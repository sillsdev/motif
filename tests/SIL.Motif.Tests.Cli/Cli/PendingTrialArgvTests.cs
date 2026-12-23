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

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class PendingTrialArgvTests(PristineProjectFixture pristine)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWaitedTrialWithAKilledParserReportsFailedAndKeepsJsonOnStdout(bool beforeOnly)
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("signal-word", scratch.DefaultVernWs)).Guid);
        SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(scratch, path, "signal-word");
        new FwDataProjectLoader().SavePrivate(scratch);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "signal-worker");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var initial = PendingChanges.Load(new PendingChangesRequest(path, MotifProductVersion.CurrentText));
        var pending = PendingChanges.Put(new PutPendingChangeRequest(path, MotifProductVersion.CurrentText,
            initial.Value!.Revision, new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "signal-word", OriginPage: "Texts")), TestActors.Person);
        Assert.True(pending.Succeeded, pending.Refusal?.Message);
        var parser = FakeParser.Copy(Path.Combine(root, "parser"));
        var killed = new { mode = "killed" };
        if (beforeOnly)
            FakeParser.BehaveInPhasesBesideExecutable(parser, "batch", killed, new { mode = "success" });
        else
            FakeParser.BehaveBesideExecutable(parser, killed);
        var words = Path.Combine(root, "signal-words.txt");
        File.WriteAllText(words, "signal-word\n");

        var result = beforeOnly
            ? await RunInProcessWithParserAsync(root, parser, "trial", "--project", path, pending.Value!.DraftId!,
                "--wait", "--json")
            // Subprocess smoke test: verifies real CLI exit code, stdout JSON, and detached worker handling.
            : await RunWithParserAsync(root, parser, "trial", "--project", path, pending.Value!.DraftId!,
                "--wait", "--json");

        Assert.True(result.ExitCode == 2, result.Error + result.Output);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Equal("failed", json.RootElement.GetProperty("status").GetString());
        Assert.Equal("parser-killed", json.RootElement.GetProperty("failureCategory").GetString());
        Assert.Equal("assess.parser-killed", json.RootElement.GetProperty("failureCode").GetString());
        Assert.True(string.IsNullOrWhiteSpace(result.Error), result.Error);
        Assert.Contains(json.RootElement.GetProperty("notices").EnumerateArray(), notice =>
            notice.GetProperty("kind").GetString() == "error" && !notice.GetProperty("text").GetString()!.StartsWith("error:"));
    }

    [Theory]
    [InlineData("describe", false)]
    [InlineData("version", false)]
    [InlineData("describe", true)]
    [InlineData("version", true)]
    public async Task AWaitedTrialFailsWhenOnlyAnInitialParserProbeIsTerminated(string probe, bool memory)
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("probe-word", scratch.DefaultVernWs)).Guid);
        SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(scratch, path, "probe-word");
        new FwDataProjectLoader().SavePrivate(scratch);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "probe-worker");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var initial = PendingChanges.Load(new PendingChangesRequest(path, MotifProductVersion.CurrentText));
        var pending = PendingChanges.Put(new PutPendingChangeRequest(path, MotifProductVersion.CurrentText,
            initial.Value!.Revision, new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "probe-word", OriginPage: "Texts")), TestActors.Person);
        Assert.True(pending.Succeeded, pending.Refusal?.Message);
        var parser = FakeParser.Copy(Path.Combine(root, "parser"));
        var failure = memory
            ? (object)new { mode = "fail", exitCode = 1, standardError = "Out of memory.\n" }
            : new { mode = "killed" };
        FakeParser.BehaveInPhasesBesideExecutable(parser, probe, probe == "version"
            ? [new { mode = "success" }, failure, new { mode = "success" }]
            : [failure, new { mode = "success" }]);
        var words = Path.Combine(root, "probe-words.txt");
        File.WriteAllText(words, "probe-word\n");

        var result = await RunInProcessWithParserAsync(root, parser, "trial", "--project", path, pending.Value!.DraftId!,
            "--wait", "--json");

        Assert.True(result.ExitCode == 2, result.Error + result.Output);
        using var json = JsonDocument.Parse(result.Output);
        Assert.True(json.RootElement.TryGetProperty("status", out var status), result.Error + result.Output);
        Assert.Equal("failed", status.GetString());
        Assert.Equal(memory ? "out-of-memory" : "parser-killed",
            json.RootElement.GetProperty("failureCategory").GetString());
        Assert.Equal(memory ? "assess.out-of-memory" : "assess.parser-killed",
            json.RootElement.GetProperty("failureCode").GetString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AWaitedTrialFailsWhenOnlyItsGrammarCheckIsTerminated(bool baseline, bool memory)
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("grammar-word", scratch.DefaultVernWs)).Guid);
        SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(scratch, path, "grammar-word");
        new FwDataProjectLoader().SavePrivate(scratch);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "grammar-worker");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var initial = PendingChanges.Load(new PendingChangesRequest(path, MotifProductVersion.CurrentText));
        var pending = PendingChanges.Put(new PutPendingChangeRequest(path, MotifProductVersion.CurrentText,
            initial.Value!.Revision, new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "grammar-word", OriginPage: "Texts")), TestActors.Person);
        Assert.True(pending.Succeeded, pending.Refusal?.Message);
        var parser = FakeParser.Copy(Path.Combine(root, "parser"));
        var failure = memory
            ? (object)new { mode = "fail", exitCode = 1, standardError = "memory allocation of 4096 bytes failed" }
            : new { mode = "killed" };
        FakeParser.BehaveInPhasesBesideExecutable(parser, "grammar-health",
            baseline ? new { mode = "success" } : failure, failure);
        var words = Path.Combine(root, "grammar-words.txt");
        File.WriteAllText(words, "grammar-word\n");

        var result = await RunInProcessWithParserAsync(root, parser, "trial", "--project", path, pending.Value!.DraftId!,
            "--wait", "--json");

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
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("retention-word", scratch.DefaultVernWs)).Guid);
        SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(scratch, path, "retention-word");
        new FwDataProjectLoader().SavePrivate(scratch);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "retention-worker");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var wordsPath = Path.Combine(Path.GetDirectoryName(path)!, "retention-words.txt");
        var oldWordsPath = Path.Combine(Path.GetDirectoryName(path)!, "old-retention-words.txt");
        File.WriteAllText(oldWordsPath, "obsolete-evidence\n");
        File.WriteAllText(wordsPath, "retention-word\n");
        var old = await RunInProcessWithParserAsync(root, FakeParser.ExecutablePath, "assess", path, "--words", oldWordsPath, "--json");
        Assert.True(old.ExitCode == 0, old.Error);
        var oldIds = ProjectionJson.Deserialize<AssessCommandResponse>(old.Output)!.AssessmentIds;
        Assert.NotEmpty(oldIds);
        var reusable = await RunInProcessWithParserAsync(root, FakeParser.ExecutablePath, "assess", path, "--words", wordsPath, "--json");
        Assert.True(reusable.ExitCode == 0, reusable.Error);
        var reusableIds = ProjectionJson.Deserialize<AssessCommandResponse>(reusable.Output)!.AssessmentIds;
        var initial = PendingChanges.Load(new PendingChangesRequest(path, MotifProductVersion.CurrentText));
        var pending = PendingChanges.Put(new PutPendingChangeRequest(path, MotifProductVersion.CurrentText,
            initial.Value!.Revision, new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "retention-word", OriginPage: "Texts")), TestActors.Person);
        Assert.True(pending.Succeeded, pending.Refusal?.Message);
        var project = new ProjectLocator(Path.GetFullPath(path), Path.GetFileNameWithoutExtension(path));
        using var database = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, MotifProductVersion.Current)
            .OpenOwned(project);
        // Seed newer standalone Assessments after reusableIds; clean-by-definition already released oldIds inline.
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
                    new AssessmentRecordMaterial.Words([new SIL.Motif.Host.Parser.AssessedWord("seeded" + i, "complete", [])]),
                    saved.AddMilliseconds(i + 1).ToString("O")));

        var result = await RunInProcessWithParserAsync(root, FakeParser.ExecutablePath, "trial", "--project", path, pending.Value!.DraftId!,
            "--wait", "--wait-timeout-ms", ((int)(JobProgress.Cap + TimeSpan.FromMinutes(1)).TotalMilliseconds)
                .ToString(System.Globalization.CultureInfo.InvariantCulture), "--json");

        Assert.True(result.ExitCode == 0, PendingTrialFailure(path, result));
        // A waited Trial prints its review summary, which does not name the job.
        var job = new JobRepository(database).Get(JobProgress.LatestJobId(path, JobCommands.TrialKind)!)!;
        var before = TrialJobInput.Parse(job.InputJson).BaselineAssessmentIds!;
        Assert.NotEmpty(before);
        var assessments = new AssessmentRepository(database);
        Assert.All(before, id => Assert.Equal(id, assessments.Get(id).AssessmentId));
        Assert.All(oldIds, id => Assert.Throws<KeyNotFoundException>(() => assessments.Get(id)));
    }

    [Fact]
    public async Task PendingTrialWaitsForTheCurrentDraftWithoutIdentityFlags()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("pending-trial-word", scratch.DefaultVernWs)).Guid);
        SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(scratch, path, "pending-trial-word");
        new FwDataProjectLoader().SavePrivate(scratch);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "pending-trial-worker");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var initial = PendingChanges.Load(new PendingChangesRequest(path, MotifProductVersion.CurrentText));
        var pending = PendingChanges.Put(new PutPendingChangeRequest(path, MotifProductVersion.CurrentText,
            initial.Value!.Revision, new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "pending-trial-word", OriginPage: "Texts")), TestActors.Person);
        Assert.True(pending.Succeeded, pending.Refusal?.Message);

        // The CLI's own wait outlasts the progress bound, so a slow Trial fails only if it stops progressing.
        var result = await RunAsync(root, "trial", "--pending", "--project", path, "--words", "pending-trial-word",
            "--wait", "--wait-timeout-ms", ((int)(JobProgress.Cap + TimeSpan.FromMinutes(1)).TotalMilliseconds)
                .ToString(System.Globalization.CultureInfo.InvariantCulture), "--json");

        if (result.ExitCode != 0)
            Assert.Fail(PendingTrialFailure(path, result));
        Assert.Equal(0, result.ExitCode);
        using var response = JsonDocument.Parse(result.Output);
        Assert.True(response.RootElement.GetProperty("evidenceComplete").GetBoolean());
        Assert.StartsWith("job/", response.RootElement.GetProperty("jobId").GetString());
    }

    [Fact]
    public void PendingTrialRequiresItsWaitFlag()
    {
        var root = MachineScope.UniqueScratch("motif-pending-wait-");
        Directory.CreateDirectory(root);
        try
        {
            var result = CliInProcess.Run(root, null, true,
                "trial", "--pending", "--project", "missing.fwdata", "--words", "word", "--json");

            Assert.Equal(1, result.ExitCode);
            Assert.Equal(FailureReason.InvalidArgument, Envelope(result.Error).Reason);
            Assert.Contains("Usage: motif trial --pending", Envelope(result.Error).Message, StringComparison.Ordinal);
            Assert.DoesNotContain("always waits", Envelope(result.Error).Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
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
