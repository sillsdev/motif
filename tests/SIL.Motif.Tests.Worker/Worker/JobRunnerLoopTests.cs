using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Timing;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>Covers what the runner's work loop does with a queued row, in-process.</summary>
/// <remarks>
/// The loop's own decisions are covered here where they are cheap to provoke; that a real runner
/// executable performs them is <c>RunnerSpineTests</c>' subject.
/// </remarks>
public sealed class JobRunnerLoopTests : IDisposable
{
    private const string Project = "project-key";
    private readonly string _root =
        MachineScope.UniqueScratch("motif-loop-");
    private readonly MotifDatabase _database;

    public JobRunnerLoopTests()
    {
        Directory.CreateDirectory(_root);
        var locator = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"), locator,
            MotifSchema.CurrentSchema, new Version(1, 0));
    }

    [Fact]
    public async Task AQueuedJobIsClaimedDispatchedAndCompleted()
    {
        var jobs = new JobRepository(_database);
        jobs.Create("job-1", Project, "demo", "{}", Stamp());
        var seen = new List<string>();

        await Loop((job, _) => { seen.Add(job.JobId); return Task.FromResult<JobOutcome?>(JobOutcome.Completed); })
            .RunUntilIdleAsync(CancellationToken.None);

        Assert.Equal(new[] { "job-1" }, seen);
        Assert.Equal(JobStatus.Completed, jobs.Get("job-1")!.Status);
    }

    [Fact]
    public async Task TerminalCallbackObservesCommittedJobAndCannotChangeItsOutcome()
    {
        var jobs = new JobRepository(_database);
        jobs.Create("job-1", Project, "demo", "{}", Stamp());
        var seen = new List<JobStatus>();
        var loop = Loop((_, _) => Task.FromResult<JobOutcome?>(JobOutcome.Completed));
        loop.AfterTerminal = job =>
        {
            seen.Add(jobs.Get(job.JobId)!.Status);
            throw new InvalidOperationException("report publication failed");
        };
        await loop.RunUntilIdleAsync(CancellationToken.None);
        Assert.Equal([JobStatus.Completed], seen);
        Assert.Equal(JobStatus.Completed, jobs.Get("job-1")!.Status);
    }

    [Fact]
    public async Task AKindWithNoHandlerFailsTheJobRatherThanSpinningOnIt()
    {
        var jobs = new JobRepository(_database);
        jobs.Create("job-1", Project, "nobody-handles-this", "{}", Stamp());

        var loop = new JobRunnerLoop(new JobClaims(_database), Project, "runner-a",
            TimeSpan.FromMinutes(5),
            TimeSpan.Zero, new Dictionary<string, JobRunnerLoop.Handler>(StringComparer.Ordinal));
        await loop.RunUntilIdleAsync(CancellationToken.None);

        var job = jobs.Get("job-1")!;
        // Failed rather than left queued: a row nothing can run is a row every later poll would re-claim.
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("nobody-handles-this", job.ResultJson!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHandlerThatFailsFailsTheJobCarryingTheReason(bool throws)
    {
        var jobs = new JobRepository(_database);
        jobs.Create("job-1", Project, "demo", "{}", Stamp());

        await Loop((_, _) => throws
                ? throw new InvalidOperationException("the capture exploded")
                : Task.FromResult<JobOutcome?>(new JobOutcome(JobStatus.Failed, JobFailureCategory.Semantic,
                    """{"detail":"the capture exploded"}""")))
            .RunUntilIdleAsync(CancellationToken.None);

        var job = jobs.Get("job-1")!;
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("the capture exploded", job.ResultJson!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHandlerThatRunsOutOfMemoryLeavesTheNamedRefusalInTheJobRecord()
    {
        SIL.Motif.Host.MemoryBudget.ObserveOutOfMemory();
        var jobs = new JobRepository(_database);
        jobs.Create("job-1", Project, "demo", "{}", Stamp());

        await Loop((_, _) =>
            {
                using var operation = SIL.Motif.Host.MemoryBudget.Doing("reading the parse of 50000 word types");
                throw new OutOfMemoryException();
            })
            .RunUntilIdleAsync(CancellationToken.None);

        var job = jobs.Get("job-1")!;
        Assert.Equal(JobStatus.Failed, job.Status);
        var detail = System.Text.Json.JsonDocument.Parse(job.ResultJson!).RootElement.GetProperty("detail").GetString()!;
        Assert.Contains("'job demo' stopped while reading the parse of 50000 word types", detail, StringComparison.Ordinal);
        Assert.Matches(@"MB of managed memory in use against a budget of \d+ MB", detail);
    }

    [Fact]
    public async Task TheLoopHeartbeatsWhileAHandlerRuns()
    {
        var jobs = new JobRepository(_database);
        jobs.Create("job-1", Project, "demo", "{}", Stamp());
        var initialTime = DateTimeOffset.Parse(Stamp());
        using var lane = new SteppedLane(initialTime);
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loop = Loop(async (_, _) =>
        {
            handlerStarted.SetResult();
            await releaseHandler.Task;
            return JobOutcome.Completed;
        }, lease: TimeSpan.FromSeconds(6), lane: lane);
        var running = loop.RunUntilIdleAsync(CancellationToken.None);

        try
        {
            await Wait.Bound(handlerStarted.Task, "the handler started");
            var initialLease = jobs.Get("job-1")!.LeaseUntilUtc;
            lane.Advance(TimeSpan.FromSeconds(1));

            var renewedLease = jobs.Get("job-1")!.LeaseUntilUtc;
            Assert.NotNull(initialLease);
            Assert.NotNull(renewedLease);
            Assert.True(DateTimeOffset.Parse(renewedLease) > DateTimeOffset.Parse(initialLease));
        }
        finally
        {
            releaseHandler.TrySetResult();
            await running;
        }
    }

    [Fact]
    public async Task AFailedHeartbeatTickDoesNotStopRenewalsOrEscapeAfterTheHandlerCompletes()
    {
        var jobs = new JobRepository(_database);
        jobs.Create("job-1", Project, "demo", "{}", Stamp());
        var initialTime = DateTimeOffset.Parse(Stamp());
        using var lane = new SteppedLane(initialTime);
        var realClaims = new JobClaims(_database, lane.Clock);
        var claims = new ScriptedClaims(realClaims, (jobId, token, now, lease, attempt) =>
        {
            if (attempt == 1) throw new InvalidOperationException("transient lease write failure");
            return realClaims.Renew(jobId, token, now, lease);
        });
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loop = Loop(claims, async (_, _) =>
        {
            handlerStarted.SetResult();
            await releaseHandler.Task;
            return JobOutcome.Completed;
        }, lease: TimeSpan.FromSeconds(6), lane: lane);
        var running = loop.RunUntilIdleAsync(CancellationToken.None);
        Exception? runFailure = null;

        try
        {
            await Wait.Bound(handlerStarted.Task, "the handler started");
            lane.Advance(TimeSpan.FromSeconds(1));
            lane.Advance(TimeSpan.FromSeconds(1));
        }
        finally
        {
            releaseHandler.TrySetResult();
            try { await running; }
            catch (Exception exception) { runFailure = exception; }
        }

        Assert.Equal(2, claims.RenewCount);
        Assert.Null(runFailure);
        Assert.Equal(JobStatus.Completed, jobs.Get("job-1")!.Status);
    }

    [Fact]
    public async Task AFailedRenewalCancelsTheHandlerAndDoesNotFinishTheJob()
    {
        var jobs = new JobRepository(_database);
        jobs.Create("job-1", Project, "demo", "{}", Stamp());
        var initialTime = DateTimeOffset.Parse(Stamp());
        using var lane = new SteppedLane(initialTime);
        var claims = new ScriptedClaims(new JobClaims(_database, lane.Clock), (_, _, _, _, _) => false);
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callerCancellation = new CancellationTokenSource();
        var loop = Loop(claims, async (_, token) =>
        {
            handlerStarted.SetResult();
            try { await Wait.UntilCancelled(token); }
            catch (OperationCanceledException)
            {
                handlerCancelled.TrySetResult();
                throw;
            }
            return JobOutcome.Completed;
        }, lease: TimeSpan.FromSeconds(6), lane: lane);
        var running = loop.RunUntilIdleAsync(callerCancellation.Token);

        try
        {
            await Wait.Bound(handlerStarted.Task, "the handler started");
            lane.Advance(TimeSpan.FromSeconds(1));
            await Wait.Bound(handlerCancelled.Task, "the handler saw its cancellation");
        }
        finally
        {
            callerCancellation.Cancel();
            await Wait.Bound(running, "the loop ended after the caller cancelled");
        }

        Assert.Equal(0, claims.FinishCount);
        Assert.Equal(JobStatus.Running, jobs.Get("job-1")!.Status);
    }

    [Fact]
    public async Task TheLoopDoesNotAbandonALeasedJobWhenItStops()
    {
        var jobs = new JobRepository(_database);
        jobs.Create("job-1", Project, "demo", "{}", Stamp());
        using var stopping = new CancellationTokenSource();

        await Loop(async (_, _) => { stopping.Cancel(); await Task.Yield(); return JobOutcome.Completed; })
            .RunUntilIdleAsync(stopping.Token);

        // Cancelled mid-handler, the row must still reach a terminal state rather than stay leased.
        Assert.True(jobs.Get("job-1")!.Status is JobStatus.Cancelled or JobStatus.Failed
            or JobStatus.Completed);
    }

    [Fact]
    public async Task ACancellationRequestReachesARunningHandlerThroughTheHeartbeatAndLandsItCancelled()
    {
        var jobs = new JobRepository(_database);
        jobs.Create("job-1", Project, "demo", "{}", Stamp());
        var started = new TaskCompletionSource();

        var running = Loop(async (_, token) =>
        {
            started.TrySetResult();
            await Wait.UntilCancelled(token);
            return JobOutcome.Completed;
        }, lease: TimeSpan.FromMilliseconds(300)).RunUntilIdleAsync(CancellationToken.None);

        await Wait.Bound(started.Task, "the handler started");
        // Set from outside the handler, exactly like `jobs cancel` does against a running row.
        jobs.RequestCancellation("job-1");
        await Wait.Bound(running, "the loop ended after the cancellation request");

        var job = jobs.Get("job-1")!;
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(JobFailureCategory.Cancellation, job.FailureCategory);
    }

    [Fact]
    public async Task TrialProgressAfterStoredCancellationIsRejectedAsCancellationAndFinishesTheClaim()
    {
        var jobs = new JobRepository(_database);
        jobs.Create("job-1", Project, "demo", "{}", Stamp());
        using var lane = new SteppedLane(DateTimeOffset.Parse(Stamp()));
        Exception? publicationFailure = null;

        var loop = Loop((job, token) =>
        {
            Assert.False(token.IsCancellationRequested);
            var cancelled = jobs.RequestCancellation(job.JobId);
            Assert.True(cancelled.CancellationRequested);
            Assert.False(token.IsCancellationRequested);

            try
            {
                job.PublishTrialProgress(new TrialWordProgress(1, 2, "held-trial"));
            }
            catch (OperationCanceledException exception)
            {
                publicationFailure = exception;
                throw;
            }
            catch (InvalidOperationException exception)
            {
                publicationFailure = exception;
                throw;
            }
            finally
            {
                Assert.Equal(cancelled, jobs.Get(job.JobId));
            }

            return Task.FromResult<JobOutcome?>(JobOutcome.Completed);
        }, lane: lane);

        await loop.RunUntilIdleAsync(CancellationToken.None);

        var result = jobs.Get("job-1")!;
        Assert.Equal(JobStatus.Cancelled, result.Status);
        Assert.Equal(JobFailureCategory.Cancellation, result.FailureCategory);
        Assert.IsType<OperationCanceledException>(publicationFailure);
        Assert.Null(result.ProgressJson);
    }

    [Fact]
    public async Task AHandlerStoppedWhileItsRowWaitsBehindTheLaneLandsItCancelled()
    {
        var jobs = new JobRepository(_database);
        jobs.Create("job-1", Project, "demo", "{}", Stamp());

        await Loop((job, _) =>
        {
            job.Transition(JobStatus.WaitingForBaseline);
            throw new OperationCanceledException();
        }).RunUntilIdleAsync(CancellationToken.None);

        // Left parked, the row is active forever: nothing reclaims it, and it keeps every later runner alive.
        Assert.Equal(JobStatus.Cancelled, jobs.Get("job-1")!.Status);
    }

    [Fact]
    public async Task AHandlerThatFailsWhileItsRowWaitsBehindTheLaneLandsItFailed()
    {
        var jobs = new JobRepository(_database);
        jobs.Create("job-1", Project, "demo", "{}", Stamp());

        await Loop((job, _) =>
        {
            job.Transition(JobStatus.WaitingForBaseline);
            throw new InvalidOperationException("the lane went away");
        }).RunUntilIdleAsync(CancellationToken.None);

        var job = jobs.Get("job-1")!;
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("the lane went away", job.ResultJson!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHandlerThatParksItsRowAndReturnsReleasesTheClaimSoTheRowDoesNotLookHeld()
    {
        var jobs = new JobRepository(_database);
        jobs.Create("job-1", Project, "demo", "{}", Stamp());

        await Loop((job, _) =>
        {
            job.Transition(JobStatus.WaitingForBaseline);
            return Task.FromResult<JobOutcome?>(null);
        }).RunUntilIdleAsync(CancellationToken.None);

        var parked = jobs.Get("job-1")!;
        Assert.Equal(JobStatus.WaitingForBaseline, parked.Status);
        Assert.Null(parked.ClaimToken);
        Assert.Null(parked.LeaseUntilUtc);
    }

    [Fact]
    public async Task AnEmptyQueueIsNotAnError()
    {
        var jobs = new JobRepository(_database);

        await Loop((_, _) => Task.FromResult<JobOutcome?>(JobOutcome.Completed)).RunUntilIdleAsync(CancellationToken.None);

        Assert.Empty(jobs.ListActive(Project));
    }

    [Fact]
    public async Task WhenClaimIsLostAfterExitStillRunsWithoutRunningAfterTerminal()
    {
        var jobs = new JobRepository(_database);
        jobs.Create("job-1", Project, "demo", "{}", Stamp());
        var initialTime = DateTimeOffset.Parse(Stamp());
        using var lane = new SteppedLane(initialTime);
        var claims = new ScriptedClaims(new JobClaims(_database, lane.Clock), (_, _, _, _, _) => false);
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminalCalls = 0;
        string? exitedJobId = null;
        var loop = Loop(claims, async (_, token) =>
        {
            handlerStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return JobOutcome.Completed;
        }, lease: TimeSpan.FromSeconds(6), lane: lane);
        loop.AfterTerminal = _ => { terminalCalls++; return Task.CompletedTask; };
        loop.AfterExit = claimed => exitedJobId = claimed.JobId;

        var running = loop.RunUntilIdleAsync(CancellationToken.None);
        await handlerStarted.Task;
        lane.Advance(TimeSpan.FromSeconds(2));
        await running;

        Assert.Equal(0, terminalCalls);
        Assert.Equal("job-1", exitedJobId);
    }

    private JobRunnerLoop Loop(JobRunnerLoop.Handler handler, TimeSpan? lease = null,
        ITimingLane? lane = null) =>
        new((IJobClaimProtocol)new JobClaims(_database, lane?.Clock), Project, "runner-a", lease ?? TimeSpan.FromMinutes(5), TimeSpan.Zero,
            new Dictionary<string, JobRunnerLoop.Handler>(StringComparer.Ordinal) { ["demo"] = handler }, lane);

    private JobRunnerLoop Loop(IJobClaimProtocol claims, JobRunnerLoop.Handler handler, TimeSpan? lease = null,
        ITimingLane? lane = null) =>
        new(claims, Project, "runner-a", lease ?? TimeSpan.FromMinutes(5), TimeSpan.Zero,
            new Dictionary<string, JobRunnerLoop.Handler>(StringComparer.Ordinal) { ["demo"] = handler }, lane);

    private static string Stamp() =>
        JobTimestamp.FormatUtc(DateTimeOffset.UtcNow);

    private sealed class ScriptedClaims(JobClaims inner,
        Func<string, string, string, TimeSpan, int, bool> renew) : IJobClaimProtocol
    {
        public int RenewCount { get; private set; }

        public int FinishCount { get; private set; }

        public JobQueueHead? PeekHead(string projectKey, string nowUtc) => inner.PeekHead(projectKey, nowUtc);

        public JobRecord? Claim(string projectKey, string ownerId, string nowUtc, TimeSpan lease) =>
            inner.Claim(projectKey, ownerId, nowUtc, lease);

        public bool IsCancellationRequested(string jobId) => inner.IsCancellationRequested(jobId);

        public ClaimedJob Wrap(JobRecord claimed) => inner.Wrap(claimed);

        public bool Renew(string jobId, string claimToken, string nowUtc, TimeSpan lease) =>
            renew(jobId, claimToken, nowUtc, lease, ++RenewCount);

        public bool ReleaseParked(string jobId, string claimToken) => inner.ReleaseParked(jobId, claimToken);

        public bool Finish(string jobId, string claimToken, JobStatus status, JobFailureCategory category,
            string? resultJson)
        {
            FinishCount++;
            return inner.Finish(jobId, claimToken, status, category, resultJson);
        }
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }
}
