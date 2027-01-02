using System.Diagnostics;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Cli;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Installation;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed partial class PendingTrialArgvTests(
    PristineProjectFixture pristine,
    PendingTrialArgvTests.SharedPendingTrialFixture shared)
    : IClassFixture<PendingTrialArgvTests.SharedPendingTrialFixture>
{
    public sealed class SharedPendingTrialFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-pending-trial-shared-");
        private readonly string _workDir;
        private readonly string _workerRoot;
        private readonly string _capturedSnapshotDir;
        private readonly string _pendingSnapshotDir;
        private string? _projectPath;
        private Guid _wordformId;
        private string? _pendingDraftId;
        private int _parserCopies;

        public SharedPendingTrialFixture()
        {
            _workDir = Path.Combine(_root, "work");
            _workerRoot = Path.Combine(_workDir, "worker");
            _capturedSnapshotDir = Path.Combine(_root, "captured-snapshot");
            _pendingSnapshotDir = Path.Combine(_root, "pending-snapshot");
        }

        internal (string ProjectPath, string WorkerRoot, Guid WordformId) RestoreCaptured(
            PristineProjectFixture pristine)
        {
            EnsureSnapshots(pristine);
            RestoreDirectory(_capturedSnapshotDir, _workDir, _workerRoot);
            return (_projectPath!, _workerRoot, _wordformId);
        }

        internal (string ProjectPath, string WorkerRoot, string DraftId) RestorePending(
            PristineProjectFixture pristine)
        {
            EnsureSnapshots(pristine);
            RestoreDirectory(_pendingSnapshotDir, _workDir, _workerRoot);
            return (_projectPath!, _workerRoot, _pendingDraftId!);
        }

        // Each test needs a unique parser path so ParserExecutableIdentity never reuses a cached probe.
        internal string PrepareParser() =>
            FakeParser.Copy(Path.Combine(_root, "parser-" + Interlocked.Increment(ref _parserCopies)));

        private void EnsureSnapshots(PristineProjectFixture pristine)
        {
            if (_projectPath is not null && _pendingDraftId is not null)
                return;

            try
            {
                var path = SeedProjectWithWord(pristine, _workDir, "trial-word", out var wordformId);
                var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _workerRoot);
                Assert.True(captured.Succeeded, captured.Refusal?.Message);
                SnapshotDirectoryAtomic(_workDir, path, _capturedSnapshotDir);

                var initial = PendingChanges.Load(new PendingChangesRequest(path, MotifProductVersion.CurrentText));
                var pending = PendingChanges.Put(new PutPendingChangeRequest(path, MotifProductVersion.CurrentText,
                    initial.Value!.Revision, new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                        CanonicalId.FromGuid(wordformId).Value, "trial-word", OriginPage: "Texts")), TestActors.Person);
                Assert.True(pending.Succeeded, pending.Refusal?.Message);
                SnapshotDirectoryAtomic(_workDir, path, _pendingSnapshotDir);

                _projectPath = path;
                _wordformId = wordformId;
                _pendingDraftId = pending.Value!.DraftId!;
            }
            catch
            {
                TryDeleteDirectory(_pendingSnapshotDir);
                TryDeleteDirectory(_capturedSnapshotDir);
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                _projectPath = null;
                _wordformId = Guid.Empty;
                _pendingDraftId = null;
                throw;
            }
        }

        private static string SeedProjectWithWord(
            PristineProjectFixture pristine, string workDir, string word, out Guid wordformId)
        {
            WaitAndQuiesceWorkDir(workDir, Path.Combine(workDir, "worker"));
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);

            var copiedPath = pristine.CopyProjectFile();
            var copiedDir = Path.GetDirectoryName(copiedPath)!;
            try
            {
                CopyDirectory(copiedDir, workDir);
            }
            finally
            {
                TryDeleteDirectory(copiedDir);
            }

            var path = Path.Combine(workDir, Path.GetFileName(copiedPath));
            Guid createdWordform = Guid.Empty;
            using (var cacheLease = ProjectApplyLease.TryAcquire(path)!)
            using (var cache = new FwDataProjectLoader().LoadCacheForWrite(path, cacheLease))
            {
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                    createdWordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                        .Create(TsStringUtils.MakeString(word, cache.DefaultVernWs)).Guid);
                SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, path, word);
                new FwDataProjectLoader().Save(cache);
            }
            wordformId = createdWordform;
            return path;
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
            QuiesceAllDatabases(sourceDir);
            StoreFiles.Quiesce(storePath);
            if (File.Exists(storePath))
                MotifDatabase.CheckpointHeldExclusively(storePath);
            var stagingDir = targetDir + ".staging";
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                if (Directory.Exists(targetDir))
                    Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static void RestoreDirectory(string snapshotDir, string workDir, string workerRoot)
        {
            var fwDataName = Path.GetFileName(Directory.GetFiles(snapshotDir, "*.fwdata").Single());
            var workFwDataPath = Path.Combine(workDir, fwDataName);
            var workStorePath = StorePathFor(workFwDataPath);
            WaitAndQuiesceWorkDir(workDir, workerRoot);
            StoreFiles.Quiesce(workStorePath);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            StoreFiles.DeleteOrphanSidecars(workStorePath);
            CopyDirectory(snapshotDir, workDir);
        }

        private static void WaitAndQuiesceWorkDir(string workDir, string workerRoot)
        {
            IsolatedRunner.WaitUntilEveryLaunchExited(workerRoot);
            QuiesceAllDatabases(workDir);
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

        private static void QuiesceAllDatabases(string root)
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
            WaitAndQuiesceWorkDir(_workDir, _workerRoot);
            QuiesceAllDatabases(_root);
            TryDeleteDirectory(_root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWaitedTrialWithAKilledParserReportsFailedAndKeepsJsonOnStdout(bool inProcess)
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();
        var killed = new { mode = "killed" };
        FakeParser.BehaveInPhasesBesideExecutable(parser, "batch", new { mode = "success" }, killed);
        var words = Path.Combine(root, "signal-words.txt");
        File.WriteAllText(words, "trial-word\n");

        var result = inProcess
            ? await RunInProcessWithParserAsync(root, parser, "trial", "--project", path, draftId,
                "--json")
            // Subprocess smoke test: verifies real CLI exit code, stdout JSON, and detached worker handling.
            : await RunWithParserAsync(root, parser, "trial", "--project", path, draftId,
                "--json");

        Assert.True(result.ExitCode == 2, result.Error + result.Output);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Equal("failed", json.RootElement.GetProperty("status").GetString());
        Assert.Equal("parser-killed", json.RootElement.GetProperty("failureCategory").GetString());
        Assert.Equal("assess.parser-killed", json.RootElement.GetProperty("failureCode").GetString());
        // The Before side was measured, so its progress line is there; the failure itself stays in the JSON.
        Assert.DoesNotContain("error:", result.Error, StringComparison.Ordinal);
        Assert.Contains(json.RootElement.GetProperty("notices").EnumerateArray(), notice =>
            notice.GetProperty("kind").GetString() == "error" && !notice.GetProperty("text").GetString()!.StartsWith("error:"));
    }

    [Fact]
    public async Task ATrialWhoseParserIsKilledBeforeAnyWordOfTheBaselineSideDoesNotStart()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();
        FakeParser.BehaveBesideExecutable(parser, new { mode = "killed" });
        var words = Path.Combine(root, "signal-words.txt");
        File.WriteAllText(words, "trial-word\n");

        var result = await RunInProcessWithParserAsync(root, parser, "trial", "--project", path, draftId, "--json");

        AssertNotStarted(result, "assess.parser-killed", path);
    }

    private static void AssertNotStarted(CliProcessResult result, string code, string path)
    {
        var refused = ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
        Assert.Equal(code, refused.Code);
        Assert.StartsWith("Trial not started: no usable Baseline.", refused.Message);
        Assert.Equal(FailureEnvelope.ExitCodeFor(refused.Reason), result.ExitCode);
        Assert.Null(JobProgress.LatestJobId(path, JobCommands.TrialKind));
    }

    [Theory]
    [InlineData("describe", false)]
    [InlineData("version", false)]
    [InlineData("describe", true)]
    [InlineData("version", true)]
    public async Task ATrialWhoseInitialParserProbeIsTerminatedDoesNotStart(string probe, bool memory)
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();
        var failure = memory
            ? (object)new { mode = "fail", exitCode = 1, standardError = "Out of memory.\n" }
            : new { mode = "killed" };
        FakeParser.BehaveInPhasesBesideExecutable(parser, probe, probe == "version"
            ? [new { mode = "success" }, failure, new { mode = "success" }]
            : [failure, new { mode = "success" }]);
        var words = Path.Combine(root, "probe-words.txt");
        File.WriteAllText(words, "trial-word\n");

        var result = await RunInProcessWithParserAsync(root, parser, "trial", "--project", path, draftId,
            "--json");

        AssertNotStarted(result, memory ? "assess.out-of-memory" : "assess.parser-killed", path);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AWaitedTrialFailsWhenOnlyItsGrammarCheckIsTerminated(bool baseline, bool memory)
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();
        var failure = memory
            ? (object)new { mode = "fail", exitCode = 1, standardError = "memory allocation of 4096 bytes failed" }
            : new { mode = "killed" };
        FakeParser.BehaveInPhasesBesideExecutable(parser, "grammar-health",
            baseline ? new { mode = "success" } : failure, failure);
        var words = Path.Combine(root, "grammar-words.txt");
        File.WriteAllText(words, "trial-word\n");

        var result = await RunInProcessWithParserAsync(root, parser, "trial", "--project", path, draftId,
            "--json");

        Assert.True(result.ExitCode == 2, result.Error + result.Output);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Equal("failed", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(memory ? "out-of-memory" : "parser-killed",
            json.RootElement.GetProperty("failureCategory").GetString());
        Assert.Equal(memory ? "assess.out-of-memory" : "assess.parser-killed",
            json.RootElement.GetProperty("failureCode").GetString());
        var jobId = json.RootElement.GetProperty("jobId").GetString()!;
        var stored = ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText,
            (database, _) => SIL.Motif.Contract.Commands.CommandOutcome<SIL.Motif.Contract.Jobs.JobRecord>
                .Success(new JobRepository(database).Get(jobId)));
        Assert.True(stored.Value!.DryRunPublished);
        Assert.NotNull(stored.Value.DryRunJson);
    }

    [Fact]
    public async Task TrialOverTheCountCapKeepsItsBeforeAndPrunesOldUnrootedEvidence()
    {
        var (path, root, wordformId) = shared.RestoreCaptured(pristine);
        var wordsPath = Path.Combine(Path.GetDirectoryName(path)!, "retention-words.txt");
        var oldWordsPath = Path.Combine(Path.GetDirectoryName(path)!, "old-retention-words.txt");
        File.WriteAllText(oldWordsPath, "obsolete-evidence\n");
        File.WriteAllText(wordsPath, "trial-word\n");
        var old = await RunInProcessWithParserAsync(root, FakeParser.ExecutablePath, "assess", path, "--words", oldWordsPath, "--json");
        Assert.True(old.ExitCode == 0, old.Error);
        var oldIds = ProjectionJson.Deserialize<AssessCommandResponse>(old.Output)!.AssessmentIds;
        Assert.NotEmpty(oldIds);
        // Advance the Baseline so oldIds is prior-revision evidence while reusableIds stays current-revision.
        using (var cacheLease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("later-baseline-word", cache.DefaultVernWs)));
            new FwDataProjectLoader().Save(cache);
        }
        var recaptured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        Assert.True(recaptured.Succeeded, recaptured.Refusal?.Message);
        var reusable = await RunInProcessWithParserAsync(root, FakeParser.ExecutablePath, "assess", path, "--words", wordsPath, "--json");
        Assert.True(reusable.ExitCode == 0, reusable.Error);
        var reusableIds = ProjectionJson.Deserialize<AssessCommandResponse>(reusable.Output)!.AssessmentIds;
        var initial = PendingChanges.Load(new PendingChangesRequest(path, MotifProductVersion.CurrentText));
        var pending = PendingChanges.Put(new PutPendingChangeRequest(path, MotifProductVersion.CurrentText,
            initial.Value!.Revision, new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "trial-word", OriginPage: "Texts")), TestActors.Person);
        Assert.True(pending.Succeeded, pending.Refusal?.Message);
        var project = new ProjectLocator(Path.GetFullPath(path), Path.GetFileNameWithoutExtension(path));
        using var database = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, MotifProductVersion.Current)
            .OpenOwned(project);
        // Seed newer standalone non-pasted-words Assessments after reusableIds to exceed the count cap.
        var kinds = new SortedSet<string>(StringComparer.Ordinal);
        var saved = DateTimeOffset.MinValue;
        using (var connection = database.OpenConnection())
            foreach (var id in reusableIds)
            {
                using var read = connection.CreateCommand();
                read.CommandText = "SELECT Kind, SavedUtc FROM Assessments WHERE AssessmentId = $id;";
                read.Parameters.AddWithValue("$id", id);
                using var reader = read.ExecuteReader();
                Assert.True(reader.Read());
                kinds.Add(reader.GetString(0));
                var when = DateTimeOffset.Parse(reader.GetString(1), System.Globalization.CultureInfo.InvariantCulture);
                if (when > saved) saved = when;
            }
        var seeding = new AssessmentRepository(database);
        foreach (var kind in kinds)
            for (var i = 0; i < 21; i++)
                seeding.Record(new NewAssessmentRecord($"seeded-{kind}-{i:D2}", null, null, "pangloss", kind, "{}", "scope",
                    new AssessmentSubject.Words(SIL.Motif.Host.Corpus.Selection.Create("fixture", ["word"]), "none", "1"),
                    "{}", "outcome", "semantic", "grammar", "model", "pipeline", 0,
                    new AssessmentRecordMaterial.Words([new SIL.Motif.Host.Parser.AssessedWord("seeded" + i, "analysed", [])]),
                    saved.AddMilliseconds(i + 1).ToString("O")));

        var result = await RunInProcessWithParserAsync(root, FakeParser.ExecutablePath, "trial", "--project", path, pending.Value!.DraftId!,
            "--wait-timeout-ms", ((int)(JobProgress.Cap + TimeSpan.FromMinutes(1)).TotalMilliseconds)
                .ToString(System.Globalization.CultureInfo.InvariantCulture), "--json");

        Assert.True(result.ExitCode == 0, PendingTrialFailure(path, result));
        // A waited Trial prints its review summary, which does not name the job.
        var job = new JobRepository(database).Get(JobProgress.LatestJobId(path, JobCommands.TrialKind)!)!;
        var before = TrialJobInput.Parse(job.InputJson).BaselineAssessmentIds!;
        Assert.NotEmpty(before);
        var assessments = new AssessmentRepository(database);
        Assert.All(before, id => Assert.Equal(id, assessments.Get(id).AssessmentId));
        Assert.All(reusableIds, id => Assert.Equal(id, assessments.Get(id).AssessmentId));
        Assert.All(oldIds, id => Assert.Throws<KeyNotFoundException>(() => assessments.Get(id)));
        Assert.All(kinds, kind => Assert.Throws<KeyNotFoundException>(() => assessments.Get($"seeded-{kind}-00")));
    }

    private static async Task<CliProcessResult> RunInProcessWithParserAsync(string root, string parser, params string[] arguments)
    {
        var options = new JobRunnerLaunchOptions(root, parser)
        {
            OwnerNamespace = Guid.NewGuid().ToString("N"),
        };
        await using var launcher = new InProcessRunnerLauncher(options);
        var start = CliProcess.CreateStartInfo(root, parser, developerCommands: true);
        start.Environment[MotifSettings.MachineScope] = Guid.NewGuid().ToString("N");
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in start.Environment) environment[entry.Key] = entry.Value;
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await Task.Run(() => global::SIL.Motif.Cli.Program.Run(
            arguments, output, error, environment, (project, warn) => launcher.Start(project, warn)));
        await launcher.WhenIdleAsync();
        return new CliProcessResult(exitCode, output.ToString(), error.ToString());
    }

    private static Task<CliProcessResult> RunAsync(string? root, params string[] arguments) =>
        RunWithParserAsync(root, FakeParser.ExecutablePath, arguments);

    private static async Task<CliProcessResult> RunWithParserAsync(string? root, string parser, params string[] arguments)
    {
        var start = CliProcess.NewStart();
        start.UseShellExecute = false;
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["MOTIF_DEVELOPER_COMMANDS"] = "1";
        if (root is not null)
        {
            start.Environment[MotifSettings.MachineScope] = Guid.NewGuid().ToString("N");
            start.Environment[MotifSettings.WorkerRoot] = root;
            start.Environment["MOTIF_PANGLOSS_EXE"] = parser;
            start.Environment[RunnerOptions.NamespaceVariable] = Guid.NewGuid().ToString("N");
            start.Environment[RunnerOptions.IdleVariable] = "1";
        }
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var stop = new CancellationTokenSource();
        var run = TestChildren.RunAsync(start, Wait.Scaled(TimeSpan.FromMinutes(30)), stop.Token);
        var project = ProjectArgument(arguments);
        if (root is not null && project is not null)
        {
            var stalled = await WatchTrialAsync(project, run);
            if (stalled is not null)
            {
                stop.Cancel();
                try { await run; }
                catch (OperationCanceledException) { }
                Assert.Fail("'motif " + string.Join(' ', arguments) + "': " + stalled);
            }
        }
        return await run;
    }

    // Why the Trial the CLI queued stopped progressing before the CLI finished, or null once it finishes.
    private static async Task<string?> WatchTrialAsync(string project, Task finished)
    {
        var progress = new JobProgress();
        var enqueueDeadline = DateTime.UtcNow + JobProgress.ClaimBound;
        string? failure = null;
        await Wait.UntilAsync(() =>
        {
            if (finished.IsCompleted) return true;
            var jobId = JobProgress.LatestJobId(project, JobCommands.TrialKind);
            if (jobId is null && DateTime.UtcNow > enqueueDeadline)
            {
                failure = "no Trial was queued within " + JobProgress.ClaimBound;
                return true;
            }
            if (jobId is not null && JobProgress.Read(project, jobId) is var job &&
                progress.Stalled(job) is { } stalled)
            {
                failure = stalled + " (" + JobProgress.Describe(job) + ")";
                return true;
            }
            return false;
        }, "the queued Trial to finish or report progress", TimeSpan.FromMinutes(30));
        if (failure is not null) return failure;
        await finished;
        return null;
    }

    private static string? ProjectArgument(string[] arguments)
    {
        var index = Array.IndexOf(arguments, "--project");
        return index >= 0 && index + 1 < arguments.Length && File.Exists(arguments[index + 1])
            ? arguments[index + 1]
            : null;
    }

    private static FailureEnvelope Envelope(string text) =>
        ProjectionJson.Deserialize<FailureEnvelope>(text)!;

    private static string PendingTrialFailure(string path, CliProcessResult result)
    {
        var stderr = string.IsNullOrWhiteSpace(result.Error) ? "(empty)" : result.Error.Trim();
        try
        {
            var project = new ProjectLocator(Path.GetFullPath(path), Path.GetFileNameWithoutExtension(path));
            using var database = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, MotifProductVersion.Current)
                .OpenOwned(project);
            var job = new JobRepository(database)
                .ListByProjectAndKind(ProjectWorkspaceKey.Compute(project), JobCommands.TrialKind)
                .OrderByDescending(record => record.CreatedUtc, StringComparer.Ordinal)
                .FirstOrDefault();
            if (job is null)
                return $"Pending Trial CLI exited {result.ExitCode}; no Trial job was found; CLI stderr: {stderr}";

            var runnerClaimed = job.OwnerId is not null || job.ClaimToken is not null;
            return $"Pending Trial CLI exited {result.ExitCode}; job {job.JobId} state {job.Status}, " +
                $"attempt {job.Attempt}, runner claimed {runnerClaimed}, owner {job.OwnerId ?? "<none>"}, " +
                $"claim token present {job.ClaimToken is not null}, claim/last heartbeat UTC " +
                $"{job.HeartbeatUtc ?? "<none>"}; CLI stderr: {stderr}";
        }
        catch (Exception exception)
        {
            return $"Pending Trial CLI exited {result.ExitCode}; job state, attempt, and runner claim " +
                $"were unavailable ({exception.GetType().Name}: {exception.Message}); CLI stderr: {stderr}";
        }
    }

}
