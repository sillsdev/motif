using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.PanGloss;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class WorkerRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-recovery-" + Guid.NewGuid().ToString("N"));

    public WorkerRecoveryTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void StartupMarksRunningAttemptInterruptedAndSchedulesOnlyInfrastructureRetry()
    {
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        var dbPath = Path.Combine(_root, "project.motif.db");
        using var database = MotifDatabase.OpenOwned(dbPath, project, MotifSchema.CurrentSchema, new Version(1, 0));
        var clock = new SteppedClock(DateTimeOffset.Parse("2026-08-23T12:00:00Z"));
        var jobs = new JobRepository(database, clock);
        var running = jobs.Transition(jobs.Create(NewJob()), JobStatus.Running);
        var recovery = new WorkerRecovery(jobs, clock);

        var result = recovery.RecoverInterruptedJobs(clock.GetUtcNow());

        Assert.Contains(running.JobId, result.InterruptedJobIds);
        Assert.Equal(JobStatus.Interrupted, jobs.Get(running.JobId)!.Status);
        var retry = Assert.Single(jobs.ListAttempts(running.LogicalJobId), x => x.JobId != running.JobId);
        Assert.Equal(JobStatus.Queued, retry.Status);
        Assert.Equal(JobFailureCategory.None, retry.FailureCategory);
        Assert.True(DateTimeOffset.Parse(retry.NotBeforeUtc!) > clock.GetUtcNow());
    }

    [Fact]
    public void CancellationRequestedRunningAttemptIsInterruptedWithoutRetry()
    {
        var project = new ProjectLocator(Path.Combine(_root, "cancel.fwdata"), "cancel");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "cancel.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var clock = new SteppedClock(DateTimeOffset.Parse("2026-08-23T12:00:00Z"));
        var jobs = new JobRepository(database, clock);
        var running = jobs.Transition(jobs.Create(NewJob() with { JobId = "cancel" }), JobStatus.Running);
        jobs.RequestCancellation(running.JobId, running.Version);

        new WorkerRecovery(jobs, clock).RecoverInterruptedJobs(clock.GetUtcNow());

        var attempts = jobs.ListAttempts(running.LogicalJobId);
        Assert.Single(attempts);
        Assert.Equal(JobFailureCategory.Cancellation, attempts[0].FailureCategory);
        Assert.True(attempts[0].CancellationRequested);
    }

    [Fact]
    public void RecoveryCancelsExpiredCancellationRequestWithoutReclaimingOrLosingDryRun()
    {
        var project = new ProjectLocator(Path.Combine(_root, "expired-cancel.fwdata"), "expired-cancel");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "expired-cancel.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var clock = new SteppedClock(DateTimeOffset.Parse("2026-08-23T12:00:00Z"));
        var jobs = new JobRepository(database, clock);
        var claims = new JobClaims(database, clock);
        jobs.Create(NewJob() with { JobId = "expired-cancel" });
        var running = claims.Claim("project", "runner-old", clock.GetUtcNow().ToString("O"), TimeSpan.FromSeconds(2))!;
        running = jobs.PublishDryRun(running.JobId, "{\"dryRun\":true}", running.Version);
        jobs.CancelActive(running.JobId);

        var recovery = new WorkerRecovery(jobs, clock, ownerId: "runner-new");
        recovery.RecoverInterruptedJobs(clock.GetUtcNow());
        Assert.Equal(JobStatus.Running, jobs.Get(running.JobId)!.Status);

        clock.Advance(TimeSpan.FromSeconds(3));
        recovery.RecoverInterruptedJobs(clock.GetUtcNow());

        var cancelled = jobs.Get(running.JobId)!;
        Assert.Equal(JobStatus.Cancelled, cancelled.Status);
        Assert.Equal(JobFailureCategory.Cancellation, cancelled.FailureCategory);
        Assert.Equal(1, cancelled.Attempt);
        Assert.True(cancelled.CancellationRequested);
        Assert.True(cancelled.DryRunPublished);
        Assert.Equal("{\"dryRun\":true}", cancelled.DryRunJson);
        Assert.Equal("{\"assessmentDisposition\":\"cancelled\"}", cancelled.ResultJson);
        Assert.Single(jobs.ListAttempts(cancelled.LogicalJobId));
        Assert.False(claims.Finish(running.JobId, running.ClaimToken!, JobStatus.Completed,
            JobFailureCategory.None, null));
    }

    [Fact]
    public void RecoveryRejectsDryRunWritesFromAnExpiredCancelledClaim()
    {
        var project = new ProjectLocator(Path.Combine(_root, "late-cancel.fwdata"), "late-cancel");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "late-cancel.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var clock = new SteppedClock(DateTimeOffset.Parse("2026-08-23T12:00:00Z"));
        var jobs = new JobRepository(database, clock);
        var claims = new JobClaims(database, clock);
        jobs.Create(NewJob() with { JobId = "late-cancel" });
        var running = claims.Claim("project", "runner-old", clock.GetUtcNow().ToString("O"), TimeSpan.FromSeconds(2))!;
        var staleHandle = ClaimedJob.Of(jobs, running.JobId);
        jobs.CancelActive(running.JobId);

        Assert.Throws<InvalidOperationException>(() => staleHandle.PublishDryRun("{\"late\":true}"));
        clock.Advance(TimeSpan.FromSeconds(3));
        new WorkerRecovery(jobs, clock, ownerId: "runner-new").RecoverInterruptedJobs(clock.GetUtcNow());
        Assert.Throws<InvalidOperationException>(() => staleHandle.PublishDryRun("{\"late\":true}"));

        var cancelled = jobs.Get(running.JobId)!;
        Assert.Equal(JobStatus.Cancelled, cancelled.Status);
        Assert.False(cancelled.DryRunPublished);
        Assert.Null(cancelled.DryRunJson);
        Assert.Null(cancelled.ResultJson);
        Assert.Equal(1, cancelled.Attempt);
        Assert.Single(jobs.ListAttempts(cancelled.LogicalJobId));
    }

    [Fact]
    public void RecoveryRejectsRenewalFromAnExpiredCancelledClaim()
    {
        var project = new ProjectLocator(Path.Combine(_root, "renew-terminal.fwdata"), "renew-terminal");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "renew-terminal.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var clock = new SteppedClock(DateTimeOffset.Parse("2026-08-23T12:00:00Z"));
        var jobs = new JobRepository(database, clock);
        var claims = new JobClaims(database, clock);
        jobs.Create(NewJob() with { JobId = "renew-terminal" });
        var running = claims.Claim("project", "runner-old", clock.GetUtcNow().ToString("O"), TimeSpan.FromSeconds(2))!;
        jobs.CancelActive(running.JobId);
        clock.Advance(TimeSpan.FromSeconds(3));

        new WorkerRecovery(jobs, clock, ownerId: "runner-new").RecoverInterruptedJobs(clock.GetUtcNow());

        Assert.Equal(JobStatus.Cancelled, jobs.Get(running.JobId)!.Status);
        Assert.False(claims.Renew(running.JobId, running.ClaimToken!, clock.GetUtcNow().ToString("O"),
            TimeSpan.FromSeconds(2)));
        Assert.Equal(JobStatus.Cancelled, jobs.Get(running.JobId)!.Status);
    }

    [Fact]
    public void RetryDelaysIncreaseAndTerminalHistoryRemainsImmutable()
    {
        var project = new ProjectLocator(Path.Combine(_root, "retry.fwdata"), "retry");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "retry.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var clock = new SteppedClock(DateTimeOffset.Parse("2026-08-23T12:00:00Z"));
        var jobs = new JobRepository(database, clock);
        var first = jobs.Transition(jobs.Create(NewJob() with { JobId = "first" }), JobStatus.Running);
        new WorkerRecovery(jobs, clock).RecoverInterruptedJobs(clock.GetUtcNow());
        var second = jobs.ListAttempts(first.LogicalJobId).Single(x => x.Attempt == 2);
        var secondRunning = jobs.Transition(second.JobId, JobStatus.Running);
        new WorkerRecovery(jobs, clock).RecoverInterruptedJobs(clock.GetUtcNow());
        var third = jobs.ListAttempts(first.LogicalJobId).Single(x => x.Attempt == 3);

        Assert.Equal(clock.GetUtcNow().AddMinutes(1), DateTimeOffset.Parse(second.NotBeforeUtc!));
        Assert.Equal(clock.GetUtcNow().AddMinutes(2), DateTimeOffset.Parse(third.NotBeforeUtc!));
        Assert.Equal(JobStatus.Interrupted, jobs.Get(first.JobId)!.Status);
        Assert.Equal(JobStatus.Interrupted, jobs.Get(secondRunning.JobId)!.Status);
        Assert.Equal(3, jobs.ListAttempts(first.LogicalJobId).Count);
        Assert.Empty(new WorkerRecovery(jobs, clock).RecoverInterruptedJobs(clock.GetUtcNow()).ExhaustedJobIds!);
    }

    [Theory]
    [InlineData(JobFailureCategory.ParserRefusal)]
    [InlineData(JobFailureCategory.Semantic)]
    [InlineData(JobFailureCategory.Unknown)]
    public void NonInfrastructureFailuresAreNeverRetried(JobFailureCategory category)
    {
        var project = new ProjectLocator(Path.Combine(_root, "refusal.fwdata"), "refusal");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, Guid.NewGuid() + ".motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var jobs = new JobRepository(database, new SteppedClock(DateTimeOffset.Parse("2026-08-23T12:00:00Z")));
        var completing = jobs.Transition(jobs.Create(NewJob() with { JobId = "completed" }), JobStatus.Running);
        var completed = jobs.Transition(completing, JobStatus.Completed, "{\"ok\":true}");
        var running = jobs.Transition(jobs.Create(NewJob() with { JobId = Guid.NewGuid().ToString("N") }), JobStatus.Running);
        var failed = jobs.Transition(running.JobId, JobStatus.Failed, running.Version, category, "{\"error\":true}");

        var result = new WorkerRecovery(jobs).RecoverInterruptedJobs(DateTimeOffset.Parse("2026-08-23T12:00:00Z"));

        Assert.Empty(result.RetryJobs);
        Assert.Single(jobs.ListAttempts(running.LogicalJobId));
        Assert.Equal((JobStatus.Completed, "{\"ok\":true}"),
            (jobs.Get(completed.JobId)!.Status, jobs.Get(completed.JobId)!.ResultJson));
        Assert.Equal((JobStatus.Failed, "{\"error\":true}"),
            (jobs.Get(failed.JobId)!.Status, jobs.Get(failed.JobId)!.ResultJson));
    }

    [Fact]
    public void RecoveryDoesNotRegressDurableTimestampsWhenSuppliedTimeIsOlder()
    {
        var project = new ProjectLocator(Path.Combine(_root, "monotonic.fwdata"), "monotonic");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "monotonic.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var clock = new SteppedClock(DateTimeOffset.Parse("2026-08-23T12:00:00Z"));
        var jobs = new JobRepository(database, clock);
        var running = jobs.Transition(jobs.Create(NewJob() with
        {
            JobId = "monotonic",
            CreatedUtc = "2026-08-23T13:00:00Z",
            UpdatedUtc = "2026-08-23T13:00:00Z"
        }), JobStatus.Running);

        new WorkerRecovery(jobs, clock).RecoverInterruptedJobs(DateTimeOffset.Parse("2026-08-23T11:00:00Z"));

        var interrupted = jobs.Get(running.JobId)!;
        Assert.Equal(DateTimeOffset.Parse("2026-08-23T13:00:00Z"), DateTimeOffset.Parse(interrupted.UpdatedUtc));
        Assert.Equal(DateTimeOffset.Parse("2026-08-23T13:00:00Z"), DateTimeOffset.Parse(interrupted.ArchivedUtc!));
    }

    [Fact]
    public void ApplyCannotBeQueuedForAutomaticRecovery()
    {
        var project = new ProjectLocator(Path.Combine(_root, "apply.fwdata"), "apply");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "apply.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var jobs = new JobRepository(database);

        Assert.Throws<InvalidOperationException>(() => jobs.Create(NewJob() with { JobId = "apply", Kind = JobKinds.Apply }));
    }

    [Fact]
    public void ThirdInterruptedAttemptIsExhaustedWithoutLosingPublishedDryRun()
    {
        var project = new ProjectLocator(Path.Combine(_root, "exhaust.fwdata"), "exhaust");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "exhaust.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var clock = new SteppedClock(DateTimeOffset.Parse("2026-08-23T12:00:00Z"));
        var jobs = new JobRepository(database, clock);
        var first = jobs.Transition(jobs.Create(NewJob() with { JobId = "exhaust" }), JobStatus.Running);
        new WorkerRecovery(jobs, clock).RecoverInterruptedJobs(clock.GetUtcNow());
        var second = jobs.Transition(jobs.ListAttempts(first.LogicalJobId).Single(x => x.Attempt == 2).JobId,
            JobStatus.Running);
        new WorkerRecovery(jobs, clock).RecoverInterruptedJobs(clock.GetUtcNow());
        var third = jobs.Transition(jobs.ListAttempts(first.LogicalJobId).Single(x => x.Attempt == 3).JobId,
            JobStatus.Running);
        third = jobs.PublishDryRun(third.JobId, "{\"dryRun\":true}", third.Version);

        var result = new WorkerRecovery(jobs, clock).RecoverInterruptedJobs(clock.GetUtcNow());
        var exhausted = jobs.Get(third.JobId)!;

        Assert.Contains(third.JobId, result.ExhaustedJobIds!);
        Assert.Equal(JobStatus.Failed, exhausted.Status);
        Assert.Equal(JobFailureCategory.Infrastructure, exhausted.FailureCategory);
        Assert.Equal("{\"dryRun\":true}", exhausted.DryRunJson);
        Assert.Equal(3, jobs.ListAttempts(first.LogicalJobId).Count);
        Assert.Empty(new WorkerRecovery(jobs, clock).RecoverInterruptedJobs(clock.GetUtcNow()).RetryJobs);
        new WorkerRecovery(jobs, clock).RecoverInterruptedJobs(clock.GetUtcNow());
        _ = second;
    }

    [Fact]
    public async Task CompetingRecoveriesExhaustAttemptThreeOnceWithoutCreatingAttemptFour()
    {
        var project = new ProjectLocator(Path.Combine(_root, "competing.fwdata"), "competing");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "competing.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var clock = new SteppedClock(DateTimeOffset.Parse("2026-08-23T12:00:00Z"));
        var jobs = new JobRepository(database, clock);
        var first = jobs.Transition(jobs.Create(NewJob() with { JobId = "competing" }), JobStatus.Running);
        new WorkerRecovery(jobs, clock).Recover();
        var second = jobs.Transition(jobs.ListAttempts(first.LogicalJobId).Single(x => x.Attempt == 2).JobId,
            JobStatus.Running);
        new WorkerRecovery(jobs, clock).Recover();
        var third = jobs.Transition(jobs.ListAttempts(first.LogicalJobId).Single(x => x.Attempt == 3).JobId,
            JobStatus.Running);
        jobs.MarkRunningInterrupted(clock.GetUtcNow());

        var left = new WorkerRecovery(new JobRepository(database, clock), clock);
        var right = new WorkerRecovery(new JobRepository(database, clock), clock);
        var results = await Task.WhenAll(Task.Run(() => left.Recover()), Task.Run(() => right.Recover()));

        var attempts = jobs.ListAttempts(first.LogicalJobId);
        Assert.Equal(3, attempts.Count);
        Assert.Equal(JobStatus.Failed, jobs.Get(third.JobId)!.Status);
        Assert.Equal(1, results.Sum(result => result.ExhaustedJobIds!.Count));
        Assert.Equal(JobStatus.Failed, jobs.ExhaustInterruptedInfrastructure(third.JobId, third.Version, clock.GetUtcNow()).Status);
        _ = second;
    }

    [Fact]
    public async Task CompetingRecoveriesStartingFromRunningCreateOneRetryWithoutThrow()
    {
        var project = new ProjectLocator(Path.Combine(_root, "running-competing.fwdata"), "running-competing");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "running-competing.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var clock = new SteppedClock(DateTimeOffset.Parse("2026-08-23T12:00:00Z"));
        var jobs = new JobRepository(database, clock);
        var running = jobs.Transition(jobs.Create(NewJob() with { JobId = "running-competing" }), JobStatus.Running);

        var left = new WorkerRecovery(new JobRepository(database, clock), clock);
        var right = new WorkerRecovery(new JobRepository(database, clock), clock);
        var results = await Task.WhenAll(Task.Run(() => left.Recover()), Task.Run(() => right.Recover()));

        var attempts = jobs.ListAttempts(running.LogicalJobId);
        Assert.Equal(2, attempts.Count);
        Assert.Equal(JobStatus.Interrupted, jobs.Get(running.JobId)!.Status);
        Assert.Equal(JobStatus.Queued, Assert.Single(attempts, job => job.Attempt == 2).Status);
        Assert.Equal(1, results.Sum(result => result.RetryJobs.Count));
        Assert.DoesNotContain(attempts, job => job.Attempt > 2);
    }

    [Fact]
    public void RecoverInterruptedJobs_WithoutConfiguredOwnership_SkipsTheSweepAndStillRequeues()
    {
        var project = new ProjectLocator(Path.Combine(_root, "no-sweep.fwdata"), "no-sweep");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "no-sweep.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var clock = new SteppedClock(DateTimeOffset.Parse("2026-08-23T12:00:00Z"));
        var jobs = new JobRepository(database, clock);
        jobs.Transition(jobs.Create(NewJob() with { JobId = "no-sweep" }), JobStatus.Running);

        var result = new WorkerRecovery(jobs, clock).RecoverInterruptedJobs(clock.GetUtcNow());

        Assert.Null(result.PanGlossCleanup);
        Assert.Single(result.RetryJobs);
    }

    [Fact]
    public void RecoverInterruptedJobs_SweepsAWorkerCrashedPanGlossWorkspaceBeforeRequeueing()
    {
        var sweepRoot = Path.Combine(_root, "sweep-owned");
        Directory.CreateDirectory(sweepRoot);
        var ownership = WorkspaceOwnership.Bootstrap(sweepRoot);
        var orphaned = PanGlossWorkspace.Create(ownership, "orphaned-attempt");
        File.WriteAllText(Path.Combine(orphaned.Root, "candidate.tsv"), "candidate");

        var project = new ProjectLocator(Path.Combine(_root, "sweep.fwdata"), "sweep");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "sweep.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var clock = new SteppedClock(DateTimeOffset.Parse("2026-08-23T12:00:00Z"));
        var jobs = new JobRepository(database, clock);
        var running = jobs.Transition(jobs.Create(NewJob() with { JobId = "sweep" }), JobStatus.Running);

        var result = new WorkerRecovery(jobs, clock, ownership).RecoverInterruptedJobs(clock.GetUtcNow());

        Assert.NotNull(result.PanGlossCleanup);
        Assert.Contains(orphaned.Root, result.PanGlossCleanup!.DeletedPaths);
        Assert.Empty(result.PanGlossCleanup.Failures);
        Assert.False(Directory.Exists(orphaned.Root));
        Assert.Contains(running.JobId, result.InterruptedJobIds);
        Assert.Single(result.RetryJobs);
    }

    [WindowsFileLockFact]
    public void RecoverInterruptedJobs_WhenAPanGlossWorkspaceFileIsLocked_ReportsADiagnosticWithoutAbortingRecovery()
    {
        var sweepRoot = Path.Combine(_root, "sweep-locked");
        Directory.CreateDirectory(sweepRoot);
        var ownership = WorkspaceOwnership.Bootstrap(sweepRoot);
        var stuck = PanGlossWorkspace.Create(ownership, "stuck-attempt");
        var lockedFile = Path.Combine(stuck.Root, "locked.bin");
        File.WriteAllText(lockedFile, "data");

        var project = new ProjectLocator(Path.Combine(_root, "locked.fwdata"), "locked");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "locked.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var clock = new SteppedClock(DateTimeOffset.Parse("2026-08-23T12:00:00Z"));
        var jobs = new JobRepository(database, clock);
        var running = jobs.Transition(jobs.Create(NewJob() with { JobId = "locked" }), JobStatus.Running);

        RecoveryResult? result = null;
        var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            var exception = Record.Exception(() =>
                result = new WorkerRecovery(jobs, clock, ownership).RecoverInterruptedJobs(clock.GetUtcNow()));
            Assert.Null(exception);
        }
        finally
        {
            lockStream.Dispose();
        }

        Assert.NotNull(result);
        Assert.NotEmpty(result!.PanGlossCleanup!.Failures);
        Assert.Contains(running.JobId, result.InterruptedJobIds);
        Assert.Single(result.RetryJobs);
        Assert.True(Directory.Exists(stuck.Root));

        var retry = PanGlossWorkspace.SweepStartup(ownership);
        Assert.Empty(retry.Failures);
        Assert.False(Directory.Exists(stuck.Root));
    }

    private static JobRecord NewJob() => new("job", "project", "dry-run", JobStatus.Queued, 1,
        "{\"proposal\":[]}", null, "2026-08-23T11:00:00Z", "2026-08-23T11:00:00Z");

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (DirectoryNotFoundException) { }
    }
}
