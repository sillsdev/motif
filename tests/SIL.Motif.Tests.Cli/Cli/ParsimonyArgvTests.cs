using SIL.Motif.Host;
using SIL.Motif.Commands.Baselines;
using System.Diagnostics;
using System.Text.Json;
using SIL.Motif.Cli;
using SIL.Motif.Commands;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class ParsimonyArgvTests : IDisposable, IClassFixture<ParsimonyArgvTests.SharedFixture>
{
    public sealed class SharedFixture : IDisposable
    {
        private readonly PristineProjectFixture _pristine;
        private readonly string _root = MachineScope.UniqueScratch("motif-cli-parsimony-fixture-");
        private readonly string _parserDir;
        private readonly string _parserPath;
        private readonly string _workDir;
        private readonly string _workerRoot;
        private readonly string _baselineSnapshotDir;
        private readonly string _baselineWorkerSnapshotDir;
        private string? _baselineFwDataName;
        private bool _baselineBuilt;

        public SharedFixture(PristineProjectFixture pristine)
        {
            _pristine = pristine;
            Directory.CreateDirectory(_root);
            _parserDir = Path.Combine(_root, "parser");
            _parserPath = FakeParser.CopyRecordingInvocations(_parserDir);
            _workDir = Path.Combine(_root, "work");
            _workerRoot = Path.Combine(_root, "worker");
            _baselineSnapshotDir = Path.Combine(_root, "baseline-snapshot");
            _baselineWorkerSnapshotDir = Path.Combine(_root, "baseline-worker-snapshot");
        }

        internal SeededProject Seed => _pristine.Seed;

        internal string PrepareFactsParser(object fixture)
        {
            // Clear invocation logs so each test observes only its own parser calls.
            foreach (var name in new[] { "_pangloss-invocations.log", "_pangloss-stored-analyses.log" })
            {
                var log = Path.Combine(_parserDir, name);
                if (File.Exists(log)) File.Delete(log);
            }
            FakeParser.WriteFactsFixture(_parserPath, fixture);
            return _parserPath;
        }

        internal (string Project, string WorkerRoot) RestoreBaselineProject()
        {
            if (!_baselineBuilt)
            {
                BuildBaselineSnapshot();
                _baselineBuilt = true;
            }
            RestoreDirectory(_baselineSnapshotDir, _workDir);
            RestoreDirectory(_baselineWorkerSnapshotDir, _workerRoot);
            return (Path.Combine(_workDir, _baselineFwDataName!), _workerRoot);
        }

        private void BuildBaselineSnapshot()
        {
            ResetTargetDirectory(_workDir);
            ResetTargetDirectory(_workerRoot);
            var copiedPath = _pristine.CopyProjectFile();
            var copiedDir = Path.GetDirectoryName(copiedPath)!;
            try
            {
                CopyDirectory(copiedDir, _workDir);
            }
            finally
            {
                TryDeleteDirectory(copiedDir);
            }
            _baselineFwDataName = Path.GetFileName(copiedPath);
            var workProject = Path.Combine(_workDir, _baselineFwDataName);
            try
            {
                Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(workProject), _workerRoot).Succeeded);
                SnapshotDirectoryAtomic(_workDir, _baselineSnapshotDir);
                SnapshotDirectoryAtomic(_workerRoot, _baselineWorkerSnapshotDir);
            }
            catch
            {
                TryDeleteDirectory(_baselineSnapshotDir);
                TryDeleteDirectory(_baselineWorkerSnapshotDir);
                QuiesceAllDatabases(_workDir);
                QuiesceAllDatabases(_workerRoot);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_workerRoot);
                throw;
            }
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string targetDir)
        {
            QuiesceAndCheckpoint(sourceDir);
            var stagingDir = targetDir + ".staging";
            QuiesceAllDatabases(stagingDir);
            if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                QuiesceAllDatabases(targetDir);
                if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static void RestoreDirectory(string snapshotDir, string targetDir)
        {
            var stores = CollectMotifStores(targetDir);
            QuiesceAllDatabases(targetDir);
            if (Directory.Exists(targetDir))
                Directory.Delete(targetDir, recursive: true);
            foreach (var store in stores)
                StoreFiles.DeleteOrphanSidecars(store);
            CopyDirectory(snapshotDir, targetDir);
        }

        private static void ResetTargetDirectory(string targetDir)
        {
            var stores = CollectMotifStores(targetDir);
            QuiesceAllDatabases(targetDir);
            if (Directory.Exists(targetDir))
                Directory.Delete(targetDir, recursive: true);
            foreach (var store in stores)
                StoreFiles.DeleteOrphanSidecars(store);
        }

        private static HashSet<string> CollectMotifStores(params string[] roots)
        {
            var stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                foreach (var fwData in Directory.EnumerateFiles(root, "*.fwdata", SearchOption.TopDirectoryOnly))
                    stores.Add(StorePathFor(fwData));
                foreach (var db in Directory.EnumerateFiles(root, "*.motif.db", SearchOption.AllDirectories))
                    stores.Add(db);
            }
            return stores;
        }

        private static void QuiesceAndCheckpoint(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var databasePath in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                {
                    StoreFiles.Quiesce(databasePath);
                    // Only *.motif.db uses the exclusive checkpoint helper; motif.db is quiesced only.
                    if (databasePath.EndsWith(".motif.db", StringComparison.OrdinalIgnoreCase) && File.Exists(databasePath))
                        MotifDatabase.CheckpointHeldExclusively(databasePath);
                }
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        internal static void QuiesceAllDatabases(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var databasePath in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                {
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            QuiesceAllDatabases(_workDir);
            QuiesceAllDatabases(_workerRoot);
            QuiesceAllDatabases(_root);
            TryDeleteDirectory(_root);
        }
    }

    private readonly PristineProjectFixture _pristine;
    private readonly SharedFixture _shared;
    private readonly string _root = MachineScope.Scratch(nameof(ParsimonyArgvTests), Guid.NewGuid().ToString("N"));
    private readonly string _workerRoot;
    private readonly string _project;

    public ParsimonyArgvTests(PristineProjectFixture pristine, SharedFixture shared)
    {
        _pristine = pristine;
        _shared = shared;
        Directory.CreateDirectory(_root);
        _workerRoot = Path.Combine(_root, "worker");
        _project = Path.Combine(_root, "sample.fwdata");
        File.WriteAllText(_project, "<languageproject/>");
    }

    public void Dispose()
    {
        SharedFixture.QuiesceAllDatabases(_root);
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task TheGrammarGroupCapturesItsOwnBaselineAndReportsItsMeasures()
    {
        var project = _pristine.CopyProjectFile();
        var parserPath = FactsParser();

        var result = await CliInProcess.RunDrainingAsync(StartWithParser(parserPath,
            "parsimony", "--project", project, "--group", "grammar", "--json"));

        Assert.True(result.ExitCode == 0, result.Error + result.Output);
        var set = JsonSerializer.Deserialize<ParsimonyReportSetResponse>(result.Output,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var grammarIds = SIL.Motif.Host.Parsimony.ParsimonyAdmission.MeasureIdsFor(ParsimonyGroupRequest.Grammar);
        Assert.Equal(grammarIds, set!.Reports.Select(report => Assert.Single(report.MeasureRuns).MeasureId));
        Assert.Equal(grammarIds.Count, set.Reports.Count);
        Assert.Null(set.Note);
    }

    [Fact]
    public async Task StatusForAProposalNoTrialHasRunReadsNotYetRunAndQueuesNothing()
    {
        var project = _pristine.CopyProjectFile();
        var proposal = CanonicalId.Mint("proposal/").Value;

        var result = await CliInProcess.RunDrainingAsync(StartWithParser(FactsParser(),
            "parsimony", "status", "--project", project, "--proposal", proposal, "--json"));

        Assert.True(result.ExitCode == 0, result.Error + result.Output);
        var status = JsonSerializer.Deserialize<ProposalParsimonyStatus>(result.Output,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(ProposalParsimonyState.NotYetRun, status.State);
        Assert.True(status.Advisory);
        Assert.Equal(proposal, status.ProposalId);
        Assert.Equal(2, status.Groups.Count);
    }

    [Fact]
    public async Task AllWithoutAParsimonySelectionRunsTheGrammarGroupAndSaysOnceHowToChooseTexts()
    {
        var project = _pristine.CopyProjectFile();
        var parserPath = FactsParser();

        var result = await CliInProcess.RunDrainingAsync(StartWithParser(parserPath,
            "parsimony", "--project", project, "--group", "all"));

        Assert.True(result.ExitCode == 0, result.Error + result.Output);
        Assert.Equal(1, result.Output.Split(ParsimonyCommands.TextGroupSkippedNote).Length - 1);
        Assert.Contains("selection set-parsimony", result.Output, StringComparison.Ordinal);

        var text = await CliInProcess.RunDrainingAsync(StartWithParser(parserPath,
            "parsimony", "--project", project, "--group", "text", "--json"));
        Assert.NotEqual(0, text.ExitCode);
        Assert.Contains("parsimony.parsimony-selection-not-configured", text.Output + text.Error,
            StringComparison.Ordinal);

        var clash = await CliInProcess.RunDrainingAsync(StartWithParser(parserPath,
            "parsimony", "--project", project, "--group", "grammar", "--evidence-scope", "project-approved"));
        Assert.NotEqual(0, clash.ExitCode);
    }

    [Fact]
    public async Task MeasureAllWaitStoresOneReportPerMeasureOnOneBundleAndReturnsThemAsJson()
    {
        var (project, workerRoot) = _shared.RestoreBaselineProject();
        var parserPath = FactsParser();

        var result = await CliInProcess.RunDrainingAsync(StartInWorker(workerRoot, parserPath,
            "parsimony", "--project", project, "--measure", "all", "--evidence-scope", "project-approved",
            "--wait", "--json"));

        Assert.True(result.ExitCode == 0, result.Error + result.Output);
        Assert.Empty(result.Error);
        var set = JsonSerializer.Deserialize<ParsimonyReportSetResponse>(result.Output,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(set);
        var supported = SIL.Motif.Host.Parsimony.ParsimonyAdmission.SupportedMeasureIds();
        Assert.Equal(supported, set!.Reports.Select(report => Assert.Single(report.MeasureRuns).MeasureId));
        Assert.All(set.Reports, report => Assert.Equal(set.BundleId, report.Inputs.BundleId));
        Assert.Equal(new[] { "describe", "grammar-health" }, FakeParser.Invocations(parserPath));
    }

    [Fact]
    public async Task MeasureAllIsRefusedForACandidateComparison()
    {

        var result = await CliInProcess.RunDrainingAsync(StartWithParser(null,
            "parsimony", "--project", _project, "--dry-run", "job/none", "--measure", "all", "--json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("parsimony.invalid-measure", result.Output + result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void TheWholeReportCommandRepeatsARepeatedFlagOncePerValue()
    {
        var command = PagingFlags.OutCommand("parsimony", new Dictionary<string, string>
        {
            ["assessment"] = "coverage/one\ncoverage/two",
            ["wait"] = "true",
        });

        Assert.Equal("motif parsimony --assessment coverage/one --assessment coverage/two --wait --out <file>",
            command);
    }

    [Theory]
    [InlineData("--wait")]
    [InlineData("--group", "all")]
    public async Task OutWithoutAFileIsRefusedBeforeAnythingIsMeasured(params string[] path)
    {
        var result = await CliInProcess.RunDrainingAsync(StartWithParser(FactsParser(),
            ["parsimony", "--project", _project, .. path, "--out", "--json"]));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("--out needs a file path.", result.Output + result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WaitCutsABaselineReportOverTheReadBudgetAndNamesTheRest()
    {
        var (project, workerRoot) = _shared.RestoreBaselineProject();
        var primary = _shared.Seed.FirstLexemeFormId.ToString("D").ToLowerInvariant();
        var other = _shared.Seed.SecondLexemeFormId.ToString("D").ToLowerInvariant();
        var parserPath = _shared.PrepareFactsParser(new
        {
            prohibitions = Enumerable.Range(1, 250).Select(number => Prohibition(
                $"00000000-0000-0000-0000-{number:D12}", primary, other, "somewhereToLeft")).ToArray(),
        });

        var result = await CliInProcess.RunDrainingAsync(StartInWorker(workerRoot, parserPath,
            "parsimony", "--project", project, "--measure", "P-adhoc-duplicate", "--evidence-scope",
            "project-approved", "--wait", "--json"));

        Assert.True(result.ExitCode == 0, result.Error + result.Output);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(result.Output) <= 8192, result.Output.Length.ToString());
        var response = JsonSerializer.Deserialize<ParsimonyReportResponse>(result.Output,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.True(response.FindingsTotal > 100, response.FindingsTotal?.ToString());
        Assert.NotEmpty(response.Findings);
        Assert.Equal(response.FindingsTotal - response.Findings.Count, response.FindingsOmitted);
        Assert.NotNull(response.NotesOmitted);
        Assert.Contains("counts are for the whole Report", response.NextStep);
        Assert.Contains("--measure P-adhoc-duplicate", response.NextStep);
        Assert.Contains("--wait --out <file>", response.NextStep);

        var outFile = Path.Combine(_root, "whole-report.json");
        var written = await CliInProcess.RunDrainingAsync(StartInWorker(workerRoot, parserPath,
            "parsimony", "--project", project, "--measure", "P-adhoc-duplicate", "--evidence-scope",
            "project-approved", "--wait", "--out", outFile, "--json"));

        Assert.True(written.ExitCode == 0, written.Error + written.Output);
        var header = JsonSerializer.Deserialize<ParsimonyReportResponse>(written.Output,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Empty(header.Findings);
        Assert.NotNull(header.Out);
        var whole = JsonSerializer.Deserialize<ParsimonyReportResponse>(File.ReadAllText(outFile),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(response.FindingsTotal, whole.Findings.Count);
        var listed = response.Findings.Select(finding => finding.FindingId).ToHashSet();
        Assert.Contains(whole.Findings, finding => !listed.Contains(finding.FindingId));
        Assert.Equal(header.ReportId, whole.ReportId);
    }

    [Fact]
    public async Task WaitStoresAndReturnsTheBaselineReportAsJson()
    {
        var (project, workerRoot) = _shared.RestoreBaselineProject();

        var parserPath = FactsParser();
        var start = StartInWorker(workerRoot, parserPath,
            "parsimony", "--project", project, "--measure", "P-adhoc-duplicate", "--evidence-scope",
            "project-approved", "--wait", "--json");
        var result = await CliInProcess.RunDrainingAsync(start);

        Assert.True(result.ExitCode == 0, result.Error + result.Output);
        Assert.Empty(result.Error);
        var response = JsonSerializer.Deserialize<ParsimonyReportResponse>(result.Output,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(response);
        Assert.Equal("baseline", response!.Inputs.InputKind);
        Assert.Equal(ParsimonyEvidenceScopeKind.ProjectApproved, response.Inputs.EvidenceScope);
        Assert.NotNull(response.JoinQuality);
        Assert.Equal("project-approved", response.JoinQuality.Scope);
        Assert.Empty(response.AssessmentIds);
        Assert.Empty(response.Inputs.AssessmentIds);
        Assert.Equal(2, response.Findings.Count);
        Assert.All(response.Findings, finding =>
        {
            Assert.Equal(2, finding.Number.Numerator);
            Assert.Equal(3, finding.Number.Denominator);
        });
        Assert.DoesNotContain(response.Findings,
            finding => finding.AttachesTo.Identity == "00000000-0000-0000-0000-000000000003");

        Assert.Equal(new[] { "describe", "grammar-health" }, FakeParser.Invocations(parserPath));
    }

    [Fact]
    public async Task ParsimonyCommandReachesProjectValidationWhenAssistantToolsAreOff()
    {
        var start = StartWithParser("missing-pangloss",
            "parsimony", "--project", Path.Combine(_root, "missing.fwdata"), "--json");

        var result = await CliInProcess.RunDrainingAsync(start);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Empty(result.Output);
        using var refusal = JsonDocument.Parse(result.Error);
        Assert.Equal("project.not-found", refusal.RootElement.GetProperty("code").GetString());
    }

    private string FactsParser()
    {
        var primary = _shared.Seed.FirstLexemeFormId.ToString("D").ToLowerInvariant();
        var other = _shared.Seed.SecondLexemeFormId.ToString("D").ToLowerInvariant();
        return _shared.PrepareFactsParser(new
        {
            prohibitions = new[]
            {
                Prohibition("00000000-0000-0000-0000-000000000001", primary, other, "somewhereToLeft"),
                Prohibition("00000000-0000-0000-0000-000000000002", primary, other, "somewhereToLeft"),
                Prohibition("00000000-0000-0000-0000-000000000004", primary, other, "somewhereToLeft"),
                Prohibition("00000000-0000-0000-0000-000000000003", primary, other, "adjacentToLeft"),
                Prohibition("00000000-0000-0000-0000-000000000005", primary, other, "somewhereToLeft",
                    disabled: true),
                Prohibition("00000000-0000-0000-0000-000000000006", primary, other, "somewhereToLeft",
                    loaded: null),
            },
        });
    }

    private static object Prohibition(string id, string primary, string other, string adjacency,
        bool disabled = false, bool? loaded = true) => new
    {
        prohibitionGuid = id,
        kind = "allomorph",
        disabled,
        adjacency,
        primaryGuid = primary,
        targetKind = "allomorph",
        others = new[] { new { targetGuid = other, targetKind = "allomorph" } },
        loaded,
    };

    private ProcessStartInfo StartWithParser(string? parserPath, params string[] args) =>
        StartInWorker(_workerRoot, parserPath, args);

    private static ProcessStartInfo StartInWorker(string workerRoot, string? parserPath, params string[] args) =>
        CliProcess.CreateStartInfo(workerRoot, parserPath, false, args);
}
