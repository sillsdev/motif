using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group1)]
[Trait("MotifTestLevel", "System")]
public sealed class AssessNoStoreCommandTests(PristineProjectFixture pristine) : IDisposable
{
    private static readonly AssessmentKind[] CollectedKinds = [AssessmentKind.Coverage, AssessmentKind.Correctness];
    private readonly string _scratchRoot = MachineScope.UniqueScratch("motif-assess-nostore-tests-");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_scratchRoot)) Directory.Delete(_scratchRoot, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void NoStoreSucceedsWithoutStoreAndCreatesNoStoreOrWorkerRootFiles()
    {
        var fwDataPath = pristine.CopyProjectFile();
        var managedRoot = Path.Combine(_scratchRoot, "absent-worker-root");
        var evidenceRoot = Path.Combine(_scratchRoot, "evidence");
        Directory.CreateDirectory(evidenceRoot);

        var expectedRevision = BaselineCapturePublisher.DigestCapturedFiles(fwDataPath, CancellationToken.None);
        var assessor = CreateBatchAssessor(evidenceRoot, ["motifa", "motifb"]);
        var request = new AssessRequest(fwDataPath,
            new SelectionRequest(false, [], ["motifa", "motifb"], false, null),
            NoStore: true);

        using var workerRoot = MotifSettings.Push((MotifSettings.WorkerRoot, managedRoot));
        var outcome = AssessCommand.Run(request, managedRoot, assessor, new FakeInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var response = outcome.Value!;
        Assert.True(response.NoStore);
        Assert.Empty(response.AssessmentIds);
        Assert.Empty(response.Measurements);
        Assert.Equal(string.Empty, response.InvocationId);
        Assert.Equal(MachineScope.FullPath(fwDataPath), response.Baseline.FwDataPath);
        Assert.Equal(expectedRevision, response.Baseline.Token.BundleDigest);
        Assert.StartsWith("sha256:", response.Baseline.Token.SemanticSnapshotDigest, StringComparison.Ordinal);
        Assert.Equal(["motifa", "motifb"], response.Words.Select(word => word.Word));

        Assert.False(File.Exists(Path.ChangeExtension(fwDataPath, ".motif.db")));
        Assert.False(File.Exists(Path.ChangeExtension(fwDataPath, ".motif.db-wal")));
        Assert.False(File.Exists(Path.ChangeExtension(fwDataPath, ".motif.db-shm")));
        Assert.False(File.Exists(Path.ChangeExtension(fwDataPath, ".motif.log")));
        Assert.False(Directory.Exists(managedRoot));

        var full = AssessSummary.Full(response);
        Assert.True(full["noStore"]!.GetValue<bool>());
        Assert.Equal(expectedRevision, full["projectRevision"]!.GetValue<string>());
        Assert.Equal(expectedRevision, full["baseline"]!["token"]!["bundleDigest"]!.GetValue<string>());
        Assert.Empty(full["assessmentIds"]!.AsArray());
        Assert.Equal(2, full["words"]!.AsArray().Count);

        var page = AssessSummary.Page(response, 0, null, detailed: false);
        Assert.True(page["noStore"]!.GetValue<bool>());
        Assert.Equal(expectedRevision, page["projectRevision"]!.GetValue<string>());
        Assert.Equal(expectedRevision, page["baselineToken"]!["bundleDigest"]!.GetValue<string>());
        Assert.Null(page["assessment"]);
        Assert.Equal(2, page["words"]!.AsArray().Count);
    }

    [Fact]
    public void NoStoreSucceedsOnCopiedProjectWithAnotherProjectsStoreWithoutOtherProjectRefusal()
    {
        var otherFwDataPath = pristine.CopyProjectFile();
        var copiedFwDataPath = pristine.CopyProjectFile();
        var otherManagedRoot = Path.Combine(_scratchRoot, "other-worker-root");
        var otherStorePath = Path.ChangeExtension(otherFwDataPath, ".motif.db");
        var copiedStorePath = Path.ChangeExtension(copiedFwDataPath, ".motif.db");
        var evidenceRoot = Path.Combine(_scratchRoot, "copy-evidence");
        Directory.CreateDirectory(evidenceRoot);

        // Seed a real Motif store bound to another project, then place a copy beside the copied .fwdata.
        var seedOutcome = SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(
            new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(otherFwDataPath, NoBackground: true),
            otherManagedRoot);
        Assert.True(seedOutcome.Succeeded, seedOutcome.Refusal?.Message);
        Assert.True(File.Exists(otherStorePath));
        File.Copy(otherStorePath, copiedStorePath, overwrite: true);
        var storeHashBefore = SHA256.HashData(File.ReadAllBytes(copiedStorePath));

        var unusedWorkerRoot = Path.Combine(_scratchRoot, "unused-worker-root");
        var expectedRevision = BaselineCapturePublisher.DigestCapturedFiles(copiedFwDataPath, CancellationToken.None);
        var assessor = CreateBatchAssessor(evidenceRoot, ["alpha"]);
        var request = new AssessRequest(copiedFwDataPath,
            new SelectionRequest(false, [], ["alpha"], false, null),
            NoStore: true);

        var outcome = AssessCommand.Run(request, unusedWorkerRoot, assessor, new FakeInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var response = outcome.Value!;
        Assert.True(response.NoStore);
        Assert.Empty(response.AssessmentIds);
        Assert.Equal(expectedRevision, response.Baseline.Token.BundleDigest);
        Assert.Equal(["alpha"], response.Words.Select(word => word.Word));
        Assert.False(Directory.Exists(unusedWorkerRoot));
        Assert.Equal(storeHashBefore, SHA256.HashData(File.ReadAllBytes(copiedStorePath)));
    }

    [Fact]
    public void NoStoreRefusesDefaultSelectionAndStoreDependentOptions()
    {
        var fwDataPath = pristine.CopyProjectFile();
        var managedRoot = Path.Combine(_scratchRoot, "refusal-worker-root");
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds);

        var noSelection = AssessCommand.Run(new AssessRequest(fwDataPath, Selection: null, NoStore: true),
            managedRoot, assessor, new FakeInvoker(), null, CancellationToken.None);
        Assert.False(noSelection.Succeeded);
        Assert.Equal("selection.default-missing", noSelection.Refusal!.Code);
        Assert.DoesNotContain("--", noSelection.Refusal!.Message, StringComparison.Ordinal);

        var replaces = AssessCommand.Run(new AssessRequest(fwDataPath,
                new SelectionRequest(false, [], ["alpha"], false, null),
                ReplaceAssessmentId: "assessment/00000000-0000-0000-0000-000000000001",
                NoStore: true),
            managedRoot, assessor, new FakeInvoker(), null, CancellationToken.None);
        Assert.False(replaces.Succeeded);
        Assert.Equal(RefusalCodes.AssessNoStoreIncompatible, replaces.Refusal!.Code);

        var retryFailed = AssessCommand.Run(new AssessRequest(fwDataPath,
                new SelectionRequest(false, [], [], RetryFailed: true, RetryWorkOver: null,
                    RetrySourceAssessmentId: "assessment/00000000-0000-0000-0000-000000000001"),
                NoStore: true),
            managedRoot, assessor, new FakeInvoker(), null, CancellationToken.None);
        Assert.False(retryFailed.Succeeded);
        Assert.Equal(RefusalCodes.AssessNoStoreIncompatible, retryFailed.Refusal!.Code);

        var missingProject = AssessCommand.Run(new AssessRequest(
                Path.Combine(_scratchRoot, "missing.fwdata"),
                new SelectionRequest(false, [], ["alpha"], false, null),
                NoStore: true),
            managedRoot, assessor, new FakeInvoker(), null, CancellationToken.None);
        Assert.False(missingProject.Succeeded);
        Assert.Equal("project.not-found", missingProject.Refusal!.Code);

        Assert.False(Directory.Exists(managedRoot));
        Assert.False(File.Exists(Path.ChangeExtension(fwDataPath, ".motif.db")));
    }

    [Fact]
    public void NoStoreReturnsConfigInvalidAndChecksFlagsBeforeReadingProjectConfig()
    {
        var fwDataPath = pristine.CopyProjectFile();
        var configPath = Path.ChangeExtension(fwDataPath, ".motif.toml");
        File.WriteAllText(configPath, "[parser]\nwork-limit = \"lots\"\n");
        var managedRoot = Path.Combine(_scratchRoot, "bad-config-worker-root");
        Directory.CreateDirectory(_scratchRoot);
        var parserPath = Path.Combine(_scratchRoot, "placeholder-parser");
        File.WriteAllText(parserPath, string.Empty);

        using var workerRoot = MotifSettings.Push((MotifSettings.WorkerRoot, managedRoot));

        var incompatible = AssessCommand.Assess(new AssessRequest(fwDataPath,
                new SelectionRequest(false, [], ["alpha"], false, null),
                ReplaceAssessmentId: "assessment/00000000-0000-0000-0000-000000000001",
                NoStore: true),
            managedRoot, parserPath, null, CancellationToken.None);
        Assert.False(incompatible.Succeeded);
        Assert.Equal(RefusalCodes.AssessNoStoreIncompatible, incompatible.Refusal!.Code);

        var badConfig = AssessCommand.Assess(new AssessRequest(fwDataPath,
                new SelectionRequest(false, [], ["alpha"], false, null),
                NoStore: true),
            managedRoot, parserPath, null, CancellationToken.None);
        Assert.False(badConfig.Succeeded);
        Assert.Equal("config.invalid", badConfig.Refusal!.Code);

        Assert.False(Directory.Exists(managedRoot));
        Assert.False(File.Exists(Path.ChangeExtension(fwDataPath, ".motif.db")));
    }

    [RealParserFact]
    public void NoStoreRealParserSucceedsWithoutStoreOrWorkerRootFiles()
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "m", "o", "t", "i", "f", "a", "b");
        var fwDataPath = cache.ProjectId.Path;
        var managedRoot = Path.Combine(_scratchRoot, "real-absent-worker-root");
        var expectedRevision = BaselineCapturePublisher.DigestCapturedFiles(fwDataPath, CancellationToken.None);

        using var workerRoot = MotifSettings.Push((MotifSettings.WorkerRoot, managedRoot));
        var outcome = AssessCommand.Assess(new AssessRequest(fwDataPath,
            new SelectionRequest(false, [], ["motifa", "motifb", "mofita"], false, null),
            NoStore: true), managedRoot);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var response = outcome.Value!;
        Assert.True(response.NoStore);
        Assert.Empty(response.AssessmentIds);
        Assert.Empty(response.Measurements);
        Assert.Equal(expectedRevision, response.Baseline.Token.BundleDigest);
        Assert.Equal(3, response.Words.Count);
        Assert.Equal(2, response.Words.Count(word => word.Outcome == "analysed"));
        Assert.Equal(1, response.Words.Count(word => word.Outcome == "no-analysis"));
        Assert.False(File.Exists(Path.ChangeExtension(fwDataPath, ".motif.db")));
        Assert.False(File.Exists(Path.ChangeExtension(fwDataPath, ".motif.log")));
        Assert.False(Directory.Exists(managedRoot));
    }

    private static FakeAssessor CreateBatchAssessor(string evidenceRoot, IReadOnlyList<string> words) =>
        new("fake-assessor", CollectedKinds, rawForScope: (_, candidate, kind) => kind switch
        {
            AssessmentKind.Coverage => new AssessmentRaw.Batch(new BatchAnalysis(
                words.Select((word, index) =>
                    new WordAnalysis(index, word, 5, WordOutcome.NoAnalysis, "none")).ToArray(),
                1000, candidate, []) { PerWordParserWorkLimit = ParserWorkLimit.Default }),
            _ => new AssessmentRaw.WordMeasurements([]),
        })
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(evidenceRoot, scope, candidate),
        };
}
