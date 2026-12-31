using SIL.Motif.Host;
using System.Collections.Concurrent;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>
/// Covers <see cref="SIL.Motif.Worker.WorkerRuntime.SweepOnceAsync"/>: the runner reading every Known project
/// each tick and claiming the globally first job among projects with none running, rather than draining one
/// project before looking at the next.
/// </summary>
public sealed class RunnerSweepTests : IDisposable
{
    private const string OwnerId = "sweep-test-runner";
    private readonly string _root =
        MachineScope.UniqueScratch("motif-sweep-");
    private readonly ProjectRuntimeRegistry _runtimes;
    private readonly ProjectLaneRegistry _lanes =
        new(_ => throw new InvalidOperationException("No Dry Run handler runs in this suite."));
    private readonly RunnerOptions _options;

    public RunnerSweepTests()
    {
        Directory.CreateDirectory(_root);
        _options = new RunnerOptions { Root = _root };
        var ownership = WorkspaceOwnership.Bootstrap(Path.Combine(_root, "owned"));
        var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, new Version(1, 0));
        _runtimes = new ProjectRuntimeRegistry(catalog,
            (jobs, key) => new WorkerRecoveryCoordinator(new WorkerRecovery(jobs), new WorkspaceCleaner(ownership)),
            new ProjectRuntimeActivity());
    }

    [Fact]
    public async Task TheSweepClaimsAcrossProjectsInGlobalQueueOrderRatherThanProjectByProject()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var a = SeedProject(known, "project-a");
        var b = SeedProject(known, "project-b");

        // Interleaved: a1, then b1, then a2 — project b's single job sorts between project a's two.
        SeedJob(a, "a1", queueOrder: 1.0);
        SeedJob(b, "b1", queueOrder: 2.0);
        SeedJob(a, "a2", queueOrder: 3.0);

        var order = await DrainAsync(known);

        Assert.Equal(new[] { "a1", "b1", "a2" }, order);
    }

    [Fact]
    public async Task AProjectsJobIsClaimedWhileAnotherProjectsLongJobRuns()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var live = SeedProject(known, "live-project");
        var scratch = SeedProject(known, "scratch-copy");
        SeedJob(live, "live-long", queueOrder: 1.0);
        SeedJob(live, "live-second", queueOrder: 2.0);
        SeedJob(scratch, "scratch-dry-run", queueOrder: 3.0);
        var running = new SIL.Motif.Worker.WorkerRuntime.RunningJobs();
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();
        var started = new ConcurrentQueue<string>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scratchRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var liveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task Run(JobRecord job, CancellationToken _)
        {
            started.Enqueue(job.JobId);
            if (job.JobId == "live-long") liveStarted.TrySetResult();
            if (job.JobId == "scratch-dry-run") scratchRan.TrySetResult();
            return job.JobId == "live-long" ? release.Task : Task.CompletedTask;
        }

        Task<SIL.Motif.Worker.WorkerRuntime.SweepOutcome> Sweep() =>
            SIL.Motif.Worker.WorkerRuntime.SweepOnceAsync(known, _runtimes, _lanes, _options, new FakeInvoker(),
                OwnerId, CancellationToken.None, running, activity, Run);

        try
        {
            var first = await Wait.Bound(Sweep(), "the sweep returned");
            Assert.Equal("live-long", first.JobId);

            // The live project's second job stays behind its own long job; the scratch copy's job does not.
            await Wait.Bound(liveStarted.Task, "the live project's long job started");
            var second = await Wait.Bound(Sweep(), "the sweep returned");
            Assert.Equal("scratch-dry-run", second.JobId);
            await Wait.Bound(scratchRan.Task, "the scratch copy job ran");

            var third = await Wait.Bound(Sweep(), "the sweep returned");
            Assert.Null(third.JobId);
            Assert.True(third.HasActiveWork);
            Assert.Equal(JobStatus.Queued, live.Jobs.Get("live-second")!.Status);
            Assert.Equal(new[] { "live-long", "scratch-dry-run" }, started.ToArray());
            Assert.True(activity.HasActiveWork);
        }
        finally
        {
            release.TrySetResult();
            await Wait.Bound(running.WhenAllAsync(), "the running jobs ended");
        }

        var after = await Wait.Bound(Sweep(), "the sweep returned");
        Assert.Equal("live-second", after.JobId);
        await Wait.Bound(running.WhenAllAsync(), "the running jobs ended");
    }

    [Fact]
    public async Task AJobTheRunnerStartsWaitsForTheParserAsABackgroundJob()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        SeedJob(SeedProject(known, "patient"), "patient-job", queueOrder: 1.0);
        var running = new SIL.Motif.Worker.WorkerRuntime.RunningJobs();
        SIL.Motif.Host.PanGloss.PanGlossWaiter? seen = null;

        await SIL.Motif.Worker.WorkerRuntime.SweepOnceAsync(known, _runtimes, _lanes, _options, new FakeInvoker(),
            OwnerId, CancellationToken.None, running, runClaimedAsync: (_, _) =>
            {
                seen = SIL.Motif.Host.PanGloss.PanGlossSlotWait.Waiter;
                return Task.CompletedTask;
            });
        await Wait.Bound(running.WhenAllAsync(), "the job ended");

        Assert.Equal(SIL.Motif.Host.PanGloss.PanGlossWaiter.Job, seen);
        Assert.Equal(SIL.Motif.Host.PanGloss.PanGlossWaiter.Command, SIL.Motif.Host.PanGloss.PanGlossSlotWait.Waiter);
    }

    [Fact]
    public async Task AFullRunnerLeavesTheNextJobQueuedUntilASlotFrees()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var a = SeedProject(known, "slot-a");
        var b = SeedProject(known, "slot-b");
        SeedJob(a, "a-long", queueOrder: 1.0);
        SeedJob(b, "b-waits", queueOrder: 2.0);
        var options = _options with { MaxConcurrentJobs = 1 };
        var running = new SIL.Motif.Worker.WorkerRuntime.RunningJobs();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Run(JobRecord job, CancellationToken _) => job.JobId == "a-long" ? release.Task : Task.CompletedTask;

        Task<SIL.Motif.Worker.WorkerRuntime.SweepOutcome> Sweep() =>
            SIL.Motif.Worker.WorkerRuntime.SweepOnceAsync(known, _runtimes, _lanes, options, new FakeInvoker(),
                OwnerId, CancellationToken.None, running, runClaimedAsync: Run);

        Assert.Equal("a-long", (await Sweep()).JobId);
        var full = await Sweep();
        Assert.Null(full.JobId);
        Assert.True(full.HasActiveWork);
        Assert.Equal(JobStatus.Queued, b.Jobs.Get("b-waits")!.Status);

        release.TrySetResult();
        await Wait.Bound(running.WhenAllAsync(), "the running jobs ended");
        Assert.Equal("b-waits", (await Sweep()).JobId);
        await Wait.Bound(running.WhenAllAsync(), "the running jobs ended");
    }

    [Fact]
    public async Task ARunningJobsStoreIsNeverOfferedForReleaseAndItsLeaseHoldsUntilTheJobEnds()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var busy = SeedProject(known, "busy-store");
        SeedProject(known, "quiet-store");
        SeedJob(busy, "busy-job", queueOrder: 1.0);
        var running = new SIL.Motif.Worker.WorkerRuntime.RunningJobs();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offered = new ConcurrentQueue<string>();

        var outcome = await Wait.Bound(SIL.Motif.Worker.WorkerRuntime.SweepOnceAsync(known, _runtimes, _lanes, _options,
            new FakeInvoker(), OwnerId, CancellationToken.None, running,
            runClaimedAsync: (_, _) => release.Task,
            releaseStore: key => { offered.Enqueue(key); return false; }), "the sweep returned");
        try
        {
            Assert.Equal("busy-job", outcome.JobId);
            Assert.DoesNotContain(busy.WorkspaceKey, offered);
            Assert.Equal(1, running.Count);
            // The job holds its own update lease, so an update cannot start under it.
            Assert.Null(SIL.Motif.Host.Installation.MotifUpdateGate.TryAcquireForUpdate());
            // Stopping the runner waits for the job rather than abandoning it.
            Assert.False(running.WhenAllAsync().IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }
        await Wait.Bound(running.WhenAllAsync(), "the running jobs ended");
        Assert.Equal(0, running.Count);
    }

    [Fact]
    public async Task AClaimedJobKeepsTheRunnerAliveWhileTheJobIsRunning()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var runtime = SeedProject(known, "long-job");
        SeedJob(runtime, "slow-job", queueOrder: 1.0);

        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();
        // An earlier sweep found nothing: the idle runner the initial busy state no longer covers.
        activity.Set(false);
        using var shutdown = new CancellationTokenSource();
        using var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        var idleTimeout = TimeSpan.FromSeconds(1);
        var lifetime = new WorkerLifetime(clock).RunUntilIdleAsync(
            idleTimeout, () => activity.HasActiveWork, shutdown.Token);
        await clock.WaitForTimersAsync(1);

        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sweeping = SweepRun.ToEndAsync(known, _runtimes, _lanes, _options,
            new FakeInvoker(), OwnerId, CancellationToken.None, activity, async (_, _) =>
            {
                started.TrySetResult(true);
                await release.Task;
            });

        try
        {
            await Wait.Bound(started.Task, "the sweep started");
            clock.Advance(idleTimeout);

            var nextDelayRequested = clock.WaitForTimersAsync(2);
            var observed = await Task.WhenAny(lifetime, nextDelayRequested);

            Assert.Same(nextDelayRequested, observed);
            Assert.False(lifetime.IsCompleted);
        }
        finally
        {
            release.TrySetResult(true);
            shutdown.Cancel();
            await sweeping;
            await lifetime;
        }
    }

    [Fact]
    public async Task AnOlderKnownProjectDoesNotHoldBackTheScratchCleanupOfTheOthers()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        SeedProject(known, "current");
        var older = SeedOlderProject(known, "older");
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();

        // The second sweep finds the older project backing off, which must not hold the cleanup back either.
        for (var sweep = 0; sweep < 2; sweep++)
        {
            activity.TrialScratchSwept = false;
            await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options, new FakeInvoker(), OwnerId,
                CancellationToken.None, activity);
            Assert.True(activity.TrialScratchSwept);
        }
        Assert.True(activity.IsOtherVersion(older));
    }

    [Fact]
    public void TheScratchSweepLeavesTheFoldersOfAProjectItCannotRead()
    {
        var root = Path.Combine(_root, "scratch");
        string Folder(char name, string owner)
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, new string(name, 64))).FullName;
            TrialScratchPath.Claim(folder, owner);
            return folder;
        }
        var unread = Folder('a', "unread-project");
        var gone = Folder('b', "gone-project");

        TrialScratchRetention.Sweep([], root, TimeSpan.Zero, DateTime.UtcNow.AddMinutes(1),
            new HashSet<string> { "unread-project" });

        Assert.True(Directory.Exists(unread));
        Assert.False(Directory.Exists(gone));
    }

    private string SeedOlderProject(KnownProjectRegistry known, string name)
    {
        var path = Path.Combine(_root, name, name + ".fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "private test project");
        var project = new ProjectLocator(path, name);
        using (var database = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, new Version(1, 0)).OpenOwned(project))
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"PRAGMA user_version = {MotifSchema.CurrentSchema - 1};";
            command.ExecuteNonQuery();
        }
        known.Record(ProjectWorkspaceKey.Compute(project), path, DateTimeOffset.UtcNow);
        return path;
    }

    [Fact]
    public async Task ARunnerThatHasRetiredClaimsNothingSoItsSuccessorCan()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var runtime = SeedProject(known, "retired");
        SeedJob(runtime, "late-job", queueOrder: 1.0);
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();
        activity.Set(false);
        Assert.True(activity.TryRetire());
        var ran = false;

        var outcome = await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options,
            new FakeInvoker(), OwnerId, CancellationToken.None, activity,
            (_, _) => { ran = true; return Task.CompletedTask; });

        Assert.Null(outcome.JobId);
        Assert.False(ran);
        // Queued, not cancelled: the runner its enqueue kicked takes it once this one lets go of the mutex.
        Assert.Equal(JobStatus.Queued, runtime.Jobs.Get("late-job")!.Status);
    }

    [Fact]
    public async Task ARunnerCannotRetireWhileASweepIsStillScanning()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var runtime = SeedProject(known, "slow-scan");
        SeedJob(runtime, "late-job", queueOrder: 1.0);
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();
        activity.Set(false);
        var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = false;

        var sweeping = SweepRun.ToEndAsync(known, _runtimes, _lanes, _options,
            new FakeInvoker(), OwnerId, CancellationToken.None, activity,
            (_, _) => { ran = true; return Task.CompletedTask; },
            async () => { scanned.TrySetResult(); await release.Task; });
        bool retiredMidScan;
        try
        {
            await Wait.Bound(scanned.Task, "the scan began");
            retiredMidScan = activity.TryRetire();
        }
        finally
        {
            release.TrySetResult();
        }
        var outcome = await Wait.Bound(sweeping, "the sweep finished");

        // Retiring here would decline the claim after a successor gave up waiting for the mutex.
        Assert.False(retiredMidScan);
        Assert.Equal("late-job", outcome.JobId);
        Assert.True(ran);
    }

    [Fact]
    public async Task AnIdleTimeoutThatExpiresMidScanRetiresOnlyOnceTheScanEnds()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        SeedProject(known, "idle-scan");
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();
        activity.Set(false);
        var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var shutdown = new CancellationTokenSource();

        var sweeping = SweepRun.ToEndAsync(known, _runtimes, _lanes, _options,
            new FakeInvoker(), OwnerId, CancellationToken.None, activity,
            scannedAsync: async () => { scanned.TrySetResult(); await release.Task; });
        using var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        var idleTimeout = TimeSpan.FromMilliseconds(50);
        Task retiring;
        try
        {
            await Wait.Bound(scanned.Task, "the scan began");
            retiring = SIL.Motif.Worker.WorkerRuntime.RunUntilRetiredAsync(new WorkerLifetime(clock),
                idleTimeout, activity, shutdown.Token);

            // Idle timeouts pass while the scan is held; none of them may retire the runner.
            for (var timeout = 1; timeout <= 3; timeout++)
            {
                await clock.WaitForTimersAsync(timeout);
                clock.Advance(idleTimeout);
                await clock.WaitForTimersAsync(timeout + 1);
                Assert.False(retiring.IsCompleted);
            }
        }
        finally
        {
            release.TrySetResult();
        }
        await Wait.Bound(sweeping, "the sweep finished");

        // The first idle period after the scan only restarts the timer; the next one retires the runner.
        await Wait.UntilAsync(() => { clock.Advance(idleTimeout); return retiring.IsCompleted; },
            "the runner retired once the scan ended");
        Assert.False(activity.TryBeginSweep());
    }

    [Fact]
    public async Task AnIdleRunnerRetiresAtOnceWhenAnUpdateAsksItToExit()
    {
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();
        activity.Set(false);
        using var shutdown = new CancellationTokenSource();

        await Wait.Bound(SIL.Motif.Worker.WorkerRuntime.RunUntilRetiredAsync(new WorkerLifetime(), TimeSpan.FromMinutes(10),
            activity, shutdown.Token, retirementRequested: () => true), "the idle runner retired");

        Assert.False(activity.TryBeginSweep());
    }

    [Fact]
    public async Task ABusyRunnerIgnoresAnUpdatesRequestToExit()
    {
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();
        activity.Set(true);
        using var shutdown = new CancellationTokenSource();

        using var clock = new SteppedClock(DateTimeOffset.UnixEpoch);

        var retiring = SIL.Motif.Worker.WorkerRuntime.RunUntilRetiredAsync(new WorkerLifetime(clock),
            TimeSpan.FromMinutes(10), activity, shutdown.Token, retirementRequested: () => true);

        // Each pass finds the runner busy and waits one poll interval, so the poll timers keep coming.
        for (var poll = 1; poll <= 3; poll++)
        {
            await clock.WaitForTimersAsync(poll);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.False(retiring.IsCompleted);
        }
        Assert.True(activity.TryBeginSweep());
        shutdown.Cancel();
        await Wait.Bound(retiring, "the runner retired");
    }

    [Fact]
    public async Task AMachineDatabaseFileDeletedBetweenSweepsFailsTheSweepAsAMachineDatabaseLoss()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        SeedProject(known, "file-lost");
        // Unpooled connections are all closed between sweeps, so the file deletes as a user's root would.
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            File.Delete(machine.FullPath + suffix);

        var failure = await Assert.ThrowsAsync<IOException>(() => SweepRun.ToEndAsync(known,
            _runtimes, _lanes, _options, new FakeInvoker(), OwnerId, CancellationToken.None));

        Assert.Contains("machine database", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AMachineDatabaseMissingItsKnownProjectsTableFailsTheSweepAsAMachineDatabaseLoss()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        using (var connection = machine.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DROP TABLE KnownProjects;";
            command.ExecuteNonQuery();
        }

        var failure = await Assert.ThrowsAsync<IOException>(() => SweepRun.ToEndAsync(known,
            _runtimes, _lanes, _options, new FakeInvoker(), OwnerId, CancellationToken.None));

        Assert.Contains("machine database", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ASweepThatBeginsAfterShutdownClaimsNothing()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var runtime = SeedProject(known, "shut-down");
        SeedJob(runtime, "late-job", queueOrder: 1.0);
        using var shutdown = new CancellationTokenSource();
        shutdown.Cancel();

        var outcome = await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options,
            new FakeInvoker(), OwnerId, shutdown.Token, runClaimedAsync: (_, _) => Task.CompletedTask);

        Assert.Null(outcome.JobId);
        Assert.Equal(JobStatus.Queued, runtime.Jobs.Get("late-job")!.Status);
    }

    [Fact]
    public async Task ARunnerWithNoWorkOfItsOwnYieldsToAJobPinnedToAnotherParser()
    {
        var oldParser = FakeParser.CopyReportingVersion(Path.Combine(_root, "old-parser"), "0.8.6");
        var newParser = FakeParser.CopyReportingVersion(Path.Combine(_root, "new-parser"), "0.8.8");
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var runtime = SeedProject(known, "pinned");
        runtime.Jobs.Create("trial-for-new", runtime.WorkspaceKey, "probe", JobParserPin.Stamp("{}", newParser),
            JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();

        var stale = await SweepRun.ToEndAsync(known, _runtimes, _lanes,
            _options with { ParserPath = oldParser }, new FakeInvoker(), OwnerId, CancellationToken.None, activity,
            runClaimedAsync: (_, _) => Task.CompletedTask);

        Assert.Null(stale.JobId);
        Assert.False(stale.HasActiveWork);
        Assert.True(stale.YieldToOtherParser);
        Assert.True(activity.YieldRequested);
        Assert.Equal(JobStatus.Queued, runtime.Jobs.Get("trial-for-new")!.Status);

        var current = await SweepRun.ToEndAsync(known, _runtimes, _lanes,
            _options with { ParserPath = newParser }, new FakeInvoker(), OwnerId, CancellationToken.None,
            runClaimedAsync: (_, _) => Task.CompletedTask);

        Assert.Equal("trial-for-new", current.JobId);
        Assert.False(current.YieldToOtherParser);
        Assert.Equal(JobStatus.Running, runtime.Jobs.Get("trial-for-new")!.Status);
    }

    [Fact]
    public async Task ARunnerWithWorkOfItsOwnDoesNotYieldWhileAJobWaitsForAnotherParser()
    {
        var oldParser = FakeParser.CopyReportingVersion(Path.Combine(_root, "old-parser"), "0.8.6");
        var newParser = FakeParser.CopyReportingVersion(Path.Combine(_root, "new-parser"), "0.8.8");
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var runtime = SeedProject(known, "mixed");
        runtime.Jobs.Create("foreign", runtime.WorkspaceKey, "probe", JobParserPin.Stamp("{}", newParser),
            JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));
        runtime.Jobs.Create("own", runtime.WorkspaceKey, "probe", JobParserPin.Stamp("{}", oldParser),
            JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));

        var outcome = await SweepRun.ToEndAsync(known, _runtimes, _lanes,
            _options with { ParserPath = oldParser }, new FakeInvoker(), OwnerId, CancellationToken.None,
            runClaimedAsync: (_, _) => Task.CompletedTask);

        Assert.Equal("own", outcome.JobId);
        Assert.False(outcome.YieldToOtherParser);
        Assert.Equal(JobStatus.Queued, runtime.Jobs.Get("foreign")!.Status);
    }

    [Fact]
    public async Task AYieldingRunnerHandsTheOldestPinnedJobToARunnerForItsParser()
    {
        var oldParser = FakeParser.CopyReportingVersion(Path.Combine(_root, "old-parser"), "0.8.6");
        var parserA = FakeParser.CopyReportingVersion(Path.Combine(_root, "parser-a"), "0.8.8");
        var parserB = FakeParser.CopyReportingVersion(Path.Combine(_root, "parser-b"), "0.8.9");
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var runtime = SeedProject(known, "handover");
        var now = DateTimeOffset.UtcNow;
        runtime.Jobs.Create("later-for-b", runtime.WorkspaceKey, "probe", JobParserPin.Stamp("{}", parserB),
            JobTimestamp.FormatUtc(now));
        runtime.Jobs.Create("earlier-for-a", runtime.WorkspaceKey, "probe", JobParserPin.Stamp("{}", parserA),
            JobTimestamp.FormatUtc(now.AddSeconds(-30)));
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();

        var stale = await SweepRun.ToEndAsync(known, _runtimes, _lanes,
            _options with { ParserPath = oldParser }, new FakeInvoker(), OwnerId, CancellationToken.None, activity,
            runClaimedAsync: (_, _) => Task.CompletedTask);

        Assert.True(activity.YieldRequested);
        Assert.Equal(new ParserHandover(Path.GetFullPath(parserA), runtime.Project.FullFwDataPath), stale.Handover);
        Assert.Equal(stale.Handover, activity.Handover);

        (string Executable, IReadOnlyList<string> Arguments)? spawned = null;
        using var _hook1 = ParserHandoverLauncher.SpawnOverride.Set((executable, arguments) => spawned = (executable, arguments));
        ParserHandoverLauncher.Start(_options with { OwnerNamespace = "ns" }, stale.Handover!,
            _ => { });
        Assert.NotNull(spawned);
        var started = RunnerOptions.Read(spawned!.Value.Arguments.ToArray());
        Assert.Equal(Path.GetFullPath(parserA), started.ParserPath);
        Assert.Equal(_options.Root, started.Root);
        Assert.Equal("ns", started.OwnerNamespace);
        Assert.Equal(runtime.Project.FullFwDataPath, started.WakeProjectPath);

        var successor = await SweepRun.ToEndAsync(known, _runtimes, _lanes, started,
            new FakeInvoker(), OwnerId, CancellationToken.None, runClaimedAsync: (_, _) => Task.CompletedTask);

        Assert.Equal("earlier-for-a", successor.JobId);
        Assert.True(successor.HasActiveWork);
        Assert.False(successor.YieldToOtherParser);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AJobPinnedToAParserDeletedOrRebuiltAfterTheEnqueueFailsWithTheParserUnavailableCode(
        bool rebuilt)
    {
        var oldParser = FakeParser.CopyReportingVersion(Path.Combine(_root, "old-parser"), "0.8.6");
        var pinned = FakeParser.CopyReportingVersion(Path.Combine(_root, "pinned-parser"), "0.8.8");
        FakeParser.ReadVersion(pinned);
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var runtime = SeedProject(known, "stranded");
        runtime.Jobs.Create("stranded-trial", runtime.WorkspaceKey, "probe", JobParserPin.Stamp("{}", pinned),
            JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));
        File.Delete(pinned);
        if (rebuilt)
        {
            File.Copy(oldParser, pinned);
            File.AppendAllText(pinned, "rebuilt");
        }
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();

        var outcome = await SweepRun.ToEndAsync(known, _runtimes, _lanes,
            _options with { ParserPath = oldParser }, new FakeInvoker(), OwnerId, CancellationToken.None, activity,
            runClaimedAsync: (_, _) => Task.CompletedTask);

        var failed = _runtimes.GetOrOpen(runtime.Project).Jobs.Get("stranded-trial")!;
        Assert.Equal(JobStatus.Failed, failed.Status);
        Assert.Equal(JobFailureCategory.Infrastructure, failed.FailureCategory);
        using var result = System.Text.Json.JsonDocument.Parse(failed.ResultJson!);
        Assert.Equal("job.parser-unavailable", result.RootElement.GetProperty("code").GetString());
        var message = result.RootElement.GetProperty("message").GetString()!;
        Assert.Contains("0.8.8", message);
        Assert.Contains(Path.GetFullPath(pinned), message);
        Assert.Contains("Run the Trial again", message);
        Assert.False(outcome.HasActiveWork);
        Assert.False(outcome.YieldToOtherParser);
        Assert.False(activity.YieldRequested);
    }

    [Fact]
    public async Task ARunningJobWithAnExpiredLeasePinnedToAVanishedParserIsFailedToo()
    {
        var oldParser = FakeParser.CopyReportingVersion(Path.Combine(_root, "old-parser"), "0.8.6");
        var pinned = FakeParser.CopyReportingVersion(Path.Combine(_root, "pinned-parser"), "0.8.8");
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var runtime = SeedProject(known, "expired");
        runtime.Jobs.Create("orphan", runtime.WorkspaceKey, "probe", JobParserPin.Stamp("{}", pinned),
            JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));
        var claimed = new JobClaims(runtime.Database, parserKey: ParserIdentity.KeyOf(pinned))
            .Claim(runtime.WorkspaceKey, "dead-runner", JobTimestamp.FormatUtc(DateTimeOffset.UtcNow),
                TimeSpan.FromMilliseconds(1))!;
        Assert.Equal(JobStatus.Running, runtime.Jobs.Get(claimed.JobId)!.Status);
        File.Delete(pinned);
        Wait.Until(() => DateTimeOffset.Parse(runtime.Jobs.Get(claimed.JobId)!.LeaseUntilUtc!) <= DateTimeOffset.UtcNow,
            "the one-millisecond lease expired");
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();

        var outcome = await SweepRun.ToEndAsync(known, _runtimes, _lanes,
            _options with { ParserPath = oldParser }, new FakeInvoker(), OwnerId, CancellationToken.None, activity,
            runClaimedAsync: (_, _) => Task.CompletedTask);

        var failed = _runtimes.GetOrOpen(runtime.Project).Jobs.Get("orphan")!;
        Assert.Equal(JobStatus.Failed, failed.Status);
        Assert.Contains("job.parser-unavailable", failed.ResultJson);
        Assert.False(outcome.HasActiveWork);
        Assert.False(activity.YieldRequested);
    }

    [Theory]
    [InlineData("/usr/share/dotnet/dotnet", "/app/SIL.Motif.Worker.dll", "/usr/share/dotnet/dotnet", "/app/SIL.Motif.Worker.dll")]
    [InlineData("/app/SIL.Motif.Worker", "/app/SIL.Motif.Worker.dll", "/app/SIL.Motif.Worker", null)]
    public void ARunnerStartedThroughTheDotnetHostIsRestartedThroughIt(string processPath, string entry,
        string executable, string? prefix)
    {
        var command = ParserHandoverLauncher.Command(processPath, entry);

        Assert.Equal(executable, command.Executable);
        Assert.Equal(prefix is null ? [] : new[] { prefix }, command.Prefix);
    }

    [Fact]
    public async Task ARunnerCannotRetireOnceASweepHasBegunToClaim()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var runtime = SeedProject(known, "claiming");
        SeedJob(runtime, "claimed-job", queueOrder: 1.0);
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();
        activity.Set(false);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var sweeping = SweepRun.ToEndAsync(known, _runtimes, _lanes, _options,
            new FakeInvoker(), OwnerId, CancellationToken.None, activity, async (_, _) =>
            {
                started.TrySetResult(true);
                await release.Task;
            });
        try
        {
            await Wait.Bound(started.Task, "the sweep started");

            Assert.False(activity.TryRetire());
        }
        finally
        {
            release.TrySetResult(true);
            await sweeping;
        }
    }

    [Fact]
    public async Task AKnownProjectWhoseFwdataWasDeletedIsForgottenAndDoesNotBreakTheSweep()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var missingPath = Path.Combine(_root, "missing.fwdata");
        known.Record(FakeWorkspaceKey(missingPath), missingPath, DateTimeOffset.UtcNow);
        var present = SeedProject(known, "still-here");
        SeedJob(present, "job-1", queueOrder: 1.0);

        var order = await DrainAsync(known);

        Assert.Equal(new[] { "job-1" }, order);
        Assert.DoesNotContain(known.List(), record => record.FullFwDataPath == missingPath);
    }

    [Fact]
    public async Task AKnownProjectWhosePairedDatabaseCannotBeOpenedIsSkippedRatherThanForgotten()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var corruptPath = Path.Combine(_root, "corrupt.fwdata");
        File.WriteAllText(corruptPath, "placeholder");
        var corruptDatabasePath = ProjectDatabaseCatalog.DatabasePathFor(
            new ProjectLocator(corruptPath, Path.GetFileNameWithoutExtension(corruptPath)));
        File.WriteAllBytes(corruptDatabasePath, new byte[] { 1, 2, 3, 4 });
        var corruptKey = FakeWorkspaceKey(corruptPath);
        known.Record(corruptKey, corruptPath, DateTimeOffset.UtcNow);

        var healthy = SeedProject(known, "healthy");
        SeedJob(healthy, "job-1", queueOrder: 1.0);

        var order = await DrainAsync(known);

        Assert.Equal(new[] { "job-1" }, order);
        // Logged, not forgotten: a corrupt store silently vanishing would leave queued work with no explanation.
        Assert.Contains(known.List(), record => record.WorkspaceKey == corruptKey);
    }

    [Fact]
    public async Task AProjectDatabaseBusyForOneSweepIsSkippedWhileHealthyProjectsContinue()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var busy = SeedProject(known, "busy-once");
        var healthy = SeedProject(known, "healthy-after-busy");
        SeedJob(busy, "busy-job", queueOrder: 1.0);
        SeedJob(healthy, "healthy-job", queueOrder: 2.0);
        var failedOnce = false;
        var warnings = new List<string>();

        var outcome = await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options,
            new FakeInvoker(), OwnerId, CancellationToken.None,
            runClaimedAsync: (_, _) => Task.CompletedTask,
            listActive: runtime =>
            {
                if (runtime.WorkspaceKey == busy.WorkspaceKey && !failedOnce)
                {
                    failedOnce = true;
                    throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5);
                }
                return runtime.Jobs.ListActive(runtime.WorkspaceKey);
            },
            reportWarning: warnings.Add);

        Assert.Equal("healthy-job", outcome.JobId);
        Assert.Equal(JobStatus.Queued, busy.Jobs.Get("busy-job")!.Status);
        Assert.Equal(JobStatus.Running, healthy.Jobs.Get("healthy-job")!.Status);
        Assert.Contains(warnings, warning => warning.Contains(busy.Project.FullFwDataPath, StringComparison.Ordinal) &&
            warning.Contains("database is locked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AKnownProjectWhoseStoreStorageIsUnavailableIsRetriedNotReportedCorruptAndOtherProjectsStillRun()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var healthy = SeedProject(known, "outage-healthy");
        SeedJob(healthy, "healthy-job", queueOrder: 2.0);
        var outagePath = Path.Combine(_root, "outage-project.fwdata");
        File.WriteAllText(outagePath, "placeholder");
        var outage = new ProjectLocator(outagePath, "outage-project");
        known.Record(ProjectWorkspaceKey.Compute(outage), outagePath, DateTimeOffset.UtcNow);
        string storePath;
        using (var first = new ProjectRuntimeRegistry(
                   new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, new Version(1, 0)),
                   (jobs, key) => new WorkerRecoveryCoordinator(new WorkerRecovery(jobs),
                       new WorkspaceCleaner(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "owned-outage")))),
                   new ProjectRuntimeActivity()))
            storePath = first.GetOrOpen(outage).Database.FullPath;
        var warnings = new List<string>();
        using (TestPoints.StorageUnavailable.Set(storePath))
        {
            var outcome = await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options,
                new FakeInvoker(), OwnerId, CancellationToken.None,
                runClaimedAsync: (_, _) => Task.CompletedTask, reportWarning: warnings.Add);

            Assert.Equal("healthy-job", outcome.JobId);
            var warning = Assert.Single(warnings);
            Assert.Contains("unavailable", warning, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("retried", warning, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("corrupt", warning, StringComparison.OrdinalIgnoreCase);
        }

        var recovered = new List<string>();
        await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options,
            new FakeInvoker(), OwnerId, CancellationToken.None,
            runClaimedAsync: (_, _) => Task.CompletedTask, reportWarning: recovered.Add);
        Assert.Empty(recovered);
    }

    [Fact]
    public async Task AProjectWithNoActiveJobIsReleasedAtTheEndOfTheSweepSoAnExclusiveStoreLeaseCanBeTaken()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var idle = SeedProject(known, "idle-project");
        var key = idle.WorkspaceKey;
        var leasePath = idle.Database.FullPath + ".use.lock";

        await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options,
            new FakeInvoker(), OwnerId, CancellationToken.None, runClaimedAsync: (_, _) => Task.CompletedTask);

        Assert.False(_runtimes.TryGet(key, out _));
        using var exclusive = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.Read, FileShare.None, 1,
            FileOptions.None);
    }

    [Fact]
    public async Task AProjectWithAnActiveJobKeepsItsStoreOpenAfterTheSweep()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var busy = SeedProject(known, "busy-project");
        SeedJob(busy, "busy-job", queueOrder: 1.0);

        await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options,
            new FakeInvoker(), OwnerId, CancellationToken.None, runClaimedAsync: (_, _) => Task.CompletedTask);

        Assert.True(_runtimes.TryGet(busy.WorkspaceKey, out _));
    }

    [Fact]
    public async Task AKnownProjectThatFailsToBeSweptThreeSweepsInARowNoLongerKeepsTheRunnerAlive()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var broken = SeedProject(known, "broken-project");
        using var clock = new SteppedClock(DateTimeOffset.UtcNow);
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity(clock: clock);
        var warnings = new List<string>();
        var outcomes = new List<bool>();

        for (var sweep = 0; sweep < 4; sweep++)
        {
            var outcome = await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options,
                new FakeInvoker(), OwnerId, CancellationToken.None, activity,
                runClaimedAsync: (_, _) => Task.CompletedTask,
                listActive: _ => throw new Microsoft.Data.Sqlite.SqliteException("schema is newer", 1),
                reportWarning: warnings.Add);
            outcomes.Add(outcome.HasActiveWork);
            clock.Advance(SIL.Motif.Worker.WorkerRuntime.SweepActivity.MaxTransientBackoff);
        }

        Assert.Equal(new[] { true, true, false, false }, outcomes);
        Assert.Single(warnings, warning => warning.Contains(broken.Project.FullFwDataPath,
            StringComparison.Ordinal));
        Assert.False(activity.HasActiveWork);
    }

    [Fact]
    public async Task AProjectThatRecoversBetweenFailuresStartsItsFailureCountOver()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        SeedProject(known, "flaky-project");
        using var clock = new SteppedClock(DateTimeOffset.UtcNow);
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity(TimeSpan.Zero, clock: clock);
        var failing = new[] { true, true, false, true, true };
        var outcomes = new List<bool>();

        foreach (var fail in failing)
        {
            var outcome = await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options,
                new FakeInvoker(), OwnerId, CancellationToken.None, activity,
                runClaimedAsync: (_, _) => Task.CompletedTask,
                listActive: runtime => fail
                    ? throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5)
                    : runtime.Jobs.ListActive(runtime.WorkspaceKey),
                reportWarning: _ => { });
            outcomes.Add(outcome.HasActiveWork);
            clock.Advance(SIL.Motif.Worker.WorkerRuntime.SweepActivity.MaxTransientBackoff);
        }

        Assert.Equal(new[] { true, true, false, true, true }, outcomes);
    }

    [Trait("Quarantine", "#417")]
    [RequiresNonWindowsFact]
    public void AnIdleRuntimeWhoseStoreFileWasDeletedAndRecreatedIsReplacedByOneOpenOnTheNewFile()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var stale = SeedProject(known, "rerun-project");
        var path = stale.Database.FullPath;
        var project = stale.Project;
        // Dropping this store's pool frees the old inode for reuse, which is the case this test covers.
        StoreFiles.Quiesce(path);
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(path + suffix)) File.Delete(path + suffix);
        using (var second = new ProjectRuntimeRegistry(
                   new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, new Version(1, 0)),
                   (jobs, key) => new WorkerRecoveryCoordinator(new WorkerRecovery(jobs),
                       new WorkspaceCleaner(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "owned-second")))),
                   new ProjectRuntimeActivity()))
            second.GetOrOpen(project);

        var fresh = _runtimes.GetOrOpen(project);

        Assert.NotSame(stale, fresh);
        Assert.Equal(ProjectRuntimeAdmission.Disposed, stale.Admission);
        Assert.False(fresh.StoreFileReplaced);
    }

    [RequiresNonWindowsFact]
    public void ARuntimeWithAnActiveJobIsNotDroppedWhenItsStoreFileIsReplaced()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var busy = SeedProject(known, "rerun-busy");
        SeedJob(busy, "keep-me", queueOrder: 1.0);
        var path = busy.Database.FullPath;
        // The open runtime keeps the old file alive, so the new one cannot reuse its inode.
        File.Move(path, path + ".old");
        File.WriteAllText(path, "not the same file");
        Assert.True(busy.StoreFileReplaced);

        Assert.Same(busy, _runtimes.GetOrOpen(busy.Project));
    }

    [Fact]
    public async Task AThrowingStoreReleaseIsReportedAndStillLetsTheSweepEndAndTheRunnerRetire()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        SeedProject(known, "release-throws");
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();
        var warnings = new List<string>();

        await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options, new FakeInvoker(),
            OwnerId, CancellationToken.None, activity, reportWarning: warnings.Add,
            releaseStore: _ => throw new AggregateException(new IOException("dispose failed")));

        Assert.Contains(warnings, warning => warning.Contains("could not be released", StringComparison.Ordinal));
        Assert.True(activity.TryRetire());
    }

    [Fact]
    public async Task WhileAJobRunsTheStoresOfTheOtherProjectsAreAlreadyReleased()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var running = SeedProject(known, "long-job");
        var other = SeedProject(known, "other-idle");
        SeedJob(running, "long", queueOrder: 1.0);
        var otherLease = other.Database.FullPath + ".use.lock";
        var otherKey = other.WorkspaceKey;
        var runningKey = running.WorkspaceKey;
        var otherReleased = false;
        var runningKept = false;

        await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options, new FakeInvoker(),
            OwnerId, CancellationToken.None, runClaimedAsync: (_, _) =>
            {
                otherReleased = !_runtimes.TryGet(otherKey, out _);
                using var exclusive = new FileStream(otherLease, FileMode.OpenOrCreate, FileAccess.Read,
                    FileShare.None, 1, FileOptions.None);
                runningKept = _runtimes.TryGet(runningKey, out _);
                return Task.CompletedTask;
            });

        Assert.True(otherReleased);
        Assert.True(runningKept);
    }

    [Fact]
    public async Task AnIdleStoreIsNotReopenedUntilItsFilesChange()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var idle = SeedProject(known, "quiet-project");
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity(TimeSpan.FromMinutes(5));
        var opened = 0;
        var countedThisSweep = false;
        Func<ProjectRuntime, IReadOnlyList<JobRecord>> countOpens = runtime =>
        {
            if (!countedThisSweep) opened++;
            countedThisSweep = true;
            return runtime.Jobs.ListActive(runtime.WorkspaceKey);
        };
        Task<SIL.Motif.Worker.WorkerRuntime.SweepOutcome> Sweep()
        {
            countedThisSweep = false;
            return SweepRun.ToEndAsync(known, _runtimes, _lanes, _options,
                new FakeInvoker(), OwnerId, CancellationToken.None, activity,
                runClaimedAsync: (_, _) => Task.CompletedTask, listActive: countOpens);
        }

        await Sweep();
        await Sweep();
        await Sweep();
        Assert.Equal(1, opened);

        SeedJob(_runtimes.GetOrOpen(idle.Project), "arrives", queueOrder: 1.0);
        var outcome = await Sweep();

        Assert.Equal(2, opened);
        Assert.Equal("arrives", outcome.JobId);
    }

    [Fact]
    public async Task AnIdleStoreIsRevisitedOnceTheRevisitIntervalHasPassed()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        SeedProject(known, "revisited-project");
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity(TimeSpan.Zero);
        var opened = 0;

        for (var sweep = 0; sweep < 3; sweep++)
        {
            var counted = false;
            await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options,
                new FakeInvoker(), OwnerId, CancellationToken.None, activity,
                listActive: runtime =>
                {
                    if (!counted) opened++;
                    counted = true;
                    return runtime.Jobs.ListActive(runtime.WorkspaceKey);
                });
        }

        Assert.Equal(3, opened);
    }

    [Fact]
    public void ACompactionHoldKeepsTheStoreOpenUntilItIsDisposedThenReleasesIt()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var project = SeedProject(known, "compacting-project");
        var key = project.WorkspaceKey;
        var record = known.List().Single(entry => entry.WorkspaceKey == key);
        _runtimes.TryReleaseIfIdle(key);

        var hold = SIL.Motif.Worker.WorkerRuntime.OpenForCompaction(_runtimes, record, CancellationToken.None);

        Assert.NotNull(hold);
        Assert.False(_runtimes.TryReleaseIfIdle(key));
        Assert.True(_runtimes.TryGet(key, out _));
        hold!.Dispose();
        Assert.False(_runtimes.TryGet(key, out _));
    }

    [Fact]
    public void CompactingEveryKnownStoreVisitsReleasedStoresAndDisposesEachHold()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var first = SeedProject(known, "compact-a");
        SeedProject(known, "compact-b");
        _runtimes.TryReleaseIfIdle(first.WorkspaceKey);
        var disposed = 0;

        var visited = SIL.Motif.Worker.WorkerRuntime.CompactOpenStores(known,
            record => SIL.Motif.Worker.WorkerRuntime.OpenForCompaction(_runtimes, record, CancellationToken.None) is
                { } hold
                ? new SIL.Motif.Worker.WorkerRuntime.CompactionHold(hold.Database,
                    new Disposer(() => { disposed++; hold.Dispose(); }))
                : null,
            CancellationToken.None);

        Assert.Equal(2, visited);
        Assert.Equal(2, disposed);
    }

    [Fact]
    public async Task ARunnerKnowingMoreProjectsThanItKeepsOpenCleansScratchAndRunsAQueuedJob()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        SeedJob(SeedProject(known, "many-0"), "queued-job", queueOrder: 1.0);
        for (var index = 1; index < ProjectRuntimeRegistry.MaxOpenRuntimes + 2; index++)
            SeedProject(known, "many-" + index);
        var orphan = Directory.CreateDirectory(TrialScratchPath.ForJob("orphan-" + Guid.NewGuid())).FullName;
        Directory.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddDays(-2));
        var warnings = new List<string>();

        var outcome = await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options, new FakeInvoker(), OwnerId,
            CancellationToken.None, runClaimedAsync: (_, _) => Task.CompletedTask, reportWarning: warnings.Add);

        Assert.Equal("queued-job", outcome.JobId);
        Assert.False(Directory.Exists(orphan));
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task AKnownProjectWithADifferentLocatorIsWarnedOnceAndSkippedUntilItsFilesChange()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var original = Path.Combine(_root, "original.fwdata");
        var moved = Path.Combine(_root, "moved.fwdata");
        File.WriteAllText(original, "placeholder");
        File.WriteAllText(moved, "placeholder");
        var originalProject = new ProjectLocator(original, "original");
        var movedProject = new ProjectLocator(moved, "moved");
        var movedStore = ProjectDatabaseCatalog.DatabasePathFor(movedProject);
        using (var db = MotifDatabase.OpenOwned(movedStore, movedProject, MotifSchema.CurrentSchema, new Version(1, 0)))
        {
            _ = db.FullPath;
        }
        var originalStore = ProjectDatabaseCatalog.DatabasePathFor(originalProject);
        Directory.CreateDirectory(Path.GetDirectoryName(originalStore)!);
        File.Copy(movedStore, originalStore, overwrite: true);
        known.Record(ProjectWorkspaceKey.Compute(originalProject), original, DateTimeOffset.UtcNow);
        using var clock = new SteppedClock(DateTimeOffset.UtcNow);
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity(clock: clock);
        var warnings = new List<string>();

        var first = await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options, new FakeInvoker(), OwnerId,
            CancellationToken.None, activity, reportWarning: warnings.Add);
        clock.Advance(TimeSpan.FromMinutes(10));
        var second = await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options, new FakeInvoker(), OwnerId,
            CancellationToken.None, activity, reportWarning: warnings.Add);
        var third = await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options, new FakeInvoker(), OwnerId,
            CancellationToken.None, activity, reportWarning: warnings.Add);

        Assert.False(first.HasActiveWork);
        Assert.False(second.HasActiveWork);
        Assert.False(third.HasActiveWork);
        var single = Assert.Single(warnings);
        Assert.Contains("different project locator", single, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("will not be retried until the project or store file changes", single, StringComparison.Ordinal);

        // Replacing the mismatched store with one registered to this project makes the next sweep succeed.
        File.Delete(originalStore);
        File.WriteAllText(original, "updated-placeholder");
        var recovered = await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options, new FakeInvoker(), OwnerId,
            CancellationToken.None, activity, reportWarning: warnings.Add);
        Assert.False(recovered.HasActiveWork);
        Assert.Single(warnings);
    }

    [Fact]
    public void TransientSweepFailuresBackOffDeduplicateWarningsAndReportSuppressedCountOnRecovery()
    {
        using var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity(clock: clock);
        var path = Path.Combine(_root, "transient.fwdata");
        var store = Path.Combine(_root, "transient.motif.db");
        var warnings = new List<string>();
        var boom = new IOException("temporary lock");

        var failed = new HashSet<string>(StringComparer.Ordinal);
        activity.RecordProjectFailure(path, "be swept", store, boom, failed, warnings.Add);
        Assert.Single(warnings);
        Assert.True(activity.ShouldSkipFailure(path, store));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(activity.ShouldSkipFailure(path, store));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(activity.ShouldSkipFailure(path, store));

        failed = new HashSet<string>(StringComparer.Ordinal);
        activity.RecordProjectFailure(path, "be swept", store, boom, failed, warnings.Add);
        Assert.Single(warnings);
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.True(activity.ShouldSkipFailure(path, store));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(activity.ShouldSkipFailure(path, store));

        // Next sweep succeeds, so the suppressed count is reported and backoff is cleared.
        activity.ForgetRecoveredProjects([], [], warnings.Add);
        Assert.Equal(2, warnings.Count);
        Assert.Contains("1 suppressed duplicate warning(s)", warnings[1], StringComparison.Ordinal);
        Assert.False(activity.ShouldSkipFailure(path, store));
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private ProjectRuntime SeedProject(KnownProjectRegistry known, string identity)
    {
        var path = Path.Combine(_root, identity + ".fwdata");
        File.WriteAllText(path, "placeholder");
        var project = new ProjectLocator(path, identity);
        known.Record(ProjectWorkspaceKey.Compute(project), path, DateTimeOffset.UtcNow);
        return _runtimes.GetOrOpen(project);
    }

    private static void SeedJob(ProjectRuntime runtime, string jobId, double queueOrder)
    {
        runtime.Jobs.Create(jobId, runtime.WorkspaceKey, "probe", "{}",
            JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));
        using var connection = runtime.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Jobs SET QueueOrder = $order WHERE JobId = $id;";
        command.Parameters.AddWithValue("$order", queueOrder);
        command.Parameters.AddWithValue("$id", jobId);
        command.ExecuteNonQuery();
    }

    private static string FakeWorkspaceKey(string fwDataPath) =>
        ProjectWorkspaceKey.Compute(new ProjectLocator(fwDataPath, Path.GetFileNameWithoutExtension(fwDataPath)));

    /// Repeatedly ticks the sweep — exactly what the runner's own loop does — until nothing is claimable.
    private async Task<IReadOnlyList<string>> DrainAsync(KnownProjectRegistry known)
    {
        var invoker = new FakeInvoker();
        var claimed = new List<string>();
        var guard = 0;
        while (true)
        {
            var outcome = await SweepRun.ToEndAsync(known, _runtimes, _lanes, _options,
                invoker, OwnerId, CancellationToken.None);
            if (outcome.JobId is not { } next) break;
            claimed.Add(next);
            if (++guard > 50) throw new InvalidOperationException("The sweep did not converge.");
        }
        return claimed;
    }

    public void Dispose()
    {
        _runtimes.Dispose();
        _lanes.Dispose();
        try { Directory.Delete(_root, true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }
}
