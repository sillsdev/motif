using SIL.Motif.Host.Platform;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

public sealed class TrialReviewArgvTests(TrialReviewArgvTests.MixedStoppedTrialFixture mixedStopped)
    : IClassFixture<TrialReviewArgvTests.MixedStoppedTrialFixture>
{
    public sealed class MixedStoppedTrialFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-cli-review-fixture-");
        private readonly string _sharedWorkDir;
        private readonly string _emptyStoreSnapshotDir;
        private readonly string _emptyPublishedSnapshotDir;
        private readonly string _rejectedAlphaPublishedSnapshotDir;
        private readonly string _legacy5100PublishedSnapshotDir;
        private readonly string _large5100BeforeSnapshotDir;
        private readonly string _largeLossCompleteSnapshotDir;
        private readonly string _largeLossIncompleteSnapshotDir;

        private bool _hasEmptyStore;
        private (string Proposal, string Job, ReportView Report)? _emptyPublished;
        private (string Proposal, string Job)? _rejectedAlphaPublished;
        private (string Proposal, string Job, string[] Words)? _legacy5100Published;
        private (string Proposal, string Job, string BeforePartial, string ReferenceJson, string BaselineJson, string[] Words)? _large5100Before;
        private (string Proposal, string Job, string[] Words, string[] Lost)? _largeLossComplete;
        private (string Proposal, string Job, string[] Words, string[] Lost)? _largeLossIncomplete;

        internal static readonly string[] Words5100 =
            Enumerable.Range(0, 5100).Select(index => "word-" + index.ToString("D4")).ToArray();

        internal readonly (string Project, string Proposal, string Job, string Root, string[] Stopped, string[] Lost) Seed;
        internal readonly (string Project, string Proposal, string Job, string Root) Witness450;
        internal readonly (string Project, string Proposal, string Job, string Root) Loss5;

        public MixedStoppedTrialFixture()
        {
            Directory.CreateDirectory(_root);
            _sharedWorkDir = Path.Combine(_root, "shared-work");
            _emptyStoreSnapshotDir = Path.Combine(_root, "empty-store-snapshot");
            _emptyPublishedSnapshotDir = Path.Combine(_root, "empty-published-snapshot");
            _rejectedAlphaPublishedSnapshotDir = Path.Combine(_root, "rejected-alpha-published-snapshot");
            _legacy5100PublishedSnapshotDir = Path.Combine(_root, "legacy-5100-published-snapshot");
            _large5100BeforeSnapshotDir = Path.Combine(_root, "large-5100-before-snapshot");
            _largeLossCompleteSnapshotDir = Path.Combine(_root, "large-loss-complete-snapshot");
            _largeLossIncompleteSnapshotDir = Path.Combine(_root, "large-loss-incomplete-snapshot");

            Seed = SeedMixedStoppedTrial(stoppedCount: 30, lostCount: 5, publishExport: true);
            Assert.True(TrialReviewReads.ReadJob(Seed.Project, MotifProductVersion.CurrentText, Seed.Proposal, Seed.Job).Succeeded);

            var witnessWords = Enumerable.Range(0, 450).Select(index => "w" + index.ToString("D4")).ToArray();
            Witness450 = SeedTrialFresh(_ => ([], []), witnessWords);
            Assert.True(TrialReviewReads.ReadJob(Witness450.Project, MotifProductVersion.CurrentText, Witness450.Proposal, Witness450.Job).Succeeded);

            var reader = new SIL.Motif.Host.PanGloss.ReadingSignatureReader(null);
            var a = reader.Capture(new ParseAnalysis([new ParseMorph(Form, Msa, null, null)]))
                with { MorphemeAcceptance = [ReadingAcceptance.LexiconBacked] };
            ParseWordEvidence Parsed(string word, params ParseAnalysis[] readings) =>
                new("pangloss.parse-analysis", 0, word, 0, false, false, false, readings, []);
            var lossWords = Enumerable.Range(0, 5).Select(index => "w" + index).ToArray();
            Loss5 = SeedTrialFresh(_ => (
                lossWords.Select(word => new TrialReviewObservation("case-" + word, word, "analysed", Parsed(word, a))).ToArray(),
                lossWords.Select(word => new TrialReviewObservation("case-" + word, word, "no-analysis", Parsed(word))).ToArray()),
                lossWords, expectedLosses: lossWords);
            Assert.True(TrialReviewReads.ReadJob(Loss5.Project, MotifProductVersion.CurrentText, Loss5.Proposal, Loss5.Job).Succeeded);
        }

        internal (string Project, string Root) RestoreEmptyStore()
        {
            if (!_hasEmptyStore)
            {
                var (project, _) = PrepareCleanSharedWork();
                using (ProjectMotifDatabase.Open(project)) { }
                SnapshotDirectoryAtomic(_sharedWorkDir, project, _emptyStoreSnapshotDir);
                _hasEmptyStore = true;
            }
            var restored = RestoreDirectory(_emptyStoreSnapshotDir, _sharedWorkDir);
            return (restored, _sharedWorkDir);
        }

        internal (string Project, string Proposal, string Job, string Root, ReportView Report) RestoreEmptyPublishedTrial()
        {
            if (_emptyPublished is null)
            {
                var seed = SeedTrialInto(RestoreEmptyStore(), _ => ([], []), []);
                var (database, report) = PublishSavedTrial(seed).GetAwaiter().GetResult();
                using (database) { }
                SnapshotDirectoryAtomic(_sharedWorkDir, seed.Project, _emptyPublishedSnapshotDir);
                _emptyPublished = (seed.Proposal, seed.Job, report);
            }
            var project = RestoreDirectory(_emptyPublishedSnapshotDir, _sharedWorkDir);
            return (project, _emptyPublished.Value.Proposal, _emptyPublished.Value.Job, _sharedWorkDir, _emptyPublished.Value.Report);
        }

        internal (string Project, string Proposal, string Job, string Root) RestoreRejectedAlphaPublishedTrial()
        {
            if (_rejectedAlphaPublished is null)
            {
                var seed = SeedTrialInto(RestoreEmptyStore(), _ => (
                    [new TrialReviewObservation("case-alpha", "alpha", "skipped", Rejected("alpha"))],
                    [new TrialReviewObservation("case-alpha", "alpha", "analysed", Analysed("alpha"))]),
                    ["alpha"], recordBuild: true);
                var (database, _) = PublishSavedTrial(seed).GetAwaiter().GetResult();
                using (database) { }
                SnapshotDirectoryAtomic(_sharedWorkDir, seed.Project, _rejectedAlphaPublishedSnapshotDir);
                _rejectedAlphaPublished = (seed.Proposal, seed.Job);
            }
            var project = RestoreDirectory(_rejectedAlphaPublishedSnapshotDir, _sharedWorkDir);
            return (project, _rejectedAlphaPublished.Value.Proposal, _rejectedAlphaPublished.Value.Job, _sharedWorkDir);
        }

        internal (string Project, string Proposal, string Job, string Root, string[] Words) RestoreLegacy5100Published()
        {
            if (_legacy5100Published is null)
            {
                var words = Words5100;
                var seed = SeedTrialInto(RestoreEmptyStore(), _ => (
                    words.Select(word => new TrialReviewObservation("case-" + word, word, "analysed", Analysed(word))).ToArray(),
                    words.Select(word => new TrialReviewObservation("case-" + word, word,
                        word == words[0] ? "no-analysis" : "analysed",
                        word == words[0] ? NoAnalysis(word) : Analysed(word))).ToArray()), words);
                Assert.True(TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job).Succeeded);
                SnapshotDirectoryAtomic(_sharedWorkDir, seed.Project, _legacy5100PublishedSnapshotDir);
                _legacy5100Published = (seed.Proposal, seed.Job, words);
            }
            var project = RestoreDirectory(_legacy5100PublishedSnapshotDir, _sharedWorkDir);
            return (project, _legacy5100Published.Value.Proposal, _legacy5100Published.Value.Job, _sharedWorkDir, _legacy5100Published.Value.Words);
        }

        internal (string Project, string Proposal, string Job, string Root, string[] Words) RestoreLarge5100WithAfter(
            string outcome)
        {
            if (_large5100Before is null)
            {
                var (project, _) = RestoreEmptyStore();
                var words = Words5100;
                var proposal = CanonicalId.Mint("proposal/").Value;
                const string job = "job/cli-wait";
                string? beforePartial = null;
                string? referenceJson = null;
                string? baselineJson = null;
                var seeded = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, locator) =>
                {
                    var key = ProjectWorkspaceKey.Compute(locator);
                    var inputs = new FrozenReviewInputs(key, proposal, "scope", "manifest", null, [], [],
                        words.Select((word, index) => new ReviewPlannedCase("case-" + word, "key-" + word, word, "ws", null, [], [])
                        {
                            ExplicitInput = new ExplicitTrialInput(index + 1, word),
                        }).ToArray());
                    var digest = "sha256:" + new string('a', 64);
                    var baseline = new BaselineToken(key, digest, "v1", "2026-01-01T00:00:00Z", digest);
                    var reference = ReviewInputArtifacts.Store(database,
                        new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
                    var proposalJson = JsonSerializer.Serialize(new
                    {
                        contractVersions = new Dictionary<string, string>(),
                        proposalId = proposal,
                        operations = Array.Empty<object>(),
                    });
                    var revision = FrozenProposalRevision.Create(proposalJson);
                    new ProposalRepository(database).SaveRevision(new ProposalRevisionRecord(CanonicalId.Parse(proposal),
                        revision.IntentDigest, revision.ProposalJson, "proposed", null, null, null), TestActors.Person.Identity);
                    var before = words.Select(word => new TrialReviewObservation("case-" + word, word, "analysed", Analysed(word))).ToArray();
                    beforePartial = TrialReviewEvidence.StoreBefore(database, before);
                    referenceJson = JsonSerializer.Serialize(reference, MotifJson.CreateOptions());
                    baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
                    return CommandOutcome<string>.Success("seeded");
                });
                Assert.True(seeded.Succeeded, seeded.Refusal?.Message);
                SnapshotDirectoryAtomic(_sharedWorkDir, project, _large5100BeforeSnapshotDir);
                _large5100Before = (proposal, job, beforePartial!, referenceJson!, baselineJson!, words);
            }

            var meta = _large5100Before.Value;
            var restored = RestoreDirectory(_large5100BeforeSnapshotDir, _sharedWorkDir);
            var recorded = ProjectStoreCommand.Run<string>(restored, MotifProductVersion.CurrentText, (database, locator) =>
            {
                var key = ProjectWorkspaceKey.Compute(locator);
                var reference = JsonSerializer.Deserialize<ReviewInputReference>(meta.ReferenceJson, MotifJson.CreateOptions())!;
                var proposalJson = JsonSerializer.Serialize(new
                {
                    contractVersions = new Dictionary<string, string>(),
                    proposalId = meta.Proposal,
                    operations = Array.Empty<object>(),
                });
                var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference, ReviewBeforePartial: meta.BeforePartial);
                var inputNode = JsonSerializer.SerializeToNode(input, MotifJson.CreateOptions())!.AsObject();
                inputNode["expectedLosses"] = null;
                var after = meta.Words.Skip(1).Select(word => new TrialReviewObservation("case-" + word, word, "analysed", Analysed(word)))
                    .Select(item => item.Word == meta.Words[1] ? item with { Outcome = outcome, Morphology = null } : item)
                    .ToArray();
                var afterId = "assessment/" + Guid.NewGuid().ToString("N");
                var selection = SIL.Motif.Host.Corpus.Selection.Create("scope", meta.Words);
                new AssessmentRepository(database).Record(new NewAssessmentRecord(afterId, null, null, "pangloss",
                    "Coverage", "{}", "scope", new SIL.Motif.Host.Assess.AssessmentSubject.Words(selection, "none", "1"),
                    meta.BaselineJson, null, null, "grammar", null, null, null,
                    new AssessmentRecordMaterial.Words(after.Select(row =>
                        new SIL.Motif.Host.Parser.AssessedWord(row.Word, row.Outcome, []) { Morphology = row.Morphology }).ToArray(), null)));
                var resultJson = JsonSerializer.Serialize(new
                {
                    reviewAfter = new[] { new ReviewAfterPartition("ws", after.Select(row => row.CaseKey).ToArray(), [afterId]) },
                    build = (object?)null,
                }, MotifJson.CreateOptions());
                new JobRepository(database).RecordInterrupted(meta.Job, key, "trial", inputNode.ToJsonString(),
                    resultJson, "2026-01-01T00:00:00Z", JobStatus.Failed);
                return CommandOutcome<string>.Success("seeded");
            });
            Assert.True(recorded.Succeeded, recorded.Refusal?.Message);
            return (restored, meta.Proposal, meta.Job, _sharedWorkDir, meta.Words);
        }

        internal (string Project, string Proposal, string Job, string Root, string[] Words, string[] Lost) RestoreLargeLossSeed(
            bool expected, bool incomplete)
        {
            ref var cached = ref (incomplete ? ref _largeLossIncomplete : ref _largeLossComplete);
            var snapshotDir = incomplete ? _largeLossIncompleteSnapshotDir : _largeLossCompleteSnapshotDir;
            if (cached is null)
            {
                var words = Words5100;
                var lost = words.Take(7).ToArray();
                var seed = SeedTrialInto(RestoreEmptyStore(), _ => (
                    words.Select(word => new TrialReviewObservation("case-" + word, word, "analysed", Analysed(word))).ToArray(),
                    words.Select(word => new TrialReviewObservation("case-" + word, word,
                        lost.Contains(word) ? "no-analysis" : "analysed",
                        lost.Contains(word) ? NoAnalysis(word) : Analysed(word)))
                        .Where(item => !incomplete || item.Word != words[^1]).ToArray()),
                    words, [Approved(Form)], []);
                SnapshotDirectoryAtomic(_sharedWorkDir, seed.Project, snapshotDir);
                cached = (seed.Proposal, seed.Job, words, lost);
            }
            var meta = cached.Value;
            var project = RestoreDirectory(snapshotDir, _sharedWorkDir);
            if (expected)
            {
                using var database = ProjectMotifDatabase.Open(project);
                using var connection = database.OpenConnection();
                using var update = connection.CreateCommand();
                update.CommandText = "UPDATE JobPayloads SET InputJson = json_set(InputJson, '$.expectedLosses', json($expected)) WHERE JobId = $job;";
                update.Parameters.AddWithValue("$expected", JsonSerializer.Serialize(meta.Lost));
                update.Parameters.AddWithValue("$job", meta.Job);
                Assert.Equal(1, update.ExecuteNonQuery());
            }
            return (project, meta.Proposal, meta.Job, _sharedWorkDir, meta.Words, meta.Lost);
        }

        private (string Project, string Root) PrepareCleanSharedWork()
        {
            var project = Path.Combine(_sharedWorkDir, "project.fwdata");
            var storePath = StorePathFor(project);
            StoreFiles.Quiesce(storePath);
            if (Directory.Exists(_sharedWorkDir))
            {
                StoreFiles.DeleteOrphanSidecars(storePath);
                Directory.Delete(_sharedWorkDir, recursive: true);
            }
            Directory.CreateDirectory(_sharedWorkDir);
            File.WriteAllText(project, "");
            return (project, _sharedWorkDir);
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new SIL.Motif.Contract.Projects.ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
            StoreFiles.Quiesce(storePath);
            if (File.Exists(storePath))
                MotifDatabase.CheckpointHeldExclusively(storePath);
            var stagingDir = targetDir + ".staging";
            if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                if (Directory.Exists(stagingDir))
                    try { Directory.Delete(stagingDir, recursive: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }

        private static string RestoreDirectory(string snapshotDir, string workDir)
        {
            var fwDataPath = Path.Combine(workDir, "project.fwdata");
            var workStorePath = StorePathFor(fwDataPath);
            StoreFiles.Quiesce(workStorePath);
            if (Directory.Exists(workDir))
            {
                StoreFiles.DeleteOrphanSidecars(workStorePath);
                Directory.Delete(workDir, recursive: true);
            }
            try
            {
                CopyDirectory(snapshotDir, workDir);
                StoreFiles.DeleteOrphanSidecars(workStorePath);
                return fwDataPath;
            }
            catch
            {
                if (Directory.Exists(workDir))
                    try { Directory.Delete(workDir, recursive: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }

        private static void CopyDirectory(string sourceDir, string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(sourceDir, directory);
                Directory.CreateDirectory(Path.Combine(targetDir, relative));
            }
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var relative = Path.GetRelativePath(sourceDir, file);
                var destination = Path.Combine(targetDir, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        private static void QuiesceAndDeleteDirectory(string directory)
        {
            if (!Directory.Exists(directory)) return;
            foreach (var store in Directory.GetFiles(directory, "*.motif.db", SearchOption.AllDirectories))
                StoreFiles.Quiesce(store);
            try { Directory.Delete(directory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            QuiesceAndDeleteDirectory(Seed.Root);
            QuiesceAndDeleteDirectory(Witness450.Root);
            QuiesceAndDeleteDirectory(Loss5.Root);
            QuiesceAndDeleteDirectory(_root);
        }
    }

    [Fact]
    public async Task NoTrialReturnsTheTypedResultAndAnExplicitStartTarget()
    {
        var root = MachineScope.UniqueScratch("motif-cli-review-");
        Directory.CreateDirectory(root);
        try
        {
            var project = Path.Combine(root, "project.fwdata");
            File.WriteAllText(project, "");
            var start = CliProcess.NewStart();
            start.UseShellExecute = false;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            foreach (var argument in new[] { "proposal", "trial", "--project", project, "proposal/one", "--json" })
                start.ArgumentList.Add(argument);
            start.Environment["MOTIF_DEVELOPER_COMMANDS"] = "1";
            var run = await CliInProcess.RunAsync(start);
            Assert.True(run.ExitCode == 0, run.Error);
            using var json = JsonDocument.Parse(run.Output);
            Assert.Equal("no-trial", json.RootElement.GetProperty("state").GetString());
            Assert.Equal("motif_trial", json.RootElement.GetProperty("next")[0].GetProperty("tool").GetString());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ExpectLossOnASavedTrialNeedsRefreshReport()
    {
        var root = MachineScope.UniqueScratch("motif-cli-review-expect-");
        Directory.CreateDirectory(root);
        try
        {
            var project = Path.Combine(root, "project.fwdata");
            File.WriteAllText(project, "");
            var words = Path.Combine(root, "losses.txt");
            File.WriteAllText(words, "alpha\n");
            var run = CliInProcess.Run(root, null, true,
                "proposal", "trial", "--project", project, "proposal/one", "--expect-loss", words);
            Assert.NotEqual(0, run.ExitCode);
            Assert.Contains("--refresh-report", run.Output + run.Error, StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task TheSavedReportReadsWithoutDeveloperCommands()
    {
        var root = MachineScope.UniqueScratch("motif-cli-review-user-");
        Directory.CreateDirectory(root);
        try
        {
            var project = Path.Combine(root, "project.fwdata");
            File.WriteAllText(project, "");
            var start = CliProcess.NewStart();
            start.UseShellExecute = false;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            foreach (var argument in new[] { "proposal", "trial", "--project", project, "proposal/one", "--json" })
                start.ArgumentList.Add(argument);
            start.Environment.Remove("MOTIF_DEVELOPER_COMMANDS");
            var run = await CliInProcess.RunAsync(start);
            Assert.True(run.ExitCode == 0, run.Error);
            using var json = JsonDocument.Parse(run.Output);
            Assert.Equal("no-trial", json.RootElement.GetProperty("state").GetString());
            Assert.False(File.Exists(Path.Combine(root, "project.motif.db")) || Directory.GetFiles(root, "*.db").Length > 0,
                "A read must not create the store.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("no-execute")]
    [InlineData("wrong-format")]
    [InlineData("missing")]
    public async Task UnavailableParserDoesNotEstablishCurrentEvidenceEvenWithMatchingPins(string problem)
    {
        if (HostPlatform.IsWindows && problem == "no-execute") return;
        var seed = mixedStopped.RestoreEmptyPublishedTrial();
        try
        {
            var parser = Path.Combine(seed.Root, Path.GetFileName(FakeParser.ExecutablePath));
            using var database = ProjectMotifDatabase.Open(seed.Project);
            var report = seed.Report;
            if (problem == "wrong-format")
            {
                File.WriteAllText(parser, "not an executable");
                if (!HostPlatform.IsWindows)
                    File.SetUnixFileMode(parser, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            else parser = FakeParser.Copy(Path.Combine(seed.Root, "parser"));

            var pins = new[] { Side.Before, Side.After }.Select(side => new CheckpointPin(
                side, [], "pangloss", "1.0.0", FileDigest(parser), null, null, null)).ToArray();
            using var connection = database.OpenConnection();
            using var update = connection.CreateCommand();
            var json = JsonSerializer.Serialize(report with { Pins = report.Pins with { Checkpoints = pins } }, ReviewJson.Options);
            update.CommandText = "UPDATE ReviewReports SET SummaryJson=$json,SummaryDigest=$digest WHERE ReportId=$id;";
            update.Parameters.AddWithValue("$json", json);
            update.Parameters.AddWithValue("$digest", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json))));
            update.Parameters.AddWithValue("$id", report.ReportId);
            Assert.Equal(1, update.ExecuteNonQuery());
            if (problem == "missing") File.Delete(parser);
            if (problem == "no-execute" && !HostPlatform.IsWindows)
                File.SetUnixFileMode(parser, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            var read = ReadTrial(seed.Project, seed.Proposal, parser);
            Assert.Equal("unknown", read.GetProperty("freshness").GetProperty("relation").GetString());
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Theory]
    [InlineData(Side.Before)]
    [InlineData(Side.After)]
    public async Task CurrentReportChecksEachParserCheckpoint(Side changedSide)
    {
        var seed = mixedStopped.RestoreEmptyPublishedTrial();
        try
        {
            var parser = FakeParser.Copy(Path.Combine(seed.Root, "active-parser"));
            using (var append = new FileStream(parser, FileMode.Append)) append.WriteByte(1);
            var active = FileDigest(parser);
            using var database = ProjectMotifDatabase.Open(seed.Project);
            var report = seed.Report;
            var checkpoints = new[] { Side.Before, Side.After }
                .Select(side => new CheckpointPin(side, [], "pangloss", "1.0.0", active, null, null, null)).ToArray();
            StoreReport(report with { Pins = report.Pins with { Checkpoints = checkpoints } });
            Assert.Equal("current", ReadTrial(seed.Project, seed.Proposal, parser)
                .GetProperty("freshness").GetProperty("relation").GetString());

            var stamp = File.GetLastWriteTimeUtc(parser);
            using (var executable = new FileStream(parser, FileMode.Open, FileAccess.Write))
            {
                executable.Seek(-1, SeekOrigin.End);
                executable.WriteByte(2);
            }
            File.SetLastWriteTimeUtc(parser, stamp);
            StoreReport(report with { Pins = report.Pins with { Checkpoints = checkpoints
                .Select(pin => pin.Side == changedSide ? pin : pin with { ParserDigest = FileDigest(parser) }).ToArray() } });

            var current = ReadTrial(seed.Project, seed.Proposal, parser);
            Assert.Equal("historical", current.GetProperty("freshness").GetProperty("relation").GetString());
            Assert.Contains(current.GetProperty("freshness").GetProperty("reasons").EnumerateArray(),
                reason => reason.GetString() == "parser-changed");
            var historical = ReadTrial(seed.Project, seed.Proposal, parser, "--report", report.ReportId);
            Assert.Equal(report.ReportId, historical.GetProperty("reportId").GetString());
            Assert.Equal(report.ReportDigest, historical.GetProperty("reportDigest").GetString());

            StoreReport(report with { Pins = report.Pins with { Checkpoints = checkpoints
                .Select(pin => pin with { ParserDigest = pin.Side == changedSide ? null : FileDigest(parser) }).ToArray() } });
            Assert.Equal("unknown", ReadTrial(seed.Project, seed.Proposal, parser)
                .GetProperty("freshness").GetProperty("relation").GetString());

            File.Delete(parser);
            var unavailable = ReadTrial(seed.Project, seed.Proposal, parser, "--report", report.ReportId);
            Assert.Equal("unknown", unavailable.GetProperty("freshness").GetProperty("relation").GetString());

            void StoreReport(ReportView updated)
            {
                using var connection = database.OpenConnection();
                using var command = connection.CreateCommand();
                var json = JsonSerializer.Serialize(updated, ReviewJson.Options);
                command.CommandText = "UPDATE ReviewReports SET SummaryJson=$json,SummaryDigest=$digest WHERE ReportId=$id;";
                command.Parameters.AddWithValue("$json", json);
                command.Parameters.AddWithValue("$digest", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json))));
                command.Parameters.AddWithValue("$id", updated.ReportId);
                Assert.Equal(1, command.ExecuteNonQuery());
            }
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Theory]
    [InlineData(JobStatus.Failed, "failed")]
    [InlineData(JobStatus.Cancelled, "cancelled")]
    public async Task LatestTrialIncludesNewerStoppedJobsAndKeepsHistoricalReports(JobStatus status, string wireStatus)
    {
        var seed = mixedStopped.RestoreEmptyPublishedTrial();
        try
        {
            using var database = ProjectMotifDatabase.Open(seed.Project);
            var report = seed.Report;
            var latestWithReport = ReadTrial(seed.Project, seed.Proposal, null, "--latest");
            Assert.Equal(seed.Job, latestWithReport.GetProperty("jobId").GetString());
            Assert.Equal("completed", latestWithReport.GetProperty("jobStatus").GetString());
            Assert.Equal(report.ReportId, latestWithReport.GetProperty("reportId").GetString());
            Assert.Equal(report.ReportDigest, latestWithReport.GetProperty("reportDigest").GetString());

            var jobs = new JobRepository(database);
            var original = jobs.Get(seed.Job)!;
            const string stopped = "job/stopped";
            jobs.RecordInterrupted(stopped, original.ProjectKey, "trial", original.InputJson, "{}",
                "2026-01-02T00:00:00Z", status);
            var unrelated = original.InputJson.Replace(seed.Proposal, CanonicalId.Mint("proposal/").Value, StringComparison.Ordinal);
            jobs.RecordInterrupted("job/unrelated", original.ProjectKey, "trial", unrelated, "{}",
                "2026-01-03T00:00:00Z", JobStatus.Failed);

            foreach (var read in new[] { ReadTrial(seed.Project, seed.Proposal, null),
                         ReadTrial(seed.Project, seed.Proposal, null, "--latest") })
            {
                Assert.Equal(stopped, read.GetProperty("jobId").GetString());
                Assert.Equal(wireStatus, read.GetProperty("jobStatus").GetString());
                Assert.Equal(JsonValueKind.Null, read.GetProperty("reportId").ValueKind);
                Assert.Equal(JsonValueKind.Null, read.GetProperty("reportDigest").ValueKind);
            }
            var historical = ReadTrial(seed.Project, seed.Proposal, null, "--report", report.ReportId);
            Assert.Equal(report.ReportId, historical.GetProperty("reportId").GetString());
            Assert.Contains(historical.GetProperty("freshness").GetProperty("reasons").EnumerateArray(),
                reason => reason.GetString() == "newer-trial");
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public async Task AnUnqualifiedReadShowsTheGateTrialAndNamesANewerWordListTrial()
    {
        var seed = mixedStopped.RestoreEmptyPublishedTrial();
        try
        {
            using var database = ProjectMotifDatabase.Open(seed.Project);
            var report = seed.Report;
            var jobs = new JobRepository(database);
            var original = jobs.Get(seed.Job)!;
            var wordList = TrialJobInput.Parse(original.InputJson) with { Sample = TrialSampleKind.WorkingSet };
            jobs.RecordInterrupted("job/word-list", original.ProjectKey, "trial",
                JsonSerializer.Serialize(wordList, MotifJson.CreateOptions()), "{}", "2026-01-02T00:00:00Z",
                JobStatus.Cancelled);

            var shown = ReadTrial(seed.Project, seed.Proposal, null);
            Assert.Equal(report.ReportId, shown.GetProperty("reportId").GetString());
            Assert.Equal(seed.Job, shown.GetProperty("pins").GetProperty("trialJobId").GetString());
            Assert.Equal("job/word-list", shown.GetProperty("latestWorkingSetTrial").GetString());
            Assert.Equal("job/word-list", ReadTrial(seed.Project, seed.Proposal, null, "--latest").GetProperty("jobId").GetString());
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public async Task LatestDoesNotReturnAnIdentityLargerThanTwoKiB()
    {
        var seed = mixedStopped.RestoreEmptyPublishedTrial();
        try
        {
            using var database = ProjectMotifDatabase.Open(seed.Project);
            var jobs = new JobRepository(database);
            var older = jobs.Get(seed.Job)!;
            jobs.Create("job/" + new string('x', 2048), older.ProjectKey, older.Kind, older.InputJson,
                "2026-01-03T00:00:00Z");
            using var output = new StringWriter();
            using var error = new StringWriter();

            var exit = SIL.Motif.Cli.Program.Run(["proposal", "trial", "--project", seed.Project,
                seed.Proposal, "--json", "--latest"], output, error, new Dictionary<string, string?>(), (_, _) => { });

            Assert.NotEqual(0, exit);
            Assert.Contains("trial.latest-too-large", error.ToString(), StringComparison.Ordinal);
            Assert.Empty(output.ToString());
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    private static string FileDigest(string path) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    // The CLI must be a process of its own: this one has already initialised SLDR.
    [Fact]
    public async Task AFreshProcessRefreshesAFinishedTrialWhoseBaselineRejectedAWord()
    {
        FwDataProjectLoader.Init();
        var seed = mixedStopped.RestoreRejectedAlphaPublishedTrial();
        try
        {
            var doubled = Path.Combine(seed.Root, "doubled.txt");
            File.WriteAllText(doubled, "alpha\ta real second reading\n");

            var run = await CliProcess.RunWithoutRunnerAsync(seed.Root, null, false, "proposal", "trial", "--project",
                seed.Project, seed.Proposal, "--refresh-report", "--expect-gold-doubled", doubled, "--json");

            Assert.True(run.ExitCode == 0, run.FailureDetails);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public async Task AWritingSystemLibraryThatCannotStartIsAPlainRefusalAndHelpStillAnswers()
    {
        FwDataProjectLoader.Init();
        var seed = mixedStopped.RestoreRejectedAlphaPublishedTrial();
        try
        {
            // A file where the SLDR cache folder belongs stops the library from starting.
            var home = Path.Combine(seed.Root, "home");
            var cache = MotifDataPaths.SldrCacheIn(home);
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            File.WriteAllText(cache, "");
            var environment = new Dictionary<string, string> { [MotifSettings.UserDataHome] = home };

            var help = await CliProcess.RunWithoutRunnerAsync(seed.Root, environment, "help");
            var run = await CliProcess.RunWithoutRunnerAsync(seed.Root, environment, "proposal", "trial", "--project",
                seed.Project, seed.Proposal, "--refresh-report", "--json");

            Assert.True(help.ExitCode == 0, help.FailureDetails);
            var refusal = ProjectionJson.Deserialize<FailureEnvelope>(run.Error)!;
            Assert.True(refusal.Code == RefusalCodes.ProjectWritingSystemLibrary, run.FailureDetails);
            Assert.Contains("could not start its writing-system library", refusal.Message, StringComparison.Ordinal);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    private static async Task<(SIL.Motif.Host.Store.MotifDatabase Database, ReportView Report)> PublishSavedTrial(
        (string Project, string Proposal, string Job, string Root) seed)
    {
        var database = ProjectMotifDatabase.Open(seed.Project);
        var id = await new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(seed.Job));
        var report = new ReviewReportRepository(database).ReadManifest(id)!.Summary;
        var baseline = report.Pins.BaselineToken;
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Jobs SET Status='completed',FailureCategory='none' WHERE JobId=$job;
            INSERT INTO Baselines (ProjectKey, ProjectIdentity, SemanticSnapshotDigest, ProjectionVersion, CapturedUtc,
                BundleDigest, RootDirectory, FwDataPath, PublishedUtc, SourceLastWriteUtc)
                VALUES ($project, $identity, $semantic, $version, $time, $bundle, $root, $fwdata,
                    $published, $published);
            INSERT INTO BaselineSummaries (ProjectKey, SummaryJson) VALUES ($project, $summary);
            """;
        command.Parameters.AddWithValue("$project", report.Pins.ProjectKey);
        command.Parameters.AddWithValue("$identity", baseline.ProjectIdentity);
        command.Parameters.AddWithValue("$semantic", baseline.SemanticSnapshotDigest);
        command.Parameters.AddWithValue("$version", baseline.ProjectionVersion);
        command.Parameters.AddWithValue("$time", baseline.CapturedUtc);
        command.Parameters.AddWithValue("$published", "2026-01-01T00:00:00.0000000+00:00");
        command.Parameters.AddWithValue("$bundle", baseline.BundleDigest);
        command.Parameters.AddWithValue("$root", seed.Root);
        command.Parameters.AddWithValue("$fwdata", seed.Project);
        command.Parameters.AddWithValue("$summary", JsonSerializer.Serialize(ProjectSummarySnapshot.Empty, MotifJson.CreateOptions()));
        command.Parameters.AddWithValue("$job", seed.Job);
        Assert.Equal(3, command.ExecuteNonQuery());
        return (database, report);
    }

    private static JsonElement SavedReport(string project, string proposal)
    {
        var file = MachineScope.UniqueScratch("motif-report-", ".jsonl");
        try
        {
            using var output = new StringWriter();
            var exit = SIL.Motif.Cli.Program.Run(["proposal", "trial", "--project", project, proposal, "--out", file, "--select", "report", "--json"],
                output, new StringWriter(), new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
            Assert.Equal(0, exit);
            using var line = JsonDocument.Parse(File.ReadAllLines(file)[0]);
            return line.RootElement.GetProperty("row").Clone();
        }
        finally { File.Delete(file); }
    }

    private static JsonElement ReadTrial(string project, string proposal, string? parser, params string[] selectors)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = SIL.Motif.Cli.Program.Run(["proposal", "trial", "--project", project, proposal, "--json", .. selectors],
            output, error, new Dictionary<string, string?>
            {
                ["MOTIF_PANGLOSS_EXE"] = parser,
                [MotifSettings.WorkerRoot] = Path.GetDirectoryName(project),
            }, static (_, _) => { });
        Assert.True(exit == 0, error.ToString());
        using var json = JsonDocument.Parse(output.ToString());
        return json.RootElement.Clone();
    }

    private const string Form = "11111111-1111-1111-1111-111111111111";
    private const string Msa = "33333333-3333-3333-3333-333333333333";

    private static ParseWordEvidence Analysed(string word) => new("pangloss.parse-analysis", 0, word, 0, false, false, false,
        [new ParseAnalysis([new ParseMorph(Form, Msa, null, null)])], []);

    private static ParseWordEvidence NoAnalysis(string word) => new("pangloss.parse-analysis", 0, word, 0, false, false, false, [], []);

    private (string Project, string Proposal, string Job, string Root) SeedTrial(
        Func<string, (TrialReviewObservation[] Before, TrialReviewObservation[] After)> observe, string[] words,
        ReviewAssertion[]? assertions = null, string[]? expectedLosses = null, bool declaredGate = false,
        GainGatePolicy? gainGate = null, string[]? blockOn = null, bool addsObject = false, bool recordImport = false, bool publishExport = true,
        IReadOnlySet<string>? nonExplicit = null, string[]? expectedGoldDoubled = null, string[]? expectedCapped = null, string[]? expectedGain = null,
        bool recordBuild = false, string[]? expectedOpen = null, string[]? expectedLostReadings = null) =>
        SeedTrialInto(mixedStopped.RestoreEmptyStore(), observe, words, assertions, expectedLosses, declaredGate,
            gainGate, blockOn, addsObject, recordImport, publishExport, nonExplicit, expectedGoldDoubled, expectedCapped,
            expectedGain, recordBuild, expectedOpen, expectedLostReadings);

    private static (string Project, string Proposal, string Job, string Root) SeedTrialFresh(
        Func<string, (TrialReviewObservation[] Before, TrialReviewObservation[] After)> observe, string[] words,
        ReviewAssertion[]? assertions = null, string[]? expectedLosses = null, bool declaredGate = false,
        GainGatePolicy? gainGate = null, string[]? blockOn = null, bool addsObject = false, bool recordImport = false, bool publishExport = true,
        IReadOnlySet<string>? nonExplicit = null, string[]? expectedGoldDoubled = null, string[]? expectedCapped = null, string[]? expectedGain = null,
        bool recordBuild = false, string[]? expectedOpen = null, string[]? expectedLostReadings = null)
    {
        var root = MachineScope.UniqueScratch("motif-cli-review-job-");
        Directory.CreateDirectory(root);
        var project = Path.Combine(root, "project.fwdata");
        File.WriteAllText(project, "");
        return SeedTrialInto((project, root), observe, words, assertions, expectedLosses, declaredGate,
            gainGate, blockOn, addsObject, recordImport, publishExport, nonExplicit, expectedGoldDoubled, expectedCapped,
            expectedGain, recordBuild, expectedOpen, expectedLostReadings);
    }

    private static (string Project, string Proposal, string Job, string Root) SeedTrialInto(
        (string Project, string Root) target,
        Func<string, (TrialReviewObservation[] Before, TrialReviewObservation[] After)> observe, string[] words,
        ReviewAssertion[]? assertions = null, string[]? expectedLosses = null, bool declaredGate = false,
        GainGatePolicy? gainGate = null, string[]? blockOn = null, bool addsObject = false, bool recordImport = false, bool publishExport = true,
        IReadOnlySet<string>? nonExplicit = null, string[]? expectedGoldDoubled = null, string[]? expectedCapped = null, string[]? expectedGain = null,
        bool recordBuild = false, string[]? expectedOpen = null, string[]? expectedLostReadings = null)
    {
        var (project, root) = target;
        var proposal = CanonicalId.Mint("proposal/").Value;
        const string job = "job/cli-wait";
        var seeded = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var key = ProjectWorkspaceKey.Compute(locator);
            var inputs = new FrozenReviewInputs(key, proposal, "scope", "manifest", null,
                declaredGate ? [new ReviewSetBinding("gold", "Gold", "regression", "members", "expectations", "source", [])] : [], [],
                words.Select((word, index) => new ReviewPlannedCase("case-" + word, "key-" + word, word, "ws", null,
                    declaredGate ? [new ReviewMembership("gold", "case-" + word, "regression", 1, null, null, [])] : [], assertions ?? [])
                {
                    ExplicitInput = nonExplicit?.Contains(word) == true ? null : new ExplicitTrialInput(index + 1, word),
                }).ToArray())
            {
                GainGate = gainGate, ParsimonyBlockOn = blockOn, RecordImport = recordImport,
                DeclaredGate = declaredGate ? new TrialGateDeclaration("policy", "scope",
                    [new TrialGateSet("gold", "source", "members", "expectations")])
                    { DeclaredSets = DeclaredWordSets.Of([DeclaredWordSet.Of("gold", "gold", ["word"])]) } : null,
            };
            var digest = "sha256:" + new string('a', 64);
            var baseline = new BaselineToken(key, digest, "v1", "2026-01-01T00:00:00Z", digest);
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
            var proposalJson = JsonSerializer.Serialize(new { contractVersions = addsObject
                    ? new Dictionary<string, string> { ["lexical"] = "1.0" } : new Dictionary<string, string>(), proposalId = proposal,
                operations = addsObject ? new object[] { new { operationId = CanonicalId.Mint("x/").Value,
                    kind = "lexical/lexDb/createEntries", entityId = CanonicalId.Mint("x/").Value, after = new { } } } : Array.Empty<object>() });
            var revision = FrozenProposalRevision.Create(proposalJson);
            new ProposalRepository(database).SaveRevision(new ProposalRevisionRecord(CanonicalId.Parse(proposal),
                revision.IntentDigest, revision.ProposalJson, "proposed", null, null, null), TestActors.Person.Identity);
            var (before, after) = observe("");
            var beforePartial = before.Length > 0 ? TrialReviewEvidence.StoreBefore(database, before) : null;
            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference, ReviewBeforePartial: beforePartial);
            var inputNode = JsonSerializer.SerializeToNode(input, MotifJson.CreateOptions())!.AsObject();
            inputNode["expectedLosses"] = JsonSerializer.SerializeToNode(expectedLosses);
            if (expectedGoldDoubled is not null) inputNode["expectedGoldDoubled"] = JsonSerializer.SerializeToNode(expectedGoldDoubled);
            if (expectedCapped is not null) inputNode["expectedCapped"] = JsonSerializer.SerializeToNode(expectedCapped);
            if (expectedOpen is not null) inputNode["expectedOpen"] = JsonSerializer.SerializeToNode(expectedOpen);
            if (expectedLostReadings is not null)
                inputNode["expectedLostReadings"] = JsonSerializer.SerializeToNode(expectedLostReadings);
            if (expectedGain is not null) inputNode["expectedGain"] = JsonSerializer.SerializeToNode(expectedGain);
            var resultJson = "{}";
            if (after.Length > 0)
            {
                var afterId = "assessment/" + Guid.NewGuid().ToString("N");
                var selection = SIL.Motif.Host.Corpus.Selection.Create("scope", words);
                new AssessmentRepository(database).Record(new NewAssessmentRecord(afterId, null, null, "pangloss",
                    "Coverage", "{}", "scope", new SIL.Motif.Host.Assess.AssessmentSubject.Words(selection, "none", "1"),
                    JsonSerializer.Serialize(baseline, MotifJson.CreateOptions()), null, null, "grammar", null, null, null,
                    new AssessmentRecordMaterial.Words(after.Select(row =>
                        new SIL.Motif.Host.Parser.AssessedWord(row.Word, row.Outcome, []) { Morphology = row.Morphology }).ToArray(), null)));
                resultJson = JsonSerializer.Serialize(new
                {
                    reviewAfter = new[] { new ReviewAfterPartition("ws", after.Select(row => row.CaseKey).ToArray(), [afterId]) },
                    build = recordBuild ? TrialBuildIdentity.Running(FakeParser.ExecutablePath) : null,
                }, MotifJson.CreateOptions());
            }
            new JobRepository(database).RecordInterrupted(job, key, "trial", inputNode.ToJsonString(),
                resultJson, "2026-01-01T00:00:00Z", JobStatus.Failed);
            if (!publishExport)
            {
                var reportId = new TrialReviewPublisher(database)
                    .PublishAsync(new ReviewPublishRequest(job))
                    .GetAwaiter().GetResult();
                using var conn = database.OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE ReviewReports SET ProvenanceJson = NULL WHERE ReportId = $rid;";
                cmd.Parameters.AddWithValue("$rid", reportId.Value);
                cmd.ExecuteNonQuery();
            }
            return CommandOutcome<string>.Success("seeded");
        });
        Assert.True(seeded.Succeeded, seeded.Refusal?.Message);
        return (project, proposal, job, root);
    }

    private static ParseWordEvidence AnalysedAs(string word, string form, bool signed = false)
    {
        var reading = new ParseAnalysis([new ParseMorph(form, Msa, null, null)]);
        if (signed)
        {
            var formId = CanonicalId.FromGuid(Guid.Parse(form)).Value;
            var msaId = CanonicalId.FromGuid(Guid.Parse(Msa)).Value;
            reading = reading with { Signature = new ReadingSignature([new ReadingMorpheme(formId, null, [],
                ReadingSenseStatus.Unresolved, msaId, formId, null, true, null, [])]) };
        }
        return Analysed(word) with { Analyses = [reading] };
    }

    private static ParseWordEvidence TimedOut(string word) => new("pangloss.parse-analysis", 0, word, 0, false, true, false, [], []);

    private static string OutcomeOf(ParseWordEvidence? evidence) =>
        evidence is { InvalidShape: true } ? "skipped" : evidence is { TimedOut: true } ? "timed-out" : evidence is { Analyses.Count: > 0 } ? "analysed" : "no-analysis";

    private TrialGate Gate(string[] words, ParseWordEvidence?[] before, ParseWordEvidence?[] after,
        string[]? expected = null, ReviewAssertion[]? assertions = null)
    {
        var seed = SeedTrial(_ => (
            words.Select((word, i) => new TrialReviewObservation("case-" + word, word,
                OutcomeOf(before[i]), before[i])).Where(o => o.Morphology is not null).ToArray(),
            words.Select((word, i) => new TrialReviewObservation("case-" + word, word,
                OutcomeOf(after[i]), after[i])).Where(o => o.Morphology is not null).ToArray()), words, assertions, expected);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            return Assert.IsType<AvailableTrialResult>(read.Value).Gate!;
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InventoryRejectionOfAPreviouslyParsedWordIsANamedLoss(bool expected)
    {
        var gate = Gate(["sol"], [Analysed("sol")], [NoAnalysis("sol") with { InvalidShape = true }],
            expected ? ["sol"] : [], [Approved(Form)]);
        Assert.Equal(expected ? TrialGateState.Green : TrialGateState.Loss, gate.State);
        Assert.Equal(1, gate.LostWords);
        Assert.Equal(new[] { "sol" }, expected ? gate.ExpectedLosses : gate.UnexpectedLosses);
        Assert.Empty(gate.StoppedWords);
    }

    [Fact]
    public void TheTrialReportCarriesTheGuideSectionsAffectedAndTheGuideStateEvenWhenTheGuideCannotBeRead()
    {
        var seed = SeedTrial(_ => ([], []), []);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            var sections = Assert.IsType<AvailableTrialResult>(read.Value).Report.GuideSections;
            Assert.NotNull(sections);
            Assert.Equal(SIL.Motif.Contract.Responses.GuideSectionsAffected.BaselineState, sections.GuideState);
            Assert.True(sections.Unavailable is null || sections.Unavailable.Length < 250);
            var saved = TrialReviewReads.ReadStored(seed.Project, new ReviewReadRequest("project", seed.Proposal));
            Assert.True(saved.Succeeded, saved.Refusal?.Message);
            Assert.Equal(sections.GuideState, Assert.IsType<AvailableTrialResult>(saved.Value).Report.GuideSections?.GuideState);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void MalformedInventoryRejectionCannotProveAnExpectedLoss()
    {
        var gate = Gate(["sol"], [Analysed("sol")], [NoAnalysis("wrong-word") with { InvalidShape = true }], ["sol"]);
        Assert.Equal(TrialGateState.Unmeasured, gate.State);
        Assert.Equal(0, gate.LostWords);
    }

    private static ParseWordEvidence Rejected(string word) => NoAnalysis(word) with { InvalidShape = true };

    private AvailableTrialResult Declared(string[] words, ParseWordEvidence[] before, ParseWordEvidence[] after,
        GainGatePolicy? gainGate = null, string[]? expectedLosses = null, string[]? expectedCapped = null,
        string[]? expectedOpen = null)
    {
        TrialReviewObservation[] Observed(ParseWordEvidence[] side) => words.Select((word, i) =>
            new TrialReviewObservation("case-" + word, word, side[i].Capped ? "capped" : OutcomeOf(side[i]), side[i])).ToArray();
        var seed = SeedTrial(_ => (Observed(before), Observed(after)), words, declaredGate: true, gainGate: gainGate,
            addsObject: gainGate is not null, expectedLosses: expectedLosses, expectedCapped: expectedCapped, expectedOpen: expectedOpen);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            return Assert.IsType<AvailableTrialResult>(read.Value);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void WordsAnEmptyInventoryRejectedBeforeAreMeasuredAndStillCounted()
    {
        var gained = Enumerable.Range(0, 20).Select(index => "gain-" + index.ToString("D2")).ToArray();
        string[] words = [.. gained, "never-parsed", "never-rejected"];

        var result = Declared(words, words.Select(Rejected).ToArray(),
            [.. gained.Select(Analysed), NoAnalysis("never-parsed"), Rejected("never-rejected")],
            expectedOpen: ["never-parsed\tnot yet analysed", "never-rejected\tnot yet analysed"]);

        Assert.Null(result.Gate!.Reason);
        Assert.Equal(TrialGateState.Green, result.Gate.State);
        Assert.Equal(22, result.Report.Summary.Incomplete.Before.Reasons.Single(item => item.Reason == "invalid-evidence").Cases);
        Assert.Equal(1, result.Report.Summary.Incomplete.After.Reasons.Single(item => item.Reason == "invalid-evidence").Cases);
        Assert.Equal(20, result.Report.Summary.Gains!.GeneratedGained + result.Report.Summary.Gains.AttestedGained);
    }

    [Theory]
    [InlineData("no-analysis", "rejected")]
    [InlineData("analysed", "rejected")]
    [InlineData("timed-out", "analysed")]
    [InlineData("rejected", "timed-out")]
    [InlineData("timed-out", "rejected")]
    public void ADeclaredWordStaysUnmeasuredWhenOnlyTheProposalRejectsItOrASearchStopped(string before, string after)
    {
        ParseWordEvidence Side(string kind, string word) => kind switch
        {
            "rejected" => Rejected(word), "timed-out" => TimedOut(word), "analysed" => Analysed(word), _ => NoAnalysis(word),
        };
        var result = Declared(["gain", "held"], [Rejected("gain"), Side(before, "held")],
            [Analysed("gain"), Side(after, "held")], expectedLosses: ["held"]);

        Assert.Equal(TrialGateState.Unmeasured, result.Gate!.State);
        Assert.Contains("not fully measured", result.Gate.Reason);
    }

    [Fact]
    public void ADeclaredSetTheInventoryRejectsWholeOnBothSidesProvesNothing()
    {
        var result = Declared(["one", "two"], [Rejected("one"), Rejected("two")], [Rejected("one"), Rejected("two")]);

        Assert.Equal(TrialGateState.Unmeasured, result.Gate!.State);
        Assert.Contains("proves nothing: gold", result.Gate.Reason);
    }

    [Fact]
    public void WordsRejectedBeforeDoNotSwitchTheGainGateOff()
    {
        var result = Declared(["one", "two"], [Rejected("one"), Rejected("two")], [Analysed("one"), NoAnalysis("two")],
            new GainGatePolicy(GainGateMode.Hold, 1));

        Assert.Equal(GainOutcome.UnderThreshold, result.Report.Summary.Gains!.Gate.Outcome);
        Assert.Equal(TrialGateState.Unmeasured, result.Gate!.State);
    }

    [Fact]
    public void AnExpectedCappedWordTheInventoryRejectedBeforeIsExcused()
    {
        var result = Declared(["gain", "word"], [Rejected("gain"), Rejected("word")], [Analysed("gain"), CappedEvidence],
            expectedCapped: ["word"]);

        Assert.Equal(TrialGateState.Green, result.Gate!.State);
    }

    [Fact]
    public void AKnownNonwordRejectedBeforeAndParsedAfterIsNewlyAccepted()
    {
        var negative = new ReviewAssertion("no", "no", null, ReferenceAuthority.Human, "actor", "1", false, true, true, []);
        var facts = new ReviewCaseFacts("case", "key", "word", "ws", Rejected("word"), Analysed("word"), [negative],
            [new ReviewMembership("never", "case", "negative", 1, null, null, ["no"])]) { IdentityAvailable = true };

        Assert.True(ReviewCaseClassifier.Compare(facts).NewlyAcceptedNegative);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void StoredLossNamesSurviveALargeReportAndKeepTheTrialsExpectedLosses(bool expected, bool incomplete)
    {
        var seed = mixedStopped.RestoreLargeLossSeed(expected, incomplete);
        var words = seed.Words;
        var lost = seed.Lost;
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            var waited = Assert.IsType<AvailableTrialResult>(read.Value);
            Assert.Equal(DetailAvailability.Available, waited.Report.DetailAvailability);
            Assert.Equal(7, waited.Gate!.LostWords);
            Assert.Equal(expected ? incomplete ? TrialGateState.Unmeasured : TrialGateState.Green : TrialGateState.Loss, waited.Gate.State);
            Assert.Equal(lost, expected ? waited.Gate.ExpectedLosses : waited.Gate.UnexpectedLosses);
            var saved = TrialReviewReads.ReadStored(seed.Project, new ReviewReadRequest("project", seed.Proposal));
            Assert.True(saved.Succeeded, saved.Refusal?.Message);
            var available = Assert.IsType<AvailableTrialResult>(saved.Value);
            Assert.NotNull(available.Gate);
            Assert.Equal(waited.Gate.State, available.Gate.State);
            Assert.Equal(lost, expected ? available.Gate.ExpectedLosses : available.Gate.UnexpectedLosses);
            var file = Path.Combine(seed.Root, "report.jsonl");
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = SIL.Motif.Cli.Program.Run(
                ["proposal", "trial", "--project", seed.Project, seed.Proposal, "--out", file, "--select", "report", "--json"], output, error,
                new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
            Assert.True(exit == 0, error.ToString());
            using var line = JsonDocument.Parse(File.ReadAllLines(file)[0]);
            var row = line.RootElement.GetProperty("row");
            Assert.Equal(expected ? incomplete ? "unmeasured" : "green" : "loss", row.GetProperty("gate").GetProperty("state").GetString());
            var losses = row.GetProperty("report").GetProperty("losses");
            Assert.Equal(lost, losses.GetProperty("newNoParseWords").EnumerateArray().Select(item => item.GetString()));
            Assert.Equal(lost, losses.GetProperty("newApprovedLossWords").EnumerateArray().Select(item => item.GetString()));
            Assert.Equal(lost, losses.GetProperty("newlyLostReadings").EnumerateArray().Select(item => item.GetProperty("word").GetString()));
            Assert.Contains("word-0000", SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(available));
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void ASavedTrialNamesTheCanonicalReadingsAndCopiesRetiredFromEachWaivedWord()
    {
        const string other = "22222222-2222-2222-2222-222222222222";
        var reader = new SIL.Motif.Host.PanGloss.ReadingSignatureReader(null);
        ParseAnalysis Backed(string form) => reader.Capture(new ParseAnalysis([new ParseMorph(form, Msa, null, null)]))
            with { MorphemeAcceptance = [ReadingAcceptance.LexiconBacked] };
        ParseWordEvidence Parsed(string word, params ParseAnalysis[] readings) =>
            new("pangloss.parse-analysis", 0, word, 0, false, false, false, readings, []);
        var a = Backed(Form);
        var b = Backed(other);
        var seed = SeedTrial(_ => (
            [new("case-cat", "cat", "analysed", Parsed("cat", a, b)), new("case-dog", "dog", "analysed", Parsed("dog", a, b)),
                new("case-fox", "fox", "analysed", Parsed("fox", a, b))],
            [new("case-cat", "cat", "analysed", Parsed("cat", b)), new("case-dog", "dog", "analysed", Parsed("dog", a)),
                new("case-fox", "fox", "analysed", Parsed("fox", a, b))]), ["cat", "dog", "fox"],
            expectedLosses: ["cat", "dog"]);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = SIL.Motif.Cli.Program.Run(["proposal", "trial", "--project", seed.Project, seed.Proposal, "--json"],
                output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
            Assert.True(exit == 0, error.ToString());
            var report = SavedReport(seed.Project, seed.Proposal).GetProperty("report");
            var losses = report.GetProperty("losses");
            var rows = losses.GetProperty("newlyLostReadings").EnumerateArray().ToArray();
            Assert.Equal(["cat", "dog"], rows.Select(row => row.GetProperty("word").GetString()));
            Assert.Equal(1, rows[0].GetProperty("count").GetInt64());
            Assert.Equal(1, rows[1].GetProperty("count").GetInt64());
            Assert.Equal(1, rows[0].GetProperty("remainingReadingCount").GetInt64());
            Assert.Equal(a.Signature!.Id, rows[0].GetProperty("readingIdentity").GetString());
            Assert.Equal(b.Signature!.Id, rows[1].GetProperty("readingIdentity").GetString());
            Assert.Equal(a.Signature.Morphemes[0].AllomorphId, rows[0].GetProperty("signature").GetProperty("morphemes")[0].GetProperty("allomorphId").GetString());
            var attestation = losses.GetProperty("retirementAttestation");
            Assert.True(attestation.GetProperty("complete").GetBoolean());
            Assert.Equal(report.GetProperty("reportDigest").GetString(), attestation.GetProperty("reportDigest").GetString());
            Assert.Equal(2, attestation.GetProperty("lostCopies").GetInt64());
            Assert.Equal(["cat", "dog"], attestation.GetProperty("waivedWords").EnumerateArray().Select(item => item.GetString()));
            var saved = Assert.IsType<AvailableTrialResult>(
                TrialReviewReads.ReadStored(seed.Project, new ReviewReadRequest("project", seed.Proposal)).Value);
            Assert.Empty(saved.Gate!.UnexpectedLosses);
            Assert.NotEqual(TrialGateState.Loss, saved.Gate.State);
            Assert.Contains("Retirement multiset of 2 waived word(s): complete; 2 lost copies",
                SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(saved));
            Assert.Contains("; 1 lost, 1 lexicon-backed remaining", SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(saved));
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    private static JsonElement RunTrialJson(string project, string proposal, params string[] extra)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = SIL.Motif.Cli.Program.Run(["proposal", "trial", "--project", project, proposal, .. extra, "--json"],
            output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
        Assert.True(exit == 0, error + output.ToString());
        return JsonDocument.Parse(output.ToString()).RootElement.Clone();
    }

    [Theory]
    [InlineData("capped-after", "case-incomplete")]
    [InlineData("unsignatured", "reading-signature-unavailable")]
    [InlineData("unmeasured-waived", "waived-word-not-measured")]
    public void AnIncompleteRetirementAttestationSaysSoAndNamesWhy(string scenario, string reason)
    {
        var reader = new SIL.Motif.Host.PanGloss.ReadingSignatureReader(null);
        var a = reader.Capture(new ParseAnalysis([new ParseMorph(Form, Msa, null, null)]))
            with { MorphemeAcceptance = [ReadingAcceptance.LexiconBacked] };
        ParseWordEvidence Parsed(string word, params ParseAnalysis[] readings) =>
            new("pangloss.parse-analysis", 0, word, 0, false, false, false, readings, []);
        var bare = new ParseAnalysis([new ParseMorph(Form, Msa, null, null)]);
        var seed = SeedTrial(_ => (
            [new("case-cat", "cat", "analysed", Parsed("cat", scenario == "unsignatured" ? bare : a))],
            [new("case-cat", "cat", scenario == "capped-after" ? "capped" : "no-analysis",
                scenario == "capped-after" ? Parsed("cat", a) with { Capped = true } : Parsed("cat"))]), ["cat"],
            expectedLosses: scenario == "unmeasured-waived" ? ["cat", "ghost"] : ["cat"]);
        try
        {
            Assert.True(TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job).Succeeded);
            var attestation = SavedReport(seed.Project, seed.Proposal).GetProperty("report").GetProperty("losses")
                .GetProperty("retirementAttestation");
            Assert.False(attestation.GetProperty("complete").GetBoolean());
            Assert.Contains(reason, attestation.GetProperty("limitations").EnumerateArray().Select(item => item.GetString()));
            var saved = Assert.IsType<AvailableTrialResult>(
                TrialReviewReads.ReadStored(seed.Project, new ReviewReadRequest("project", seed.Proposal)).Value);
            Assert.Contains("incomplete (", SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(saved));
            Assert.Contains(reason, SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(saved));
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void AWordThatLosesAReadingWhileKeepingOthersIsReportedWithoutHoldingTheGate()
    {
        const string wrong1 = "22222222-2222-2222-2222-222222222222";
        const string wrong2 = "33333333-3333-3333-3333-333333333333";
        var reader = new SIL.Motif.Host.PanGloss.ReadingSignatureReader(null);
        ParseAnalysis Backed(string form) => reader.Capture(new ParseAnalysis([new ParseMorph(form, Msa, null, null)]))
            with { MorphemeAcceptance = [ReadingAcceptance.LexiconBacked] };
        ParseWordEvidence Parsed(string word, params ParseAnalysis[] readings) =>
            new("pangloss.parse-analysis", 0, word, 0, false, false, false, readings, []);
        var right = Backed(Form);
        var alt1 = Backed(wrong1);
        var alt2 = Backed(wrong2);
        var senseEntry = CanonicalId.FromGuid(Guid.Parse("44444444-4444-4444-4444-444444444444")).Value;
        var sense1 = CanonicalId.FromGuid(Guid.Parse("55555555-5555-5555-5555-555555555555")).Value;
        var sense2 = CanonicalId.FromGuid(Guid.Parse("66666666-6666-6666-6666-666666666666")).Value;
        var msaCanonical = CanonicalId.FromGuid(Guid.Parse(Msa)).Value;
        var formCanonical = CanonicalId.FromGuid(Guid.Parse(Form)).Value;
        var senseResolved = right with
        {
            Signature = new SIL.Motif.Contract.HandAnalysis.ReadingSignature([
                new SIL.Motif.Contract.HandAnalysis.ReadingMorpheme(
                    senseEntry, sense1, [], SIL.Motif.Contract.HandAnalysis.ReadingSenseStatus.Resolved, msaCanonical, formCanonical, null, true, null, [])
            ])
        };
        var senseBroadened = right with
        {
            Signature = new SIL.Motif.Contract.HandAnalysis.ReadingSignature([
                new SIL.Motif.Contract.HandAnalysis.ReadingMorpheme(
                    senseEntry, null, [sense1, sense2], SIL.Motif.Contract.HandAnalysis.ReadingSenseStatus.Ambiguous, msaCanonical, formCanonical, null, true, null, [])
            ])
        };
        var seed = SeedTrial(_ => (
            [
                new("case-keep", "keep", "analysed", Parsed("keep", right, alt1, alt2)),
                new("case-decl", "decl", "analysed", Parsed("decl", right, alt1)),
                new("case-drop", "drop", "analysed", Parsed("drop", right)),
                new("case-same", "same", "analysed", Parsed("same", right, alt1)),
                new("case-sensed", "sensed", "analysed", Parsed("sensed", senseResolved)),
            ],
            [
                new("case-keep", "keep", "analysed", Parsed("keep", alt1, alt2)),
                new("case-decl", "decl", "analysed", Parsed("decl", alt1)),
                new("case-drop", "drop", "no-analysis", Parsed("drop")),
                new("case-same", "same", "analysed", Parsed("same", right, alt1)),
                new("case-sensed", "sensed", "analysed", Parsed("sensed", senseBroadened)),
            ]), ["keep", "decl", "drop", "same", "sensed"],
            expectedLosses: ["decl", "drop"]);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            var report = SavedReport(seed.Project, seed.Proposal).GetProperty("report");
            Assert.Equal("green", report.GetProperty("gate").GetProperty("state").GetString());
            var losses = report.GetProperty("losses");
            Assert.Equal(["drop"], losses.GetProperty("newNoParseWords").EnumerateArray().Select(item => item.GetString()));
            var partial = losses.GetProperty("partialLosses");
            Assert.Equal(2, partial.GetProperty("wordCount").GetInt64());
            Assert.Equal(1, partial.GetProperty("undeclaredWordCount").GetInt64());

            var summary = RunTrialJson(seed.Project, seed.Proposal);
            var counts = summary.GetProperty("counts");
            Assert.Equal(2, counts.GetProperty("partialLosses").GetInt64());
            Assert.Equal(1, counts.GetProperty("undeclaredPartialLosses").GetInt64());
            Assert.Equal("green", summary.GetProperty("gate").GetProperty("state").GetString());

            var saved = Assert.IsType<AvailableTrialResult>(
                TrialReviewReads.ReadStored(seed.Project, new ReviewReadRequest("project", seed.Proposal)).Value);
            var rendered = SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(saved);
            Assert.Contains("2 words lost a reading and still have others, 1 of them not declared", rendered);
            Assert.Contains("losses.retirementAttestation", rendered);
            Assert.Contains("proposal trial --project <fwdata>", rendered);
            Assert.Contains("--out <file.jsonl>", rendered);
            Assert.Contains("still reads", rendered);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void OutWritesEveryWitnessAndLossRowOfATrialLargerThanOnePageAndTheSummaryCountsMatchTheLines()
    {
        var reader = new SIL.Motif.Host.PanGloss.ReadingSignatureReader(null);
        var a = reader.Capture(new ParseAnalysis([new ParseMorph(Form, Msa, null, null)]))
            with { MorphemeAcceptance = [ReadingAcceptance.LexiconBacked] };
        ParseWordEvidence Parsed(string word, params ParseAnalysis[] readings) =>
            new("pangloss.parse-analysis", 0, word, 0, false, false, false, readings, []);
        var words = Enumerable.Range(0, 450).Select(index => "w" + index.ToString("D4")).ToArray();
        var seed = SeedTrial(_ => (
            words.Select(word => new TrialReviewObservation("case-" + word, word, "analysed", Parsed(word, a))).ToArray(),
            words.Select(word => new TrialReviewObservation("case-" + word, word, "no-analysis", Parsed(word))).ToArray()), words,
            expectedLosses: words);
        try
        {
            Assert.True(TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job).Succeeded);
            var file = Path.Combine(seed.Root, "rows.jsonl");
            using var output = new StringWriter();
            using var error = new StringWriter();
            var code = SIL.Motif.Cli.Program.Run(["proposal", "trial", "--project", seed.Project, seed.Proposal, "--out", file,
                "--json"], output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
            Assert.Equal(0, code);
            var lines = File.ReadAllLines(file);
            var parsed = lines.Select(line => JsonDocument.Parse(line).RootElement).ToArray();
            Assert.Equal(450, parsed.Count(line => line.GetProperty("kind").GetString() == "retirement"));
            var lossRows = parsed.Where(line => line.GetProperty("kind").GetString() == "loss" &&
                line.GetProperty("flag").GetString() == "new-word-failures").ToArray();
            Assert.NotEmpty(lossRows);
            using var summary = JsonDocument.Parse(output.ToString());
            var witnesses = parsed.Where(line => line.GetProperty("kind").GetString() == "witness").Select(line => line.GetProperty("row")).ToArray();
            Assert.Equal(words.Length, witnesses.Length);
            Assert.Equal(Enumerable.Range(1, words.Length), witnesses.Select(row => row.GetProperty("explicitInput").GetProperty("ordinal").GetInt32()));
            Assert.Equal(words, witnesses.Select(row => row.GetProperty("explicitInput").GetProperty("submittedForm").GetString()));
            Assert.Equal(parsed.Length - witnesses.Length, parsed.TakeWhile(line => line.GetProperty("kind").GetString() != "witness").Count());
            Assert.Equal(words.Length, summary.RootElement.GetProperty("witnessRows").GetInt32());
            Assert.Equal(seed.Job, summary.RootElement.GetProperty("trialJobId").GetString());
            Assert.Equal(lines.Length, summary.RootElement.GetProperty("rows").GetInt32());
            Assert.Equal(lossRows.Length, summary.RootElement.GetProperty("lossLists").EnumerateArray().First(list => list.GetProperty("flag").GetString() == "new-word-failures").GetProperty("written").GetInt32());
            Assert.Equal(new FileInfo(file).Length, summary.RootElement.GetProperty("bytes").GetInt64());
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant(),
                summary.RootElement.GetProperty("sha256").GetString());
            Assert.True(summary.RootElement.GetProperty("complete").GetBoolean());
            Assert.Equal(450, parsed.Count(line => line.GetProperty("kind").GetString() == "witness"));
            Assert.All(summary.RootElement.GetProperty("lossLists").EnumerateArray(), list =>
                Assert.Equal(list.GetProperty("totalMatching").GetInt64(), list.GetProperty("written").GetInt64()));
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void OutWritesEveryRetirementRowInOneCallExactlyAsTheCursorPagesReturnThem()
    {
        var reader = new SIL.Motif.Host.PanGloss.ReadingSignatureReader(null);
        var a = reader.Capture(new ParseAnalysis([new ParseMorph(Form, Msa, null, null)]))
            with { MorphemeAcceptance = [ReadingAcceptance.LexiconBacked] };
        ParseWordEvidence Parsed(string word, params ParseAnalysis[] readings) =>
            new("pangloss.parse-analysis", 0, word, 0, false, false, false, readings, []);
        var words = Enumerable.Range(0, 150).Select(index => "w" + index.ToString("D4") + new string('x', 300)).ToArray();
        var seed = SeedTrial(_ => (
            words.Select(word => new TrialReviewObservation("case-" + word, word, "analysed", Parsed(word, a))).ToArray(),
            words.Select(word => new TrialReviewObservation("case-" + word, word, "no-analysis", Parsed(word))).ToArray()), words,
            expectedLosses: words);
        try
        {
            Assert.True(TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job).Succeeded);
            var file = Path.Combine(seed.Root, "rows.jsonl");
            using var output = new StringWriter();
            using var error = new StringWriter();
            var code = SIL.Motif.Cli.Program.Run(["proposal", "trial", "--project", seed.Project, seed.Proposal, "--out", file,
                "--json"], output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
            Assert.Equal(0, code);
            var lines = File.ReadAllLines(file);
            var parsed = lines.Select(line => JsonDocument.Parse(line).RootElement).ToArray();
            Assert.Equal(150, parsed.Count(line => line.GetProperty("kind").GetString() == "retirement"));
            var lossRows = parsed.Where(line => line.GetProperty("kind").GetString() == "loss" &&
                line.GetProperty("flag").GetString() == "new-word-failures").ToArray();
            Assert.NotEmpty(lossRows);
            using var summary = JsonDocument.Parse(output.ToString());
            var witnesses = parsed.Where(line => line.GetProperty("kind").GetString() == "witness").Select(line => line.GetProperty("row")).ToArray();
            Assert.Equal(words.Length, witnesses.Length);
            Assert.Equal(Enumerable.Range(1, words.Length), witnesses.Select(row => row.GetProperty("explicitInput").GetProperty("ordinal").GetInt32()));
            Assert.Equal(words, witnesses.Select(row => row.GetProperty("explicitInput").GetProperty("submittedForm").GetString()));
            Assert.Equal(parsed.Length - witnesses.Length, parsed.TakeWhile(line => line.GetProperty("kind").GetString() != "witness").Count());
            Assert.Equal(words.Length, summary.RootElement.GetProperty("witnessRows").GetInt32());
            Assert.Equal(seed.Job, summary.RootElement.GetProperty("trialJobId").GetString());
            Assert.Equal(lines.Length, summary.RootElement.GetProperty("rows").GetInt32());
            Assert.Equal(lossRows.Length, summary.RootElement.GetProperty("lossLists").EnumerateArray().First(list => list.GetProperty("flag").GetString() == "new-word-failures").GetProperty("written").GetInt32());
            Assert.Equal(new FileInfo(file).Length, summary.RootElement.GetProperty("bytes").GetInt64());
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant(),
                summary.RootElement.GetProperty("sha256").GetString());
            Assert.True(summary.RootElement.GetProperty("complete").GetBoolean());
            using var refused = new StringWriter();
            Assert.NotEqual(0, SIL.Motif.Cli.Program.Run(["proposal", "trial", "--project", seed.Project, seed.Proposal, "--out", file,
                "--limit", "5", "--json"], refused, new StringWriter(), new Dictionary<string, string?>(StringComparer.Ordinal),
                static (_, _) => { }));
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Theory]
    [InlineData("partial", "new-word-failures")]
    [InlineData("unavailable", "new-word-failures")]
    [InlineData("failure", "confirmed-readings-lost")]
    [InlineData("short", "new-word-failures")]
    [InlineData("non-word-row", "new-word-failures")]
    public void OutRefusesAndWritesNoFileWhenALossListIsNotWhole(string scenario, string flag)
    {
        var seed = mixedStopped.Loss5;
        var outDir = MachineScope.UniqueScratch("motif-cli-loss-out-");
        Directory.CreateDirectory(outDir);
        try
        {
            var file = Path.Combine(outDir, "kept.jsonl");
            File.WriteAllText(file, "KEEP");
            CommandOutcome<TrialReviewResult> Intercept(ReviewReadRequest request, CommandOutcome<TrialReviewResult> real)
            {
                if (request.Flag is not { } requested || Wire(requested) != flag) return real;
                if (scenario == "failure")
                    return CommandOutcome<TrialReviewResult>.Refused(new Refusal(RefusalCodes.TrialProposalGone, FailureReason.NotFound, "gone mid-walk"));
                var page = ((AvailableTrialResult)real.Value!).Report.Page!;
                page = scenario switch
                {
                    "partial" => page with { ListAvailability = ListAvailability.Partial },
                    "unavailable" => page with { ListAvailability = ListAvailability.Unavailable, TotalMatching = null, Items = [] },
                    "non-word-row" => page with { Items = page.Items.Select(_ => (ReviewRow)new NotAWordRow()).ToArray() },
                    _ => page with { Items = page.Items.Take(1).ToArray() },
                };
                return CommandOutcome<TrialReviewResult>.Success(new AvailableTrialResult(((AvailableTrialResult)real.Value!).Report with { Page = page }));
            }
            var outcome = TrialReportRowsExport.Write(seed.Project, new ReviewReadRequest("project", seed.Proposal, seed.Job), file, TestActors.Person,
                Intercept, force: true);
            Assert.False(outcome.Succeeded);
            Assert.Equal(scenario == "failure" ? RefusalCodes.TrialProposalGone : RefusalCodes.TrialLossListIncomplete, outcome.Refusal!.Code);
            if (scenario != "failure")
            {
                Assert.Contains(flag, outcome.Refusal.Message);
                Assert.Contains(scenario switch
                {
                    "short" => "listAvailability complete, 1 of 5",
                    "non-word-row" => "listAvailability complete, 0 of 5",
                    _ => "listAvailability " + scenario,
                }, outcome.Refusal.Message);
            }
            Assert.Equal("KEEP", File.ReadAllText(file));
            Assert.Equal([file], Directory.GetFiles(outDir).Where(path => path.Contains("kept")));
            Assert.DoesNotContain(Directory.GetFiles(outDir), path => path.EndsWith(".tmp", StringComparison.Ordinal));
        }
        finally { Directory.Delete(outDir, recursive: true); }
    }

    [Theory]
    [InlineData("missing-page")]
    [InlineData("short-page")]
    [InlineData("short-final-page")]
    [InlineData("other-export-on-page-two")]
    [InlineData("premature-end")]
    public void OutRefusesAndWritesNoFileWhenTheWitnessListIsNotWhole(string scenario)
    {
        var seed = mixedStopped.Witness450;
        var outDir = MachineScope.UniqueScratch("motif-cli-witness-out-");
        Directory.CreateDirectory(outDir);
        try
        {
            var file = Path.Combine(outDir, "kept.jsonl");
            File.WriteAllText(file, "KEEP");
            var calls = 0;
            TrialWitnessPage? Intercept(TrialWitnessPage page)
            {
                calls++;
                return scenario switch
                {
                    "missing-page" when calls == 2 => null,
                    "short-page" when calls == 2 => page with { Words = page.Words.Take(10).ToArray() },
                    "short-final-page" when calls == 3 => page with { Words = page.Words.Take(49).ToArray(), NextCursor = null },
                    "other-export-on-page-two" when calls == 2 => page with { EvidenceDigest = "sha256:" + new string('b', 64) },
                    "premature-end" when calls == 1 => page with { NextCursor = null },
                    _ => page,
                };
            }
            var outcome = TrialReportRowsExport.Write(seed.Project, new ReviewReadRequest("project", seed.Proposal, seed.Job), file, TestActors.Person,
                interceptPage: null, interceptWitnessPage: Intercept, force: true);
            Assert.False(outcome.Succeeded);
            Assert.Equal(RefusalCodes.TrialWitnessListIncomplete, outcome.Refusal!.Code);
            Assert.Contains("no file was written", outcome.Refusal.Message);
            Assert.Equal("KEEP", File.ReadAllText(file));
            Assert.Equal([file], Directory.GetFiles(outDir).Where(path => path.Contains("kept")));
            Assert.DoesNotContain(Directory.GetFiles(outDir), path => path.EndsWith(".tmp", StringComparison.Ordinal));
        }
        finally { Directory.Delete(outDir, recursive: true); }
    }

    [Fact]
    public void OutRefusesWhenTheTrialRetainedNoExport()
    {
        var seed = SeedTrial(_ => ([], []), ["word"], publishExport: false);
        try
        {
            Assert.True(TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job).Succeeded);
            var file = Path.Combine(seed.Root, "kept.jsonl");
            File.WriteAllText(file, "KEEP");
            var outcome = TrialReportRowsExport.Write(seed.Project, new ReviewReadRequest("project", seed.Proposal, seed.Job), file,
                new TrialRowsSelection(), TestActors.Person, force: true);
            Assert.Equal(RefusalCodes.TrialWitnessListIncomplete, outcome.Refusal!.Code);
            Assert.Equal("KEEP", File.ReadAllText(file));
            Assert.DoesNotContain(Directory.GetFiles(seed.Root), path => path.EndsWith(".tmp", StringComparison.Ordinal));
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void OutOfAnEvictedReportWithNoStoppedCasesNeedsNoRetainedDetailForThem()
    {
        var seed = SeedTrial(_ => ([], []), ["word"]);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            var report = Assert.IsType<AvailableTrialResult>(read.Value).Report;
            Assert.Equal(0, report.StoppedWordsTotal);
            using (var database = ProjectMotifDatabase.Open(seed.Project))
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE ReviewReports SET DetailAvailable=0 WHERE ReportId=$id;";
                command.Parameters.AddWithValue("$id", report.ReportId);
                command.ExecuteNonQuery();
            }
            var file = Path.Combine(seed.Root, "evicted.jsonl");
            var outcome = TrialReportRowsExport.Write(seed.Project, new ReviewReadRequest("project", seed.Proposal, ReportId: report.ReportId),
                file, new TrialRowsSelection(Rows: false), TestActors.Person, force: true);
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            Assert.Equal(0, outcome.Value!.StoppedRows);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void OutDoesNotReplaceAnExistingFileWithoutForce()
    {
        var seed = SeedTrial(_ => ([], []), ["word"]);
        try
        {
            Assert.True(TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job).Succeeded);
            var file = Path.Combine(seed.Root, "mine.jsonl");
            File.WriteAllText(file, "KEEP");
            var outcome = TrialReportRowsExport.Write(seed.Project, new ReviewReadRequest("project", seed.Proposal, seed.Job), file, TestActors.Person);
            Assert.False(outcome.Succeeded);
            Assert.Equal("KEEP", File.ReadAllText(file));
            Assert.True(TrialReportRowsExport.Write(seed.Project, new ReviewReadRequest("project", seed.Proposal, seed.Job), file,
                new TrialRowsSelection(), TestActors.Person, force: true).Succeeded);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void OutWritesAWitnessRowWithoutExplicitInputForANonExplicitCase()
    {
        var seed = SeedTrial(_ => ([], []), ["aa", "bb", "cc"], nonExplicit: new HashSet<string> { "bb" });
        try
        {
            Assert.True(TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job).Succeeded);
            var file = Path.Combine(seed.Root, "rows.jsonl");
            var outcome = TrialReportRowsExport.Write(seed.Project, new ReviewReadRequest("project", seed.Proposal, seed.Job), file, TestActors.Person);
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            var rows = File.ReadAllLines(file).Select(line => JsonDocument.Parse(line).RootElement)
                .Where(line => line.GetProperty("kind").GetString() == "witness").Select(line => line.GetProperty("row")).ToArray();
            Assert.Equal(3, rows.Length);
            Assert.Equal([true, false, true], rows.Select(row => row.TryGetProperty("explicitInput", out var input) && input.ValueKind == JsonValueKind.Object));
            Assert.Equal(1, rows[0].GetProperty("explicitInput").GetProperty("ordinal").GetInt32());
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void OutInAMissingDirectoryRefusesAsUnwritableAndLeavesNothingBehind()
    {
        var seed = SeedTrial(_ => ([new("case-word", "word", "analysed", Analysed("word"))],
            [new("case-word", "word", "analysed", Analysed("word"))]), ["word"]);
        try
        {
            Assert.True(TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job).Succeeded);
            var file = Path.Combine(seed.Root, "no-such-directory", "rows.jsonl");
            using var output = new StringWriter();
            using var error = new StringWriter();
            var code = SIL.Motif.Cli.Program.Run(["proposal", "trial", "--project", seed.Project, seed.Proposal, "--out", file,
                "--json"], output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
            Assert.NotEqual(0, code);
            Assert.Contains("trial.rows-out-unwritable", output.ToString() + error);
            Assert.False(Directory.Exists(Path.GetDirectoryName(file)));
            Assert.DoesNotContain(Directory.GetFiles(seed.Root, "*", SearchOption.AllDirectories), path => path.EndsWith(".tmp", StringComparison.Ordinal));
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    private sealed record NotAWordRow : ReviewRow;

    private static string Wire(ReviewFlagId flag) => JsonSerializer.Serialize(flag, ReviewJson.Options).Trim('"');

    [Fact]
    public void OutOnACleanTrialStillListsBothLossFlagsWithNoRows()
    {
        var seed = SeedTrial(_ => ([new("case-word", "word", "analysed", Analysed("word"))],
            [new("case-word", "word", "analysed", Analysed("word"))]), ["word"]);
        try
        {
            Assert.True(TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job).Succeeded);
            var file = Path.Combine(seed.Root, "clean.jsonl");
            using var output = new StringWriter();
            var code = SIL.Motif.Cli.Program.Run(["proposal", "trial", "--project", seed.Project, seed.Proposal, "--out", file,
                "--json"], output, new StringWriter(), new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
            Assert.Equal(0, code);
            using var summary = JsonDocument.Parse(output.ToString());
            var lists = summary.RootElement.GetProperty("lossLists").EnumerateArray().ToArray();
            Assert.Equal(["new-word-failures", "confirmed-readings-lost"], lists.Select(list => list.GetProperty("flag").GetString()));
            Assert.All(lists, list =>
            {
                Assert.Equal(0, list.GetProperty("totalMatching").GetInt64());
                Assert.Equal(0, list.GetProperty("written").GetInt32());
            });
            Assert.All(File.ReadAllLines(file), line => JsonAssert.LacksMember(line, "kind", "loss"));
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Theory]
    [InlineData(false, GainGateMode.Hold, false, TrialGateState.Green)]
    [InlineData(true, GainGateMode.Hold, false, TrialGateState.Unmeasured)]
    [InlineData(true, GainGateMode.Advisory, false, TrialGateState.Green)]
    [InlineData(true, GainGateMode.Off, false, TrialGateState.Green)]
    [InlineData(true, GainGateMode.Advisory, true, TrialGateState.Unmeasured)]
    public void ADeclaredGateReusesExistingGainAndParsimonyPolicies(bool declared, GainGateMode mode,
        bool parsimony, TrialGateState expected)
    {
        var seed = SeedTrial(_ => ([new("case-word", "word", "analysed", Analysed("word"))],
            [new("case-word", "word", "analysed", Analysed("word"))]), ["word"],
            declaredGate: declared, gainGate: new GainGatePolicy(mode, 1.5),
            blockOn: parsimony ? ["R-word-negative-accepted"] : [], addsObject: true);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            var result = Assert.IsType<AvailableTrialResult>(read.Value);
            Assert.Equal(expected, result.Gate!.State);
            Assert.Equal(mode == GainGateMode.Hold, result.Report.Summary.Gains!.Gate.Hold);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Theory]
    [InlineData(false, GainOutcome.UnderThreshold, true)]
    [InlineData(true, GainOutcome.RecordImport, false)]
    public void ARecordImportIsExemptFromTheGainHoldButNotFromALostWord(bool recordImport, GainOutcome outcome, bool hold)
    {
        var seed = SeedTrial(_ => ([new("case-word", "word", "analysed", Analysed("word"))],
            [new("case-word", "word", "no-analysis", NoAnalysis("word"))]), ["word"],
            gainGate: new GainGatePolicy(GainGateMode.Hold, 1.5), addsObject: true, recordImport: recordImport);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            var result = Assert.IsType<AvailableTrialResult>(read.Value);
            Assert.Equal(outcome, result.Report.Summary.Gains!.Gate.Outcome);
            Assert.Equal(hold, result.Report.Summary.Gains.Gate.Hold);
            Assert.Equal(TrialGateState.Loss, result.Gate!.State);
            Assert.Equal(1, result.Gate.LostWords);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Theory]
    [InlineData(1, true, false, true)]
    [InlineData(5100, true, false, true)]
    [InlineData(1, false, false, true)]
    [InlineData(1, true, true, true)]
    [InlineData(1, true, false, false)]
    public void ANewSecondReadingOnAnAttestedWordIsHeldUntilReviewed(int count, bool attested, bool reviewed, bool signed)
    {
        var words = Enumerable.Range(0, count).Select(index => "word-" + index.ToString("D4")).ToArray();
        var first = AnalysedAs(words[0], Form, signed);
        var second = AnalysedAs(words[0], OtherForm, signed).Analyses[0];
        ParseWordEvidence Before(string word) => first with { Word = word };
        var seed = SeedTrial(_ => (
            words.Select(word => new TrialReviewObservation("case-" + word, word, "analysed", Before(word))).ToArray(),
            words.Select(word => new TrialReviewObservation("case-" + word, word, "analysed", word == words[0]
                ? first with { Analyses = [first.Analyses[0], second] } : Before(word))).ToArray()), words,
            attested ? reviewed ? [Approved(Form), Approved(OtherForm)] : [Approved(Form)] : []);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            var result = Assert.IsType<AvailableTrialResult>(read.Value);
            var held = attested && !reviewed;
            var doubled = !attested && !reviewed;
            Assert.Equal(held || doubled ? TrialGateState.Unmeasured : TrialGateState.Green, result.Gate!.State);
            if (count == 5100) Assert.Equal(DetailAvailability.Available, result.Report.DetailAvailability);
            var saved = TrialReviewReads.ReadStored(seed.Project, new ReviewReadRequest("", seed.Proposal));
            var available = Assert.IsType<AvailableTrialResult>(saved.Value);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(available, ReviewJson.Options));
            var reportJson = json.RootElement.GetProperty("report");
            Assert.Equal(held && signed ? new[] { words[0] } : Array.Empty<string>(), reportJson
                .GetProperty("heldWords").EnumerateArray().Select(item => item.GetString()));
            if (doubled && signed)
                Assert.Equal(new[] { words[0] }, reportJson.GetProperty("doubledWords").EnumerateArray().Select(item => item.GetString()));
            else
                Assert.False(reportJson.TryGetProperty("doubledWords", out _));
            if ((held || doubled) && signed) Assert.Contains(words[0], SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(available));
            if (held && !signed)
            {
                Assert.Contains("identity", result.Gate.Reason);
                Assert.Equal(result.Gate.State, available.Gate!.State);
                Assert.Equal(result.Gate.Reason, available.Gate.Reason);
            }
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void AWaivedHeldWordLeavesHeldWordsAndTheGateGreenAndIsListedWithItsReason()
    {
        const string word = "word";
        var first = AnalysedAs(word, Form, signed: true);
        var second = AnalysedAs(word, OtherForm, signed: true).Analyses[0];
        ReviewAssertion[] approval = [Approved(Form)];
        TrialReviewObservation Observe(ParseWordEvidence evidence) => new("case-" + word, word, "analysed", evidence);
        foreach (var waiver in new[] { null, new[] { word + "\tthe new suffix doubles it on purpose" } })
        {
            var seed = SeedTrial(_ => ([Observe(first)], [Observe(first with { Analyses = [first.Analyses[0], second] })]), [word],
                approval, expectedGoldDoubled: waiver);
            try
            {
                var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
                Assert.True(read.Succeeded, read.Refusal?.Message);
                var result = Assert.IsType<AvailableTrialResult>(read.Value);
                var report = result.Report;
                if (waiver is null)
                {
                    Assert.Equal(TrialGateState.Unmeasured, result.Gate!.State);
                    Assert.Equal([word], report.HeldWords);
                    Assert.Null(report.HeldWaivedWords);
                }
                else
                {
                    Assert.Equal(TrialGateState.Green, result.Gate!.State);
                    Assert.Empty(report.HeldWords!);
                    Assert.Equal(waiver, report.HeldWaivedWords);
                    Assert.Contains("the new suffix", SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(result));
                }
            }
            finally { Directory.Delete(seed.Root, recursive: true); }
        }
    }

    private AvailableTrialResult ReadCapped(Func<string, (TrialReviewObservation[] Before, TrialReviewObservation[] After)> observe,
        string[]? declared, bool declaredGate = false)
    {
        var seed = SeedTrial(observe, ["word"], expectedCapped: declared, declaredGate: declaredGate);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            return Assert.IsType<AvailableTrialResult>(read.Value);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    private static TrialReviewObservation Case(string outcome, ParseWordEvidence evidence) => new("case-word", "word", outcome, evidence);
    private static ParseWordEvidence CappedEvidence => Analysed("word") with { Capped = true };

    [Fact]
    public void AnUndeclaredCappedWordStillFailsTheGate()
    {
        var result = ReadCapped(_ => ([Case("analysed", Analysed("word"))], [Case("capped", CappedEvidence)]), null);
        Assert.Equal(TrialGateState.Unmeasured, result.Gate!.State);
        Assert.Equal(["word"], result.Gate.StoppedWords);
        Assert.Null(result.Report.ExpectedCappedWords);
    }

    [Fact]
    public void ADeclaredCappedWordIsExpectedCappedWithItsBeforeStateAndDoesNotFailTheGate()
    {
        var result = ReadCapped(_ => ([Case("analysed", Analysed("word"))], [Case("capped", CappedEvidence)]), ["word"]);
        Assert.Equal(TrialGateState.Green, result.Gate!.State);
        Assert.Empty(result.Gate.StoppedWords);
        Assert.Equal(["word\twork-limit; parsed before"], result.Report.ExpectedCappedWords);
        Assert.Null(result.Report.DeclaredCappedButParsed);
        Assert.Contains("expected-capped", SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(result));
        Assert.Contains("word (work-limit; parsed before)", SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(result));
    }

    [Fact]
    public void ADeclaredWordCappedByMemoryIsExcusedAndNamesTheMemoryLimit()
    {
        var result = ReadCapped(_ => ([Case("analysed", Analysed("word"))], [Case("memory-capped", CappedEvidence)]), ["word"]);
        Assert.Equal(TrialGateState.Green, result.Gate!.State);
        Assert.Empty(result.Gate.StoppedWords);
        Assert.Equal(["word\tmemory-limit; parsed before"], result.Report.ExpectedCappedWords);
        var text = SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(result);
        Assert.Contains("word (memory-limit; parsed before)", text);
        Assert.DoesNotContain("work limit", text);
        var stopped = Assert.Single(result.Report.StoppedWords!);
        Assert.Equal(["The parser reached the word's memory limit."], stopped.Details);
    }

    [Fact]
    public void AMemoryCapAndAWorkCapAreBothExcusedAndEachNamesItsOwnLimit()
    {
        var memory = ReadCapped(_ => ([Case("analysed", Analysed("word"))], [Case("memory-capped", CappedEvidence)]), ["word"]);
        var work = ReadCapped(_ => ([Case("analysed", Analysed("word"))], [Case("capped", CappedEvidence)]), ["word"]);
        Assert.Equal(TrialGateState.Green, memory.Gate!.State);
        Assert.Equal(TrialGateState.Green, work.Gate!.State);
        Assert.Contains("memory-limit", Assert.Single(memory.Report.ExpectedCappedWords!));
        Assert.Contains("work-limit", Assert.Single(work.Report.ExpectedCappedWords!));
        Assert.DoesNotContain("work-limit", memory.Report.ExpectedCappedWords![0]);
        Assert.DoesNotContain("memory-limit", work.Report.ExpectedCappedWords![0]);
    }

    [Fact]
    public void AnUndeclaredMemoryCappedWordStillFailsTheGate()
    {
        var result = ReadCapped(_ => ([Case("analysed", Analysed("word"))], [Case("memory-capped", CappedEvidence)]), null);
        Assert.Equal(TrialGateState.Unmeasured, result.Gate!.State);
        Assert.Equal(["word"], result.Gate.StoppedWords);
        Assert.Null(result.Report.ExpectedCappedWords);
    }

    [Fact]
    public void ADeclaredWordThatCappedBeforeTooSaysSo()
    {
        var result = ReadCapped(_ => ([Case("capped", CappedEvidence)], [Case("capped", CappedEvidence)]), ["word"]);
        Assert.Equal(TrialGateState.Green, result.Gate!.State);
        Assert.Equal(["word\twork-limit; capped before too"], result.Report.ExpectedCappedWords);
        Assert.Contains("word (work-limit; capped before too)", SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(result));
    }

    [Fact]
    public void ADeclaredWordThatParsedWithinTheLimitIsOnlyNoted()
    {
        var result = ReadCapped(_ => ([Case("analysed", Analysed("word"))], [Case("analysed", Analysed("word"))]), ["word"]);
        Assert.Equal(TrialGateState.Green, result.Gate!.State);
        Assert.Null(result.Report.ExpectedCappedWords);
        Assert.Equal(["word"], result.Report.DeclaredCappedButParsed);
        Assert.Contains("declared-capped-but-parsed", SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(result));
    }

    [Fact]
    public void ADeclaredWordStoppedByTimeStillFailsTheGate()
    {
        var result = ReadCapped(_ => ([Case("analysed", Analysed("word"))], [Case("timed-out", TimedOut("word"))]), ["word"]);
        Assert.Equal(TrialGateState.Unmeasured, result.Gate!.State);
        Assert.Equal(["word"], result.Gate.StoppedWords);
        Assert.Null(result.Report.ExpectedCappedWords);
    }

    [Theory]
    [InlineData(false, TrialGateState.Unmeasured)]
    [InlineData(true, TrialGateState.Green)]
    public void ADeclaredCappedWordInARequiredSetDoesNotLeaveTheGateIncomplete(bool declared, TrialGateState expected)
    {
        var result = ReadCapped(_ => ([Case("analysed", Analysed("word"))], [Case("capped", CappedEvidence)]),
            declared ? ["word"] : null, declaredGate: true);
        Assert.Equal(expected, result.Gate!.State);
    }

    private AvailableTrialResult ReadGain(Func<string, (TrialReviewObservation[] Before, TrialReviewObservation[] After)> observe,
        string[] words, string[] declared)
    {
        var seed = SeedTrial(observe, words, expectedGain: declared);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            return Assert.IsType<AvailableTrialResult>(read.Value);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void AGainTargetThatGainedItsFirstParseIsGained()
    {
        var result = ReadGain(_ => ([Case("no-analysis", NoAnalysis("word"))], [Case("analysed", Analysed("word"))]), ["word"], ["word"]);
        Assert.Equal([new GainTarget("word", "gained")], result.Report.GainTargets);
        Assert.Contains("gain targets (declared with --expect-gain): word (gained)", SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(result));
    }

    [Fact]
    public void AGainTargetThatStillDoesNotParseIsNotGainedAndDoesNotChangeTheGate()
    {
        var without = ReadGain(_ => ([Case("no-analysis", NoAnalysis("word"))], [Case("no-analysis", NoAnalysis("word"))]), ["word"], []);
        var result = ReadGain(_ => ([Case("no-analysis", NoAnalysis("word"))], [Case("no-analysis", NoAnalysis("word"))]), ["word"], ["word"]);
        Assert.Equal([new GainTarget("word", "not gained")], result.Report.GainTargets);
        Assert.Equal(without.Gate!.State, result.Gate!.State);
        Assert.Null(without.Report.GainTargets);
    }

    [Fact]
    public void AGainTargetThatParsedBeforeIsAlreadyParsed()
    {
        var result = ReadGain(_ => ([Case("analysed", Analysed("word"))], [Case("analysed", Analysed("word"))]), ["word"], ["word"]);
        Assert.Equal([new GainTarget("word", "already parsed")], result.Report.GainTargets);
    }

    [Fact]
    public void GainTargetsAreNamedInOrderAndAnUnmeasuredOneIsNotGained()
    {
        var result = ReadGain(_ => ([Case("no-analysis", NoAnalysis("word"))], [Case("analysed", Analysed("word"))]), ["word"], ["zzz", "word"]);
        Assert.Equal([new GainTarget("word", "gained"), new GainTarget("zzz", "not gained")], result.Report.GainTargets);
    }

    [Fact]
    public void TheGainTargetsFieldReachesTheReportJsonAsGainTargets()
    {
        var result = ReadGain(_ => ([Case("no-analysis", NoAnalysis("word"))], [Case("analysed", Analysed("word"))]), ["word"], ["word"]);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Report, ReviewJson.Options));
        var target = Assert.Single(json.RootElement.GetProperty("gainTargets").EnumerateArray());
        Assert.Equal(("word", "gained"), (target.GetProperty("word").GetString(), target.GetProperty("status").GetString()));
    }

    [Fact]
    public void TheDeclaredSetsDigestChangesWhenTheGainTargetsChange()
    {
        var configuration = new SIL.Motif.Host.Config.ProjectConfiguration(
            [new SIL.Motif.Host.Config.AssessmentScopeConfiguration("default", "all wordforms", "pangloss", [], TimeSpan.FromSeconds(1))], false,
            reviewWordSets: [new("gold", "Gold", "regression", null, "gold.jsonl")], gateWordSets: ["gold"]);
        var inputs = new FrozenReviewInputs("project", "proposal/p", "scope", "evidence", null,
            [new ReviewSetBinding("gold", "gold", "regression", "members", "expectations", "source", [])], [],
            [new ReviewPlannedCase("c1", "c1", "a", "ws", null, [new ReviewMembership("gold", "c1", "regression", 1, null, null, [])], [])]);

        var none = DeclaredTrialGatePolicy.Capture(configuration, inputs)!.DeclaredSets;
        var one = DeclaredTrialGatePolicy.Capture(configuration, inputs, ["x"])!.DeclaredSets;
        var again = DeclaredTrialGatePolicy.Capture(configuration, inputs, ["x", "x"])!.DeclaredSets;
        var other = DeclaredTrialGatePolicy.Capture(configuration, inputs, ["y"])!.DeclaredSets;

        Assert.NotEqual(none.Digest, one.Digest);
        Assert.NotEqual(one.Digest, other.Digest);
        Assert.Equal(one.Digest, again.Digest);
        var set = one.Sets.Single(item => item.Kind == "gain");
        Assert.Equal(("$expect-gain", 1L), (set.Id, set.Count));
        Assert.Equal(DeclaredWordSet.Of("x", "gain", ["x"]).Sha256, set.Sha256);
        Assert.Equal(["gold"], none.Sets.Select(item => item.Id));
    }

    [Fact]
    public void TheReportNamesEachDeclaredSetByKindCountAndShaAndOneOverallDigest()
    {
        var result = ReadCapped(_ => ([Case("analysed", Analysed("word"))], [Case("analysed", Analysed("word"))]), null, declaredGate: true);
        var declared = result.Report.DeclaredGate!.DeclaredSets;
        var set = Assert.Single(declared.Sets);
        Assert.Equal(("gold", "gold", 1L), (set.Id, set.Kind, set.Count));
        Assert.Equal(DeclaredWordSet.Of("x", "gold", ["word"]).Sha256, set.Sha256);
        Assert.Equal(DeclaredWordSets.Of(declared.Sets).Digest, declared.Digest);
        Assert.Contains("Declared sets: " + declared.Digest, SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(result), StringComparison.Ordinal);
    }

    [Fact]
    public void ARefreshNamingADifferentDeclaredSetsDigestIsRefusedAndOneNamingTheTrialsDigestIsNot()
    {
        var seed = SeedTrial(_ => ([Case("analysed", Analysed("word"))], [Case("analysed", Analysed("word"))]), ["word"], declaredGate: true);
        try
        {
            string Refresh(string digest, out int exit)
            {
                using var output = new StringWriter();
                using var error = new StringWriter();
                exit = SIL.Motif.Cli.Program.Run(["proposal", "trial", "--project", seed.Project, seed.Proposal, "--job", seed.Job,
                    "--refresh-report", "--expect-declared-sets", digest, "--json"], output, error,
                    new Dictionary<string, string?>(), (_, _) => { });
                return error + output.ToString();
            }
            var wrong = Refresh("SHA256:" + new string('A', 64), out var wrongExit);
            Assert.NotEqual(0, wrongExit);
            Assert.Contains("trial.declared-sets-mismatch", wrong, StringComparison.Ordinal);
            Refresh("not-a-digest", out var malformedExit);
            Assert.NotEqual(0, malformedExit);
            var bare = DeclaredWordSets.Of([DeclaredWordSet.Of("gold", "gold", ["word"])]).Digest["sha256:".Length..].ToUpperInvariant();
            var right = Refresh(bare, out var rightExit);
            Assert.True(rightExit == 0 || !right.Contains("trial.declared-sets-mismatch", StringComparison.Ordinal), right);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void TheFrozenDeclaredSetsMatchTheLiveResolvedSetsAcrossSpellingsDuplicatesAnEmptySetAndSeveralSets()
    {
        ReviewSetBinding Binding(string id, string role) => new(id, id, role, "members", "expectations", "source", []);
        ReviewPlannedCase Case(string key, string word, string set, string role) => new(key, key, word, "ws", null,
            [new ReviewMembership(set, key, role, 1, null, null, [])], []);
        var configuration = new SIL.Motif.Host.Config.ProjectConfiguration(
            [new SIL.Motif.Host.Config.AssessmentScopeConfiguration("default", "all wordforms", "pangloss", [], TimeSpan.FromSeconds(1))], false,
            reviewWordSets:
            [
                new("gold", "Gold", "regression", null, "gold.jsonl"), new("neg", "Neg", "negative", null, "neg.jsonl"),
                new("ctl", "Ctl", "regression", null, "ctl.jsonl"),
            ], gateWordSets: ["gold", "neg", "ctl"]);
        var inputs = new FrozenReviewInputs("project", "proposal/p", "scope", "evidence", null,
            [Binding("gold", "regression"), Binding("neg", "negative"), Binding("ctl", "regression")], [],
            [Case("c1", "\u00C1", "gold", "regression"), Case("c2", "A\u0301", "gold", "regression"),
             Case("c3", "b", "gold", "regression"), Case("c4", "b", "gold", "regression"), Case("c5", "x", "neg", "negative")]);

        var frozen = DeclaredTrialGatePolicy.Capture(configuration, inputs)!.DeclaredSets;
        var live = TrialCoverage.DeclaredSetsOf([new ResolvedGateSet("gold", "regression", ["b", "\u00C1"]),
            new ResolvedGateSet("neg", "negative", ["x"]), new ResolvedGateSet("ctl", "regression", [])]);

        Assert.Equal(live.Digest, frozen.Digest);
        Assert.Equal(live.Sets, frozen.Sets);
        Assert.Equal([0L, 2L, 1L], frozen.Sets.Select(set => set.Count).ToArray());
    }

    [Theory]
    [InlineData("SHA256:ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789", true)]
    [InlineData("abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789", true)]
    [InlineData("sha256:xyz", false)]
    [InlineData("", false)]
    public void ADeclaredSetsDigestIsAcceptedBareOrPrefixedInAnyCase(string text, bool valid)
    {
        var normal = DeclaredWordSets.NormalizeDigest(text);
        if (valid) Assert.Equal("sha256:abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789", normal);
        else Assert.Null(normal);
    }

    [Fact]
    public void TheDeclaredSetsEchoAndDigestCarryExpectedCappedWords()
    {
        var without = new SIL.Motif.Model.Receipts.TrialGateWaiver("report/1", "sha256:abc", []);
        var with = without with { ExpectedCapped = ["word\twork-limit; parsed before"] };
        var plain = AutonomousTrialGate.EchoOf(without with { GoldDoubled = [] })!;
        var echo = AutonomousTrialGate.EchoOf(with)!;
        Assert.Equal(["word\twork-limit; parsed before"], echo.ExpectedCapped);
        Assert.NotEqual(plain.Digest, echo.Digest);
        Assert.Equal(AutonomousTrialGate.DeclaredSetsDigest("sha256:abc", [], [], ["word\twork-limit; parsed before"]), echo.Digest);
        Assert.Equal(AutonomousTrialGate.DeclaredSetsDigest("sha256:abc", [], []), plain.Digest);
    }

    [Fact]
    public void AGoldWordWithNoApprovalThatDoublesIsHeldAtTheTrialAsAtTheDelta()
    {
        const string word = "word";
        var first = AnalysedAs(word, Form, signed: true);
        var second = AnalysedAs(word, OtherForm, signed: true).Analyses[0];
        var seed = SeedTrial(_ => ([new("case-" + word, word, "analysed", first)],
            [new("case-" + word, word, "analysed", first with { Analyses = [first.Analyses[0], second] })]), [word], declaredGate: true);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            Assert.Equal([word], Assert.IsType<AvailableTrialResult>(read.Value).Report.HeldWords);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    // The gold word retires one signed Reading (Third, or the approved Form) and gains two.
    private (string Project, string Proposal, string Job, string Root) SeedRetireAndGain(bool signed, string[]? waiver,
        bool retireApprovedForm = false, bool approveForm = false, string[]? lost = null)
    {
        const string word = "word";
        var first = AnalysedAs(word, Form, signed);
        ParseAnalysis Other(string form) => AnalysedAs(word, form, signed).Analyses[0];
        var before = new[] { first.Analyses[0], Other(ThirdForm) };
        var after = retireApprovedForm ? new[] { Other(ThirdForm), Other(OtherForm), Other(FourthForm) }
            : new[] { first.Analyses[0], Other(OtherForm), Other(FourthForm) };
        return SeedTrial(_ => ([new("case-" + word, word, "analysed", first with { Analyses = before })],
            [new("case-" + word, word, "analysed", first with { Analyses = after })]),
            [word], approveForm ? [Approved(Form)] : null, declaredGate: true, expectedGoldDoubled: waiver,
            expectedLostReadings: lost);
    }

    [Fact]
    public void TheHeldGateReasonNamesEveryHeldWordUpToTheCapThenCountsTheRest()
    {
        var three = TrialGateEvaluation.HeldReason(["vyakula", "chakula", "kwakuwa"]);
        Assert.Contains("3 approved word(s)", three);
        Assert.Contains("held for review: chakula, kwakuwa, vyakula.", three);
        var many = Enumerable.Range(0, 25).Select(index => "w" + index.ToString("D2")).ToArray();
        var capped = TrialGateEvaluation.HeldReason(many);
        Assert.Contains("w19", capped);
        Assert.DoesNotContain("w20", capped);
        Assert.Contains("and 5 more", capped);
        Assert.Contains("--expect-gold-doubled", capped);
    }

    [Fact]
    public void AGoldWordThatRetiresAndGainsWithEveryReadingExactIsHeldNotUnmeasuredForIdentity()
    {
        var seed = SeedRetireAndGain(signed: true, waiver: null);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            var result = Assert.IsType<AvailableTrialResult>(read.Value);
            Assert.Equal(["word"], result.Report.HeldWords);
            Assert.DoesNotContain(result.Report.Limitations, item => item.Code == TrialGateEvaluation.HoldIdentityUnavailable);
            Assert.Equal(TrialGateState.Unmeasured, result.Gate!.State);
            Assert.Contains(result.Gate.Holds!, hold => hold.Kind == TrialHoldKind.HeldWords && hold.Waiver == "--expect-gold-doubled");
            Assert.Contains(result.Gate.Holds!, hold => hold.Kind == TrialHoldKind.LostGoldReadings && hold.Waiver == "--expect-lost-reading");
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void ADeclaredGoldDoubledWaiverClearsAnAllExactRetireAndGainWord()
    {
        var waiver = new[] { "word\tthe derivation retires a stem and adds readings on purpose" };
        var seed = SeedRetireAndGain(signed: true, waiver, lost: waiver);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            var result = Assert.IsType<AvailableTrialResult>(read.Value);
            Assert.Equal(TrialGateState.Green, result.Gate!.State);
            Assert.Empty(result.Report.HeldWords!);
            Assert.Equal(waiver, result.Report.HeldWaivedWords);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Theory]
    [InlineData(false, true, TrialGateState.Green)]
    [InlineData(true, false, TrialGateState.Loss)]
    [InlineData(true, true, TrialGateState.Green)]
    public void ARetiredReadingHoldsUntilDeclaredLostAndASecondReadingWaiverDoesNotDeclareIt(bool retireApprovedForm,
        bool declareLost, TrialGateState expected)
    {
        var waiver = new[] { "word\tdeclared on purpose" };
        var seed = SeedRetireAndGain(signed: true, waiver, retireApprovedForm, approveForm: true,
            lost: declareLost ? waiver : null);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            var result = Assert.IsType<AvailableTrialResult>(read.Value);
            Assert.Equal(expected, result.Gate!.State);
            if (expected == TrialGateState.Loss) Assert.Contains("word", result.Report.Losses!.Words);
            else Assert.Equal(waiver, result.Report.HeldWaivedWords);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void ARetireAndGainGoldWordWithAnUnsignedReadingStillReportsIdentityUnavailable()
    {
        var seed = SeedRetireAndGain(signed: false, waiver: null);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            var result = Assert.IsType<AvailableTrialResult>(read.Value);
            Assert.Empty(result.Report.HeldWords!);
            Assert.Contains(result.Report.Limitations, item => item.Code == TrialGateEvaluation.HoldIdentityUnavailable);
            Assert.Equal(TrialGateState.Unmeasured, result.Gate!.State);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void AnUnreadableQueuedGoldDoubledWaiverRefusesThePublishedReport()
    {
        const string word = "word";
        var seed = SeedTrial(_ => ([new("case-" + word, word, "analysed", Analysed(word))],
            [new("case-" + word, word, "analysed", Analysed(word))]), [word], expectedGoldDoubled: [word]);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.False(read.Succeeded);
            Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.TrialGoldDoubledWaiversUnreadable, read.Refusal?.Code);
            Assert.Equal(SIL.Motif.Contract.Responses.FailureReason.InvalidArgument, read.Refusal?.Reason);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void AGoldWordThatGainsItsFirstParseIsNotHeld()
    {
        const string word = "word";
        var first = AnalysedAs(word, Form, signed: true);
        var second = AnalysedAs(word, OtherForm, signed: true).Analyses[0];
        var seed = SeedTrial(_ => ([new("case-" + word, word, "no-analysis", NoAnalysis(word))],
            [new("case-" + word, word, "analysed", first with { Analyses = [first.Analyses[0], second] })]), [word], [Approved(Form)]);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            Assert.Empty(Assert.IsType<AvailableTrialResult>(read.Value).Report.HeldWords!);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void ExpectGoldDoubledNeedsWaitAndEveryLineNeedsAReason()
    {
        var dir = MachineScope.UniqueScratch("motif-gold-doubled-");
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "doubled.txt");
            File.WriteAllText(file, "word\n");
            foreach (var (args, expected) in new[]
                     {
                         (new[] { "trial", "--project", "absent.fwdata", "proposal", "--expect-gold-doubled", file }, "reason is required"),
                     })
            {
                using var output = new StringWriter();
                using var error = new StringWriter();
                var exitCode = SIL.Motif.Cli.Program.Run(args, output, error, new Dictionary<string, string?>(StringComparer.Ordinal),
                    static (_, _) => { });
                Assert.Equal(1, exitCode);
                Assert.Contains(expected, error.ToString() + output.ToString());
            }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData("duplicate-candidate", TrialGateState.Green)]
    [InlineData("duplicate-unsigned-candidate", TrialGateState.Green)]
    [InlineData("duplicate-mixed-candidate", TrialGateState.Green)]
    [InlineData("distinct-baseline", TrialGateState.Green)]
    [InlineData("distinct-mixed-baseline", TrialGateState.Green)]
    [InlineData("known-reading", TrialGateState.Green)]
    [InlineData("possible-new-reading", TrialGateState.Unmeasured)]
    public void AttestedGateUsesDistinctReadingsWithIncompleteIdentity(string scenario, TrialGateState expected)
    {
        const string word = "word";
        var known = AnalysedAs(word, Form, signed: true).Analyses[0];
        var other = AnalysedAs(word, OtherForm, signed: true).Analyses[0];
        var unsigned = known with { Signature = null };
        var unsignedOther = other with { Signature = null };
        (ParseAnalysis[] Before, ParseAnalysis[] After, ReviewAssertion Approval) evidence = scenario switch
        {
            "duplicate-candidate" => ([unsigned], [other, other], Approved(Msa)),
            "duplicate-unsigned-candidate" => ([unsigned], [unsignedOther, unsignedOther], Approved(Msa)),
            "duplicate-mixed-candidate" => ([unsigned], [other, unsignedOther], Approved(Msa)),
            "distinct-baseline" => ([known, other], [known, unsignedOther], Approved(Form)),
            "distinct-mixed-baseline" => ([known, unsignedOther], [known, unsignedOther], Approved(Form)),
            "known-reading" => ([known, unsigned], [known, other], Approved(OtherForm)),
            "possible-new-reading" => ([known, unsigned], [known, unsignedOther], Approved(Form)),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        TrialReviewObservation Observe(ParseAnalysis[] readings) =>
            new("case-" + word, word, "analysed", Analysed(word) with { Analyses = readings });
        var seed = SeedTrial(_ => ([Observe(evidence.Before)], [Observe(evidence.After)]), [word], [evidence.Approval]);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            var result = Assert.IsType<AvailableTrialResult>(read.Value);
            Assert.Equal(expected, result.Gate!.State);
            Assert.Empty(result.Report.HeldWords!);
            Assert.Contains(result.Report.Limitations, limitation => limitation.Code == "reading-identity-unavailable");
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Theory]
    [InlineData("timed-out", "time-limit")]
    [InlineData("capped", "work-limit")]
    [InlineData("memory-capped", "memory-limit")]
    [InlineData("skipped", null)]
    public void AttributedStopsWithoutMorphologySurviveALargeReport(string outcome, string? reason)
    {
        var seed = mixedStopped.RestoreLarge5100WithAfter(outcome);
        var words = seed.Words;
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            var result = Assert.IsType<AvailableTrialResult>(read.Value);
            Assert.Equal(DetailAvailability.Available, result.Report.DetailAvailability);
            var stopped = Assert.Single(result.Report.StoppedWords!);
            Assert.Equal(words[1], stopped.Word);
            Assert.Equal(outcome, stopped.Outcome);
            Assert.Equal(reason is null ? Array.Empty<string>() : new[] { reason }, stopped.Reasons);
            Assert.Equal(new[] { words[1] }, result.Gate!.StoppedWords);
            Assert.Equal(TrialGateState.Unmeasured, result.Gate.State);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void StoppedWordsWithoutBaselineAnalysesKeepTheirNamesAndSpecificCauses()
    {
        var invalid = NoAnalysis("canada") with { InvalidShape = true,
            Refusal = new ParserRefusal("invalid-shape", "Unrecognized segment 'c' at position 0.") };
        var seed = SeedTrial(_ => ([new("case-canada", "canada", "skipped", invalid)],
            [new("case-canada", "canada", "skipped", invalid)]), ["canada"]);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            var available = Assert.IsType<AvailableTrialResult>(read.Value);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(available, ReviewJson.Options));
            var stopped = json.RootElement.GetProperty("report").GetProperty("stoppedWords");
            Assert.Equal(2, stopped.GetArrayLength());
            Assert.All(stopped.EnumerateArray(), item =>
            {
                Assert.Equal("canada", item.GetProperty("word").GetString());
                Assert.Contains("invalid-evidence", item.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));
                Assert.Contains("Unrecognized segment 'c'", item.GetProperty("details")[0].GetString());
            });
            var page = TrialReviewReads.ReadStored(seed.Project, new ReviewReadRequest("", seed.Proposal,
                ReportId: available.Report.ReportId, Detail: DetailLevel.Full, Section: "incomplete"));
            Assert.True(page.Succeeded, page.Refusal?.Message);
            var row = Assert.IsType<SIL.Motif.Contract.Review.WordRow>(Assert.Single(Assert.IsType<AvailableTrialResult>(page.Value).Report.Page!.Items));
            using var rowJson = JsonDocument.Parse(JsonSerializer.Serialize(row, ReviewJson.Options));
            Assert.Contains("Unrecognized segment 'c'", rowJson.RootElement.GetProperty("after").GetProperty("stopDetails")[0].GetString());
            Assert.Contains("canada", SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(available));
            Assert.Contains("Unrecognized segment 'c'", SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(available));
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void LegacyLossCountsWithoutRetainedNamesAreExplicitlyUnmeasured()
    {
        var seed = SeedTrial(_ => ([new("case-word", "word", "analysed", Analysed("word"))],
            [new("case-word", "word", "no-analysis", NoAnalysis("word"))]), ["word"]);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            var report = Assert.IsType<AvailableTrialResult>(read.Value).Report with { Gate = null, Losses = null };
            var gate = TrialReviewReads.GateOf(new AvailableTrialResult(report), [], new(null, null));
            Assert.Equal(TrialGateState.Unmeasured, gate.State);
            Assert.Contains("rerun", gate.Reason!, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("unavailable", gate.Reason!, StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyBudgetDroppedReportsRequireAnExplicitRebuildOrRerun(bool retained)
    {
        var seed = mixedStopped.RestoreLegacy5100Published();
        var words = seed.Words;
        try
        {
            var first = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            var available = Assert.IsType<AvailableTrialResult>(first.Value);
            using var database = ProjectMotifDatabase.Open(seed.Project);
            var legacy = available.Report with { Gate = null, Losses = null, HeldWords = null };
            var json = JsonSerializer.Serialize(legacy, ReviewJson.Options);
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE ReviewReports SET SummaryJson=$json,SummaryDigest=$hash,ManifestDigest='legacy' WHERE ReportId=$id;";
                command.Parameters.AddWithValue("$json", json);
                command.Parameters.AddWithValue("$hash", Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json))));
                command.Parameters.AddWithValue("$id", available.Report.ReportId);
                command.ExecuteNonQuery();
            }
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(read.Succeeded, read.Refusal?.Message);
            var old = Assert.IsType<AvailableTrialResult>(read.Value);
            Assert.Equal(TrialGateState.Unmeasured, old.Gate!.State);
            Assert.Contains("rerun", old.Gate.Reason!, StringComparison.OrdinalIgnoreCase);
            if (!retained)
                foreach (var file in Directory.GetFiles(database.FullPath + ".review-inputs")) File.Delete(file);
            var key = ProjectWorkspaceKey.Compute(new SIL.Motif.Contract.Projects.ProjectLocator(seed.Project, "project"));
            var rebuilt = await new TrialReviewCommands(database).ProduceAsync(new ReviewProduceRequest(key, seed.Proposal, seed.Job, null));
            if (retained)
            {
                Assert.True(rebuilt.Succeeded, rebuilt.Refusal?.Message);
                var fresh = Assert.IsType<AvailableTrialResult>(rebuilt.Value);
                Assert.Equal(TrialGateState.Loss, fresh.Gate!.State);
                Assert.Equal(new[] { words[0] }, fresh.Gate.UnexpectedLosses);
            }
            else Assert.False(rebuilt.Succeeded);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public async Task ATrialThatCapturedNoReviewInputsIsANamedRefusal()
    {
        var seed = SeedTrial(_ => ([], []), ["word"]);
        try
        {
            using var database = ProjectMotifDatabase.Open(seed.Project);
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE JobPayloads SET InputJson=json_remove(InputJson,'$.reviewInputs') WHERE JobId=$job;";
                command.Parameters.AddWithValue("$job", seed.Job);
                Assert.Equal(1, command.ExecuteNonQuery());
            }
            var key = ProjectWorkspaceKey.Compute(new SIL.Motif.Contract.Projects.ProjectLocator(seed.Project, "project"));

            var outcome = await new TrialReviewCommands(database).ProduceAsync(
                new ReviewProduceRequest(key, seed.Proposal, seed.Job, null));

            Assert.False(outcome.Succeeded);
            Assert.Equal(RefusalCodes.DifferenceNoBefore, outcome.Refusal!.Code);
            Assert.Contains("did not capture review inputs", outcome.Refusal.Message, StringComparison.Ordinal);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void AFinishedTrialJobReturnsItsSummaryReportWithAGate()
    {
        var seed = SeedTrial(_ => ([], []), ["word"]);
        try
        {
            var read = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);

            Assert.True(read.Succeeded, read.Refusal?.Message);
            var available = Assert.IsType<AvailableTrialResult>(read.Value);
            Assert.NotEmpty(available.Report.ReportId);
            Assert.NotNull(available.Report.Summary.Incomplete);
            Assert.NotNull(available.Report.Summary.Flags);
            Assert.Equal(TrialGateState.Unmeasured, available.Gate!.State);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void AMeasuredWordThatLosesItsAnalysisIsALossEvenWithNoReviewSets()
    {
        var gate = Gate(["word"], [Analysed("word")], [NoAnalysis("word")]);

        Assert.Equal(TrialGateState.Loss, gate.State);
        Assert.Equal(1, gate.LostWords);
        Assert.Equal(["word"], gate.UnexpectedLosses);
    }

    [Fact]
    public void TypedWordsWithNoIdentityThatLoseTheirAnalysisExitNonZeroWithTheLossCode()
    {
        // The 0191 shape: words typed on the command line carry no entry identity and went from analysed to none.
        var words = new[] { "alpha", "beta", "gamma" };
        var gate = Gate(words, words.Select(Analysed).ToArray(), words.Select(NoAnalysis).ToArray());

        Assert.Equal(TrialGateState.Loss, gate.State);
        Assert.Equal(3, gate.LostWords);
        Assert.Equal(FailureEnvelope.TrialLossExitCode, SIL.Motif.Cli.Program.TrialGateExitCode(gate));
        Assert.NotEqual(0, SIL.Motif.Cli.Program.TrialGateExitCode(gate));
        Assert.NotEqual(SIL.Motif.Cli.Program.TrialGateExitCode(gate), SIL.Motif.Cli.Program.TrialGateExitCode(gate with { State = TrialGateState.Unmeasured }));
        Assert.Equal(0, SIL.Motif.Cli.Program.TrialGateExitCode(gate with { State = TrialGateState.Green }));
    }

    [Fact]
    public void TrialGateExitCodeSeparatesHeldForReviewFromNotMeasured()
    {
        TrialGate WithHold(TrialGateState state, params TrialHoldKind[] kinds) =>
            new(state, state == TrialGateState.Green ? null : "Holds: test.", 0, [], [], [])
            {
                Holds = [.. kinds.Select(kind => new TrialHold(kind, 1, [], "remedy", null))],
            };

        foreach (var kind in new[]
        {
            TrialHoldKind.LostGoldReadings,
            TrialHoldKind.HeldWords,
            TrialHoldKind.DoubledWords,
            TrialHoldKind.SplitListedWords,
            TrialHoldKind.OpenWords,
            TrialHoldKind.ParserWork,
        })
        {
            Assert.Equal(FailureEnvelope.TrialHeldExitCode,
                SIL.Motif.Cli.Program.TrialGateExitCode(WithHold(TrialGateState.Unmeasured, kind)));
        }

        Assert.Equal(FailureEnvelope.TrialHeldExitCode,
            SIL.Motif.Cli.Program.TrialGateExitCode(WithHold(TrialGateState.Unmeasured,
                TrialHoldKind.HeldWords, TrialHoldKind.OpenWords)));
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused),
            SIL.Motif.Cli.Program.TrialGateExitCode(WithHold(TrialGateState.Unmeasured,
                TrialHoldKind.HeldWords, TrialHoldKind.StoppedWords)));
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused),
            SIL.Motif.Cli.Program.TrialGateExitCode(WithHold(TrialGateState.Unmeasured, TrialHoldKind.UnidentifiedReading)));
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused),
            SIL.Motif.Cli.Program.TrialGateExitCode(WithHold(TrialGateState.Unmeasured, TrialHoldKind.UnjudgedOpenWords)));
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused),
            SIL.Motif.Cli.Program.TrialGateExitCode(WithHold(TrialGateState.Unmeasured, TrialHoldKind.GatePolicy)));
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused),
            SIL.Motif.Cli.Program.TrialGateExitCode(WithHold(TrialGateState.DroppedGrammar, TrialHoldKind.DroppedGrammar)));
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused),
            SIL.Motif.Cli.Program.TrialGateExitCode(new TrialGate(TrialGateState.Unmeasured, "Legacy.", 0, [], [], [])));
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused),
            SIL.Motif.Cli.Program.TrialGateExitCode(WithHold(TrialGateState.Unmeasured)));
    }

    private static ReviewAssertion Approved(string form) => new(form, form,
        new ApprovedMorphology([new ApprovedMorph(form, Msa, null, [])]), ReferenceAuthority.Human,
        "actor", "revision", true, false, true, []);

    private const string OtherForm = "22222222-2222-2222-2222-222222222222";
    private const string ThirdForm = "44444444-4444-4444-4444-444444444444";
    private const string FourthForm = "55555555-5555-5555-5555-555555555555";

    [Fact]
    public void ALostConfirmedReadingIsALossEvenWhenTheWordKeepsAnAnalysis()
    {
        var gate = Gate(["word"], [AnalysedAs("word", Form)], [AnalysedAs("word", OtherForm)],
            assertions: [Approved(Form)]);

        Assert.Equal(TrialGateState.Loss, gate.State);
        Assert.Equal(["word"], gate.UnexpectedLosses);
    }

    [Fact]
    public void AnExpectedLossExcusesALostConfirmedReading()
    {
        var gate = Gate(["word"], [AnalysedAs("word", Form)], [AnalysedAs("word", OtherForm)],
            expected: ["word"], assertions: [Approved(Form)]);

        Assert.Equal(TrialGateState.Green, gate.State);
        Assert.Equal(["word"], gate.ExpectedLosses);
    }

    [Fact]
    public void ManyBlockingStoppedWordsStillHoldTheGateButTheStoredGateNamesOnlyTheFirstFewWithTheExactTotal()
    {
        var words = Enumerable.Range(0, 60).Select(number => "w" + number.ToString("D3")).ToArray();
        var gate = Gate(words, [.. words.Select(Analysed)], [.. words.Select(TimedOut)]);

        Assert.Equal(TrialGateState.Unmeasured, gate.State);
        Assert.Equal(words.Take(ReportView.StoppedWordsShown), gate.StoppedWords);
        Assert.Equal(60, gate.StoppedWordsTotal);
    }

    [Fact]
    public void AWordStoppedAfterAnalysingInTheBaselineIsUnmeasuredAndNamed()
    {
        var gate = Gate(["slow", "fine"], [Analysed("slow"), Analysed("fine")], [TimedOut("slow"), Analysed("fine")]);

        Assert.Equal(TrialGateState.Unmeasured, gate.State);
        Assert.Equal(["slow"], gate.StoppedWords);
        Assert.Equal(SIL.Motif.Contract.Responses.FailureEnvelope.ExitCodeFor(FailureReason.Refused),
            SIL.Motif.Cli.Program.TrialGateExitCode(gate));
    }

    [Theory]
    [InlineData("timed-out")]
    [InlineData("skipped")]
    public void AnUnavailableBaselineObservationCannotAuthorizeADeclaredGate(string outcome)
    {
        var seed = SeedTrial(_ => ([new("case-word", "word", outcome, null)],
            [new("case-word", "word", "analysed", Analysed("word"))]), ["word"], declaredGate: true);
        try
        {
            var result = TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job);
            Assert.True(result.Succeeded, result.Refusal?.Message);
            var available = Assert.IsType<AvailableTrialResult>(result.Value);
            Assert.Equal(TrialGateState.Unmeasured, available.Gate!.State);
            Assert.Contains(available.Report.StoppedWords!, item => item.Word == "word" && item.Side == Side.Before);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void AWordStoppedAfterFinishingWithNoBaselineAnalysisIsUnmeasuredAndNamed()
    {
        var gate = Gate(["slow"], [NoAnalysis("slow")], [TimedOut("slow")]);

        Assert.Equal(TrialGateState.Unmeasured, gate.State);
        Assert.Equal(["slow"], gate.StoppedWords);
        Assert.Contains("or finished in the Baseline", gate.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AWordStoppedOnBothSidesDoesNotHoldTheGate()
    {
        var gate = Gate(["slow"], [TimedOut("slow")], [TimedOut("slow")]);

        Assert.Equal(TrialGateState.Green, gate.State);
        Assert.Empty(gate.StoppedWords);
    }

    [Fact]
    public void AnUnparsedWordRejectedByTheInventoryAfterDoesNotHoldTheGate()
    {
        var gate = Gate(["unseg"], [NoAnalysis("unseg")], [Rejected("unseg")]);

        Assert.Equal(TrialGateState.Green, gate.State);
        Assert.Empty(gate.StoppedWords);
    }

    [Fact]
    public void ADeclaredWordCappedAfterFinishingWithNoBaselineAnalysisIsExpectedCappedAndDoesNotHold()
    {
        var result = ReadCapped(_ => ([Case("no-analysis", NoAnalysis("word"))], [Case("capped", CappedEvidence)]), ["word"]);
        Assert.Equal(TrialGateState.Green, result.Gate!.State);
        Assert.Empty(result.Gate.StoppedWords);
        Assert.Equal(["word\twork-limit; no parse before"], result.Report.ExpectedCappedWords);
    }

    [Fact]
    public void AnExpectedLossMatchesAcrossNormalisationForms()
    {
        var word = "caf\u00e9";
        var gate = Gate([word], [Analysed(word)], [NoAnalysis(word)], expected: ["cafe\u0301"]);

        Assert.Equal(TrialGateState.Green, gate.State);
        Assert.Equal([word], gate.ExpectedLosses);
    }

    [Fact]
    public void TheExpectLossFileIgnoresBlankLinesAndAMissingFileIsRefused()
    {
        var dir = MachineScope.UniqueScratch("motif-expect-loss-");
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "expected.txt");
            File.WriteAllText(file, "one\n\n  \ntwo\n");
            var listed = SIL.Motif.Commands.Assess.WordListFile.Resolve(null, file);
            Assert.True(listed.Succeeded);
            Assert.Equal(["one", "two"], listed.Value);
            Assert.False(SIL.Motif.Commands.Assess.WordListFile.Resolve(null, Path.Combine(dir, "absent.txt")).Succeeded);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData("--expect-loss")]
    [InlineData("--expect-gold-doubled")]
    [InlineData("--expect-gain")]
    [InlineData("--expect-gold-lost")]
    [InlineData("--expect-retired")]
    [InlineData("--expect-added")]
    [InlineData("--max-doubled")]
    [InlineData("--max-doubled-frac")]
    [InlineData("--receipt")]
    public void ApplyRefusesTheRemovedDeclaredSetFlagsAsUnknown(string flag)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = SIL.Motif.Cli.Program.Run(
            ["apply", "--proposal", "proposal", "--project", "absent.fwdata", flag, "expected.txt", "--autonomous", "--message", "x"], output, error,
            new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });

        var text = error.ToString() + output.ToString();
        Assert.Equal(1, exitCode);
        Assert.Contains($"has no flag {flag}", text);
        Assert.Contains("Usage: motif apply [--proposal <id>] [<proposalId>]", text);
    }

    [Fact]
    public void AListedExpectedLossIsReportedAndDoesNotFailTheGate()
    {
        var gate = Gate(["word"], [Analysed("word")], [NoAnalysis("word")], expected: ["word"]);

        Assert.Equal(TrialGateState.Green, gate.State);
        Assert.Equal(["word"], gate.ExpectedLosses);
        Assert.Empty(gate.UnexpectedLosses);
    }

    [Fact]
    public void ALossThatIsNotListedStillFailsWhenAnotherIsExpected()
    {
        var gate = Gate(["kept", "gone", "other"], [Analysed("kept"), Analysed("gone"), Analysed("other")],
            [Analysed("kept"), NoAnalysis("gone"), NoAnalysis("other")], expected: ["gone"]);

        Assert.Equal(TrialGateState.Loss, gate.State);
        Assert.Equal(["gone"], gate.ExpectedLosses);
        Assert.Equal(["other"], gate.UnexpectedLosses);
    }

    [Fact]
    public void AWordThatKeepsItsAnalysisIsGreen()
    {
        var gate = Gate(["word"], [Analysed("word")], [Analysed("word")]);

        Assert.Equal(TrialGateState.Green, gate.State);
    }

    [Theory]
    [InlineData("--job", "job/one", "--report", "report/one")]
    [InlineData("--word", "word", "--detail", "summary")]
    [InlineData("--filter", "changed", "--detail", "summary")]
    [InlineData("--word", "word", "--case", "case/one")]
    public void InvalidSelectorCombinationsDoNoWork(string first, string firstValue, string second, string secondValue)
    {
        var root = MachineScope.UniqueScratch("motif-cli-review-sel-");
        Directory.CreateDirectory(root);
        try
        {
            var run = CliInProcess.Run(root, null, true,
                "proposal", "trial", "--project", "missing.fwdata", "proposal/one",
                first, firstValue, second, secondValue);
            Assert.NotEqual(0, run.ExitCode);
            Assert.DoesNotContain("Project file not found", run.Output + run.Error, StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task AJobAndAReportSelectorTogetherExitNonZero()
    {
        var start = CliProcess.NewStart();
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        foreach (var argument in new[] { "proposal", "trial", "--project", "missing.fwdata", "proposal/one",
                     "--job", "job/one", "--report", "report/one" }) start.ArgumentList.Add(argument);
        start.Environment["MOTIF_DEVELOPER_COMMANDS"] = "1";
        var run = await CliInProcess.RunAsync(start);
        Assert.NotEqual(0, run.ExitCode);
        Assert.DoesNotContain("Project file not found", run.Output + run.Error, StringComparison.Ordinal);
    }

    private static (string Project, string Proposal, string Job, string Root, string[] Stopped, string[] Lost) SeedMixedStoppedTrial(
        int stoppedCount = 30, int lostCount = 5, bool publishExport = true)
    {
        var reader = new SIL.Motif.Host.PanGloss.ReadingSignatureReader(null);
        var a = reader.Capture(new ParseAnalysis([new ParseMorph(Form, Msa, null, null)]))
            with { MorphemeAcceptance = [ReadingAcceptance.LexiconBacked] };
        ParseWordEvidence Parsed(string word, params ParseAnalysis[] readings) =>
            new("pangloss.parse-analysis", 0, word, 0, false, false, false, readings, []);
        var stoppedWords = Enumerable.Range(0, stoppedCount).Select(i => "stop-" + i.ToString("D3")).ToArray();
        var lostWords = Enumerable.Range(0, lostCount).Select(i => "lost-" + i.ToString("D3")).ToArray();
        var allWords = stoppedWords.Concat(lostWords).ToArray();
        var seed = SeedTrialFresh(_ => (
            stoppedWords.Select(w => new TrialReviewObservation("case-" + w, w, "analysed", Analysed(w)))
                .Concat(lostWords.Select(w => new TrialReviewObservation("case-" + w, w, "analysed", Parsed(w, a))))
                .ToArray(),
            stoppedWords.Select(w => new TrialReviewObservation("case-" + w, w, "timed-out", TimedOut(w)))
                .Concat(lostWords.Select(w => new TrialReviewObservation("case-" + w, w, "no-analysis", Parsed(w))))
                .ToArray()),
            allWords, expectedLosses: lostWords, publishExport: publishExport);
        return (seed.Project, seed.Proposal, seed.Job, seed.Root, stoppedWords, lostWords);
    }

    [Theory]
    [InlineData("report,stopped")]
    [InlineData("stopped,report")]
    public void OutSelectReportStoppedWritesReportAndAllStoppedRowsWithoutWitnessesRetirementOrLossRows(string select)
    {
        var seed = mixedStopped.Seed;
        var file = Path.Combine(seed.Root, $"report-stopped-{Guid.NewGuid():N}.jsonl");
        try
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = SIL.Motif.Cli.Program.Run(
                ["proposal", "trial", "--project", seed.Project, seed.Proposal, "--out", file, "--select", select, "--json"],
                output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
            Assert.True(exit == 0, error + output.ToString());

            using var receipt = JsonDocument.Parse(output.ToString());
            Assert.Equal(select, receipt.RootElement.GetProperty("written").GetString());
            Assert.Equal(31, receipt.RootElement.GetProperty("rows").GetInt32());
            Assert.Equal(30, receipt.RootElement.GetProperty("stoppedRows").GetInt32());
            Assert.False(receipt.RootElement.TryGetProperty("witnessRows", out _));
            Assert.False(receipt.RootElement.TryGetProperty("retirementRows", out _));
            Assert.False(receipt.RootElement.TryGetProperty("signatureRows", out _));
            Assert.False(receipt.RootElement.TryGetProperty("lossLists", out _));

            var parsed = File.ReadAllLines(file).Select(line => JsonDocument.Parse(line).RootElement).ToArray();
            Assert.Equal(31, parsed.Length);
            Assert.Equal("report", parsed[0].GetProperty("kind").GetString());
            var reportNode = parsed[0].GetProperty("row").GetProperty("report");
            Assert.Equal(ReportView.StoppedWordsShown, reportNode.GetProperty("stoppedWords").GetArrayLength());
            Assert.Equal(30, reportNode.GetProperty("stoppedWordsTotal").GetInt32());

            var stoppedRows = parsed.Skip(1).ToArray();
            Assert.All(stoppedRows, line => Assert.Equal("stopped", line.GetProperty("kind").GetString()));
            Assert.Equal(seed.Stopped, stoppedRows.Select(line => line.GetProperty("row").GetProperty("word").GetString()));
            Assert.DoesNotContain(parsed, line => line.GetProperty("kind").GetString() is "witness" or "retirement" or "loss");
        }
        finally { if (File.Exists(file)) File.Delete(file); }
    }

    [Fact]
    public void OutSelectReportStoppedSucceedsWithoutRetainedWitnessExport()
    {
        var seed = SeedMixedStoppedTrial(stoppedCount: 3, lostCount: 0, publishExport: false);
        try
        {
            Assert.True(TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job).Succeeded);
            var file = Path.Combine(seed.Root, "no-export-stopped.jsonl");
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = SIL.Motif.Cli.Program.Run(
                ["proposal", "trial", "--project", seed.Project, seed.Proposal, "--out", file, "--select", "report,stopped", "--json"],
                output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
            Assert.True(exit == 0, error + output.ToString());
            var parsed = File.ReadAllLines(file).Select(line => JsonDocument.Parse(line).RootElement).ToArray();
            Assert.Equal(4, parsed.Length);
            Assert.Equal("report", parsed[0].GetProperty("kind").GetString());
            Assert.Equal(3, parsed.Count(line => line.GetProperty("kind").GetString() == "stopped"));
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void OutSelectReportStoppedDoesNotReadWitnessPages()
    {
        var seed = SeedMixedStoppedTrial(stoppedCount: 3, lostCount: 0, publishExport: true);
        try
        {
            Assert.True(TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job).Succeeded);
            var file = Path.Combine(seed.Root, "no-witness-read.jsonl");
            var outcome = TrialReportRowsExport.Write(
                seed.Project,
                new ReviewReadRequest("project", seed.Proposal, seed.Job),
                file,
                TestActors.Person,
                interceptPage: null,
                interceptWitnessPage: _ => throw new InvalidOperationException("Witness pages must not be read for report,stopped."),
                selection: new TrialRowsSelection(Report: true, Rows: false, Stopped: true));
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            Assert.Equal(3, outcome.Value!.StoppedRows);
            Assert.Equal(0, outcome.Value.WitnessRows);
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Fact]
    public void OutSelectStoppedWritesOnlyStoppedRows()
    {
        var seed = mixedStopped.Seed;
        var file = Path.Combine(seed.Root, $"stopped-only-{Guid.NewGuid():N}.jsonl");
        try
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = SIL.Motif.Cli.Program.Run(
                ["proposal", "trial", "--project", seed.Project, seed.Proposal, "--out", file, "--select", "stopped", "--json"],
                output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
            Assert.True(exit == 0, error + output.ToString());

            using var receipt = JsonDocument.Parse(output.ToString());
            Assert.Equal("stopped", receipt.RootElement.GetProperty("written").GetString());
            Assert.Equal(30, receipt.RootElement.GetProperty("rows").GetInt32());
            Assert.Equal(30, receipt.RootElement.GetProperty("stoppedRows").GetInt32());
            Assert.False(receipt.RootElement.TryGetProperty("witnessRows", out _));
            Assert.False(receipt.RootElement.TryGetProperty("retirementRows", out _));
            Assert.False(receipt.RootElement.TryGetProperty("lossLists", out _));

            var parsed = File.ReadAllLines(file).Select(line => JsonDocument.Parse(line).RootElement).ToArray();
            Assert.Equal(30, parsed.Length);
            Assert.All(parsed, line => Assert.Equal("stopped", line.GetProperty("kind").GetString()));
            Assert.Equal(seed.Stopped, parsed.Select(line => line.GetProperty("row").GetProperty("word").GetString()));
        }
        finally { if (File.Exists(file)) File.Delete(file); }
    }

    [Theory]
    [InlineData("rows,stopped", false)]
    [InlineData("report,rows,stopped", true)]
    public void OutSelectRowsAndStoppedNeverDuplicatesStoppedRows(string select, bool expectReport)
    {
        var seed = mixedStopped.Seed;
        var file = Path.Combine(seed.Root, $"dedup-{Guid.NewGuid():N}.jsonl");
        try
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = SIL.Motif.Cli.Program.Run(
                ["proposal", "trial", "--project", seed.Project, seed.Proposal, "--out", file, "--select", select, "--json"],
                output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
            Assert.True(exit == 0, error + output.ToString());

            using var receipt = JsonDocument.Parse(output.ToString());
            Assert.Equal(select, receipt.RootElement.GetProperty("written").GetString());
            Assert.Equal(30, receipt.RootElement.GetProperty("stoppedRows").GetInt32());
            Assert.Equal(35, receipt.RootElement.GetProperty("witnessRows").GetInt32());
            Assert.Equal(5, receipt.RootElement.GetProperty("retirementRows").GetInt32());

            var parsed = File.ReadAllLines(file).Select(line => JsonDocument.Parse(line).RootElement).ToArray();
            Assert.Equal(expectReport ? 1 : 0, parsed.Count(line => line.GetProperty("kind").GetString() == "report"));
            Assert.Equal(30, parsed.Count(line => line.GetProperty("kind").GetString() == "stopped"));
            Assert.Equal(5, parsed.Count(line => line.GetProperty("kind").GetString() == "retirement"));
            Assert.Equal(35, parsed.Count(line => line.GetProperty("kind").GetString() == "witness"));
            Assert.Equal(seed.Stopped, parsed.Where(line => line.GetProperty("kind").GetString() == "stopped")
                .Select(line => line.GetProperty("row").GetProperty("word").GetString()));
        }
        finally { if (File.Exists(file)) File.Delete(file); }
    }

    [Theory]
    [InlineData("bogus")]
    [InlineData("report,bogus")]
    [InlineData("report,")]
    [InlineData(",stopped")]
    [InlineData("report,,stopped")]
    [InlineData("report, stopped")]
    [InlineData("REPORT")]
    [InlineData("open,gained")]
    [InlineData("doubled,report")]
    [InlineData("lost-readings,rows")]
    public void InvalidOutSelectTokenRefusesWithUpdatedAllowedHint(string invalidSelect)
    {
        var refusal = ProposalTrialReads.Validate(
            new SIL.Motif.Contract.Requests.ProposalTrialRequest("absent.fwdata", "proposal/one", Out: "out.jsonl", Select: invalidSelect),
            TestActors.Person);
        Assert.NotNull(refusal);
        Assert.Equal(RefusalCodes.TrialCheckInvalid, refusal.Code);
        Assert.Contains("report", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("rows", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("stopped", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("gained", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("lost", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("doubled", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("lost-readings", refusal.Message, StringComparison.Ordinal);
        Assert.Equal("report,rows,stopped,gained,lost,open,doubled,lost-readings", refusal.Facts!["allowed"]);

        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = SIL.Motif.Cli.Program.Run(
            ["proposal", "trial", "--project", "absent.fwdata", "proposal/one", "--out", "out.jsonl", "--select", invalidSelect, "--json"],
            output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
        Assert.NotEqual(0, exit);
        var text = output.ToString() + error;
        Assert.Contains("InvalidArgument", text, StringComparison.Ordinal);
        Assert.Contains("report", text, StringComparison.Ordinal);
        Assert.Contains("rows", text, StringComparison.Ordinal);
        Assert.Contains("stopped", text, StringComparison.Ordinal);
    }

    [Fact]
    public void OutSelectGainedAndLostWriteOnlyCompactNewlyParsedAndUnparsedWordforms()
    {
        var formCanonical = CanonicalId.FromGuid(Guid.Parse(Form)).Value;
        var msaCanonical = CanonicalId.FromGuid(Guid.Parse(Msa)).Value;
        var entryId = CanonicalId.FromGuid(Guid.Parse("44444444-4444-4444-4444-444444444444")).Value;
        var senseId = CanonicalId.FromGuid(Guid.Parse("55555555-5555-5555-5555-555555555555")).Value;
        var morph = new ReadingMorpheme(entryId, senseId, [], ReadingSenseStatus.Resolved, msaCanonical, formCanonical, null, true, null, []);
        var r1 = new ParseAnalysis([new ParseMorph(Form, Msa, null, null)])
        {
            MorphemeAcceptance = [ReadingAcceptance.LexiconBacked],
            Signature = new ReadingSignature([morph]),
        };
        var r2 = new ParseAnalysis([new ParseMorph(Form, Msa, null, null), new ParseMorph(Form, Msa, null, null)])
        {
            MorphemeAcceptance = [ReadingAcceptance.LexiconBacked, ReadingAcceptance.LexiconBacked],
            Signature = new ReadingSignature([morph, morph]),
        };
        ParseWordEvidence Parsed(string word, params ParseAnalysis[] readings) =>
            new("pangloss.parse-analysis", 0, word, 0, false, false, false, readings, []);

        var words = new[] { "gained-a", "gained-b", "lost-a", "doubled-a", "same-a" };
        var seed = SeedTrialFresh(_ => (
            [
                new TrialReviewObservation("case-gained-a", "gained-a", "no-analysis", Parsed("gained-a")),
                new TrialReviewObservation("case-gained-b", "gained-b", "no-analysis", Parsed("gained-b")),
                new TrialReviewObservation("case-lost-a", "lost-a", "analysed", Parsed("lost-a", r1)),
                new TrialReviewObservation("case-doubled-a", "doubled-a", "analysed", Parsed("doubled-a", r1)),
                new TrialReviewObservation("case-same-a", "same-a", "analysed", Parsed("same-a", r1)),
            ],
            [
                new TrialReviewObservation("case-gained-a", "gained-a", "analysed", Parsed("gained-a", r1)),
                new TrialReviewObservation("case-gained-b", "gained-b", "analysed", Parsed("gained-b", r1)),
                new TrialReviewObservation("case-lost-a", "lost-a", "no-analysis", Parsed("lost-a")),
                new TrialReviewObservation("case-doubled-a", "doubled-a", "analysed", Parsed("doubled-a", r1, r2)),
                new TrialReviewObservation("case-same-a", "same-a", "analysed", Parsed("same-a", r1)),
            ]),
            words, expectedLosses: ["lost-a"], publishExport: true);
        try
        {
            Assert.True(TrialReviewReads.ReadJob(seed.Project, MotifProductVersion.CurrentText, seed.Proposal, seed.Job).Succeeded);
            var gainedFile = Path.Combine(seed.Root, "gained.jsonl");
            var lostFile = Path.Combine(seed.Root, "lost.jsonl");
            var bothFile = Path.Combine(seed.Root, "report-gained-lost.jsonl");

            using (var output = new StringWriter())
            using (var error = new StringWriter())
            {
                var exit = SIL.Motif.Cli.Program.Run(
                    ["proposal", "trial", "--project", seed.Project, seed.Proposal, "--out", gainedFile, "--select", "gained", "--json"],
                    output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
                Assert.True(exit == 0, error + output.ToString());
                using var receipt = JsonDocument.Parse(output.ToString());
                Assert.Equal("gained", receipt.RootElement.GetProperty("written").GetString());
                Assert.Equal(2, receipt.RootElement.GetProperty("rows").GetInt32());
                Assert.Equal(2, receipt.RootElement.GetProperty("gainedRows").GetInt32());
                Assert.False(receipt.RootElement.TryGetProperty("lostRows", out _));
                Assert.False(receipt.RootElement.TryGetProperty("witnessRows", out _));
                Assert.False(receipt.RootElement.TryGetProperty("lossLists", out _));
                var rows = File.ReadAllLines(gainedFile).Select(line => JsonDocument.Parse(line).RootElement).ToArray();
                Assert.Equal(["gained-a", "gained-b"], rows.Select(row => row.GetProperty("row").GetProperty("word").GetString()));
                Assert.All(rows, row =>
                {
                    Assert.Equal("gained", row.GetProperty("kind").GetString());
                    Assert.Equal(0, row.GetProperty("row").GetProperty("beforeCount").GetInt64());
                    Assert.True(row.GetProperty("row").GetProperty("afterCount").GetInt64() > 0);
                });
            }

            using (var output = new StringWriter())
            using (var error = new StringWriter())
            {
                var exit = SIL.Motif.Cli.Program.Run(
                    ["proposal", "trial", "--project", seed.Project, seed.Proposal, "--out", lostFile, "--select", "lost", "--json"],
                    output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
                Assert.True(exit == 0, error + output.ToString());
                using var receipt = JsonDocument.Parse(output.ToString());
                Assert.Equal("lost", receipt.RootElement.GetProperty("written").GetString());
                Assert.Equal(1, receipt.RootElement.GetProperty("rows").GetInt32());
                Assert.Equal(1, receipt.RootElement.GetProperty("lostRows").GetInt32());
                Assert.False(receipt.RootElement.TryGetProperty("gainedRows", out _));
                var rows = File.ReadAllLines(lostFile).Select(line => JsonDocument.Parse(line).RootElement).ToArray();
                Assert.Single(rows);
                Assert.Equal("lost", rows[0].GetProperty("kind").GetString());
                Assert.Equal("lost-a", rows[0].GetProperty("row").GetProperty("word").GetString());
                Assert.True(rows[0].GetProperty("row").GetProperty("beforeCount").GetInt64() > 0);
                Assert.Equal(0, rows[0].GetProperty("row").GetProperty("afterCount").GetInt64());
            }

            using (var output = new StringWriter())
            using (var error = new StringWriter())
            {
                var exit = SIL.Motif.Cli.Program.Run(
                    ["proposal", "trial", "--project", seed.Project, seed.Proposal, "--out", bothFile, "--select", "report,gained,lost", "--json"],
                    output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
                Assert.True(exit == 0, error + output.ToString());
                using var receipt = JsonDocument.Parse(output.ToString());
                Assert.Equal("report,gained,lost", receipt.RootElement.GetProperty("written").GetString());
                Assert.Equal(4, receipt.RootElement.GetProperty("rows").GetInt32());
                Assert.Equal(2, receipt.RootElement.GetProperty("gainedRows").GetInt32());
                Assert.Equal(1, receipt.RootElement.GetProperty("lostRows").GetInt32());
                var rows = File.ReadAllLines(bothFile).Select(line => JsonDocument.Parse(line).RootElement).ToArray();
                Assert.Equal(1, rows.Count(row => row.GetProperty("kind").GetString() == "report"));
                Assert.Equal(2, rows.Count(row => row.GetProperty("kind").GetString() == "gained"));
                Assert.Equal(1, rows.Count(row => row.GetProperty("kind").GetString() == "lost"));
            }
        }
        finally { Directory.Delete(seed.Root, recursive: true); }
    }

    [Theory]
    [InlineData("report", 1, 0, 0, 0, 0)]
    [InlineData("rows", 0, 30, 5, 5, 35)]
    [InlineData("report,rows", 1, 30, 5, 5, 35)]
    public void ExistingOutSelectModesRemainUnchanged(string select, int reportCount, int stoppedCount, int retirementCount, int lossCount, int witnessCount)
    {
        var seed = mixedStopped.Seed;
        var file = Path.Combine(seed.Root, $"existing-{Guid.NewGuid():N}.jsonl");
        try
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = SIL.Motif.Cli.Program.Run(
                ["proposal", "trial", "--project", seed.Project, seed.Proposal, "--out", file, "--select", select, "--json"],
                output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
            Assert.True(exit == 0, error + output.ToString());

            var parsed = File.ReadAllLines(file).Select(line => JsonDocument.Parse(line).RootElement).ToArray();
            Assert.Equal(reportCount, parsed.Count(line => line.GetProperty("kind").GetString() == "report"));
            Assert.Equal(stoppedCount, parsed.Count(line => line.GetProperty("kind").GetString() == "stopped"));
            Assert.Equal(retirementCount, parsed.Count(line => line.GetProperty("kind").GetString() == "retirement"));
            Assert.Equal(lossCount, parsed.Count(line => line.GetProperty("kind").GetString() == "loss"));
            Assert.Equal(witnessCount, parsed.Count(line => line.GetProperty("kind").GetString() == "witness"));
        }
        finally { if (File.Exists(file)) File.Delete(file); }
    }
}
