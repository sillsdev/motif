using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Threading;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class MachinePanGlossQueueTests
{
    private const string ChildSmallLockVariable = "MOTIF_PAN_GLOSS_QUEUE_CHILD_SMALL_LOCK";
    private const string ChildSlotVariable = "MOTIF_PAN_GLOSS_QUEUE_CHILD_SLOT";
    private const string ChildReadyPathVariable = "MOTIF_PAN_GLOSS_QUEUE_CHILD_READY";
    private const string ChildReleasePathVariable = "MOTIF_PAN_GLOSS_QUEUE_CHILD_RELEASE";

    [Fact]
    public void DisposingSlotLeaseDisposesItsLockOwner()
    {
        using var owner = new WorkerMutexOwner("MotifPanGlossLeaseTest-" + Guid.NewGuid().ToString("N"));
        Assert.True(owner.TryAcquire());

        using (new MachineSlotLease(owner, 0, "job", null)) { }

        Assert.Throws<ObjectDisposedException>(() => owner.TryAcquire());
    }

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    [RequiresUnixFact]
    public async Task InaccessibleMachineLockFailsItsQueuedJobWithPathAndRecoveryGuidance()
    {
        var name = "MotifPanGlossRestrictedLockTest-" + Guid.NewGuid().ToString("N");
        var path = UnixFileLock.GetLockPath(name, machineWide: true);
        using (new FileStream(path, FileMode.CreateNew, FileAccess.Write)) { }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
            using var queue = new MachinePanGlossQueue(new[] { name });
            var waitEvents = new ConcurrentQueue<bool>();
            var error = await Assert.ThrowsAsync<IOException>(() => queue.RunAsync("denied",
                (_, _) => Task.FromResult(0), CancellationToken.None, waitEvents.Enqueue)
                .WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.Contains(path, error.Message);
            Assert.Contains("read/write permissions", error.Message);
            Assert.Contains("only if it is stale", error.Message);
            Assert.Empty(waitEvents);
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Delete(path);
        }
    }

    [Fact]
    public void DefaultSlotsStayMachineWideOutsideAnIsolatedTestProcess()
    {
        Assert.Equal(new[]
        {
            "Global\\MotifPanGlossSlot-0",
            "Global\\MotifPanGlossSlot-1",
        }, MachinePanGlossQueue.GetDefaultSlotNames(testProcessNamespace: null));

        Assert.Equal(new[]
        {
            "Global\\MotifPanGlossSlot-worker-123-0",
            "Global\\MotifPanGlossSlot-worker-123-1",
        }, MachinePanGlossQueue.GetDefaultSlotNames("worker-123"));
    }

    [Fact]
    public void ExplicitMachineSlotsMustHaveUniqueNames()
    {
        var name = "Global\\MotifPanGlossDuplicateSlot-" + Guid.NewGuid().ToString("N");

        Assert.Throws<ArgumentException>(() => new MachinePanGlossQueue([name, name]));
    }

    [RequiresUnixFact]
    public async Task RunAsync_AcrossTwoQueuesNeverExceedsOneAdmittedJob()
    {
        var slotNames = UniqueSlotNames(2);
        using var userA = new MachinePanGlossQueue(slotNames);
        using var userB = new MachinePanGlossQueue(slotNames);
        var gate = new object();
        var running = 0;
        var peak = 0;
        var releaseAll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task Enqueue(MachinePanGlossQueue queue, string jobId) => queue.RunAsync(jobId, async (job, ct) =>
        {
            Assert.NotNull(job.Report);
            lock (gate) peak = Math.Max(peak, ++running);
            try { await releaseAll.Task.WaitAsync(TimeSpan.FromSeconds(15), ct); }
            finally { lock (gate) running--; }
            return 0;
        }, CancellationToken.None);

        var tasks = new[]
        {
            Enqueue(userA, "a-1"), Enqueue(userA, "a-2"),
            Enqueue(userB, "b-1"), Enqueue(userB, "b-2"),
        };
        await Wait.UntilAsync(() => Volatile.Read(ref peak) == 1, timeout: TimeSpan.FromSeconds(10));
        releaseAll.SetResult();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(1, peak);
        Assert.Equal(0, running);
    }

    [RequiresUnixFact]
    public async Task RunAsync_SmallJobInAnotherQueueRunsWhileABatchHoldsEverySlot()
    {
        var slotNames = UniqueSlotNames(2);
        using var batchUser = new MachinePanGlossQueue(slotNames);
        using var smallUser = new MachinePanGlossQueue(slotNames);
        var batchRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batch = batchUser.RunAsync("batch", async (_, ct) =>
        {
            batchRunning.SetResult();
            await releaseBatch.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            return 0;
        }, CancellationToken.None);
        await batchRunning.Task.WaitAsync(TimeSpan.FromSeconds(10));

        try
        {
            var waited = Stopwatch.StartNew();
            var small = await smallUser.RunAsync("small", (_, _) => Task.FromResult(7), CancellationToken.None,
                jobClass: PanGlossJobClass.Small).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(7, small);
            Assert.False(batch.IsCompleted);
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseBatch.TrySetResult();
            await batch.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    [RequiresUnixFact]
    public async Task RunAsync_SmallJobsRunOneAtATimeAcrossQueuesAndNeverBehindALaterBatchQueuedInTheSameQueue()
    {
        var slotNames = UniqueSlotNames(2);
        using var queueA = new MachinePanGlossQueue(slotNames);
        using var queueB = new MachinePanGlossQueue(slotNames);
        var gate = new object();
        var running = 0;
        var peak = 0;
        var firstRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batchRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> Small(MachinePanGlossQueue queue, string id, Func<Task>? hold) => queue.RunAsync(id, async (_, _) =>
        {
            lock (gate) peak = Math.Max(peak, ++running);
            try { if (hold is not null) await hold(); }
            finally { lock (gate) running--; }
            return 1;
        }, CancellationToken.None, jobClass: PanGlossJobClass.Small);

        // A batch holds every slot and a second batch waits behind it in the same queue.
        var batch = queueA.RunAsync("batch", async (_, ct) =>
        {
            batchRunning.SetResult();
            await releaseBatch.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            return 0;
        }, CancellationToken.None);
        await batchRunning.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var laterBatch = queueA.RunAsync("later-batch", (_, _) => Task.FromResult(0), CancellationToken.None);

        var first = Small(queueB, "small-1", async () =>
        {
            firstRunning.SetResult();
            await releaseFirst.Task.WaitAsync(TimeSpan.FromSeconds(30));
        });
        await firstRunning.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = Small(queueA, "small-2", null);
        var third = Small(queueB, "small-3", null);
        await Task.Delay(300);
        Assert.False(second.IsCompleted);
        Assert.False(third.IsCompleted);
        Assert.False(laterBatch.IsCompleted);

        releaseFirst.SetResult();
        await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(laterBatch.IsCompleted);
        releaseBatch.SetResult();
        await Task.WhenAll(batch, laterBatch).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1, peak);
    }

    [RequiresUnixFact]
    public async Task RunAsync_RecordsTheSlotWaitAndTheOverlapOfEachSmallRunInTheAdmissionLog()
    {
        var slotNames = UniqueSlotNames(2);
        using var batchUser = new MachinePanGlossQueue(slotNames);
        using var smallUser = new MachinePanGlossQueue(slotNames);
        var batchRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batch = batchUser.RunAsync("batch", async (_, ct) =>
        {
            batchRunning.SetResult();
            await releaseBatch.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            return 0;
        }, CancellationToken.None);
        await batchRunning.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using var log = PanGlossSlotWait.Collect();
        var firstRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = smallUser.RunAsync("small-1", async (_, _) =>
        {
            firstRunning.SetResult();
            await Task.Delay(600);
            return 1;
        }, CancellationToken.None, jobClass: PanGlossJobClass.Small, words: 7);
        await firstRunning.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = smallUser.RunAsync("small-2", (_, _) => Task.FromResult(2), CancellationToken.None,
            jobClass: PanGlossJobClass.Small, words: 3);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        releaseBatch.SetResult();
        await batch.WaitAsync(TimeSpan.FromSeconds(10));

        var entries = log.Entries.Where(entry => entry.JobClass == PanGlossJobClass.Small).ToDictionary(e => e.JobId);
        Assert.Equal(7, entries["small-1"].Words);
        Assert.True(entries["small-1"].Overlapped >= TimeSpan.FromMilliseconds(300), entries["small-1"].Overlapped.ToString());
        Assert.True(entries["small-2"].Waited >= TimeSpan.FromMilliseconds(200), entries["small-2"].Waited.ToString());
        Assert.Equal(3, entries["small-2"].Words);
    }

    [Fact]
    public void JobClassFor_SendsRecordedLimitedWordSetsOfFiveHundredOrFewerAndSingleWordReadsToTheSmallLane()
    {
        string[] Words(int count) => Enumerable.Range(0, count).Select(i => "w" + i).ToArray();
        var limit = TimeSpan.FromSeconds(1);

        using (PanGlossSlotWait.Collect())
        {
            Assert.Equal(PanGlossJobClass.Small,
                PanGlossInvoker.JobClassFor(new PanGlossRequest.Batch("p.fwdata", Words(500), limit)));
            Assert.Equal(PanGlossJobClass.Batch,
                PanGlossInvoker.JobClassFor(new PanGlossRequest.Batch("p.fwdata", Words(501), limit)));
            Assert.Equal(PanGlossJobClass.Batch,
                PanGlossInvoker.JobClassFor(new PanGlossRequest.Batch("p.fwdata", Words(5), null)));
        }

        Assert.Equal(PanGlossJobClass.Batch,
            PanGlossInvoker.JobClassFor(new PanGlossRequest.Batch("p.fwdata", Words(5), limit)));
        Assert.Equal(PanGlossJobClass.Small, PanGlossInvoker.JobClassFor(new PanGlossRequest.Trace("g.json", "w")));
        Assert.Equal(PanGlossJobClass.Batch,
            PanGlossInvoker.JobClassFor(new PanGlossRequest.Import("p.fwdata", "g.json")));
        Assert.Equal(PanGlossJobClass.Batch,
            PanGlossInvoker.JobClassFor(new PanGlossRequest.Screen("g.json", "w", "q", "r", "s")));
        Assert.Equal(PanGlossJobClass.Batch,
            PanGlossInvoker.JobClassFor(new PanGlossRequest.GenerateRequests("g.json", ["l"], "o")));
        Assert.Equal(PanGlossJobClass.Batch,
            PanGlossInvoker.JobClassFor(new PanGlossRequest.Facts("s.json", "{}")));
        Assert.Equal(PanGlossJobClass.Small, PanGlossInvoker.JobClassForWords(500));
        Assert.Equal(PanGlossJobClass.Batch, PanGlossInvoker.JobClassForWords(501));
    }

    [Fact]
    public void Collect_OpensNoScopeWhenNoneExists()
    {
        Assert.Null(PanGlossSlotWait.CurrentLog);
        using (var log = PanGlossSlotWait.Collect()) Assert.Same(log, PanGlossSlotWait.CurrentLog);
        Assert.Null(PanGlossSlotWait.CurrentLog);
    }

    [RequiresUnixFact]
    public async Task RunAsync_CancellingASmallJobWhileItWaitsForTheSmallLockLeavesTheLockToTheNextJob()
    {
        var slotNames = UniqueSlotNames(2);
        using var queue = new MachinePanGlossQueue(slotNames);
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = queue.RunAsync("small-1", async (_, _) =>
        {
            holding.SetResult();
            await release.Task;
            return 1;
        }, CancellationToken.None, jobClass: PanGlossJobClass.Small);
        await holding.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.SlotWaitStarted = id => { if (id == "small-2") waiting.TrySetResult(); };
        using var cancel = new CancellationTokenSource();
        var second = queue.RunAsync("small-2", (_, _) => Task.FromResult(2), cancel.Token,
            jobClass: PanGlossJobClass.Small);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(10)));
        release.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(3, await queue.RunAsync("small-3", (_, _) => Task.FromResult(3), CancellationToken.None,
            jobClass: PanGlossJobClass.Small).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [RequiresUnixFact]
    public async Task RunAsync_ASmallJobWhoseWorkThrowsReleasesTheSmallLock()
    {
        var slotNames = UniqueSlotNames(2);
        using var queue = new MachinePanGlossQueue(slotNames);

        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.RunAsync<int>("throws",
            (_, _) => throw new InvalidOperationException("boom"), CancellationToken.None,
            jobClass: PanGlossJobClass.Small).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(5, await queue.RunAsync("after", (_, _) => Task.FromResult(5), CancellationToken.None,
            jobClass: PanGlossJobClass.Small).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [RequiresUnixFact]
    public async Task RunAsync_AcrossProcessesASmallJobWaitsForTheSmallLockAndTakesItWhenItsOwnerProcessDies()
    {
        if (Environment.GetEnvironmentVariable(ChildSmallLockVariable) is { Length: > 0 } childLockName)
        {
            using var owner = new WorkerMutexOwner(childLockName, machineWide: true);
            Assert.True(owner.TryAcquire());
            await File.WriteAllTextAsync(Environment.GetEnvironmentVariable(ChildReadyPathVariable)!, string.Empty);
            await Task.Delay(TimeSpan.FromSeconds(60));
            return;
        }

        var slotNames = UniqueSlotNames(2);
        var scratch = Path.Combine(Path.GetTempPath(), "MotifPanGlossSmall-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        var readyFile = Path.Combine(scratch, "ready");
        var projectPath = Path.Combine(FindRepositoryRoot(), "tests", "SIL.Motif.Tests.Worker",
            "SIL.Motif.Tests.Worker.csproj");
        var childStart = DotnetTestProcess.CreateTestStartInfo(projectPath,
            "FullyQualifiedName=SIL.Motif.Tests.Worker.MachinePanGlossQueueTests.RunAsync_AcrossProcessesASmallJobWaitsForTheSmallLockAndTakesItWhenItsOwnerProcessDies");
        childStart.Environment[ChildSmallLockVariable] = MachinePanGlossQueue.SmallLaneName(slotNames);
        childStart.Environment[ChildReadyPathVariable] = readyFile;

        using var child = Process.Start(childStart)
            ?? throw new InvalidOperationException("Could not start the child test process.");
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        try
        {
            await DotnetTestProcess.WaitForReadyAsync(child, readyFile, output, error);
            using var queue = new MachinePanGlossQueue(slotNames);
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.SlotWaitStarted = _ => waiting.TrySetResult();
            var small = queue.RunAsync("small", (_, _) => Task.FromResult(9), CancellationToken.None,
                jobClass: PanGlossJobClass.Small);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(small.IsCompleted);

            // A batch is not held by the small lock.
            Assert.Equal(4, await queue.RunAsync("batch", (_, _) => Task.FromResult(4), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10)));

            child.Kill(entireProcessTree: true);
            Assert.Equal(9, await small.WaitAsync(TimeSpan.FromSeconds(20)));
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            try { Directory.Delete(scratch, recursive: true); }
            catch (IOException) { }
        }
    }

    [RequiresUnixFact]
    public async Task RunAsync_AdmissionObserverBracketsARealWaitBeforeOneQueuedInvocation()
    {
        var slotNames = UniqueSlotNames(2);
        using var firstSlot = new WorkerMutexOwner(slotNames[0], machineWide: true);
        using var secondSlot = new WorkerMutexOwner(slotNames[1], machineWide: true);
        Assert.True(firstSlot.TryAcquire());
        Assert.True(secondSlot.TryAcquire());

        var parserDirectory = Path.Combine(Path.GetTempPath(), "MotifPanGlossWait-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parserDirectory);
        var executable = FakeParser.CopyRecordingInvocations(Path.Combine(parserDirectory, "parser"));
        var fwdata = Path.Combine(parserDirectory, "scratch.fwdata");
        var grammar = Path.Combine(parserDirectory, "grammar.json");
        await File.WriteAllTextAsync(fwdata, "scratch grammar bytes");
        using var queue = new MachinePanGlossQueue(slotNames);
        using var invoker = new PanGlossInvoker(executable, queue);
        var waitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.SlotWaitStarted = _ => waitStarted.TrySetResult();
        var events = new ConcurrentQueue<bool>();
        var request = new PanGlossRequest.Import(fwdata, grammar)
        {
            OnAdmissionWait = waiting => events.Enqueue(waiting),
        };

        var pending = invoker.RunAsync(request, "wait-before-describe", CancellationToken.None);
        try
        {
            await waitStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal([true], events.ToArray());
            Assert.Empty(FakeParser.Invocations(executable));

            firstSlot.Release();
            secondSlot.Release();
            Assert.IsType<PanGlossOutcome.Completed>(await pending.WaitAsync(TimeSpan.FromSeconds(20)));

            Assert.Equal([true, false], events.ToArray());
            Assert.Equal(["describe", "import"], FakeParser.Invocations(executable));
            Assert.True(File.Exists(grammar));
        }
        finally
        {
            firstSlot.Release();
            secondSlot.Release();
            if (!pending.IsCompleted)
            {
                try { await pending.WaitAsync(TimeSpan.FromSeconds(20)); }
                catch (OperationCanceledException) { }
            }
            try { Directory.Delete(parserDirectory, recursive: true); }
            catch (IOException) { }
        }
    }

    [RequiresUnixFact]
    public async Task RunAsync_CancellingAnInvokerWhileWaitingDoesNotStartDescribeOrImport()
    {
        var slotNames = UniqueSlotNames(2);
        using var firstSlot = new WorkerMutexOwner(slotNames[0], machineWide: true);
        using var secondSlot = new WorkerMutexOwner(slotNames[1], machineWide: true);
        Assert.True(firstSlot.TryAcquire());
        Assert.True(secondSlot.TryAcquire());

        var parserDirectory = Path.Combine(Path.GetTempPath(), "MotifPanGlossCancelWait-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parserDirectory);
        var executable = FakeParser.CopyRecordingInvocations(Path.Combine(parserDirectory, "parser"));
        var fwdata = Path.Combine(parserDirectory, "scratch.fwdata");
        await File.WriteAllTextAsync(fwdata, "scratch grammar bytes");
        using var queue = new MachinePanGlossQueue(slotNames);
        using var invoker = new PanGlossInvoker(executable, queue);
        using var cancellation = new CancellationTokenSource();
        var waitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.SlotWaitStarted = _ => waitStarted.TrySetResult();
        var events = new ConcurrentQueue<bool>();
        var request = new PanGlossRequest.Import(fwdata, Path.Combine(parserDirectory, "grammar.json"))
        {
            OnAdmissionWait = waiting => events.Enqueue(waiting),
        };

        var pending = invoker.RunAsync(request, "cancel-before-describe", cancellation.Token);
        try
        {
            await waitStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal([true], events.ToArray());
            Assert.Empty(FakeParser.Invocations(executable));
            cancellation.Cancel();
            Assert.IsType<PanGlossOutcome.Cancelled>(await pending.WaitAsync(TimeSpan.FromSeconds(10)));

            Assert.Equal([true, false], events.ToArray());
            Assert.Empty(FakeParser.Invocations(executable));
        }
        finally
        {
            cancellation.Cancel();
            firstSlot.Release();
            secondSlot.Release();
            if (!pending.IsCompleted)
            {
                try { await pending.WaitAsync(TimeSpan.FromSeconds(20)); }
                catch (OperationCanceledException) { }
            }
            try { Directory.Delete(parserDirectory, recursive: true); }
            catch (IOException) { }
        }
    }

    [RequiresUnixFact]
    public async Task RunAsync_CancellationAndThrowingObserverDoNotStrandTheNextCaller()
    {
        var slotNames = UniqueSlotNames(2);
        using var firstSlot = new WorkerMutexOwner(slotNames[0], machineWide: true);
        using var secondSlot = new WorkerMutexOwner(slotNames[1], machineWide: true);
        Assert.True(firstSlot.TryAcquire());
        Assert.True(secondSlot.TryAcquire());

        using var queue = new MachinePanGlossQueue(slotNames);
        using var cancellation = new CancellationTokenSource();
        var waitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.SlotWaitStarted = _ => waitStarted.TrySetResult();
        var events = new ConcurrentQueue<bool>();
        var waiting = queue.RunAsync("cancel-with-observer", (_, _) => Task.FromResult(1), cancellation.Token,
            value =>
            {
                events.Enqueue(value);
                throw new InvalidOperationException("An advisory observer must not own admission.");
            });

        try
        {
            await waitStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal([true], events.ToArray());
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal([true, false], events.ToArray());

            firstSlot.Release();
            secondSlot.Release();
            Assert.Equal(19, await queue.RunAsync("next-caller", (_, _) => Task.FromResult(19),
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            cancellation.Cancel();
            firstSlot.Release();
            secondSlot.Release();
            if (!waiting.IsCompleted)
            {
                try { await waiting.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (OperationCanceledException) { }
            }
        }
    }

    [RequiresUnixFact]
    public async Task RunAsync_WorkFailureAfterAWaitStillEndsTheObserverAndQueueContinues()
    {
        var slotNames = UniqueSlotNames(2);
        using var firstSlot = new WorkerMutexOwner(slotNames[0], machineWide: true);
        using var secondSlot = new WorkerMutexOwner(slotNames[1], machineWide: true);
        Assert.True(firstSlot.TryAcquire());
        Assert.True(secondSlot.TryAcquire());

        using var queue = new MachinePanGlossQueue(slotNames);
        var waitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.SlotWaitStarted = _ => waitStarted.TrySetResult();
        var events = new ConcurrentQueue<bool>();
        var failed = queue.RunAsync("wait-then-fail", (_, _) =>
                Task.FromException<int>(new InvalidOperationException("The admitted work failed.")),
            CancellationToken.None, events.Enqueue);

        try
        {
            await waitStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal([true], events.ToArray());
            firstSlot.Release();
            secondSlot.Release();

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => failed)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("The admitted work failed.", error.Message);
            Assert.Equal([true, false], events.ToArray());
            Assert.Equal(29, await queue.RunAsync("after-failure", (_, _) => Task.FromResult(29),
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            firstSlot.Release();
            secondSlot.Release();
            if (!failed.IsCompleted)
            {
                try { await failed.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (InvalidOperationException) { }
            }
        }
    }

    [RequiresUnixFact]
    public async Task RunAsync_AcquisitionErrorAfterWaitReleasesPartialCapacityAndContinues()
    {
        var slotNames = UniqueSlotNames(2);
        using var secondSlot = new WorkerMutexOwner(slotNames[1], machineWide: true);
        Assert.True(secondSlot.TryAcquire());

        using var queue = new MachinePanGlossQueue(slotNames);
        using var cancellation = new CancellationTokenSource();
        var waitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new ConcurrentQueue<bool>();
        var intendedError = new IOException("The test interrupted machine-slot acquisition.");
        queue.SlotWaitStarted = _ =>
        {
            waitStarted.TrySetResult();
            throw intendedError;
        };
        var admittedCount = 0;
        var workCount = 0;
        queue.JobAdmitted = _ => Interlocked.Increment(ref admittedCount);
        var failed = queue.RunAsync("wait-then-acquire-error", (_, _) =>
        {
            Interlocked.Increment(ref workCount);
            return Task.FromResult(31);
        }, cancellation.Token, events.Enqueue);
        Task<int>? next = null;

        try
        {
            await waitStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var error = await Assert.ThrowsAsync<IOException>(() => failed)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(intendedError, error);
            Assert.Equal([true, false], events.ToArray());
            Assert.Equal(0, Volatile.Read(ref admittedCount));
            Assert.Equal(0, Volatile.Read(ref workCount));

            using (var firstProbe = new WorkerMutexOwner(slotNames[0], machineWide: true))
            {
                Assert.True(firstProbe.TryAcquire());
                firstProbe.Release();
            }
            using (var secondProbe = new WorkerMutexOwner(slotNames[1], machineWide: true))
                Assert.False(secondProbe.TryAcquire());

            queue.SlotWaitStarted = null;
            secondSlot.Release();
            next = queue.RunAsync("after-acquisition-error", (_, _) =>
            {
                Interlocked.Increment(ref workCount);
                return Task.FromResult(32);
            }, CancellationToken.None);
            Assert.Equal(32, await next.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(1, Volatile.Read(ref admittedCount));
            Assert.Equal(1, Volatile.Read(ref workCount));
        }
        finally
        {
            queue.SlotWaitStarted = null;
            cancellation.Cancel();
            secondSlot.Release();
            try { await failed.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            if (next is { IsCompleted: false })
                await next.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task RunAsync_AnUncontendedJobDoesNotPublishAWaitEvent()
    {
        var slotNames = UniqueSlotNames(2);
        using var queue = new MachinePanGlossQueue(slotNames);
        var events = new ConcurrentQueue<bool>();

        var result = await queue.RunAsync("uncontended", (_, _) => Task.FromResult(7),
            CancellationToken.None, events.Enqueue).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(7, result);
        Assert.Empty(events);
    }

    [RequiresUnixFact]
    public async Task RunAsync_AcrossProcessesWaitsUntilEveryMachineSlotIsReleased()
    {
        if (Environment.GetEnvironmentVariable(ChildSlotVariable) is { Length: > 0 } childSlotName)
        {
            using var owner = new WorkerMutexOwner(childSlotName, machineWide: true);
            Assert.True(owner.TryAcquire());
            var readyPath = Environment.GetEnvironmentVariable(ChildReadyPathVariable)
                ?? throw new InvalidOperationException("The child ready path is required.");
            var releasePath = Environment.GetEnvironmentVariable(ChildReleasePathVariable)
                ?? throw new InvalidOperationException("The child release path is required.");
            await File.WriteAllTextAsync(readyPath, string.Empty);
            await Wait.UntilAsync(() => File.Exists(releasePath), timeout: TimeSpan.FromSeconds(15));
            return;
        }

        var slotNames = UniqueSlotNames(2);
        var scratch = Path.Combine(Path.GetTempPath(), "MotifPanGlossQueue-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        var readyFile = Path.Combine(scratch, "ready");
        var releaseFile = Path.Combine(scratch, "release");
        var projectPath = Path.Combine(FindRepositoryRoot(), "tests", "SIL.Motif.Tests.Worker",
            "SIL.Motif.Tests.Worker.csproj");
        var childStart = DotnetTestProcess.CreateTestStartInfo(projectPath,
            "FullyQualifiedName=SIL.Motif.Tests.Worker.MachinePanGlossQueueTests.RunAsync_AcrossProcessesWaitsUntilEveryMachineSlotIsReleased");
        childStart.Environment[ChildSlotVariable] = slotNames[1];
        childStart.Environment[ChildReadyPathVariable] = readyFile;
        childStart.Environment[ChildReleasePathVariable] = releaseFile;

        using var child = Process.Start(childStart)
            ?? throw new InvalidOperationException("Could not start the child test process.");
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        var releaseJobs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await Wait.UntilAsync(() => File.Exists(readyFile), timeout: TimeSpan.FromSeconds(15));

            using var queue = new MachinePanGlossQueue(slotNames);
            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstWaitingForSlot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondWaitingForSlot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.SlotWaitStarted = jobId =>
            {
                if (jobId == "first") firstWaitingForSlot.TrySetResult();
                if (jobId == "second") secondWaitingForSlot.TrySetResult();
            };
            var first = queue.RunAsync("first", async (_, cancellationToken) =>
            {
                firstStarted.SetResult();
                await releaseJobs.Task.WaitAsync(cancellationToken);
                return 1;
            }, CancellationToken.None);
            await firstWaitingForSlot.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(firstStarted.Task.IsCompleted);

            await File.WriteAllTextAsync(releaseFile, string.Empty);
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var second = queue.RunAsync("second", (_, _) =>
            {
                secondStarted.SetResult();
                return Task.FromResult(2);
            }, CancellationToken.None);
            await secondWaitingForSlot.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(secondStarted.Task.IsCompleted);

            releaseJobs.SetResult();
            Assert.Equal(1, await first.WaitAsync(TimeSpan.FromSeconds(10)));
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, await second.WaitAsync(TimeSpan.FromSeconds(10)));
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(child.ExitCode == 0, $"Child test failed. stdout: {await output} stderr: {await error}");
        }
        finally
        {
            releaseJobs.TrySetResult();
            await File.WriteAllTextAsync(releaseFile, string.Empty);
            if (!child.HasExited)
            {
                try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (TimeoutException)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync();
                }
            }
            Directory.Delete(scratch, recursive: true);
        }
    }

    [RequiresWindowsFact]
    public async Task RunAsync_AdmitsOneProjectAtATimeInSubmissionOrder()
    {
        var slotNames = UniqueSlotNames(2);
        using var queue = new MachinePanGlossQueue(slotNames);
        var admissionOrder = new ConcurrentQueue<string>();
        var firstAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGates = new[] { "project-a", "project-b", "project-c" }
            .ToDictionary(id => id, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        Task<int> Enqueue(string jobId) => queue.RunAsync(jobId, async (_, ct) =>
        {
            admissionOrder.Enqueue(jobId);
            if (jobId == "project-a") firstAdmitted.TrySetResult();
            if (jobId == "project-b") secondAdmitted.TrySetResult();
            if (jobId == "project-c") thirdAdmitted.TrySetResult();
            await releaseGates[jobId].Task.WaitAsync(ct);
            return 0;
        }, CancellationToken.None);

        var first = Enqueue("project-a");
        var second = Enqueue("project-b");
        var third = Enqueue("project-c");

        await firstAdmitted.Task;
        Assert.Equal(new[] { "project-a" }, admissionOrder.ToArray());
        Assert.False(secondAdmitted.Task.IsCompleted);
        Assert.False(thirdAdmitted.Task.IsCompleted);
        releaseGates["project-a"].SetResult();
        await secondAdmitted.Task;
        Assert.Equal(new[] { "project-a", "project-b" }, admissionOrder.ToArray());
        Assert.False(thirdAdmitted.Task.IsCompleted);
        releaseGates["project-b"].SetResult();
        await thirdAdmitted.Task;
        releaseGates["project-c"].SetResult();

        await Task.WhenAll(first, second, third);
        Assert.Equal(new[] { "project-a", "project-b", "project-c" }, admissionOrder.ToArray());
    }

    [RequiresWindowsFact]
    [SupportedOSPlatform("windows")]
    public async Task RunAsync_AcrossTwoUserNamespaces_NeverExceedsOneAdmittedJob()
    {
        var slotNames = UniqueSlotNames(2);
        // Two queues sharing the same machine-global slot names, standing in for two user sessions.
        using var userA = new MachinePanGlossQueue(slotNames);
        using var userB = new MachinePanGlossQueue(slotNames);

        var gate = new object();
        var currentlyRunning = 0;
        var peakRunning = 0;
        var observedRates = new ConcurrentBag<uint>();
        var releaseAll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oneJobStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> Enqueue(MachinePanGlossQueue queue, string jobId) => queue.RunAsync(jobId, async (cpuJob, ct) =>
        {
            observedRates.Add(Assert.IsType<WindowsCpuJob>(cpuJob).QueryCpuRateControl().CpuRate);
            lock (gate)
            {
                peakRunning = Math.Max(peakRunning, ++currentlyRunning);
                oneJobStarted.TrySetResult();
            }
            try { await releaseAll.Task.WaitAsync(TimeSpan.FromSeconds(15), ct); }
            finally { lock (gate) currentlyRunning--; }
            return 0;
        }, CancellationToken.None);

        // Both queues lease every machine slot before starting any parser work.
        var tasks = new[]
        {
            Enqueue(userA, "a-1"), Enqueue(userA, "a-2"),
            Enqueue(userB, "b-1"), Enqueue(userB, "b-2"),
        };

        await oneJobStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseAll.SetResult();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(1, peakRunning);
        Assert.Equal(0, currentlyRunning);
        Assert.All(observedRates, rate => Assert.Equal((uint)WindowsCpuJob.CpuRateHardCapBasisPoints, rate));
    }

    [Trait("Quarantine", "#417")]
    [RequiresWindowsFact]
    public async Task RunAsync_CancelsAJobStillWaitingForASlotWithoutBlockingOthers()
    {
        var slotNames = UniqueSlotNames(1);
        using var queue = new MachinePanGlossQueue(slotNames);
        var holderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holderRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holderTask = queue.RunAsync("holder", async (_, ct) =>
        {
            holderStarted.SetResult();
            await holderRelease.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
            return 0;
        }, CancellationToken.None);
        // Events, not a clock: a holder that fails before it starts ends this wait with its own exception.
        await await Task.WhenAny(holderStarted.Task, holderTask).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(holderStarted.Task.IsCompleted);

        using var waitingJobCancellation = new CancellationTokenSource();
        var waitingTask = queue.RunAsync("waiting", (_, _) => Task.FromResult(0), waitingJobCancellation.Token);
        waitingJobCancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingTask)
            .WaitAsync(TimeSpan.FromSeconds(60));

        holderRelease.SetResult();
        Assert.Equal(0, await holderTask.WaitAsync(TimeSpan.FromSeconds(60)));

        // The cancelled waiter must not have leaked the slot it never held.
        var afterTask = queue.RunAsync("after", (_, _) => Task.FromResult(7), CancellationToken.None);
        Assert.Equal(7, await afterTask.WaitAsync(TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public async Task RunAsync_FailsAnAdmittedJobWhoseContainmentCannotBeCreatedAndReleasesItsSlot()
    {
        var slotNames = UniqueSlotNames(1);
        using var queue = new MachinePanGlossQueue(slotNames);
        queue.JobFactory = () => throw new InvalidOperationException("no job object");

        var failed = await Assert.ThrowsAsync<InvalidOperationException>(
            () => queue.RunAsync("broken", (_, _) => Task.FromResult(1), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.Equal("no job object", failed.Message);

        queue.JobFactory = null;
        Assert.Equal(7, await queue.RunAsync("after", (_, _) => Task.FromResult(7), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public async Task RunAsync_ReportsACancelledJobOnlyAfterItsParserProcessHasExited()
    {
        using var queue = new MachinePanGlossQueue(UniqueSlotNames(1));
        using var cancel = new CancellationTokenSource();
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.JobFactory = () => new InertContainment(exit.Task);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var child = new PanGlossChildProcess(new ExitingLaterChild(exit.Task));

        // The work leaves by cancellation without waiting for its process.
        var run = queue.RunAsync("cancelled-while-parked", async (job, token) =>
        {
            job.Remember(child);
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(60));
        await cancel.CancelAsync();

        await Task.Delay(Wait.Scaled(TimeSpan.FromMilliseconds(500)));
        Assert.False(run.IsCompleted);

        exit.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.True(child.HasExited);
    }

    private sealed class InertContainment(Task descendantsGone) : PanGlossContainmentJob(new(null, null, false, "", "", "", []))
    {
        internal override Task WaitForTerminatedDescendantsAsync(int processId, CancellationToken cancellationToken) =>
            descendantsGone.WaitAsync(cancellationToken);

        public override PanGlossChildProcess Start(ProcessStartInfo startInfo) => throw new NotSupportedException();
        public override void Terminate(PanGlossChildProcess process) { }
        public override void Dispose() { }
    }

    private sealed class ExitingLaterChild(Task exit) : IPanGlossChildProcess
    {
        public int Id => 1;
        public int ExitCode => 0;
        public bool HasExited => exit.IsCompleted;
        public PanGlossMemoryKill? MemoryKill => null;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => exit.WaitAsync(cancellationToken);
        public Task<string> ReadStandardOutputAsync() => Task.FromResult("");
        public Task<string> ReadStandardErrorAsync() => Task.FromResult("");
        public void KillProcessTree() { }
        public void Dispose() { }
    }

    [RequiresWindowsFact]
    public async Task MachinePanGlossQueue_RecoversASlotAbandonedByADeadOwner()
    {
        var abandonedSlotName = UniqueSlotNames(1)[0];
        AbandonMutex(abandonedSlotName);

        using var queue = new MachinePanGlossQueue(new[] { abandonedSlotName });

        var result = await queue.RunAsync("recovered", (_, _) => Task.FromResult(42), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(42, result);
    }

    private static string[] UniqueSlotNames(int count)
    {
        var suffix = Guid.NewGuid().ToString("N");
        return Enumerable.Range(0, count).Select(i => $"Global\\MotifPanGlossSlotTest-{suffix}-{i}").ToArray();
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Motif.sln"))) return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Could not find Motif.sln above the test output directory.");
    }

    // Simulates a dead owner: a Win32 mutex abandons when its owning thread exits without releasing.
    private static void AbandonMutex(string name)
    {
        var acquired = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            var mutex = new Mutex(false, name);
            mutex.WaitOne();
            acquired.Set();
        });
        thread.IsBackground = true;
        thread.Start();
        if (!acquired.Wait(TimeSpan.FromSeconds(5)))
            throw new TimeoutException("The victim thread did not acquire the mutex in time.");
        thread.Join(TimeSpan.FromSeconds(5));
    }
}
