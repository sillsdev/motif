using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Pins <see cref="StatsCommand"/> over a real, file-backed project store: resolving the latest Baseline
/// Assessment by default and an explicitly selected Assessment under <c>--assessment</c>, refusing absent source evidence, cache,
/// or Assessment with a distinct <c>stats.*</c> code each, the <c>--format</c>/<c>--json</c> conflict, that
/// forwarding to the invocation module preserves argument order exactly and appends <c>--json</c>
/// only for JSON rows, and that every non-completed outcome the invoker returns becomes its own refusal.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class StatsCommandTests : IDisposable
{
    private readonly PristineProjectFixture _pristine;
    private readonly string _managedRootsParent =
        Path.Combine(Path.GetTempPath(), "SIL.Motif.StatsCommandTests", Guid.NewGuid().ToString("N"));

    public StatsCommandTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
        Directory.CreateDirectory(_managedRootsParent);
    }

    public void Dispose()
    {
        try { Directory.Delete(_managedRootsParent, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void NoAssessmentIsRefusedWithoutRequiringABaseline()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var fake = new FakeInvoker();

        var outcome = Run(fwDataPath, null, StatsOutputKind.Text, [], fake);

        Assert.False(outcome.Succeeded);
        Assert.Equal("stats.no-assessment", outcome.Refusal!.Code);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void NoObjectTimingBaselineAssessmentIsRefused()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        CaptureBaseline(fwDataPath);
        var fake = new FakeInvoker();

        var outcome = Run(fwDataPath, null, StatsOutputKind.Text, [], fake);

        Assert.False(outcome.Succeeded);
        Assert.Equal("stats.no-assessment", outcome.Refusal!.Code);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void ABaselineAssessmentRecordedWithoutACacheIsRefusedWithItsOwnCode()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        CaptureBaseline(fwDataPath);
        RecordAssessment(fwDataPath, proposalId: null, cachePath: null);
        var fake = new FakeInvoker();

        var outcome = Run(fwDataPath, null, StatsOutputKind.Text, [], fake);

        Assert.False(outcome.Succeeded);
        Assert.Equal("stats.no-cache", outcome.Refusal!.Code);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void ADeletedStatisticsCacheIsRefusedWithoutInvokingTheParser()
    {
        var project = _pristine.CopyProjectFile();
        var id = RecordAssessment(project, null, "cache.sqlite");
        using var database = OpenDatabase(project);
        var record = new AssessmentRepository(database).Get(id);
        File.Delete(record.CachePath!);
        var fake = Completing("must not run");

        var result = Run(project, null, StatsOutputKind.Text, [], fake);

        Assert.Equal("stats.no-cache", result.Refusal!.Code);
        Assert.Contains("run a new Assessment", result.Refusal.Message);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void TheCurrentBaselineAssessmentIsQueriedByDefaultAndForwardingIsExact()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var baseline = CaptureBaseline(fwDataPath);
        var assessmentId = RecordAssessment(fwDataPath, proposalId: null, cachePath: "cache.sqlite");
        var fake = Completing("group    key    count" + Environment.NewLine);
        string[] forwarded = ["--Group", "word And spaces", "-x", "--group", "word"];

        var outcome = Run(fwDataPath, null, StatsOutputKind.Text, forwarded, fake);

        Assert.True(outcome.Succeeded);
        var response = outcome.Value!;
        Assert.Equal(assessmentId, response.AssessmentId);
        Assert.Equal(RetainedSource(fwDataPath, assessmentId), response.GrammarPath);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(response.GrammarPath)!, "cache.sqlite"), response.CachePath);
        Assert.Equal("group    key    count" + Environment.NewLine, response.Text);
        Assert.Null(response.Rows);
        var seen = SeenStats(fake);
        Assert.NotEqual(response.GrammarPath, seen.GrammarPath);
        Assert.NotEqual(response.CachePath, seen.CachePath);
        Assert.False(File.Exists(seen.GrammarPath));
        Assert.False(File.Exists(seen.CachePath));
        Assert.Equal(forwarded, seen.ForwardedArguments);
    }

    [Fact]
    public void JsonRowsAppendsFormatJsonlAndParsesEachLineAsAClonedElement()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        CaptureBaseline(fwDataPath);
        RecordAssessment(fwDataPath, proposalId: null, cachePath: "cache.sqlite");
        var jsonl = "{\"group\":\"word\",\"count\":3}" + Environment.NewLine +
            Environment.NewLine + // a blank line must never become a row
            "{\"group\":\"beta\",\"count\":1}" + Environment.NewLine;
        var fake = Completing(jsonl);

        var outcome = Run(fwDataPath, null, StatsOutputKind.JsonRows, ["--group", "word"], fake);

        Assert.True(outcome.Succeeded);
        var response = outcome.Value!;
        Assert.Null(response.Text);
        Assert.Equal(2, response.Rows!.Count);
        Assert.Equal("word", response.Rows[0].GetProperty("group").GetString());
        Assert.Equal(1, response.Rows[1].GetProperty("count").GetInt32());
        Assert.Equal(["--group", "word", "--json"], SeenStats(fake).ForwardedArguments);
    }

    [Fact]
    public void JsonOutputWithAForwardedFormatIsRefusedRatherThanOverridden()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        CaptureBaseline(fwDataPath);
        RecordAssessment(fwDataPath, proposalId: null, cachePath: "cache.sqlite");
        var fake = new FakeInvoker();

        var outcome = Run(fwDataPath, null, StatsOutputKind.JsonRows, ["--format", "text"], fake);

        Assert.False(outcome.Succeeded);
        Assert.Equal("stats.format-conflict", outcome.Refusal!.Code);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void JsonOutputWithAForwardedJsonFlagIsRefusedRatherThanRepeated()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        CaptureBaseline(fwDataPath);
        RecordAssessment(fwDataPath, proposalId: null, cachePath: "cache.sqlite");
        var fake = new FakeInvoker();

        var outcome = Run(fwDataPath, null, StatsOutputKind.JsonRows, ["--json"], fake);

        Assert.False(outcome.Succeeded);
        Assert.Equal("stats.format-conflict", outcome.Refusal!.Code);
        Assert.Empty(fake.Requests);
    }

    // The joined spelling is the same flag: missing it would append a second, contradictory --format.
    [Fact]
    public void JsonOutputWithAForwardedFormatWrittenWithAnEqualsSignIsAlsoRefused()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        CaptureBaseline(fwDataPath);
        RecordAssessment(fwDataPath, proposalId: null, cachePath: "cache.sqlite");
        var fake = new FakeInvoker();

        var outcome = Run(fwDataPath, null, StatsOutputKind.JsonRows, ["--format=text"], fake);

        Assert.False(outcome.Succeeded);
        Assert.Equal("stats.format-conflict", outcome.Refusal!.Code);
        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData("--group allomorph")]
    [InlineData("--group=allomorph")]
    public void AllomorphGroupingArgumentsAreForwardedForBothFlagSpellings(string arguments)
    {
        var forwarded = arguments.Split(' ');
        var fwDataPath = _pristine.CopyProjectFile();
        CaptureBaseline(fwDataPath);
        RecordAssessment(fwDataPath, proposalId: null, cachePath: "cache.sqlite");
        var fake = Completing("group    key    count" + Environment.NewLine);

        var outcome = Run(fwDataPath, null, StatsOutputKind.Text, forwarded, fake);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(forwarded, SeenStats(fake).ForwardedArguments);
    }

    [Fact]
    public void AGroupNamedAfterAnAllomorphValueElsewhereIsStillForwarded()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        CaptureBaseline(fwDataPath);
        RecordAssessment(fwDataPath, proposalId: null, cachePath: "cache.sqlite");
        var fake = new FakeInvoker();

        var outcome = Run(fwDataPath, null, StatsOutputKind.Text, ["--group", "object", "--word", "allomorph"], fake);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
    }

    [Fact]
    public void AnUnknownAssessmentIdIsRefused()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        CaptureBaseline(fwDataPath);
        var fake = new FakeInvoker();

        var outcome = Run(fwDataPath, "not-a-canonical-id", StatsOutputKind.Text, [], fake);

        Assert.False(outcome.Succeeded);
        Assert.Equal("stats.no-assessment", outcome.Refusal!.Code);
        Assert.Equal(FailureReason.NotFound, outcome.Refusal.Reason);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void AnExplicitAssessmentWithNoRecordIsRefused()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        CaptureBaseline(fwDataPath);
        var fake = new FakeInvoker();

        var outcome = Run(fwDataPath, "assessment/missing", StatsOutputKind.Text, [], fake);

        Assert.False(outcome.Succeeded);
        Assert.Equal("stats.no-assessment", outcome.Refusal!.Code);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void AnExactAssessmentIdSelectsThatAssessmentInsteadOfTheNewestBaseline()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        CaptureBaseline(fwDataPath);
        RecordAssessment(fwDataPath, proposalId: null, cachePath: "baseline-cache.sqlite");
        var selectedAssessmentId = RecordAssessment(fwDataPath, proposalId: null, cachePath: "selected-cache.sqlite");
        var fake = Completing("trial stats" + Environment.NewLine);

        var outcome = Run(fwDataPath, selectedAssessmentId, StatsOutputKind.Text, [], fake);

        Assert.True(outcome.Succeeded);
        Assert.Equal(selectedAssessmentId, outcome.Value!.AssessmentId);
        Assert.Equal("selected-cache.sqlite", Path.GetFileName(outcome.Value.CachePath));
        Assert.NotEqual(outcome.Value.CachePath, SeenStats(fake).CachePath);
    }

    [Fact]
    public void AnUnavailableParserIsRefusedRatherThanEscapingAsAnException()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        CaptureBaseline(fwDataPath);
        RecordAssessment(fwDataPath, proposalId: null, cachePath: "cache.sqlite");
        var fake = new FakeInvoker { Respond = _ => new PanGlossOutcome.Unavailable("no pangloss here") };

        var outcome = Run(fwDataPath, null, StatsOutputKind.Text, [], fake);

        Assert.False(outcome.Succeeded);
        Assert.Equal("stats.parser-unavailable", outcome.Refusal!.Code);
        Assert.Equal("no pangloss here", outcome.Refusal.Message);
    }

    [Fact]
    public void CancellationDuringTheQueryIsRefusedAsCancelled()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        CaptureBaseline(fwDataPath);
        RecordAssessment(fwDataPath, proposalId: null, cachePath: "cache.sqlite");
        var fake = new FakeInvoker { Respond = _ => new PanGlossOutcome.Cancelled() };

        var outcome = Run(fwDataPath, null, StatsOutputKind.Text, [], fake);

        Assert.False(outcome.Succeeded);
        Assert.Equal("stats.cancelled", outcome.Refusal!.Code);
    }

    [Fact]
    public void ARefusedStatsRunBecomesAParserRefusedRefusal_CarryingTheExitCode()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        CaptureBaseline(fwDataPath);
        RecordAssessment(fwDataPath, proposalId: null, cachePath: "cache.sqlite");
        var fake = new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Refused(2, "stale cache", string.Empty, "pangloss stats exited 2:\nstale cache"),
        };

        var outcome = Run(fwDataPath, null, StatsOutputKind.Text, [], fake);

        Assert.False(outcome.Succeeded);
        Assert.Equal("stats.parser-refused", outcome.Refusal!.Code);
        Assert.Equal("2", outcome.Refusal.Facts["exitCode"]);
        Assert.Contains("stale cache", outcome.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATimedOutStatsRunBecomesATimedOutRefusal()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        CaptureBaseline(fwDataPath);
        RecordAssessment(fwDataPath, proposalId: null, cachePath: "cache.sqlite");
        var fake = new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.TimedOut(TimeSpan.FromMinutes(10),
                "pangloss stats did not finish within 10 minutes and was stopped."),
        };

        var outcome = Run(fwDataPath, null, StatsOutputKind.Text, [], fake);

        Assert.Equal("stats.timed-out", outcome.Refusal!.Code);
        Assert.Equal("10", outcome.Refusal.Facts["capMinutes"]);
    }

    [Fact]
    public void AnExactAssessmentRemainsSelectedAfterANewerAssessmentAndBaseline()
    {
        var project = _pristine.CopyProjectFile();
        var original = RecordAssessment(project, null, "original.sqlite", "2026-01-01T00:00:00Z");
        RecordAssessment(project, null, "newer.sqlite", "2026-01-02T00:00:00Z");
        CaptureBaseline(project);
        var fake = Completing("original stats");
        var result = StatsCommand.Run(new StatsRequest(project, original, StatsOutputKind.Text, []), fake,
            CancellationToken.None);
        Assert.True(result.Succeeded);
        Assert.Equal(original, result.Value!.AssessmentId);
        Assert.Equal(RetainedSource(project, original), result.Value.GrammarPath);
    }

    [Fact]
    public void RetainedEvidenceWorksWithoutAnyCurrentBaselineAndIsProtectedFromParserWrites()
    {
        var project = _pristine.CopyProjectFile();
        var id = RecordAssessment(project, null, "original.sqlite");
        var source = RetainedSource(project, id);
        var expected = File.ReadAllText(source);
        var fake = new FakeInvoker { Respond = request =>
        {
            var stats = Assert.IsType<PanGlossRequest.Stats>(request);
            Assert.Equal(expected, File.ReadAllText(stats.GrammarPath));
            File.WriteAllText(stats.GrammarPath, "parser changed source");
            File.WriteAllText(stats.CachePath, "parser changed cache");
            return new PanGlossOutcome.Completed("stats", string.Empty, TimeSpan.Zero);
        }};
        var result = Run(project, null, StatsOutputKind.Text, [], fake);
        Assert.True(result.Succeeded);
        Assert.Equal(expected, File.ReadAllText(source));
        Assert.Equal("retained cache " + id, File.ReadAllText(result.Value!.CachePath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(SeenStats(fake).CachePath)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TamperedSourceOrCacheRefusesBeforeInvokingTheParser(bool source)
    {
        var project = _pristine.CopyProjectFile();
        var id = RecordAssessment(project, null, "cache.sqlite");
        using var database = OpenDatabase(project);
        var record = new AssessmentRepository(database).Get(id);
        File.WriteAllText(source ? record.Invocation!.SourcePath : record.CachePath!, "tampered");
        var fake = Completing("must not run");
        var result = Run(project, null, StatsOutputKind.Text, [], fake);
        Assert.False(result.Succeeded);
        Assert.Equal("stats.invalid-evidence", result.Refusal!.Code);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void ReplayCleanupToleratesATemporaryFileLock()
    {
        if (!OperatingSystem.IsWindows()) return;
        var project = _pristine.CopyProjectFile();
        var id = RecordAssessment(project, null, "cache.sqlite");
        using var database = OpenDatabase(project);
        var record = new AssessmentRepository(database).Get(id);
        var replay = StatsEvidenceReplay.Create(record.Invocation!, record.CachePath!, record.CacheDigest!);
        try
        {
            using var held = new FileStream(replay.CachePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            replay.Dispose();
            Assert.True(File.Exists(replay.CachePath));
        }
        finally
        {
            replay.Dispose();
        }
        Assert.False(Directory.Exists(Path.GetDirectoryName(replay.CachePath)));
    }

    [Fact]
    public void MissingInvocationEvidenceRefusesBeforeInvokingTheParser()
    {
        var project = _pristine.CopyProjectFile();
        RecordAssessment(project, null, "cache.sqlite", includeEvidence: false);
        var fake = Completing("must not run");
        var result = Run(project, null, StatsOutputKind.Text, [], fake);
        Assert.Equal("stats.no-evidence", result.Refusal!.Code);
        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExactAssessmentRefusesUnknownIdsAndWrongKinds(bool wrongKind)
    {
        var project = _pristine.CopyProjectFile();
        var id = wrongKind ? RecordAssessment(project, null, "cache.sqlite", kind: AssessmentKind.ParseTime) : "missing";
        var fake = Completing("must not run");
        var result = StatsCommand.Run(new StatsRequest(project, id, StatsOutputKind.Text, []), fake,
            CancellationToken.None);
        Assert.Equal(wrongKind ? "stats.wrong-kind" : "stats.no-assessment", result.Refusal!.Code);
        Assert.Empty(fake.Requests);
    }

    private static CommandOutcome<StatsCommandResponse> Run(string fwDataPath, string? assessmentId,
        StatsOutputKind output, IReadOnlyList<string> forwarded, IPanGlossInvoker invoker,
        CancellationToken cancellationToken = default) =>
        StatsCommand.Run(new StatsRequest(fwDataPath, assessmentId, output, forwarded), invoker, cancellationToken);

    // Answers every stats request with the same rows; what the command sent is read back from Requests.
    private static FakeInvoker Completing(string standardOutput) => new()
    {
        Respond = _ => new PanGlossOutcome.Completed(standardOutput, string.Empty, TimeSpan.Zero),
    };

    private static PanGlossRequest.Stats SeenStats(FakeInvoker fake) =>
        Assert.IsType<PanGlossRequest.Stats>(Assert.Single(fake.Requests).Request);

    private BaselineCaptureResponse CaptureBaseline(string fwDataPath)
    {
        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), NewManagedRoot());
        Assert.True(outcome.Succeeded);
        return outcome.Value!;
    }

    private string NewManagedRoot()
    {
        var root = Path.Combine(_managedRootsParent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    // ProposalId is a real foreign key; a Trial Assessment needs a Proposal row to point at.
    private static void SeedProposal(string fwDataPath, CanonicalId proposalId) =>
        new ProposalRepository(OpenDatabase(fwDataPath)).SaveRevision(new ProposalRevisionRecord(
            proposalId, "sha256:" + new string('2', 64), "{}", "proposed", null, null, null));

    private static string RecordAssessment(string fwDataPath, CanonicalId? proposalId, string? cachePath,
        string? savedUtc = null, AssessmentKind kind = AssessmentKind.ObjectTiming, bool includeEvidence = true)
    {
        var repository = new AssessmentRepository(OpenDatabase(fwDataPath));
        var assessmentId = CanonicalId.Mint("assessment/").Value;
        var run = Path.Combine(Path.GetDirectoryName(fwDataPath)!, "evidence", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        var source = Path.Combine(run, "source.fwdata");
        File.WriteAllText(source, "retained grammar " + assessmentId);
        if (cachePath is not null)
        {
            cachePath = Path.Combine(run, cachePath);
            File.WriteAllText(cachePath, "retained cache " + assessmentId);
        }
        var evidence = new BatchInvocationEvidence(Guid.NewGuid().ToString("N"), source,
            BatchInvocationEvidence.DigestFile(source), "sha256:executable", "words.txt", "sha256:words",
            "rows.tsv", "sha256:rows", "stderr.txt", "sha256:stderr", 1000, 200000, 1, true);
        repository.Record(new NewAssessmentRecord(
            AssessmentId: assessmentId,
            ProposalId: proposalId,
            ProposalIntentDigest: null,
            Assessor: "fake-assessor",
            Kind: kind.ToStoredKind(),
            ScopeJson: "{}",
            ScopeDigest: "sha256:" + new string('0', 64),
            Subject: new AssessmentSubject.Words(Selection.Create("test", Array.Empty<string>()), "none", "1"),
            BaselineToken: "{}",
            OutcomeDigest: "sha256:" + new string('0', 64),
            SemanticDigest: "sha256:" + new string('0', 64),
            GrammarSourceSha256: "sha256:" + new string('0', 64),
            ModelFingerprint: "fp",
            Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words(Array.Empty<AssessedWord>(), cachePath, cachePath is null ? null : BatchInvocationEvidence.DigestFile(cachePath), []) with { Invocation = includeEvidence ? evidence : null },
            SavedUtc: savedUtc
        ));
        return assessmentId;
    }

    private static string RetainedSource(string fwDataPath, string assessmentId)
    {
        using var database = OpenDatabase(fwDataPath);
        return new AssessmentRepository(database).Get(assessmentId).Invocation!.SourcePath;
    }

    private static MotifDatabase OpenDatabase(string fwDataPath)
    {
        var project = new ProjectLocator(Path.GetFullPath(fwDataPath), Path.GetFileNameWithoutExtension(fwDataPath));
        var databasePath = ProjectDatabaseCatalog.DatabasePathFor(project);
        return MotifDatabase.OpenOwned(databasePath, project, MotifSchema.CurrentSchema, new Version(1, 0));
    }
}
