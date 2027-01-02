using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class JobProgressProjectionTests(PristineProjectFixture pristine)
{
    [Fact]
    public void ShowReturnsTrialWaitingStageWithoutInventingWordProgress()
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        var expected = new JobStageProgress("waiting-for-parser-slot", 1, 1, "grammar-check");
        WriteProgress(fwDataPath, jobId, JsonSerializer.Serialize(expected, MotifJson.CreateOptions()));

        var shown = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal(expected, shown.Value!.StageProgress);
        Assert.Null(shown.Value.TrialProgress);
    }

    [Fact]
    public void ShowWithInvocationsPagesTheJobsPanGlossRunsAndRefusesABadCursor()
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        var directory = MachineScope.UniqueScratch("motif-show-invocations-");
        try
        {
            using var relocated = SIL.Motif.Host.PanGloss.PanGlossInvocationStore.RelocateForTest(directory);
            using (SIL.Motif.Host.PanGloss.PanGlossInvocationStore.BeginScope(jobId))
                for (var index = 0; index < 3; index++)
                    SIL.Motif.Host.PanGloss.PanGlossInvocationStore.Append(new PanGlossInvocation(0, "run-" + index, "screen",
                        ["pangloss", "screen"], "/w", [new PanGlossInvocationInput("/w/words.tsv", 9, "ab")], "1.2.3",
                        "2026-12-10T00:00:00.0000000Z", 1.5, 0, "completed", null, null, "/w/kept"));

            var plain = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText));
            Assert.Null(plain.Value!.PanGlossInvocations);

            var first = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText, true, 2));
            var page = first.Value!.PanGlossInvocations!;
            Assert.Equal(3, page.Total);
            Assert.Equal(["run-2", "run-1"], page.Items.Select(item => item.Label));
            var second = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText, true, 2, page.NextCursor));
            Assert.Equal(["run-0"], second.Value!.PanGlossInvocations!.Items.Select(item => item.Label));
            Assert.Null(second.Value.PanGlossInvocations.NextCursor);
            Assert.Equal("/w/kept", second.Value.PanGlossInvocations.Items[0].KeptScratch);

            var unscoped = JobCommands.Show(new ShowJobRequest(fwDataPath, "unscoped", MotifProductVersion.CurrentText, true));
            Assert.True(unscoped.Succeeded, unscoped.Refusal?.Message);
            Assert.Empty(unscoped.Value!.PanGlossInvocations!.Items);

            var bad = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText, true, null, "nonsense!"));
            Assert.Equal("paging.invalid", bad.Refusal!.Code);
        }
        finally { try { Directory.Delete(directory, true); } catch (IOException) { } }
    }

    [Fact]
    public void ShowPreservesTrialWordProgressForAWordPayload()
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        var expected = new TrialWordProgress(1, 2, "dog");
        WriteProgress(fwDataPath, jobId, JsonSerializer.Serialize(expected, MotifJson.CreateOptions()));

        var shown = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal(JsonSerializer.Serialize(expected, MotifJson.CreateOptions()),
            JsonSerializer.Serialize(shown.Value!.TrialProgress, MotifJson.CreateOptions()));
        Assert.Null(shown.Value.StageProgress);
    }

    [Fact]
    public void ShowPreservesOptionalTrialWordProgressFields()
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        var expected = new TrialWordProgress(1, 2, "dog")
        {
            StoppedWords = [new StoppedParseWord("cat", "CAP", 54000)],
            SlowestWord = new ParseWordTiming("cat", 54000),
            PerWordLimitMs = 700,
        };
        var progressJson = JsonSerializer.Serialize(expected, MotifJson.CreateOptions());
        WriteProgress(fwDataPath, jobId, progressJson);

        var shown = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal(progressJson,
            JsonSerializer.Serialize(shown.Value!.TrialProgress, MotifJson.CreateOptions()));
    }

    [Theory]
    [InlineData("{\"Completed\":0,\"Total\":1,\"SlowestWord\":{\"Word\":\"cat\",\"ElapsedMs\":1},\"StoppedWords\":[{\"Word\":\"cat\",\"Reason\":\"CAP\",\"ElapsedMs\":1}]}", null, null)]
    [InlineData("{\"Completed\":0,\"Total\":1,\"SlowestWord\":{\"Word\":\"cat\",\"ElapsedMs\":1,\"ParserWork\":null},\"StoppedWords\":[{\"Word\":\"cat\",\"Reason\":\"CAP\",\"ElapsedMs\":1,\"ParserWork\":null}]}", null, null)]
    [InlineData("{\"Completed\":0,\"Total\":1,\"SlowestWord\":{\"Word\":\"cat\",\"ElapsedMs\":1,\"ParserWork\":42},\"StoppedWords\":[{\"Word\":\"cat\",\"Reason\":\"CAP\",\"ElapsedMs\":1,\"ParserWork\":7}]}", 42L, 7L)]
    public void ShowAcceptsAbsentNullAndPresentParserWork(string progressJson, long? slowest, long? stopped)
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        WriteProgress(fwDataPath, jobId, progressJson);

        var shown = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var progress = shown.Value!.TrialProgress!;
        Assert.Equal(slowest, progress.SlowestWord!.ParserWork);
        Assert.Equal(stopped, Assert.Single(progress.StoppedWords!).ParserWork);
    }

    [Theory]
    [InlineData("{\"Completed\":\"one\",\"Total\":1,\"CurrentWord\":null}")]
    [InlineData("{\"Stage\":\"import\",\"Step\":1,\"Steps\":1,\"Completed\":0,\"Total\":1,\"CurrentWord\":null}")]
    [InlineData("{\"Stage\":\"import\",\"Stage\":\"facts\",\"Step\":1,\"Steps\":2}")]
    [InlineData("{\"Stage\":\"import\",\"Steps\":1}")]
    [InlineData("{\"Stage\":\"import\",\"Step\":\"one\",\"Steps\":1}")]
    [InlineData("{\"Completed\":0,\"Total\":1,\"StoppedWords\":[{\"Word\":\"cat\",\"Word\":\"dog\",\"Reason\":\"CAP\",\"ElapsedMs\":1}]}")]
    [InlineData("{\"Completed\":0,\"Total\":1,\"SlowestWord\":\"cat\"}")]
    [InlineData("{\"Completed\":0,\"Total\":1,\"PerWordLimitMs\":\"fast\"}")]
    [InlineData("{\"Completed\":0,\"Total\":1,\"SlowestWord\":{\"Word\":\"cat\",\"ElapsedMs\":\"fast\"}}")]
    [InlineData("{\"Completed\":0,\"Total\":1,\"SlowestWord\":{\"Word\":\"cat\",\"ElapsedMs\":1,\"ParserWork\":-1}}")]
    [InlineData("{\"Completed\":0,\"Total\":1,\"SlowestWord\":{\"Word\":\"cat\",\"ElapsedMs\":1,\"ParserWork\":1.5}}")]
    [InlineData("{\"Completed\":0,\"Total\":1,\"SlowestWord\":{\"Word\":\"cat\",\"ElapsedMs\":1,\"ParserWork\":\"many\"}}")]
    [InlineData("{\"Completed\":0,\"Total\":1,\"StoppedWords\":[{\"Word\":\"cat\",\"Reason\":\"CAP\",\"ElapsedMs\":1,\"ParserWork\":-5}]}")]
    [InlineData("{\"Completed\":0,\"Total\":1,\"StoppedWords\":[{\"Word\":\"cat\",\"Reason\":\"CAP\",\"ElapsedMs\":1,\"ParserWork\":2.5}]}")]
    public void ShowRefusesMalformedMixedAndDuplicateProgressShapes(string progressJson)
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        WriteProgress(fwDataPath, jobId, progressJson);

        var shown = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText));

        Assert.False(shown.Succeeded);
        Assert.Equal("store.inconsistent", shown.Refusal?.Code);
    }

    [Fact]
    public void ShowSuppressesAWaitingStageOnATerminalRow()
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        WriteProgress(fwDataPath, jobId,
            JsonSerializer.Serialize(new JobStageProgress("waiting-for-parser-slot", 1, 2, "facts"),
                MotifJson.CreateOptions()));
        TransitionToFailure(fwDataPath, jobId);

        var shown = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal(JobStatus.Failed, shown.Value!.Status);
        Assert.Null(shown.Value.StageProgress);
        Assert.Null(shown.Value.TrialProgress);
    }

    [Fact]
    public void ShowPreservesFinalWordProgressOnATerminalRow()
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        var finalProgress = new TrialWordProgress(1, 1, null)
        {
            StoppedWords = [new StoppedParseWord("cat", "CAP", 54000)],
        };
        WriteProgress(fwDataPath, jobId,
            JsonSerializer.Serialize(finalProgress, MotifJson.CreateOptions()));
        TransitionToFailure(fwDataPath, jobId);

        var shown = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal(JobStatus.Failed, shown.Value!.Status);
        Assert.Equal(JsonSerializer.Serialize(finalProgress, MotifJson.CreateOptions()),
            JsonSerializer.Serialize(shown.Value.TrialProgress, MotifJson.CreateOptions()));
        Assert.Null(shown.Value.StageProgress);
    }

    [Fact]
    public async Task WaitTimeoutReportsTheLastObservedStageAndDetail()
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        WriteProgress(fwDataPath, jobId,
            JsonSerializer.Serialize(new JobStageProgress("waiting-for-parser-slot", 1, 2, "facts: baseline"),
                MotifJson.CreateOptions()));

        var waited = await JobWait.WaitAsync(fwDataPath, jobId, null, CancellationToken.None,
            TimeSpan.Zero, MotifProductVersion.CurrentText);

        Assert.False(waited.Succeeded);
        Assert.Equal("job.wait-timeout", waited.Refusal?.Code);
        Assert.Equal("waiting-for-parser-slot", waited.Refusal!.Facts!["stage"]);
        Assert.Equal("facts: baseline", waited.Refusal.Facts["stageDetail"]);
        Assert.Contains("waiting-for-parser-slot", waited.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("facts: baseline", waited.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("stays queued", waited.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("jobs wait " + jobId, waited.Refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalWaitReportsIncompleteCleanupWhenTheExecutionLeaseStaysHeld(bool callerCancels)
    {
        var id = CreateRunningTrial(out var project, leaveQueued: true);
        using var database = OpenStore(project);
        using var lease = JobClaims.ExecutionLock(database.FullPath, id);
        Assert.True(lease.TryAcquire());
        using var cancellation = new CancellationTokenSource();
        if (callerCancels) cancellation.Cancel();

        var wait = JobWait.WaitAsync(project, id, null, cancellation.Token,
            callerCancels ? TimeSpan.FromMinutes(1) : TimeSpan.Zero, waitForTerminal: true);
        var result = await Wait.Bound(wait, "terminal wait to return refusal", TimeSpan.FromSeconds(15));

        Assert.Equal(callerCancels ? "job.wait-cancelled" : "job.wait-timeout", result.Refusal?.Code);
        Assert.Equal("cancelled", result.Refusal!.Facts["status"]);
        Assert.Equal("true", result.Refusal.Facts["terminal"]);
        Assert.Equal("incomplete", result.Refusal.Facts["cleanup"]);
    }

    [Fact]
    public async Task TerminalWaitReportsUnconfirmedContainmentEvenAfterTheExecutionLeaseReleases()
    {
        var id = CreateRunningTrial(out var project, leaveQueued: true);
        using var database = OpenStore(project);
        using (var connection = database.OpenConnection())
        using (var update = connection.CreateCommand())
        {
            update.CommandText = "UPDATE Jobs SET Status='cancelled', FailureCategory='cancellation', " +
                "ArchivedUtc=UpdatedUtc, ProgressJson=$progress WHERE JobId=$id";
            update.Parameters.AddWithValue("$progress", """{"StatusProgress":null,"TerminalCleanupUnconfirmed":true}""");
            update.Parameters.AddWithValue("$id", id);
            Assert.Equal(1, update.ExecuteNonQuery());
        }

        var outcome = await JobWait.WaitAsync(project, id, null, CancellationToken.None,
            TimeSpan.Zero, waitForTerminal: true);
        Assert.Equal(RefusalCodes.JobWaitCleanupUnconfirmed, outcome.Refusal?.Code);
        Assert.Equal("true", outcome.Refusal?.Facts?["terminal"]);
        Assert.Equal("incomplete", outcome.Refusal?.Facts?["cleanup"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalWaitReportsWhenBusyStorePreventsCancellingTheJob(bool callerCancels)
    {
        var id = CreateRunningTrial(out var project, leaveQueued: true);
        using var database = OpenStore(project);
        using var writer = database.OpenConnection();
        using var transaction = writer.BeginTransaction(deferred: false);
        using var cancellation = new CancellationTokenSource();
        if (callerCancels) cancellation.Cancel();

        var wait = JobWait.WaitAsync(project, id, null, cancellation.Token,
            callerCancels ? TimeSpan.FromMinutes(1) : TimeSpan.Zero, waitForTerminal: true);
        var result = await Wait.Bound(wait, "terminal wait to return refusal", TimeSpan.FromSeconds(15));

        Assert.Equal(callerCancels ? "job.wait-cancelled" : "job.wait-timeout", result.Refusal?.Code);
        Assert.Equal("incomplete", result.Refusal!.Facts["cleanup"]);
        Assert.Equal("false", result.Refusal.Facts["jobCancelled"]);
    }

    [Fact]
    public async Task TerminalWaitNeverReportsAFinishedJobAsTimedOut()
    {
        var id = CreateRunningTrial(out var project);
        TransitionTo(project, id, JobStatus.Completed);

        var waited = await JobWait.WaitAsync(project, id, null, CancellationToken.None,
            TimeSpan.Zero, waitForTerminal: true);

        Assert.True(waited.Succeeded, waited.Refusal?.Message);
        Assert.Equal(JobStatus.Completed, waited.Value!.Status);
    }

    [Fact]
    public async Task TerminalWaitLeavesAJobThatStandsAsidePastItsLimitToSucceed()
    {
        var id = CreateRunningTrial(out var project);
        WriteProgress(project, id, GaveWayProgress());
        var limit = TimeSpan.FromSeconds(3);
        var progress = new FinishAfter(limit + TimeSpan.FromSeconds(1),
            () => TransitionTo(project, id, JobStatus.Completed));

        var waited = await Wait.Bound(JobWait.WaitAsync(project, id, progress, CancellationToken.None, limit,
            waitForTerminal: true), "the terminal wait to end", TimeSpan.FromSeconds(30));

        Assert.True(waited.Succeeded, waited.Refusal?.Message);
        Assert.Equal(JobStatus.Completed, waited.Value!.Status);
    }

    [Fact]
    public async Task APlainWaitKeepsItsOwnLimitWhileTheJobStandsAside()
    {
        var id = CreateRunningTrial(out var project);
        WriteProgress(project, id, GaveWayProgress());
        // Finishing the job much later keeps a wait that ignored its limit from hanging the test.
        var progress = new FinishAfter(TimeSpan.FromSeconds(10),
            () => TransitionTo(project, id, JobStatus.Completed));

        var waited = await Wait.Bound(JobWait.WaitAsync(project, id, progress, CancellationToken.None,
            TimeSpan.FromSeconds(1)), "the wait to end", TimeSpan.FromSeconds(30));

        Assert.Equal(RefusalCodes.JobWaitTimeout, waited.Refusal?.Code);
        Assert.Contains("it keeps running", waited.Refusal!.Message, StringComparison.Ordinal);
    }

    private static string GaveWayProgress() => JsonSerializer.Serialize(
        new JobStageProgress(JobStageProgress.GaveWay, 1, 1), MotifJson.CreateOptions());

    private static void TransitionTo(string fwDataPath, string jobId, JobStatus status)
    {
        using var database = OpenStore(fwDataPath);
        var jobs = new JobRepository(database);
        var running = jobs.Get(jobId)!;
        var published = jobs.PublishDryRun(jobId, "{}", running.Version);
        jobs.Transition(jobId, status, published.Version, JobFailureCategory.None, "{}");
    }

    // Runs its action once, on the first status observed after the given time.
    private sealed class FinishAfter(TimeSpan after, Action finish) : IProgress<JobStatusResponse>
    {
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private bool _done;

        public void Report(JobStatusResponse value)
        {
            if (_done || _clock.Elapsed < after) return;
            _done = true;
            finish();
        }
    }

    [Fact]
    public void ShowLeavesBothProgressViewsNullWhenTheJobHasNoProgress()
    {
        var jobId = CreateRunningTrial(out var fwDataPath);

        var shown = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Null(shown.Value!.TrialProgress);
        Assert.Null(shown.Value.StageProgress);
    }

    [Fact]
    public async Task AWaitOnAQueuedJobWakesTheRunnerAndTheTimeoutSaysNoRunnerClaimedIt()
    {
        // Keep the timeout's blocker lookup off the process-wide Known project registry.
        using var managedRoot = PrivateManagedRoot.UseTemporary("wait-queued-wakes");
        var jobId = CreateRunningTrial(out var fwDataPath, leaveQueued: true);
        var wakes = 0;

        var waited = await JobWait.WaitAsync(fwDataPath, jobId, null, CancellationToken.None,
            TimeSpan.FromMilliseconds(500), MotifProductVersion.CurrentText,
            wakeRunner: () => wakes++, rewakeAfter: TimeSpan.Zero);

        Assert.Equal("job.wait-timeout", waited.Refusal?.Code);
        Assert.True(wakes >= 1, "A queued job's wait never woke a runner.");
        Assert.Equal("true", waited.Refusal!.Facts!["unclaimed"]);
        Assert.Contains("No runner has claimed it", waited.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWaitOnAJobNoRunnerClaimsSaysSoOnceBeforeItsTimeoutEnds()
    {
        // Keep the stall notice's blocker lookup off the process-wide Known project registry.
        using var managedRoot = PrivateManagedRoot.UseTemporary("wait-no-runner-stall");
        var jobId = CreateRunningTrial(out var fwDataPath, leaveQueued: true);
        var notices = new List<string>();

        await JobWait.WaitAsync(fwDataPath, jobId, null, CancellationToken.None, TimeSpan.FromMilliseconds(900),
            MotifProductVersion.CurrentText, reportStall: notices.Add, stallNoticeAfter: TimeSpan.FromMilliseconds(300));

        var notice = Assert.Single(notices);
        Assert.True(notice.Contains(jobId, StringComparison.Ordinal), notice);
        Assert.True(notice.Contains("no runner has claimed it", StringComparison.Ordinal), notice);
    }

    [Fact]
    public async Task AStallNamesTheJobAnotherProjectHasAheadOfIt()
    {
        // Isolate the Known project registry so parallel tests cannot add jobs ahead of this fixture.
        using var managedRoot = PrivateManagedRoot.UseTemporary("stall-other-project");
        var ahead = CreateRunningTrial(out var aheadProject, leaveQueued: true);
        var behind = CreateRunningTrial(out var behindProject, leaveQueued: true);
        foreach (var path in new[] { aheadProject, behindProject })
            KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), path, Path.GetFileNameWithoutExtension(path));
        SetQueueOrder(aheadProject, ahead, -1e12);
        var notices = new List<string>();

        await JobWait.WaitAsync(behindProject, behind, null, CancellationToken.None, TimeSpan.FromMilliseconds(900),
            MotifProductVersion.CurrentText, reportStall: notices.Add, stallNoticeAfter: TimeSpan.FromMilliseconds(300));

        var notice = Assert.Single(notices);
        // A free slot means the other project's job is named but does not hold this one back.
        Assert.True(notice.Contains("1 job of other projects is also ahead", StringComparison.Ordinal), notice);
        Assert.True(notice.Contains("only while every slot is taken", StringComparison.Ordinal), notice);
        Assert.False(notice.Contains("in this project's queue", StringComparison.Ordinal), notice);
        Assert.True(notice.Contains("first: " + ahead, StringComparison.Ordinal), notice);
        Assert.True(notice.Contains(aheadProject, StringComparison.Ordinal), notice);
    }

    [Fact]
    public async Task AWaitOnAClaimedJobDoesNotWakeAnotherRunner()
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        var wakes = 0;

        var waited = await JobWait.WaitAsync(fwDataPath, jobId, null, CancellationToken.None,
            TimeSpan.FromMilliseconds(500), MotifProductVersion.CurrentText,
            wakeRunner: () => wakes++, rewakeAfter: TimeSpan.Zero);

        Assert.Equal("job.wait-timeout", waited.Refusal?.Code);
        Assert.Equal(0, wakes);
        Assert.False(waited.Refusal!.Facts!.ContainsKey("unclaimed"));
    }

    [Fact]
    public async Task WakesAreRateLimitedToOnePerInterval()
    {
        // Keep the timeout's blocker lookup off the process-wide Known project registry.
        using var managedRoot = PrivateManagedRoot.UseTemporary("wait-wake-rate-limit");
        var jobId = CreateRunningTrial(out var fwDataPath, leaveQueued: true);
        var wakes = 0;

        await JobWait.WaitAsync(fwDataPath, jobId, null, CancellationToken.None, TimeSpan.FromMilliseconds(2500),
            MotifProductVersion.CurrentText, wakeRunner: () => wakes++, rewakeAfter: TimeSpan.FromSeconds(1));

        Assert.InRange(wakes, 1, 3);
    }

    [Fact]
    public async Task CancellingDuringAWakeCancelsTheWaitAndTheJob()
    {
        var jobId = CreateRunningTrial(out var fwDataPath, leaveQueued: true);
        using var source = new CancellationTokenSource();

        var waited = await JobWait.WaitAsync(fwDataPath, jobId, null, source.Token, TimeSpan.FromSeconds(30),
            MotifProductVersion.CurrentText, wakeRunner: source.Cancel, rewakeAfter: TimeSpan.Zero);

        Assert.Equal("job.wait-cancelled", waited.Refusal?.Code);
        var shown = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText));
        Assert.Equal(JobStatus.Cancelled, shown.Value!.Status);
    }

    [Fact]
    public async Task AJobAClaimedDuringTheWaitIsNotReportedAsUnclaimed()
    {
        var jobId = CreateRunningTrial(out var fwDataPath, leaveQueued: true);

        var waited = await JobWait.WaitAsync(fwDataPath, jobId, null, CancellationToken.None,
            TimeSpan.FromMilliseconds(600), MotifProductVersion.CurrentText,
            wakeRunner: () => Claim(fwDataPath, jobId), rewakeAfter: TimeSpan.Zero);

        Assert.Equal("job.wait-timeout", waited.Refusal?.Code);
        Assert.False(waited.Refusal!.Facts!.ContainsKey("unclaimed"));
        Assert.DoesNotContain("No runner has claimed it", waited.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACancelledQueuedJobIsStillReportedAsUnclaimed()
    {
        // Keep the timeout's blocker lookup off the process-wide Known project registry.
        using var managedRoot = PrivateManagedRoot.UseTemporary("wait-cancelled-unclaimed");
        var jobId = CreateRunningTrial(out var fwDataPath, leaveQueued: true);

        var waited = await JobWait.WaitAsync(fwDataPath, jobId, null, CancellationToken.None,
            TimeSpan.Zero, MotifProductVersion.CurrentText, cancelOnTimeout: true);

        Assert.Equal("true", waited.Refusal!.Facts!["unclaimed"]);
        Assert.Equal("cancelled", waited.Refusal.Facts["status"]);
        Assert.Equal("cancelled", waited.Refusal.Facts["jobStatus"]);
        Assert.Contains("Start the work again if it is still wanted.", waited.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("job-wait-ended-cancelled", SIL.Motif.Contract.Commands.RefusalCatalog.WaitOutcomeHelp(waited.Refusal));
    }

    [Fact]
    public void CompletedWithAssessmentFailureSurfacesStoredFailureDetailWithoutAFailureCode()
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        using (var database = OpenStore(fwDataPath))
        {
            var jobs = new JobRepository(database);
            var running = jobs.Get(jobId)!;
            var published = jobs.PublishDryRun(jobId, "{}", running.Version);
            jobs.Transition(jobId, JobStatus.CompletedWithAssessmentFailure, published.Version,
                JobFailureCategory.None, """{"detail":"Targets no longer exist."}""");
        }

        var shown = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal("Targets no longer exist.", shown.Value!.FailureDetail);
    }

    [Fact]
    public void RunnerWarningsForwardEachDistinctMessageOnce()
    {
        var seen = new List<string>();
        var once = RunnerWarnings.Once(seen.Add)!;

        once("a");
        once("a");
        once("b");

        Assert.Equal(["a", "b"], seen);
    }

    private static void Claim(string fwDataPath, string jobId)
    {
        var project = ProjectStoreCommand.Locate(fwDataPath);
        var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema,
            MotifProductVersion.CompatibilityVersion(MotifProductVersion.CurrentText));
        using var database = catalog.OpenOwned(project);
        var jobs = new JobRepository(database);
        var queued = jobs.Get(jobId)!;
        if (queued.Status == JobStatus.Queued) jobs.Transition(queued, JobStatus.Running);
    }

    [Fact]
    public void AClaimedJobWhoseLeaseRanOutIsReportedAsClaimLost()
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        SetClaim(fwDataPath, jobId, DateTimeOffset.UtcNow.AddMinutes(-3));

        var shown = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.True(shown.Value!.ClaimLost);
    }

    [Fact]
    public void AClaimedJobWhoseLeaseHoldsIsNotClaimLost()
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        SetClaim(fwDataPath, jobId, DateTimeOffset.UtcNow.AddMinutes(3));

        var shown = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText));

        Assert.False(shown.Value!.ClaimLost);
    }

    [Fact]
    public async Task AWaitOnAClaimLostJobWakesTheRunnerAndTheTimeoutSaysTheRunnerStopped()
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        SetClaim(fwDataPath, jobId, DateTimeOffset.UtcNow.AddMinutes(-3));
        var wakes = 0;

        var waited = await JobWait.WaitAsync(fwDataPath, jobId, null, CancellationToken.None,
            TimeSpan.FromMilliseconds(500), MotifProductVersion.CurrentText,
            wakeRunner: () => wakes++, rewakeAfter: TimeSpan.Zero);

        Assert.Equal("job.wait-timeout", waited.Refusal?.Code);
        Assert.True(wakes >= 1, "A job whose claimer died never woke a runner.");
        Assert.Equal("true", waited.Refusal!.Facts!["claimLost"]);
        Assert.Contains("runner that claimed it stopped", waited.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ALostClaimOnAParkedJobShowsTheStatusTheNextRunnerGivesItAndATypedWarning()
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        SetClaim(fwDataPath, jobId, DateTimeOffset.UtcNow.AddMinutes(-3));
        SetStatus(fwDataPath, jobId, "waiting-for-baseline");
        RecordBaseline(fwDataPath);

        var shown = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal(JobStatus.Queued, shown.Value!.Status);
        Assert.True(shown.Value.ClaimLost);
        var warning = Assert.Single(shown.Value.Warnings!);
        Assert.Equal("job.claim-lost", warning.Code);
        Assert.Contains("waiting-for-baseline", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AParkedJobWithNoBaselineYetKeepsWaitingForItEvenWithALostClaim()
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        SetClaim(fwDataPath, jobId, DateTimeOffset.UtcNow.AddMinutes(-3));
        SetStatus(fwDataPath, jobId, "waiting-for-baseline");

        var shown = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText));

        Assert.Equal(JobStatus.WaitingForBaseline, shown.Value!.Status);
        Assert.True(shown.Value.ClaimLost);
        Assert.Equal("job.claim-lost", Assert.Single(shown.Value.Warnings!).Code);
    }

    [Theory]
    [InlineData("waiting-for-project-host")]
    [InlineData("waiting-for-baseline")]
    public void AParkedJobWhoseClaimWasReleasedOnPurposeShowsItsStoredStatusAndNoWarning(string parked)
    {
        var jobId = CreateRunningTrial(out var fwDataPath);
        SetStatus(fwDataPath, jobId, parked);
        ReleaseClaim(fwDataPath, jobId);
        RecordBaseline(fwDataPath);

        var shown = JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, MotifProductVersion.CurrentText));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal(parked, JobStatusJson.ToWire(shown.Value!.Status!.Value));
        Assert.False(shown.Value.ClaimLost);
        Assert.Null(shown.Value.Warnings);
    }

    private static void ReleaseClaim(string fwDataPath, string jobId)
    {
        using var database = OpenStore(fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Jobs SET OwnerId = NULL, ClaimToken = NULL, LeaseUntilUtc = NULL " +
            "WHERE JobId = $id;";
        command.Parameters.AddWithValue("$id", jobId);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private static void SetStatus(string fwDataPath, string jobId, string status)
    {
        using var database = OpenStore(fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Jobs SET Status = $status WHERE JobId = $id;";
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$id", jobId);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private static void RecordBaseline(string fwDataPath)
    {
        var project = ProjectStoreCommand.Locate(fwDataPath);
        using var database = OpenStore(fwDataPath);
        var token = new SIL.Motif.Contract.Baselines.BaselineToken("project-identity",
            "sha256:" + new string('a', 64), "1", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            "sha256:" + new string('b', 64));
        new SIL.Motif.Worker.Baselines.BaselineRepository(database).Record(
            SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(project),
            new SIL.Motif.Worker.Baselines.BaselinePublication(MachineScope.TempRoot,
                MachineScope.Scratch("baseline.zip"), token),
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, TestTextWords.Empty);
    }

    private static SIL.Motif.Host.Store.MotifDatabase OpenStore(string fwDataPath) =>
        new ProjectDatabaseCatalog(MotifSchema.CurrentSchema,
            MotifProductVersion.CompatibilityVersion(MotifProductVersion.CurrentText))
            .OpenOwned(ProjectStoreCommand.Locate(fwDataPath));

    private static void SetClaim(string fwDataPath, string jobId, DateTimeOffset leaseUntil)
    {
        var project = ProjectStoreCommand.Locate(fwDataPath);
        var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema,
            MotifProductVersion.CompatibilityVersion(MotifProductVersion.CurrentText));
        using var database = catalog.OpenOwned(project);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Jobs SET OwnerId = 'runner-dead', ClaimToken = 'claim-dead', " +
            "LeaseUntilUtc = $lease, HeartbeatUtc = $lease WHERE JobId = $id;";
        command.Parameters.AddWithValue("$lease", JobTimestamp.FormatUtc(leaseUntil));
        command.Parameters.AddWithValue("$id", jobId);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private string CreateRunningTrial(out string fwDataPath, bool leaveQueued = false)
    {
        fwDataPath = pristine.CopyProjectFile();
        var project = ProjectStoreCommand.Locate(fwDataPath);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposal = Draft(proposalId);
        var proposalJson = ProposalCommands.BuildProposalJson(proposal);
        var digest = IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson));
        var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema,
            MotifProductVersion.CompatibilityVersion(MotifProductVersion.CurrentText));

        using (var database = catalog.OpenOwned(project))
        {
            new ProposalRepository(database).SaveRevision(new ProposalRevisionRecord(proposalId, digest,
                proposalJson, "proposed", null, null, null), TestActors.Person.Identity);
        }

        var enqueued = JobCommands.EnqueueTrial(new EnqueueTrialRequest(fwDataPath,
            MotifProductVersion.CurrentText, proposalId.Value, Words: ["cat"]));
        Assert.True(enqueued.Succeeded, enqueued.Refusal?.Message);
        var jobId = enqueued.Value!.JobId;

        if (leaveQueued) return jobId;
        using (var database = catalog.OpenOwned(project))
        {
            var jobs = new JobRepository(database);
            var queued = jobs.Get(jobId)!;
            jobs.Transition(queued, JobStatus.Running);
        }

        return jobId;
    }

    private static void SetQueueOrder(string fwDataPath, string jobId, double queueOrder)
    {
        using var database = OpenStore(fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Jobs SET QueueOrder = $order WHERE JobId = $id;";
        command.Parameters.AddWithValue("$order", queueOrder);
        command.Parameters.AddWithValue("$id", jobId);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private static void WriteProgress(string fwDataPath, string jobId, string progressJson)
    {
        var project = ProjectStoreCommand.Locate(fwDataPath);
        var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema,
            MotifProductVersion.CompatibilityVersion(MotifProductVersion.CurrentText));
        using var database = catalog.OpenOwned(project);
        var jobs = new JobRepository(database);
        var running = jobs.Get(jobId)!;
        jobs.UpdateProgress(jobId, progressJson, running.Version);
    }

    private static void TransitionToFailure(string fwDataPath, string jobId)
    {
        var project = ProjectStoreCommand.Locate(fwDataPath);
        var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema,
            MotifProductVersion.CompatibilityVersion(MotifProductVersion.CurrentText));
        using var database = catalog.OpenOwned(project);
        var jobs = new JobRepository(database);
        var running = jobs.Get(jobId)!;
        jobs.Transition(jobId, JobStatus.Failed, running.Version, JobFailureCategory.Unknown, "{}");
    }

    private static DraftDocument Draft(CanonicalId proposalId)
    {
        using var after = JsonDocument.Parse(JsonSerializer.Serialize(new { ws = "en", text = "progress fixture" }));
        return new DraftDocument
        {
            ProposalId = proposalId.Value,
            ContractVersions = new Dictionary<string, string>(StringComparer.Ordinal) { ["lexical"] = "1.0" },
            Operations =
            [
                new DraftOperation
                {
                    OperationId = CanonicalId.Mint("operation/").Value,
                    Kind = "lexical/lexSense/setGloss",
                    Target = CanonicalId.Mint("lexSense/").Value,
                    After = after.RootElement.EnumerateObject()
                        .ToDictionary(property => property.Name, property => property.Value.Clone(),
                            StringComparer.Ordinal),
                },
            ],
        };
    }
}
