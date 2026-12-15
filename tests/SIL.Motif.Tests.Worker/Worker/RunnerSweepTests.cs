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

using SIL.Motif.Tests.Store;

namespace SIL.Motif.Tests.Worker;

/// <summary>
/// Covers <see cref="SIL.Motif.Worker.WorkerRuntime.SweepOnceAsync"/>: the runner reading every Known project
/// each tick and claiming the globally first job among projects with none running, rather than draining one
/// project before looking at the next.
/// </summary>
[Collection(SqlitePoolClearingCollection.Name)]
public sealed class RunnerSweepTests : IDisposable
{
    private const string OwnerId = "sweep-test-runner";
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "motif-sweep-" + Guid.NewGuid().ToString("N"));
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

        Task Run(JobRecord job, CancellationToken _)
        {
            started.Enqueue(job.JobId);
            if (job.JobId == "scratch-dry-run") scratchRan.TrySetResult();
            return job.JobId == "live-long" ? release.Task : Task.CompletedTask;
        }

        Task<SIL.Motif.Worker.WorkerRuntime.SweepOutcome> Sweep() =>
            SIL.Motif.Worker.WorkerRuntime.SweepOnceAsync(known, _runtimes, _lanes, _options, new FakeInvoker(),
                OwnerId, CancellationToken.None, running, activity, Run);

        try
        {
            var first = await Sweep().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("live-long", first.JobId);

            // The live project's second job stays behind its own long job; the scratch copy's job does not.
            var second = await Sweep().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("scratch-dry-run", second.JobId);
            await scratchRan.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var third = await Sweep().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(third.JobId);
            Assert.True(third.HasActiveWork);
            Assert.Equal(JobStatus.Queued, live.Jobs.Get("live-second")!.Status);
            Assert.Equal(new[] { "live-long", "scratch-dry-run" }, started.ToArray());
            Assert.True(activity.HasActiveWork);
        }
        finally
        {
            release.TrySetResult();
            await running.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }

        var after = await Sweep().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("live-second", after.JobId);
        await running.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(10));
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
        await running.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("b-waits", (await Sweep()).JobId);
        await running.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(10));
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

        var outcome = await SIL.Motif.Worker.WorkerRuntime.SweepOnceAsync(known, _runtimes, _lanes, _options,
            new FakeInvoker(), OwnerId, CancellationToken.None, running,
            runClaimedAsync: (_, _) => release.Task,
            releaseStore: key => { offered.Enqueue(key); return false; }).WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.Equal("busy-job", outcome.JobId);
            Assert.DoesNotContain(busy.WorkspaceKey, offered);
            Assert.Equal(1, running.Count);
            // The job holds its own update lease, so an update cannot start under it.
            Assert.Null(SIL.Motif.Host.Installation.MotifUpdateGate.TryAcquireForUpdate());
            // Stopping the runner waits for the job rather than abandoning it.
            var stopping = running.WhenAllAsync();
            Assert.NotSame(stopping, await Task.WhenAny(stopping, Task.Delay(TimeSpan.FromMilliseconds(300))));
        }
        finally
        {
            release.TrySetResult();
        }
        await running.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(10));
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
        using var clock = new ManualWorkerClock();
        var idleTimeout = TimeSpan.FromSeconds(1);
        var lifetime = new WorkerLifetime(clock).RunUntilIdleAsync(
            idleTimeout, () => activity.HasActiveWork, shutdown.Token);
        await clock.WaitForDelayRequestAsync();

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
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.AdvanceNextDelay();

            var nextDelayRequested = clock.WaitForDelayRequestAsync();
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
            await scanned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            retiredMidScan = activity.TryRetire();
        }
        finally
        {
            release.TrySetResult();
        }
        var outcome = await sweeping.WaitAsync(TimeSpan.FromSeconds(5));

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
        Task retiring;
        try
        {
            await scanned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            retiring = SIL.Motif.Worker.WorkerRuntime.RunUntilRetiredAsync(new WorkerLifetime(),
                TimeSpan.FromMilliseconds(50), activity, shutdown.Token);

            // Many idle timeouts pass while the scan is held; none of them may retire the runner.
            Assert.NotSame(retiring, await Task.WhenAny(retiring, Task.Delay(TimeSpan.FromMilliseconds(500))));
        }
        finally
        {
            release.TrySetResult();
        }
        await sweeping.WaitAsync(TimeSpan.FromSeconds(5));

        await retiring.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(activity.TryBeginSweep());
    }

    [Fact]
    public async Task AnIdleRunnerRetiresAtOnceWhenAnUpdateAsksItToExit()
    {
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();
        activity.Set(false);
        using var shutdown = new CancellationTokenSource();

        await SIL.Motif.Worker.WorkerRuntime.RunUntilRetiredAsync(new WorkerLifetime(), TimeSpan.FromMinutes(10),
            activity, shutdown.Token, retirementRequested: () => true).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(activity.TryBeginSweep());
    }

    [Fact]
    public async Task ABusyRunnerIgnoresAnUpdatesRequestToExit()
    {
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();
        activity.Set(true);
        using var shutdown = new CancellationTokenSource();

        var retiring = SIL.Motif.Worker.WorkerRuntime.RunUntilRetiredAsync(new WorkerLifetime(),
            TimeSpan.FromMinutes(10), activity, shutdown.Token, retirementRequested: () => true);

        Assert.NotSame(retiring, await Task.WhenAny(retiring, Task.Delay(TimeSpan.FromMilliseconds(700))));
        Assert.True(activity.TryBeginSweep());
        shutdown.Cancel();
        await retiring.WaitAsync(TimeSpan.FromSeconds(5));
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
        ParserHandoverLauncher.SpawnOverride = (executable, arguments) => spawned = (executable, arguments);
        try
        {
            ParserHandoverLauncher.Start(_options with { OwnerNamespace = "ns" }, stale.Handover!,
                _ => { });
        }
        finally
        {
            ParserHandoverLauncher.SpawnOverride = null;
        }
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
        await Task.Delay(50);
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
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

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
        Environment.SetEnvironmentVariable("MOTIF_TEST_STORAGE_UNAVAILABLE_FOR", storePath);
        try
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
        finally
        {
            Environment.SetEnvironmentVariable("MOTIF_TEST_STORAGE_UNAVAILABLE_FOR", null);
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
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity();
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
        }

        Assert.Equal(new[] { true, true, false, false }, outcomes);
        Assert.Equal(4, warnings.Count(warning => warning.Contains(broken.Project.FullFwDataPath,
            StringComparison.Ordinal)));
        Assert.False(activity.HasActiveWork);
    }

    [Fact]
    public async Task AProjectThatRecoversBetweenFailuresStartsItsFailureCountOver()
    {
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        SeedProject(known, "flaky-project");
        var activity = new SIL.Motif.Worker.WorkerRuntime.SweepActivity(TimeSpan.Zero);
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
        }

        Assert.Equal(new[] { true, true, false, true, true }, outcomes);
    }

    [Trait("Quarantine", "#417")]
    [Fact]
    public void AnIdleRuntimeWhoseStoreFileWasDeletedAndRecreatedIsReplacedByOneOpenOnTheNewFile()
    {
        if (OperatingSystem.IsWindows()) return; // Windows will not delete or move an open store.
        using var machine = MachineDatabase.Open(_options.Root);
        var known = new KnownProjectRegistry(machine);
        var stale = SeedProject(known, "rerun-project");
        var path = stale.Database.FullPath;
        var project = stale.Project;
        // Another test clearing the shared pools frees the old inode for reuse; do it here so that always happens.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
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

    [Fact]
    public void ARuntimeWithAnActiveJobIsNotDroppedWhenItsStoreFileIsReplaced()
    {
        if (OperatingSystem.IsWindows()) return; // Windows will not delete or move an open store.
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

    private sealed class ManualWorkerClock : IWorkerClock, IDisposable
    {
        private readonly ConcurrentQueue<(TimeSpan Delay, TaskCompletionSource<bool> Completion)> _waiters = new();
        private readonly SemaphoreSlim _delayRequests = new(0);
        private long _ticks;

        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch + MonotonicNow;

        public TimeSpan MonotonicNow => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

        public async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Enqueue((delay, completion));
            _delayRequests.Release();
            await completion.Task.WaitAsync(cancellationToken);
        }

        public Task WaitForDelayRequestAsync() => _delayRequests.WaitAsync();

        public void AdvanceNextDelay()
        {
            if (!_waiters.TryDequeue(out var waiter))
                throw new InvalidOperationException("No worker delay is waiting to advance.");
            Interlocked.Add(ref _ticks, waiter.Delay.Ticks);
            waiter.Completion.TrySetResult(true);
        }

        public void Dispose() => _delayRequests.Dispose();
    }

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
