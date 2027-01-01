using SIL.Motif.Host;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Threading;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class MachinePanGlossQueueTests
{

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
            var error = await Assert.ThrowsAsync<IOException>(() => Wait.Bound(queue.RunAsync("denied",
                (_, _) => Task.FromResult(0), CancellationToken.None, waitEvents.Enqueue),
                "the denied slot was refused"));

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
    public async Task AWaitNoticeReachesStandardErrorWhileACollectingCallIsStillWaiting()
    {
        var error = new FirstLine();
        using var scope = InvocationOutput.Begin(error, NoticeMode.Collect);
        var slot = "MotifWaitNoticeTest-" + Guid.NewGuid().ToString("N");
        using var queue = new MachinePanGlossQueue(new[] { slot });
        queue.NoticeDelay = TimeSpan.Zero;
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = queue.RunAsync("holding", (_, _) => release.Task, CancellationToken.None);

        var waiting = queue.RunAsync("waiting", (_, _) => Task.FromResult(0), CancellationToken.None);
        var line = await Wait.Bound(error.Written, "the wait was named on standard error");

        Assert.StartsWith("motif: waiting for the machine's PanGloss parser slots", line);
        Assert.False(waiting.IsCompleted);
        release.SetResult(0);
        await Wait.Bound(Task.WhenAll(holding, waiting), "both jobs ran");
        Assert.Contains(scope.Notices, notice => notice.Kind == NoticeKinds.Wait);
    }

    [Fact]
    public async Task AJobWhoseAdmissionThrowsFailsAloneAndFreesTheSlotItHeld()
    {
        var slotNames = UniqueSlotNames(2);
        using var elsewhere = new WorkerMutexOwner(slotNames[1], machineWide: true);
        Assert.True(elsewhere.TryAcquire());
        using var queue = new MachinePanGlossQueue(slotNames);
        queue.NoticeDelay = TimeSpan.Zero;
        var heldAtTheThrow = false;
        var thrown = new InvalidOperationException("the notice sink is broken");
        queue.WaitNotice = _ =>
        {
            using var probe = new WorkerMutexOwner(slotNames[0], machineWide: true);
            heldAtTheThrow = !probe.TryAcquire();
            throw thrown;
        };
        var limit = TimeSpan.FromSeconds(30);

        var failing = queue.RunAsync("failing", (_, _) => Task.FromResult(1), CancellationToken.None);
        var failure = await Wait.Bound(Assert.ThrowsAsync<InvalidOperationException>(() => failing),
            "the job whose admission threw settled", limit);

        Assert.Same(thrown, failure);
        Assert.True(heldAtTheThrow);
        queue.WaitNotice = _ => { };
        elsewhere.Release();
        Assert.Equal(2, await Wait.Bound(queue.RunAsync("next", (_, _) => Task.FromResult(2), CancellationToken.None),
            "the next job in the lane ran", limit));
    }

    private sealed class FirstLine : StringWriter
    {
        private readonly TaskCompletionSource<string> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> Written => _first.Task;

        public override void WriteLine(string? value) => _first.TrySetResult(value ?? "");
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
            try { await releaseAll.Task.WaitAsync(ct); }
            finally { lock (gate) running--; }
            return 0;
        }, CancellationToken.None);

        var tasks = new[]
        {
            Enqueue(userA, "a-1"), Enqueue(userA, "a-2"),
            Enqueue(userB, "b-1"), Enqueue(userB, "b-2"),
        };
        await Wait.UntilAsync(() => Volatile.Read(ref peak) == 1);
        releaseAll.SetResult();
        await Wait.Bound(Task.WhenAll(tasks), "all the runs (tasks) settled");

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
            await releaseBatch.Task.WaitAsync(ct);
            return 0;
        }, CancellationToken.None);
        await Wait.Bound(batchRunning.Task, "the batch job got its slot and started");

        try
        {
            var small = await Wait.Bound(smallUser.RunAsync("small", (_, _) => Task.FromResult(7), CancellationToken.None,
                jobClass: PanGlossJobClass.Small), "the small job ran beside the batch");

            Assert.Equal(7, small);
            Assert.False(batch.IsCompleted);
        }
        finally
        {
            releaseBatch.TrySetResult();
            await Wait.Bound(batch, "the batch run settled");
        }
    }

    [RequiresUnixFact]
    public async Task RunAsync_SmallJobsRunOneAtATimeAcrossQueuesAndNeverBehindALaterBatchQueuedInTheSameQueue()
    {
        // Waiting jobs poll on the lane's clock, so each step is one more look that found no slot.
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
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

        // The queue reports a failed slot acquisition through onAdmissionWait, so a test knows a job is parked.
        var parked = new Dictionary<string, TaskCompletionSource>();
        Action<bool> Parked(string id)
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            parked[id] = signal;
            return waiting => { if (waiting) signal.TrySetResult(); };
        }

        Task<int> Small(MachinePanGlossQueue queue, string id, Func<Task>? hold) => queue.RunAsync(id, async (_, _) =>
        {
            lock (gate) peak = Math.Max(peak, ++running);
            try { if (hold is not null) await hold(); }
            finally { lock (gate) running--; }
            return 1;
        }, CancellationToken.None, Parked(id), PanGlossJobClass.Small);

        // A batch holds every slot and a second batch waits behind it in the same queue.
        var batch = queueA.RunAsync("batch", async (_, ct) =>
        {
            batchRunning.SetResult();
            await releaseBatch.Task.WaitAsync(ct);
            return 0;
        }, CancellationToken.None);
        await Wait.Bound(batchRunning.Task, "the batch job got its slot and started");
        var armedBeforeLaterBatch = lane.Clock.PendingTimers;
        var laterBatch = queueA.RunAsync("later-batch", (_, _) => Task.FromResult(0), CancellationToken.None, Parked("later-batch"));
        await Wait.Bound(parked["later-batch"].Task, "later-batch was told to wait for a slot");
        await Wait.UntilAsync(() => lane.Clock.PendingTimers > armedBeforeLaterBatch, "later-batch armed a poll for its slot");

        var first = Small(queueB, "small-1", async () =>
        {
            firstRunning.SetResult();
            await Wait.Bound(releaseFirst.Task, "the test released the first job");
        });
        await Wait.Bound(firstRunning.Task, "the first small job got its slot and started");
        var pollersBefore = lane.Clock.PendingTimers;
        var second = Small(queueA, "small-2", null);
        var third = Small(queueB, "small-3", null);
        foreach (var id in new[] { "small-2", "small-3" })
            await Wait.Bound(parked[id].Task, $"{id} was told to wait for a slot");
        await Wait.UntilAsync(() => lane.Clock.PendingTimers >= pollersBefore + 2,
            "small-2 and small-3 each armed a poll for their slot");
        for (var look = 0; look < 3; look++)
        {
            var created = lane.Clock.TimersCreated;
            lane.Clock.Advance(LongestPoll);
            await Wait.UntilAsync(() => lane.Clock.TimersCreated >= created + 3 || second.IsCompleted || third.IsCompleted || laterBatch.IsCompleted,
                "the three waiting jobs looked for their slot again, or one of them ran");
        }
        Assert.False(second.IsCompleted, "small-2 ran while small-1 held the small slot");
        Assert.False(third.IsCompleted, "small-3 ran while small-1 held the small slot");
        Assert.False(laterBatch.IsCompleted, "the later batch ran while the first batch held every slot");

        releaseFirst.SetResult();
        await StepUntilAsync(lane, Task.WhenAll(first, second, third), "the three small runs settled in turn");
        Assert.False(laterBatch.IsCompleted);
        releaseBatch.SetResult();
        await StepUntilAsync(lane, Task.WhenAll(batch, laterBatch), "the batch and the later batch settled in turn");
        Assert.Equal(1, peak);
    }

    [RequiresUnixFact]
    public async Task RunAsync_RecordsTheSlotWaitAndTheOverlapOfEachSmallRunInTheAdmissionLog()
    {
        // The queue measures the wait and the overlap on the timing lane's clock, so the test steps it.
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        var slotNames = UniqueSlotNames(2);
        using var batchUser = new MachinePanGlossQueue(slotNames);
        using var smallUser = new MachinePanGlossQueue(slotNames);
        var batchRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batch = batchUser.RunAsync("batch", async (_, ct) =>
        {
            batchRunning.SetResult();
            await releaseBatch.Task.WaitAsync(ct);
            return 0;
        }, CancellationToken.None);
        await Wait.Bound(batchRunning.Task, "the batch job got its slot and started");

        using var log = PanGlossSlotWait.Collect();
        var firstRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = smallUser.RunAsync("small-1", async (_, _) =>
        {
            firstRunning.SetResult();
            await Wait.Bound(releaseFirst.Task, "the test released the first small job");
            return 1;
        }, CancellationToken.None, jobClass: PanGlossJobClass.Small, words: 7);
        await Wait.Bound(firstRunning.Task, "the first small job got its slot and started");
        var secondWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = smallUser.RunAsync("small-2", (_, _) => Task.FromResult(2), CancellationToken.None,
            waiting => { if (waiting) secondWaiting.TrySetResult(); }, PanGlossJobClass.Small, words: 3);
        await Wait.Bound(secondWaiting.Task, "the second small job began waiting for the slot");
        lane.Clock.Advance(TimeSpan.FromMilliseconds(300));
        releaseFirst.SetResult();
        await StepUntilAsync(lane, Task.WhenAll(first, second), "both small runs settled");
        releaseBatch.SetResult();
        await Wait.Bound(batch, "the batch run settled");

        var entries = log.Entries.Where(entry => entry.JobClass == PanGlossJobClass.Small).ToDictionary(e => e.JobId);
        Assert.Equal(7, entries["small-1"].Words);
        Assert.True(entries["small-1"].Overlapped >= TimeSpan.FromMilliseconds(300), $"small-1 overlapped the batch run by {entries["small-1"].Overlapped}, expected at least 300 ms");
        Assert.True(entries["small-2"].Waited >= TimeSpan.FromMilliseconds(200), $"small-2 waited {entries["small-2"].Waited} for its slot, expected at least 200 ms");
        Assert.Equal(3, entries["small-2"].Words);
    }

    [Fact]
    public void JobClassFor_SendsRecordedShortListsAndSingleWordReadsToTheSmallLane()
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
            // A second pass's raised limit: few stopped words stay small, many would hold the lane for hours.
            var raised = TimeSpan.FromSeconds(80);
            Assert.Equal(PanGlossJobClass.Small,
                PanGlossInvoker.JobClassFor(new PanGlossRequest.Batch("p.fwdata", Words(67), raised)));
            Assert.Equal(PanGlossJobClass.Batch,
                PanGlossInvoker.JobClassFor(new PanGlossRequest.Batch("p.fwdata", Words(68), raised)));
        }

        // A command's own short list takes the small lane whatever its limit and however a batch of it is spelled.
        using (PanGlossSlotWait.CollectForWords(1000))
        {
            Assert.Equal(PanGlossJobClass.Small, PanGlossInvoker.JobClassFor(
                new PanGlossRequest.Batch("p.fwdata", Words(140), TimeSpan.FromSeconds(540))));
            Assert.Equal(PanGlossJobClass.Small,
                PanGlossInvoker.JobClassFor(new PanGlossRequest.Batch("p.fwdata", Words(2000), null)));
        }
        Assert.Null(PanGlossSlotWait.CollectForWords(1001));

        Assert.Equal(PanGlossJobClass.Batch,
            PanGlossInvoker.JobClassFor(new PanGlossRequest.Batch("p.fwdata", Words(5), limit)));
        Assert.Equal(PanGlossJobClass.Diagnostic, PanGlossInvoker.JobClassFor(new PanGlossRequest.Trace("g.json", "w")));
        Assert.Equal(PanGlossJobClass.Diagnostic, PanGlossInvoker.JobClassFor(new PanGlossRequest.RejectionTrace("g.json", "w", 16)));
        Assert.Equal(PanGlossJobClass.Diagnostic,
            PanGlossInvoker.JobClassFor(new PanGlossRequest.WhyNot("g.json", "w",
                [new WhyNotCandidate([[new WhyNotChoice("m", null, null)]])])));
        Assert.Equal(PanGlossJobClass.Batch,
            PanGlossInvoker.JobClassFor(new PanGlossRequest.Import("p.fwdata", "g.json")));
        Assert.Equal(PanGlossJobClass.Batch,
            PanGlossInvoker.JobClassFor(new PanGlossRequest.Screen("g.json", "w", "q", "r", "s")));
        Assert.Equal(PanGlossJobClass.Small,
            PanGlossInvoker.JobClassFor(new PanGlossRequest.GenerateRequests("g.json", ["l"], "o")));
        Assert.Equal(PanGlossJobClass.Batch,
            PanGlossInvoker.JobClassFor(new PanGlossRequest.Facts("s.json", "{}")));
    }

    [Fact]
    public async Task RunAsync_ADiagnosticJobRunsBesideBothABatchAndASmallJob()
    {
        using var queue = new MachinePanGlossQueue(UniqueSlotNames(2));
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var batchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var smallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var batch = queue.RunAsync("batch", (_, _) =>
        {
            batchStarted.TrySetResult();
            return release.Task;
        }, CancellationToken.None, jobClass: PanGlossJobClass.Batch);
        var small = queue.RunAsync("small", (_, _) =>
        {
            smallStarted.TrySetResult();
            return release.Task;
        }, CancellationToken.None, jobClass: PanGlossJobClass.Small);

        await Wait.Bound(batchStarted.Task, "the batch job acquired its slots");
        await Wait.Bound(smallStarted.Task, "the small job acquired its slot");

        var diagnostic = await Wait.Bound(queue.RunAsync("diagnostic", (_, _) => Task.FromResult(7),
            CancellationToken.None, jobClass: PanGlossJobClass.Diagnostic), "the diagnostic job ran beside batch and small");
        Assert.Equal(7, diagnostic);

        Assert.Equal(PanGlossMemoryLimit.FromEnvironment(PanGlossJobClass.Small),
            PanGlossMemoryLimit.FromEnvironment(PanGlossJobClass.Diagnostic));

        release.SetResult(1);
        await Wait.Bound(Task.WhenAll(batch, small), "batch and small settled");
    }

    [RequiresUnixFact]
    public async Task RunAsync_ASmallJobsWaitNamesTheSmallLanesOwnHolder()
    {
        var slotNames = UniqueSlotNames(2);
        using var corpus = new MachinePanGlossQueue(slotNames);
        using var small = new MachinePanGlossQueue(slotNames);
        using var waiter = new MachinePanGlossQueue(slotNames);
        waiter.NoticeDelay = TimeSpan.Zero;
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var corpusHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var smallHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notice = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiter.WaitNotice = line => notice.TrySetResult(line);
        Task<int> first, second;
        using (PanGlossSlotWait.Begin("assess corpus", "corpus.fwdata", null))
            first = corpus.RunAsync("corpus", (_, _) => { corpusHeld.SetResult(); return release.Task; },
                CancellationToken.None);
        using (PanGlossSlotWait.Begin("check small", "small.fwdata", null))
            second = small.RunAsync("small", (_, _) => { smallHeld.SetResult(); return release.Task; },
                CancellationToken.None, jobClass: PanGlossJobClass.Small);
        await Wait.Bound(Task.WhenAll(corpusHeld.Task, smallHeld.Task), "both lanes are held");

        var waiting = waiter.RunAsync("waiting", (_, _) => Task.FromResult(0), CancellationToken.None,
            jobClass: PanGlossJobClass.Small);
        var line = await Wait.Bound(notice.Task, "the wait was named");

        Assert.Contains("small PanGloss parser lane", line);
        Assert.Contains("check small", line);
        Assert.DoesNotContain("assess corpus", line);
        release.SetResult(0);
        await Wait.Bound(Task.WhenAll(first, second, waiting), "every job ran");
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
        await Wait.Bound(holding.Task, "the holding job got its slot");
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.SlotWaitStarted = id => { if (id == "small-2") waiting.TrySetResult(); };
        using var cancel = new CancellationTokenSource();
        var second = queue.RunAsync("small-2", (_, _) => Task.FromResult(2), cancel.Token,
            jobClass: PanGlossJobClass.Small);
        await Wait.Bound(waiting.Task, "the second job started waiting for a slot");

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Wait.Bound(second, "the second run settled"));
        release.SetResult();
        await Wait.Bound(first, "the first run settled");
        Assert.Equal(3, await Wait.Bound(queue.RunAsync("small-3", (_, _) => Task.FromResult(3), CancellationToken.None,
            jobClass: PanGlossJobClass.Small), "the third small run settled"));
    }

    [RequiresUnixFact]
    public async Task RunAsync_ASmallJobWhoseWorkThrowsReleasesTheSmallLock()
    {
        var slotNames = UniqueSlotNames(2);
        using var queue = new MachinePanGlossQueue(slotNames);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Wait.Bound(queue.RunAsync<int>("throws",
            (_, _) => throw new InvalidOperationException("boom"), CancellationToken.None,
            jobClass: PanGlossJobClass.Small), "the throwing small run settled"));

        Assert.Equal(5, await Wait.Bound(queue.RunAsync("after", (_, _) => Task.FromResult(5), CancellationToken.None,
            jobClass: PanGlossJobClass.Small), "the small run after the failure settled"));
    }

    [RequiresUnixFact]
    public async Task RunAsync_AcrossProcessesASmallJobWaitsForTheSmallLockAndTakesItWhenItsOwnerProcessDies()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        var slotNames = UniqueSlotNames(2);
        var scratch = MachineScope.UniqueScratch("MotifPanGlossSmall-");
        Directory.CreateDirectory(scratch);
        var readyFile = Path.Combine(scratch, "ready");
        using var holder = LockHolderProcess.Start(MachineScope.PanGlossSmallLane(slotNames), readyFile);
        try
        {
            await holder.WaitUntilHeldAsync();
            using var queue = new MachinePanGlossQueue(slotNames);
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.SlotWaitStarted = _ => waiting.TrySetResult();
            var small = queue.RunAsync("small", (_, _) => Task.FromResult(9), CancellationToken.None,
                jobClass: PanGlossJobClass.Small);
            await Wait.Bound(waiting.Task, "the second job started waiting for a slot");
            await PollAgainAsync(lane, 3, () => small.IsCompleted);
            Assert.False(small.IsCompleted, "the small job ran while another process held the small lock");

            // A batch is not held by the small lock.
            Assert.Equal(4, await Wait.Bound(queue.RunAsync("batch", (_, _) => Task.FromResult(4), CancellationToken.None), "the batch run finished"));

            holder.Stop();
            await StepUntilAsync(lane, small, "the small job took the lock after its owner process died");
            Assert.Equal(9, await Wait.Bound(small, "the small run settled"));
        }
        finally
        {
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

        var parserDirectory = MachineScope.UniqueScratch("MotifPanGlossWait-");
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
            await Wait.Bound(waitStarted.Task, "the queued job began waiting for a slot");
            Assert.Equal([true], events.ToArray());
            Assert.Empty(FakeParser.Invocations(executable));

            firstSlot.Release();
            secondSlot.Release();
            Assert.IsType<PanGlossOutcome.Completed>(await Wait.Bound(pending, "the queued run settled"));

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
                try { await Wait.Bound(pending, "the queued run settled"); }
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

        var parserDirectory = MachineScope.UniqueScratch("MotifPanGlossCancelWait-");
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
            await Wait.Bound(waitStarted.Task, "the queued job began waiting for a slot");
            Assert.Equal([true], events.ToArray());
            Assert.Empty(FakeParser.Invocations(executable));
            cancellation.Cancel();
            Assert.IsType<PanGlossOutcome.Cancelled>(await Wait.Bound(pending, "the queued run settled"));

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
                try { await Wait.Bound(pending, "the queued run settled"); }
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
            await Wait.Bound(waitStarted.Task, "the queued job began waiting for a slot");
            Assert.Equal([true], events.ToArray());
            cancellation.Cancel();
            await Wait.Bound(Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting), "the waiting run settled");
            Assert.Equal([true, false], events.ToArray());

            firstSlot.Release();
            secondSlot.Release();
            Assert.Equal(19, await Wait.Bound(queue.RunAsync("next-caller", (_, _) => Task.FromResult(19),
                CancellationToken.None), "the next caller settled"));
        }
        finally
        {
            cancellation.Cancel();
            firstSlot.Release();
            secondSlot.Release();
            if (!waiting.IsCompleted)
            {
                try { await Wait.Bound(waiting, "the waiting run settled"); }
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
            await Wait.Bound(waitStarted.Task, "the queued job began waiting for a slot");
            Assert.Equal([true], events.ToArray());
            firstSlot.Release();
            secondSlot.Release();

            var error = await Wait.Bound(Assert.ThrowsAsync<InvalidOperationException>(() => failed), "the failing run settled");
            Assert.Equal("The admitted work failed.", error.Message);
            Assert.Equal([true, false], events.ToArray());
            Assert.Equal(29, await Wait.Bound(queue.RunAsync("after-failure", (_, _) => Task.FromResult(29),
                CancellationToken.None), "the run after the failure settled"));
        }
        finally
        {
            firstSlot.Release();
            secondSlot.Release();
            if (!failed.IsCompleted)
            {
                try { await Wait.Bound(failed, "the failing run settled"); }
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
            await Wait.Bound(waitStarted.Task, "the queued job began waiting for a slot");
            var error = await Wait.Bound(Assert.ThrowsAsync<IOException>(() => failed), "the failing run settled");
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
            Assert.Equal(32, await Wait.Bound(next, "the next run settled"));
            Assert.Equal(1, Volatile.Read(ref admittedCount));
            Assert.Equal(1, Volatile.Read(ref workCount));
        }
        finally
        {
            queue.SlotWaitStarted = null;
            cancellation.Cancel();
            secondSlot.Release();
            try { await Wait.Bound(failed, "the failing run settled"); }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            if (next is { IsCompleted: false })
                await Wait.Bound(next, "the next run settled");
        }
    }

    [Fact]
    public async Task RunAsync_AnUncontendedJobDoesNotPublishAWaitEvent()
    {
        var slotNames = UniqueSlotNames(2);
        using var queue = new MachinePanGlossQueue(slotNames);
        var events = new ConcurrentQueue<bool>();

        var result = await Wait.Bound(queue.RunAsync("uncontended", (_, _) => Task.FromResult(7),
            CancellationToken.None, events.Enqueue), "the uncontended run settled");

        Assert.Equal(7, result);
        Assert.Empty(events);
    }

    [RequiresUnixFact]
    public async Task RunAsync_AcrossProcessesWaitsUntilEveryMachineSlotIsReleased()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        var slotNames = UniqueSlotNames(2);
        var scratch = MachineScope.UniqueScratch("MotifPanGlossQueue-");
        Directory.CreateDirectory(scratch);
        var readyFile = Path.Combine(scratch, "ready");
        var releaseFile = Path.Combine(scratch, "release");
        using var holder = LockHolderProcess.Start(slotNames[1], readyFile, releaseFile);
        var releaseJobs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await holder.WaitUntilHeldAsync();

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
            await Wait.Bound(firstWaitingForSlot.Task, "the first job began waiting for a slot");
            await PollAgainAsync(lane, 3, () => firstStarted.Task.IsCompleted);
            Assert.False(firstStarted.Task.IsCompleted, "the first job ran while another process held a slot");

            await File.WriteAllTextAsync(releaseFile, string.Empty);
            await StepUntilAsync(lane, firstStarted.Task, "the first job took the slots once the other process released them");

            var second = queue.RunAsync("second", (_, _) =>
            {
                secondStarted.SetResult();
                return Task.FromResult(2);
            }, CancellationToken.None);
            await Wait.Bound(secondWaitingForSlot.Task, "the second job began waiting for a slot");
            await PollAgainAsync(lane, 3, () => secondStarted.Task.IsCompleted);
            Assert.False(secondStarted.Task.IsCompleted, "the second job ran while the first held the slots");

            releaseJobs.SetResult();
            Assert.Equal(1, await Wait.Bound(first, "the first run settled"));
            await StepUntilAsync(lane, secondStarted.Task, "the second job took the slots after the first finished");
            Assert.Equal(2, await Wait.Bound(second, "the second run settled"));
            await holder.AssertExitedCleanlyAsync();
        }
        finally
        {
            releaseJobs.TrySetResult();
            await File.WriteAllTextAsync(releaseFile, string.Empty);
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
        releaseGates["project-a"].SetResult();
        await secondAdmitted.Task;
        Assert.Equal(new[] { "project-a", "project-b" }, admissionOrder.ToArray());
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
            try { await releaseAll.Task.WaitAsync(ct); }
            finally { lock (gate) currentlyRunning--; }
            return 0;
        }, CancellationToken.None);

        // Both queues lease every machine slot before starting any parser work.
        var tasks = new[]
        {
            Enqueue(userA, "a-1"), Enqueue(userA, "a-2"),
            Enqueue(userB, "b-1"), Enqueue(userB, "b-2"),
        };

        await Wait.Bound(oneJobStarted.Task, "one job started");
        releaseAll.SetResult();
        await Wait.Bound(Task.WhenAll(tasks), "all the runs (tasks) settled");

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
            await holderRelease.Task.WaitAsync(ct);
            return 0;
        }, CancellationToken.None);
        // Events, not a clock: a holder that fails before it starts ends this wait with its own exception.
        await await Wait.Bound(Task.WhenAny(holderStarted.Task, holderTask), "the holder started or ended");
        Assert.True(holderStarted.Task.IsCompleted);

        using var waitingJobCancellation = new CancellationTokenSource();
        var waitingTask = queue.RunAsync("waiting", (_, _) => Task.FromResult(0), waitingJobCancellation.Token);
        waitingJobCancellation.Cancel();

        await Wait.Bound(Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingTask), "the waiting run was cancelled");

        holderRelease.SetResult();
        Assert.Equal(0, await Wait.Bound(holderTask, "the holder run settled"));

        // The cancelled waiter must not have leaked the slot it never held.
        var afterTask = queue.RunAsync("after", (_, _) => Task.FromResult(7), CancellationToken.None);
        Assert.Equal(7, await Wait.Bound(afterTask, "the run queued after the holder settled"));
    }

    [Fact]
    public async Task RunAsync_FailsAnAdmittedJobWhoseContainmentCannotBeCreatedAndReleasesItsSlot()
    {
        var slotNames = UniqueSlotNames(1);
        using var queue = new MachinePanGlossQueue(slotNames);
        queue.JobFactory = () => throw new InvalidOperationException("no job object");

        var failed = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Wait.Bound(queue.RunAsync("broken", (_, _) => Task.FromResult(1), CancellationToken.None), "the broken run finished"));
        Assert.Equal("no job object", failed.Message);

        queue.JobFactory = null;
        Assert.Equal(7, await Wait.Bound(queue.RunAsync("after", (_, _) => Task.FromResult(7), CancellationToken.None), "the after run finished"));
    }

    [Fact]
    public async Task RunAsync_ReportsACancelledJobOnlyAfterItsParserProcessHasExited()
    {
        using var queue = new MachinePanGlossQueue(UniqueSlotNames(1));
        using var cancel = new CancellationTokenSource();
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingForExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.JobFactory = () => new InertContainment(exit.Task, waitingForExit);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var child = new PanGlossChildProcess(new ExitingLaterChild(exit.Task));

        // The work leaves by cancellation without waiting for its process.
        var run = queue.RunAsync("cancelled-while-parked", async (job, token) =>
        {
            job.Remember(child);
            started.SetResult();
            await Wait.UntilCancelled(token);
            return 0;
        }, cancel.Token);
        await Wait.Bound(started.Task, "the job started");
        await cancel.CancelAsync();

        await Wait.Bound(waitingForExit.Task, "the queue began waiting for the parser process to exit under its confirm deadline");
        Assert.False(run.IsCompleted, "the run settled while its parser process had not exited");

        exit.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Wait.Bound(run, "the run settled"));
        Assert.True(child.HasExited);
    }

    [RequiresUnixFact]
    public async Task RunAsync_ACancelledJobWhoseParserNeverExitsIsReportedUnconfirmedAndNotCancelled()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        using var queue = new MachinePanGlossQueue(UniqueSlotNames(1));
        using var cancel = new CancellationTokenSource();
        var neverExits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingForExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.JobFactory = () => new InertContainment(neverExits.Task, waitingForExit);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var child = new PanGlossChildProcess(new ExitingLaterChild(neverExits.Task));
        var run = queue.RunAsync("cancelled-and-parked", async (job, token) =>
        {
            job.Remember(child);
            started.SetResult();
            await Wait.UntilCancelled(token);
            return 0;
        }, cancel.Token);
        await Wait.Bound(started.Task, "the job started and remembered its parser process");
        await cancel.CancelAsync();
        await Wait.Bound(waitingForExit.Task, "the queue began waiting for the parser process to exit under its confirm deadline");

        // Only the exit or the confirm budget may settle the run; the budget passes on the lane's clock.
        lane.Clock.Advance(TimeSpan.FromSeconds(6));

        await Assert.ThrowsAsync<ParserTerminationUnconfirmedException>(() =>
            Wait.Bound(run, "the run settled once its confirm budget passed"));
    }

    [Fact]
    public async Task RunAsync_SettlesWhenTheJobCannotBeQueriedForItsParserProcess()
    {
        using var queue = new MachinePanGlossQueue(UniqueSlotNames(1));
        queue.JobFactory = () => new UnqueryableContainment();
        using var child = new PanGlossChildProcess(new UnreadableChild());

        var run = queue.RunAsync("unqueryable", (job, _) =>
        {
            job.Remember(child);
            return Task.FromResult(0);
        }, CancellationToken.None);

        await Assert.ThrowsAsync<ParserTerminationUnconfirmedException>(() => Wait.Bound(run, "the run settled"));
    }

    private sealed class UnqueryableContainment() : PanGlossContainmentJob(new(null, null, false, "", "", "", []))
    {
        internal override Task WaitForTerminatedDescendantsAsync(int processId, CancellationToken cancellationToken) =>
            throw new System.ComponentModel.Win32Exception(5, "job query failed");

        public override PanGlossChildProcess Start(ProcessStartInfo startInfo) => throw new NotSupportedException();
        public override void Terminate(PanGlossChildProcess process) { }
        public override void Dispose() { }
    }

    private sealed class UnreadableChild : IPanGlossChildProcess
    {
        public int Id => 2;
        public int ExitCode => 0;
        public bool HasExited => throw new InvalidOperationException("No process is associated with this object.");
        public PanGlossMemoryKill? MemoryKill => null;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<string> ReadStandardOutputAsync() => Task.FromResult("");
        public Task<string> ReadStandardErrorAsync() => Task.FromResult("");
        public void KillProcessTree() { }
        public void Dispose() { }
    }

    // A step this long reaches every waiter's next look, first in line or behind it.
    private static readonly TimeSpan LongestPoll = TimeSpan.FromMilliseconds(250);

    // Steps the lane so a waiting job looks again for its slot, stopping early if it ran.
    private static async Task PollAgainAsync(SteppedLane lane, int looks, Func<bool> ran)
    {
        await Wait.UntilAsync(() => lane.Clock.PendingTimers >= 1 || ran(), "the waiting job armed a poll for its slot");
        for (var look = 0; look < looks && !ran(); look++)
        {
            var created = lane.Clock.TimersCreated;
            lane.Clock.Advance(LongestPoll);
            await Wait.UntilAsync(() => lane.Clock.TimersCreated > created || ran(), "the waiting job looked for its slot again");
        }
    }

    // A waiting job takes a freed slot on its next poll, which comes when the lane's clock moves.
    private static Task StepUntilAsync(SteppedLane lane, Task done, string why) =>
        Wait.UntilAsync(() => { lane.Clock.Advance(LongestPoll); return done.IsCompleted; }, why);

    private sealed class InertContainment(Task descendantsGone, TaskCompletionSource? waiting = null)
        : PanGlossContainmentJob(new(null, null, false, "", "", "", []))
    {
        internal override Task WaitForTerminatedDescendantsAsync(int processId, CancellationToken cancellationToken)
        {
            // The probe passes a cancelled token; only the wait under the armed confirm deadline passes a live one.
            if (!cancellationToken.IsCancellationRequested) waiting?.TrySetResult();
            return descendantsGone.WaitAsync(cancellationToken);
        }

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

        var result = await Wait.Bound(queue.RunAsync("recovered", (_, _) => Task.FromResult(42), CancellationToken.None),
            "the abandoned slot was recovered");

        Assert.Equal(42, result);
    }

    [RequiresWindowsFact]
    public void WorkerMutexOwner_AcquiresAMutexItsOwnerAbandoned()
    {
        var name = UniqueSlotNames(1)[0];
        AbandonMutex(name);

        using var owner = new WorkerMutexOwner(name, machineWide: true);

        Assert.True(owner.TryAcquire(), "a mutex abandoned by a dead owner was not acquired");
    }

    [RequiresUnixFact]
    public async Task BeginBatchLeaseScope_HoldsBatchSlotsAcrossTailPhasesWithoutReleasingToWaiters()
    {
        var slotNames = UniqueSlotNames(2);
        using var queueA = new MachinePanGlossQueue(slotNames);
        using var queueB = new MachinePanGlossQueue(slotNames);
        var waiterStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new ConcurrentQueue<string>();
        queueB.SlotWaitStarted = id =>
        {
            if (id == "other-batch") waiterStarted.TrySetResult();
        };

        Task<int> otherTask;
        using (var log = PanGlossSlotWait.Collect())
        {
            await using (queueA.BeginBatchLeaseScope())
            {
                await Wait.Bound(queueA.RunAsync("assess:batch", (_, _) =>
                {
                    order.Enqueue("assess:batch");
                    return Task.FromResult(1);
                }, CancellationToken.None), "first batch phase completed");

                otherTask = queueB.RunAsync("other-batch", (_, _) =>
                {
                    order.Enqueue("other-batch");
                    return Task.FromResult(3);
                }, CancellationToken.None);
                await Wait.Bound(waiterStarted.Task, "other queue waited for the held slots");

                await Wait.Bound(queueA.RunAsync("assess:retry-stopped", (_, _) =>
                {
                    order.Enqueue("assess:retry-stopped");
                    return Task.FromResult(2);
                }, CancellationToken.None), "tail phase reused the held batch slots");
                Assert.False(otherTask.IsCompleted);
            }

            Assert.Equal(3, await Wait.Bound(otherTask, "other queue acquired slots after scope exit"));
            var retryAdmission = Assert.Single(log.Entries, entry => entry.JobId == "assess:retry-stopped");
            Assert.Equal(TimeSpan.Zero, retryAdmission.Waited);
        }

        Assert.Equal(["assess:batch", "assess:retry-stopped", "other-batch"], order.ToArray());
    }

    [RequiresUnixFact]
    public async Task BeginBatchLeaseScope_DoesNotAcquireBatchSlotsForSmallLaneWork()
    {
        var slotNames = UniqueSlotNames(2);
        using var firstSlot = new WorkerMutexOwner(slotNames[0], machineWide: true);
        using var secondSlot = new WorkerMutexOwner(slotNames[1], machineWide: true);
        Assert.True(firstSlot.TryAcquire());
        Assert.True(secondSlot.TryAcquire());
        using var queue = new MachinePanGlossQueue(slotNames);

        await using (queue.BeginBatchLeaseScope())
        {
            var result = await Wait.Bound(queue.RunAsync("small-only", (_, _) => Task.FromResult(7),
                CancellationToken.None, jobClass: PanGlossJobClass.Small), "small job ran while batch slots busy");
            Assert.Equal(7, result);
        }
    }

    [RequiresUnixFact]
    public async Task BeginBatchLeaseScope_ReleasesBatchSlotsOnException()
    {
        var slotNames = UniqueSlotNames(2);
        using var queueA = new MachinePanGlossQueue(slotNames);
        using var queueB = new MachinePanGlossQueue(slotNames);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using (queueA.BeginBatchLeaseScope())
            {
                await Wait.Bound(queueA.RunAsync("first", (_, _) => Task.FromResult(1),
                    CancellationToken.None), "first phase acquired slots");
                await Wait.Bound(queueA.RunAsync<int>("boom", (_, _) => throw new InvalidOperationException("fail"),
                    CancellationToken.None), "failing tail phase ran");
            }
        });

        Assert.Equal(9, await Wait.Bound(queueB.RunAsync("after", (_, _) => Task.FromResult(9),
            CancellationToken.None), "other queue acquired slots after exception"));
    }

    [RequiresUnixFact]
    public async Task ObserveAdmissionWaits_FiresForWaitEvenWithoutRequestCallbackAndAcrossNestedScope()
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

        using (PanGlossSlotWait.ObserveAdmissionWaits(events.Enqueue))
        using (PanGlossSlotWait.Begin("nested", "project.fwdata"))
        {
            var pending = queue.RunAsync("ambient-wait", (_, _) => Task.FromResult(1),
                CancellationToken.None, onAdmissionWait: null);
            await Wait.Bound(waitStarted.Task, "queued job waited for slots");
            Assert.Equal([true], events.ToArray());

            firstSlot.Release();
            secondSlot.Release();
            Assert.Equal(1, await Wait.Bound(pending, "queued job finished"));
        }

        Assert.Equal([true, false], events.ToArray());
    }

    [RequiresUnixFact]
    public async Task BeginBatchLeaseScope_SmallRetryReusesHeldBatchLeaseEvenWhenSmallLaneIsBusy()
    {
        var slotNames = UniqueSlotNames(2);
        using var smallLock = new WorkerMutexOwner(MachineScope.PanGlossSmallLane(slotNames), machineWide: true);
        Assert.True(smallLock.TryAcquire());
        var scratch = MachineScope.UniqueScratch("MotifBatchLeaseSmallRetry-");
        Directory.CreateDirectory(scratch);
        try
        {
            var executable = FakeParser.CopyRecordingInvocations(Path.Combine(scratch, "parser"));
            var fwdata = Path.Combine(scratch, "grammar.fwdata");
            await File.WriteAllTextAsync(fwdata, "grammar bytes");
            var bigWords = Enumerable.Range(0, PanGlossInvoker.SmallBatchWordLimit + 1).Select(i => "w" + i).ToArray();
            var retryWords = new[] { "slow1", "slow2" };

            using var queue = new MachinePanGlossQueue(slotNames);
            using var invoker = new PanGlossInvoker(executable, queue);
            using var log = PanGlossSlotWait.Collect();
            Assert.Equal(PanGlossJobClass.Batch,
                PanGlossInvoker.JobClassFor(new PanGlossRequest.Batch(fwdata, bigWords, TimeSpan.FromSeconds(1))));
            Assert.Equal(PanGlossJobClass.Small,
                PanGlossInvoker.JobClassFor(new PanGlossRequest.Batch(fwdata, retryWords, TimeSpan.FromSeconds(1))));

            await using (invoker.BeginBatchLeaseScope())
            {
                var first = await Wait.Bound(invoker.RunAsync(
                    new PanGlossRequest.Batch(fwdata, bigWords, TimeSpan.FromSeconds(1)),
                    "assess:batch", CancellationToken.None), "first batch phase completed");
                Assert.IsType<PanGlossOutcome.Completed>(first);

                var retry = await Wait.Bound(invoker.RunAsync(
                    new PanGlossRequest.Batch(fwdata, retryWords, TimeSpan.FromSeconds(1)),
                    "assess:retry-stopped", CancellationToken.None), "small retry reused held batch lease");
                Assert.IsType<PanGlossOutcome.Completed>(retry);
            }

            var retryAdmission = Assert.Single(log.Entries, entry => entry.JobId == "assess:retry-stopped");
            Assert.Equal(TimeSpan.Zero, retryAdmission.Waited);
            Assert.Equal(PanGlossJobClass.Batch, retryAdmission.JobClass);
        }
        finally
        {
            smallLock.Release();
            try { Directory.Delete(scratch, recursive: true); }
            catch (IOException) { }
        }
    }

    [RequiresUnixFact]
    public async Task BeginBatchLeaseScope_NestedScopeOnSameQueueReusesOuterLeaseWithoutDeadlock()
    {
        var slotNames = UniqueSlotNames(2);
        using var queueA = new MachinePanGlossQueue(slotNames);
        using var queueB = new MachinePanGlossQueue(slotNames);
        var waiterStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queueB.SlotWaitStarted = id =>
        {
            if (id == "other-batch") waiterStarted.TrySetResult();
        };

        Task<int> otherTask;
        await using (queueA.BeginBatchLeaseScope())
        {
            Assert.Equal(1, await Wait.Bound(queueA.RunAsync("outer-1", (_, _) => Task.FromResult(1),
                CancellationToken.None), "outer first job acquired slots"));
            otherTask = queueB.RunAsync("other-batch", (_, _) => Task.FromResult(4), CancellationToken.None);
            await Wait.Bound(waiterStarted.Task, "other queue waited for outer lease");

            await using (queueA.BeginBatchLeaseScope())
            {
                Assert.Equal(2, await Wait.Bound(queueA.RunAsync("inner", (_, _) => Task.FromResult(2),
                    CancellationToken.None), "inner job reused outer lease"));
            }

            Assert.False(otherTask.IsCompleted);
            Assert.Equal(3, await Wait.Bound(queueA.RunAsync("outer-2", (_, _) => Task.FromResult(3),
                CancellationToken.None), "outer second job still held lease after inner exit"));
            Assert.False(otherTask.IsCompleted);
        }

        Assert.Equal(4, await Wait.Bound(otherTask, "other queue acquired slots after outer exit"));
    }

    [RequiresUnixFact]
    public async Task BeginBatchLeaseScope_RunAfterQueueDisposeThrowsObjectDisposedException()
    {
        var slotNames = UniqueSlotNames(2);
        var queue = new MachinePanGlossQueue(slotNames);
        await using (queue.BeginBatchLeaseScope())
        {
            Assert.Equal(1, await Wait.Bound(queue.RunAsync("first", (_, _) => Task.FromResult(1),
                CancellationToken.None), "first job acquired slots"));
            queue.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                queue.RunAsync("after-dispose", (_, _) => Task.FromResult(2), CancellationToken.None));
        }
    }

    [RequiresUnixFact]
    public async Task ObserveAdmissionWaits_RunsOuterObserverEvenWhenPreviousThrows()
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

        using (PanGlossSlotWait.ObserveAdmissionWaits(_ => throw new InvalidOperationException("previous boom")))
        using (PanGlossSlotWait.ObserveAdmissionWaits(events.Enqueue))
        {
            var pending = queue.RunAsync("throwing-prev", (_, _) => Task.FromResult(1), CancellationToken.None);
            await Wait.Bound(waitStarted.Task, "queued job waited for slots");
            firstSlot.Release();
            secondSlot.Release();
            Assert.Equal(1, await Wait.Bound(pending, "queued job completed"));
        }

        Assert.Equal([true, false], events.ToArray());
    }

    private static string[] UniqueSlotNames(int count)
    {
        var suffix = Guid.NewGuid().ToString("N");
        return Enumerable.Range(0, count).Select(i => $"Global\\MotifPanGlossSlotTest-{suffix}-{i}").ToArray();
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
        Wait.Bound(acquired, "the victim thread acquired the mutex");
        Assert.True(thread.Join(Wait.Scaled(TimeSpan.FromSeconds(30))), "the victim thread had not exited, so its mutex was still owned and not abandoned");
    }
}
