using SIL.Motif.Host.Platform;
using System.Diagnostics;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using SIL.Motif.Host.PanGloss;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>
/// Covers <see cref="WorkerRuntime.TryAcquireOwnershipWithRetryAsync"/>: the reason a runner the CLI kicks does
/// not need a protocol to defer to one already alive, and the reason it does not give up the instant a
/// live owner is mid-shutdown rather than gone.
/// </summary>
public sealed class JobRunnerHostOwnershipTests
{
    private const string CrossTempRootVariable = "MOTIF_TEST_CROSS_TEMP_ROOT";
    private const string CrossTempOwnerVariable = "MOTIF_TEST_CROSS_TEMP_OWNER";

    [Fact]
    public void CurrentOwnerNameIncludesThePlatformUserAndConfiguredRoot()
    {
        var name = JobRunnerHost.GetOwnerMutexName();

        if (HostPlatform.IsWindows)
            Assert.StartsWith(@"Local\SIL.Motif.Worker.Owner.", name, StringComparison.Ordinal);
        else
            Assert.Matches("^uid-[0-9]+$", WorkerIdentity.GetCurrentUserNamespace());
        Assert.Contains(WorkerIdentity.GetCurrentUserNamespace(), name, StringComparison.Ordinal);
        Assert.Contains(".Root.", name, StringComparison.Ordinal);
    }

    [Fact]
    public void DifferentRootsCanOwnRunnersAtTheSameTimeForOneUser()
    {
        var root = MachineScope.UniqueScratch("motif-owner-roots-");
        var firstRoot = Path.Combine(root, "first");
        var secondRoot = Path.Combine(root, "second");
        var identity = "test-owner-" + Guid.NewGuid().ToString("N");
        using var first = JobRunnerHost.ForRoot(firstRoot, identity);
        using var second = JobRunnerHost.ForRoot(secondRoot, identity);
        using var duplicate = JobRunnerHost.ForRoot(firstRoot, identity);

        Assert.NotEqual(first.OwnerName, second.OwnerName);
        Assert.Equal(first.OwnerName, duplicate.OwnerName);
        Assert.True(first.TryAcquireOwnership());
        Assert.True(second.TryAcquireOwnership());
        Assert.False(duplicate.TryAcquireOwnership());
    }

    [UnixWorkerLockFact]
    public void PhysicalAliasesShareOneRunnerOwner()
    {
        var root = MachineScope.UniqueScratch("motif-owner-physical-alias-");
        var realParent = Path.Combine(root, "real");
        var aliasParent = Path.Combine(root, "alias");
        var realRoot = Path.Combine(realParent, "installation");
        var aliasRoot = Path.Combine(aliasParent, "installation");
        var ownerNamespace = "physical-alias-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(realRoot);
            Directory.CreateSymbolicLink(aliasParent, realParent);
            using var first = JobRunnerHost.ForRoot(realRoot, ownerNamespace);
            using var alias = JobRunnerHost.ForRoot(aliasRoot, ownerNamespace);

            Assert.Equal(first.OwnerName, alias.OwnerName);
            Assert.True(first.TryAcquireOwnership());
            Assert.False(alias.TryAcquireOwnership());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // On macOS a link made in the temporary folder points at a path that passes through /var, itself a link.
    [UnixWorkerLockFact]
    public void AliasWhoseTargetPassesThroughAnotherLinkedFolderSharesTheRunnerOwner()
    {
        var root = MachineScope.UniqueScratch("motif-owner-linked-target-");
        var realParent = Path.Combine(root, "real");
        var viaLink = Path.Combine(root, "via-link");
        var aliasParent = Path.Combine(root, "alias");
        var ownerNamespace = "linked-target-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.Combine(realParent, "sub", "installation"));
            Directory.CreateSymbolicLink(viaLink, realParent);
            Directory.CreateSymbolicLink(aliasParent, Path.Combine(viaLink, "sub"));
            using var first = JobRunnerHost.ForRoot(Path.Combine(realParent, "sub", "installation"), ownerNamespace);
            using var alias = JobRunnerHost.ForRoot(Path.Combine(aliasParent, "installation"), ownerNamespace);

            Assert.Equal(first.OwnerName, alias.OwnerName);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [UnixWorkerLockFact]
    public async Task SameRootOwnerIsSharedAcrossDifferentTempDirectories()
    {
        if (Environment.GetEnvironmentVariable(CrossTempRootVariable) is { Length: > 0 } childRoot &&
            Environment.GetEnvironmentVariable(CrossTempOwnerVariable) is { Length: > 0 } childNamespace)
        {
            using var childOwner = JobRunnerHost.ForRoot(childRoot, childNamespace);
            Assert.False(childOwner.TryAcquireOwnership());
            return;
        }

        var baseRoot = MachineScope.UniqueScratch("motif-owner-cross-temp-");
        Directory.CreateDirectory(baseRoot);
        // Short, outside the temp folder: the child names a mutex after a path under it, which macOS caps.
        var alternateTemp = Path.Combine("/tmp", "mt-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(alternateTemp);
        var workerRoot = Path.Combine(baseRoot, "worker-root");
        var ownerNamespace = "cross-temp-test-" + Guid.NewGuid().ToString("N");
        using var owner = JobRunnerHost.ForRoot(workerRoot, ownerNamespace);
        Assert.True(owner.TryAcquireOwnership());

        var projectPath = Path.Combine(FindRepositoryRoot(), "tests", "SIL.Motif.Tests.Worker",
            "SIL.Motif.Tests.Worker.csproj");
        var childStart = TestChildren.DotnetTestStartInfo(projectPath,
            "FullyQualifiedName=SIL.Motif.Tests.Worker.JobRunnerHostOwnershipTests." +
            "SameRootOwnerIsSharedAcrossDifferentTempDirectories");
        childStart.Environment[CrossTempRootVariable] = workerRoot;
        childStart.Environment[CrossTempOwnerVariable] = ownerNamespace;
        childStart.Environment["TMPDIR"] = alternateTemp;
        childStart.Environment["TMP"] = alternateTemp;
        childStart.Environment["TEMP"] = alternateTemp;
        using var child = TestChildren.Start(childStart);
        var output = child.Output;
        var error = child.Error;
        try
        {
            await Wait.Bound(child.WaitForExitAsync(), "the child test run exited", TimeSpan.FromSeconds(45));
            Assert.True(child.ExitCode == 0,
                "Child test failed. stdout: " + await output + " stderr: " + await error);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Stop();
                await child.WaitForExitAsync();
            }
            Directory.Delete(baseRoot, recursive: true);
            if (Directory.Exists(alternateTemp)) Directory.Delete(alternateTemp, recursive: true);
        }
    }

    [Fact]
    public async Task KickingWhenARunnerIsAlreadyAliveDoesNotStartASecondOwner()
    {
        var ns = "kick-alive-" + Guid.NewGuid().ToString("N");
        using var alive = JobRunnerHost.ForNamespace(ns);
        Assert.True(alive.TryAcquireOwnership());

        using var kicked = JobRunnerHost.ForNamespace(ns);
        var acquired = await SIL.Motif.Worker.WorkerRuntime.TryAcquireOwnershipWithRetryAsync(kicked);

        Assert.False(acquired);
        Assert.False(kicked.IsOwner);
        Assert.True(alive.IsOwner);
    }

    [Fact]
    public async Task RetryingAcquiresOwnershipOnceTheExitingRunnerReleasesItWithinTheWindow()
    {
        var ns = "kick-race-" + Guid.NewGuid().ToString("N");
        using var exiting = JobRunnerHost.ForNamespace(ns);
        Assert.True(exiting.TryAcquireOwnership());

        using var kicked = JobRunnerHost.ForNamespace(ns);
        var clock = new SteppedClock(DateTimeOffset.UtcNow);
        var retrying = SIL.Motif.Worker.WorkerRuntime.TryAcquireOwnershipWithRetryAsync(kicked, clock);

        await clock.WaitForTimersAsync(1);
        Assert.True(exiting.IsOwner);
        Assert.False(kicked.IsOwner);
        exiting.Dispose();
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.True(await Wait.Bound(retrying, "the kicked runner took ownership after the release"));
        Assert.True(kicked.IsOwner);
    }

    [Fact]
    public async Task ALateQueuedJobKeepsTheKickedRunnerWaitingForTheRetiringOwner()
    {
        var root = MachineScope.UniqueScratch("motif-retiring-owner-");
        var ns = "kick-late-release-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(root);
        try
        {
            using var exiting = JobRunnerHost.CreateForTests(ns, composeRuntime: false, workerRoot: root);
            using var kicked = JobRunnerHost.ForNamespace(ns);
            using var machine = MachineDatabase.Open(root);
            var known = new KnownProjectRegistry(machine);
            var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, new Version(1, 0));
            var ownership = WorkspaceOwnership.Bootstrap(root);
            var runtimes = exiting.CreateRuntimeRegistry(catalog, (jobs, _) =>
                new WorkerRecoveryCoordinator(new WorkerRecovery(jobs), new WorkspaceCleaner(ownership)));
            Assert.True(exiting.TryAcquireOwnership());
            exiting.Start();

            var path = Path.Combine(root, "retiring-owner.fwdata");
            File.WriteAllText(path, "placeholder");
            var project = new ProjectLocator(path, "retiring-owner");
            var key = ProjectWorkspaceKey.Compute(project);
            known.Record(key, path, DateTimeOffset.UtcNow);
            var activity = new WorkerRuntime.SweepActivity();
            var empty = await SweepRun.ToEndAsync(known, runtimes, exiting.ProjectLanes,
                new RunnerOptions { Root = root }, new FakeInvoker(), "retiring-owner",
                CancellationToken.None, activity);
            Assert.Null(empty.JobId);
            Assert.False(runtimes.TryGet(key, out _));
            runtimes.GetOrOpen(project);
            Assert.False(activity.HasActiveWork);
            Assert.True(activity.TryRetire());
            Assert.False(activity.TryBeginSweep());

            var disposalEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new SteppedClock(DateTimeOffset.UtcNow);
            Task? disposing = null;
            Task<bool>? retrying = null;
            try
            {
                exiting.SetRuntimeRegistryDisposeOverrideForTests(registry =>
                {
                    disposalEntered.TrySetResult();
                    try { Wait.Bound(releaseDisposal.Task, "the test released the held disposal").GetAwaiter().GetResult(); }
                    finally { registry.Dispose(); }
                });
                disposing = Task.Run(exiting.Dispose);
                await Wait.Bound(disposalEntered.Task, "the retiring owner began disposing");

                const string jobId = "queued-during-retirement";
                using (var enqueueStore = catalog.OpenOwned(project, TimeSpan.FromSeconds(10)))
                {
                    var jobs = new JobRepository(enqueueStore);
                    jobs.Create(jobId, key, "probe", "{}", JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));
                    Assert.Equal(JobStatus.Queued, jobs.Get(jobId)!.Status);
                }

                retrying = WorkerRuntime.TryAcquireOwnershipWithRetryAsync(kicked, clock,
                    wakeProjectPath: path);
                await clock.WaitForTimersAsync(1);
                var pastWindow = clock.GetUtcNow() + TimeSpan.FromSeconds(3);
                // Whole-second steps keep the queue reads few, so the held disposal is released within its bound.
                await SteppedClock.StepUntilAsync([clock], TimeSpan.FromSeconds(1),
                    () => retrying.IsCompleted || (clock.GetUtcNow() >= pastWindow && clock.PendingTimers > 0),
                    "the kicked runner polled past the retry window");

                Assert.False(retrying.IsCompleted);
                Assert.False(kicked.IsOwner);
                Assert.False(releaseDisposal.Task.IsCompleted);
                Assert.False(disposing.IsCompleted);

                releaseDisposal.TrySetResult();
                await Wait.Bound(disposing, "the retiring owner finished disposing");
                await SteppedClock.StepUntilAsync([clock], TimeSpan.FromMilliseconds(50), () => retrying.IsCompleted,
                    "the kicked runner took ownership once the owner was gone");
                Assert.True(await Wait.Bound(retrying, "the kicked runner took ownership once the owner was gone"));
                Assert.True(kicked.IsOwner);
                using var reopened = catalog.OpenOwned(project, TimeSpan.FromSeconds(10));
                Assert.Equal(JobStatus.Queued, new JobRepository(reopened).Get(jobId)!.Status);
            }
            finally
            {
                releaseDisposal.TrySetResult();
                try
                {
                    if (disposing is not null) await Wait.Bound(disposing, "the retiring owner finished disposing");
                }
                finally
                {
                    if (retrying is not null)
                    {
                        await SteppedClock.StepUntilAsync([clock], TimeSpan.FromMilliseconds(50),
                            () => retrying.IsCompleted, "the kicked runner finished retrying");
                        await Wait.Bound(retrying, "the kicked runner finished retrying");
                    }
                }
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SeveralQueuedJobsLeaveAtMostOneKickedWaiterBehindAnOwner()
    {
        var root = MachineScope.UniqueScratch("motif-wake-waiters-");
        var ns = "wake-waiters-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "busy-owner.fwdata");
            File.WriteAllText(path, "placeholder");
            var project = new ProjectLocator(path, "busy-owner");
            var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, new Version(1, 0));
            using (var database = catalog.OpenOwned(project))
            {
                var jobs = new JobRepository(database);
                for (var index = 0; index < 3; index++)
                    jobs.Create("queued-" + index, ProjectWorkspaceKey.Compute(project), "probe", "{}",
                        JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));
            }

            using var owner = JobRunnerHost.ForNamespace(ns);
            Assert.True(owner.TryAcquireOwnership());
            var kicked = Enumerable.Range(0, 3).Select(_ => JobRunnerHost.ForNamespace(ns)).ToArray();
            try
            {
                var clocks = kicked.Select(_ => new SteppedClock(DateTimeOffset.UtcNow)).ToArray();
                var attempts = kicked.Select((host, index) => WorkerRuntime.TryAcquireOwnershipWithRetryAsync(
                    host, clocks[index], path, extraWaitLimit: TimeSpan.FromSeconds(10))).ToArray();
                await Task.WhenAll(clocks.Select(clock => clock.WaitForTimersAsync(1)));

                // One poll per step, only while a timer is armed: a single big advance outruns the re-arm.
                await SteppedClock.StepUntilAsync(clocks, TimeSpan.FromMilliseconds(50),
                    () => attempts.Count(attempt => attempt.IsCompleted) >= 2, "two of the kicked runners gave up");
                Assert.Equal(2, attempts.Count(attempt => attempt.IsCompleted));
                Assert.Equal(2, attempts.Count(attempt => attempt.IsCompletedSuccessfully && !attempt.Result));
                Assert.Equal(1, attempts.Count(attempt => !attempt.IsCompleted));

                owner.Dispose();
                var waiter = Array.FindIndex(attempts, attempt => !attempt.IsCompleted);
                await SteppedClock.StepUntilAsync([clocks[waiter]], TimeSpan.FromMilliseconds(50),
                    () => attempts[waiter].IsCompleted, "the last kicked runner took ownership");
                Assert.True(await Wait.Bound(attempts[waiter], "the last kicked runner took ownership"));
            }
            finally
            {
                owner.Dispose();
                foreach (var host in kicked) host.Dispose();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AContendedWakeProbeGivesUpAtTheExtraWaitBound()
    {
        var ns = "wake-bound-" + Guid.NewGuid().ToString("N");
        using var owner = JobRunnerHost.ForNamespace(ns);
        using var kicked = JobRunnerHost.ForNamespace(ns);
        Assert.True(owner.TryAcquireOwnership());
        var clock = new SteppedClock(DateTimeOffset.UtcNow);
        var warnings = new List<string>();
        var attempts = 0;
        var started = clock.GetUtcNow();
        var retrying = WorkerRuntime.TryAcquireOwnershipWithRetryAsync(kicked, clock,
            wakeProjectPath: "unreadable.fwdata", extraWaitLimit: TimeSpan.FromSeconds(4),
            reportWarning: warnings.Add,
            queuedWorkProbe: _ =>
            {
                Interlocked.Increment(ref attempts);
                throw new MotifStoreLockException("persistent lock", new IOException("locked"));
            });

        await clock.WaitForTimersAsync(1);
        await SteppedClock.StepUntilAsync([clock], TimeSpan.FromMilliseconds(50), () => retrying.IsCompleted,
            "the probe gave up at the extra wait bound");

        Assert.False(await Wait.Bound(retrying, "the probe gave up at the extra wait bound"));
        // The two-second retry window, then the four-second extra wait.
        Assert.Equal(TimeSpan.FromSeconds(6), clock.GetUtcNow() - started);
        Assert.True(Volatile.Read(ref attempts) > 0);
        Assert.Single(warnings);
        Assert.Contains("queued work", warnings[0], StringComparison.OrdinalIgnoreCase);
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "Motif.sln")))
            current = current.Parent;
        return current?.FullName ?? throw new DirectoryNotFoundException("Could not find Motif.sln.");
    }
}
