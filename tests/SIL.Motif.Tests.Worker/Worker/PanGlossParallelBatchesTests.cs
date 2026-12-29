using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>The machine setting that lets two whole-corpus runs hold the parser at once, one slot each.</summary>
public sealed class PanGlossParallelBatchesTests : IDisposable
{
    private readonly string[] _slots;

    public PanGlossParallelBatchesTests()
    {
        var name = "MotifParallelBatchTest-" + Guid.NewGuid().ToString("N");
        _slots = [name + "-0", name + "-1"];
    }

    public void Dispose()
    {
        foreach (var path in PanGlossSlotHolder.PathsFor(_slots))
            if (File.Exists(path)) File.Delete(path);
    }

    [Fact]
    public async Task TwoRunsShareTheMachineAndAThirdWaits()
    {
        using var first = new Run(_slots, "2");
        using var second = new Run(_slots, "2");
        await Wait.Bound(first.Started, "the first run holds a slot");
        await Wait.Bound(second.Started, "the second run holds the other slot");
        using var third = new Run(_slots, "2");

        await Wait.Bound(third.Waiting, "the third run waits");
        Assert.False(third.Started.IsCompleted);

        await first.FinishAsync();
        await Wait.Bound(third.Started, "the third run takes the freed slot");
        await second.FinishAsync();
        await third.FinishAsync();
    }

    [Theory]
    [InlineData("1", "2")]
    [InlineData("2", "1")]
    [InlineData(null, null)]
    public async Task ARunThatTakesBothSlotsNeverOverlapsAnother(string? holding, string? waiting)
    {
        using var first = new Run(_slots, holding);
        await Wait.Bound(first.Started, "the first run holds its slots");
        using var second = new Run(_slots, waiting);

        await Wait.Bound(second.Waiting, "the second run waits");
        Assert.False(second.Started.IsCompleted);

        await first.FinishAsync();
        await Wait.Bound(second.Started, "the second run takes the freed slots");
        await second.FinishAsync();
    }

    [Fact]
    public async Task ARunThatEndsLeavesTheOtherHoldersRecord()
    {
        var records = PanGlossSlotHolder.PathsFor(_slots);
        using var first = new Run(_slots, "2");
        await Wait.Bound(first.Started, "the first run holds a slot");
        using var second = new Run(_slots, "2");
        await Wait.Bound(second.Started, "the second run holds the other slot");
        Assert.All(records, path => Assert.True(File.Exists(path), path));

        await first.FinishAsync();

        Assert.False(File.Exists(records[0]));
        Assert.NotNull(PanGlossSlotHolder.ReadAny(records));
        await second.FinishAsync();
        Assert.Null(PanGlossSlotHolder.ReadAny(records));
    }

    [Fact]
    public async Task BothSlotRunRecordsOnFirstSlotEvenWhenSecondSlotOpensFirst()
    {
        var records = PanGlossSlotHolder.PathsFor(_slots);
        var project = Path.Combine(SIL.Motif.Host.MachineScope.TempRoot, "both-slot-" + Guid.NewGuid().ToString("N") + ".fwdata");
        using var firstSlot = new WorkerMutexOwner(_slots[0], machineWide: true);
        Assert.True(firstSlot.TryAcquire());
        using var queue = new MachinePanGlossQueue(_slots);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.SlotWaitStarted = _ => waiting.TrySetResult();

        Task<int> pending;
        using (PanGlossSlotWait.Begin("trial after-assess", project))
        {
            pending = queue.RunAsync("both-slot-job", (_, _) =>
            {
                started.TrySetResult();
                return release.Task;
            }, CancellationToken.None);
        }

        try
        {
            await Wait.Bound(waiting.Task, "the both-slot run waited for slot 0");
            await Wait.UntilAsync(() => File.Exists(records[1]),
                "the waiting run never recorded its partial hold on slot 1");

            firstSlot.Release();
            await Wait.Bound(started.Task, "the both-slot run acquired both slots");

            Assert.True(File.Exists(records[0]));
            Assert.False(File.Exists(records[1]));
            Assert.Contains("trial after-assess", PanGlossSlotWait.DescribeProjectHolder(project, _slots));

            release.TrySetResult(1);
            await Wait.Bound(pending, "the both-slot run finished");
            Assert.False(File.Exists(records[0]));
            Assert.False(File.Exists(records[1]));
        }
        finally
        {
            firstSlot.Release();
            release.TrySetResult(1);
            if (!pending.IsCompleted)
            {
                try { await Wait.Bound(pending, "the both-slot run stopped", TimeSpan.FromSeconds(10)); }
                catch (OperationCanceledException) { }
            }
        }
    }

    [Fact]
    public async Task AHeldBatchLeaseKeepsOneSlotAndLeavesTheOther()
    {
        using var env = MotifSettings.Push((MotifSettings.ParserBatches, "2"));
        using var leasing = new MachinePanGlossQueue(_slots);
        await using (leasing.BeginBatchLeaseScope())
        {
            await leasing.RunAsync("first phase", (_, _) => Task.FromResult(0), CancellationToken.None);
            using var other = new Run(_slots, "2");
            await Wait.Bound(other.Started, "another run takes the other slot");
            await Wait.Bound(leasing.RunAsync("second phase", (_, _) => Task.FromResult(0), CancellationToken.None),
                "the second phase runs on the held slot");
            await other.FinishAsync();
        }
    }

    [Fact]
    public async Task PairedBatchesUnderTwoSlotsReuseTheTicketWithoutRequeueingUnlessYielded()
    {
        using var env = MotifSettings.Push((MotifSettings.ParserBatches, "2"));
        using var leasing = new MachinePanGlossQueue(_slots);
        var waitedSecond = false;
        var log = PanGlossSlotWait.Collect();
        try
        {
            await using (leasing.BeginBatchLeaseScope())
            {
                await leasing.RunAsync("batch-1", (_, _) => Task.FromResult(0), CancellationToken.None);
                // Fill the second slot and park a third waiter behind both slots.
                using var neighbor = new Run(_slots, "2");
                await Wait.Bound(neighbor.Started, "neighbor takes the second slot");
                using var waiter = new Run(_slots, "2");
                await Wait.Bound(waiter.Waiting, "waiter queues behind both slots");

                await Wait.Bound(leasing.RunAsync("batch-2", (_, _) => Task.FromResult(0), CancellationToken.None,
                    waiting => { if (waiting) waitedSecond = true; }),
                    "batch-2 reuses the held slot without waiting behind the queued run");
                Assert.False(waitedSecond);
                Assert.False(waiter.Started.IsCompleted);

                // Explicit cooperative give-way still releases the held slot so the waiter runs.
                await leasing.YieldHeldBatchLeaseAsync();
                await Wait.Bound(waiter.Started, "waiter takes the slot after explicit yield");
                await waiter.FinishAsync();
                await neighbor.FinishAsync();
            }
            Assert.Equal(TimeSpan.Zero, log.Entries.Single(entry => entry.JobId == "batch-2").Waited);
        }
        finally
        {
            log.Dispose();
        }
    }

    [Fact]
    public async Task ARunThatNeedsBothSlotsGetsThemBeforeALaterRunThatTakesOne()
    {
        var folder = Directory.CreateTempSubdirectory("motif-queue-run-").FullName;
        try
        {
            var ready = Path.Combine(folder, "ready");
            var release = Path.Combine(folder, "release");
            using var other = LockHolderProcess.StartQueueRun(_slots, "2", ready, release);
            await other.WaitUntilHeldAsync();
            using var both = new Run(_slots, "1");
            await Wait.Bound(both.Waiting, "the run that needs both slots waits");
            await Wait.UntilAsync(() => !SlotIsFree(_slots[1]), "it keeps the slot that was free");

            using var later = new Run(_slots, "2");
            await Wait.Bound(later.Waiting, "the later run waits behind it");
            File.WriteAllText(release, "");

            await Wait.Bound(both.Started, "the older run takes both slots");
            Assert.False(later.Started.IsCompleted);
            await both.FinishAsync();
            await Wait.Bound(later.Started, "the later run follows");
            await later.FinishAsync();
            await other.AssertExitedCleanlyAsync();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task ARunWaitingForTheSecondSlotNamesItsHolder()
    {
        using var firstSlot = new WorkerMutexOwner(_slots[0], machineWide: true);
        Assert.True(firstSlot.TryAcquire());
        using var holder = new Run(_slots, "2");
        await Wait.Bound(holder.Started, "a run holds the second slot");
        firstSlot.Release();

        using var queue = new MachinePanGlossQueue(_slots);
        using var impatient = PanGlossSlotWait.Begin("check", "/work/other.fwdata", TimeSpan.Zero);
        var busy = await Assert.ThrowsAsync<PanGlossSlotsBusyException>(
            () => queue.RunAsync("check", (_, _) => Task.FromResult(0), CancellationToken.None));

        Assert.Contains($"pid {Environment.ProcessId}", busy.Message);
        await holder.FinishAsync();
    }

    [Fact]
    public async Task TwoRunsThatNeedBothSlotsFinishWhenTheTicketFileIsDeletedBetweenThem()
    {
        // A number already drawn lets the second run take number one again, below the place the first still holds.
        new PanGlossSlotLine(_slots).Join(out _)?.Dispose();
        using var blocker = new WorkerMutexOwner(_slots[0], machineWide: true);
        Assert.True(blocker.TryAcquire());
        using var olderLane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var newerLane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var first = await KeepingOneSlotAsync(olderLane);
        File.Delete(TicketFile());
        using var second = await WaitingAsync(newerLane);

        blocker.Release();
        await LookAgainAsync(newerLane);

        Assert.True(SlotIsFree(_slots[0]), "the second run keeps no slot while it waits");
        await FinishBothAsync(first, second, olderLane, newerLane);
    }

    [Fact]
    public async Task TwoRunsThatNeedBothSlotsFinishWhenTheTicketFileCannotBeRead()
    {
        using var blocker = new WorkerMutexOwner(_slots[0], machineWide: true);
        Assert.True(blocker.TryAcquire());
        using var olderLane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var newerLane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var first = await KeepingOneSlotAsync(olderLane);
        using var second = await WaitingAsync(newerLane);
        using var locked = new FileStream(TicketFile(), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        blocker.Release();
        await LookAgainAsync(newerLane);

        Assert.True(SlotIsFree(_slots[0]), "the second run keeps no slot while it waits");
        await FinishBothAsync(first, second, olderLane, newerLane);
    }

    // A run that needs both slots, looking only when its own clock is stepped.
    private async Task<Run> WaitingAsync(SteppedLane lane)
    {
        Run run;
        using (TimingLanes.Use(lane)) run = new Run(_slots, "1");
        await Wait.Bound(run.Waiting, "the run waits");
        await lane.Clock.WaitForTimersAsync(1);
        return run;
    }

    private async Task<Run> KeepingOneSlotAsync(SteppedLane lane)
    {
        var run = await WaitingAsync(lane);
        Assert.False(SlotIsFree(_slots[1]), "the run keeps the slot that was free");
        return run;
    }

    // One whole look: the next timer is armed only when the look is over.
    private static async Task LookAgainAsync(SteppedLane lane)
    {
        var armed = lane.Clock.TimersCreated;
        lane.Advance(TimeSpan.FromMilliseconds(250));
        await lane.Clock.WaitForTimersAsync(armed + 1);
    }

    [Fact]
    public async Task AKilledWaiterGivesUpItsPlaceAtOnce()
    {
        var folder = Directory.CreateTempSubdirectory("motif-killed-waiter-").FullName;
        try
        {
            using var blocker = new WorkerMutexOwner(_slots[0], machineWide: true);
            Assert.True(blocker.TryAcquire());
            using var killed = LockHolderProcess.StartQueueRun(_slots, "1", Path.Combine(folder, "ready"),
                Path.Combine(folder, "release"));
            var line = new PanGlossSlotLine(_slots);
            await Wait.UntilAsync(() => line.Ahead(null, out _) == 1, "the other process to take its place");
            killed.Stop();
            blocker.Release();

            // No time passes on a stepped clock, so a run left behind the dead place would never take the slot.
            using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
            using var installed = TimingLanes.Use(lane);
            using var queue = new MachinePanGlossQueue(_slots);

            await Wait.Bound(queue.RunAsync("after", (_, _) => Task.FromResult(0), CancellationToken.None),
                "the run takes the slots past the dead waiter");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private string TicketFile() => PanGlossSlotHolder.PathFor(_slots) + ".line";

    // Whichever takes the slots first is finished first, so that the other can follow.
    private static async Task FinishBothAsync(Run first, Run second, SteppedLane firstLane, SteppedLane secondLane)
    {
        SteppedClock[] clocks = [firstLane.Clock, secondLane.Clock];
        var step = TimeSpan.FromMilliseconds(250);
        await SteppedClock.StepUntilAsync(clocks, step,
            () => first.Started.IsCompleted || second.Started.IsCompleted, "one of the runs takes both slots");
        var (leader, follower) = first.Started.IsCompleted ? (first, second) : (second, first);
        await leader.FinishAsync();
        await SteppedClock.StepUntilAsync(clocks, step, () => follower.Started.IsCompleted,
            "the other run takes them next");
        await follower.FinishAsync();
    }

    private static bool SlotIsFree(string name)
    {
        using var probe = new WorkerMutexOwner(name, machineWide: true);
        return probe.TryAcquire();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("3")]
    [InlineData("two")]
    public void AnyOtherValueIsRefused(string value)
    {
        using var env = MotifSettings.Push((MotifSettings.ParserBatches, value));

        var refused = Assert.Throws<PanGlossMemoryLimitSettingException>(
            () => PanGlossMemoryLimit.FromEnvironment(PanGlossJobClass.Batch));

        Assert.Contains("MOTIF_PARSER_BATCHES", refused.Message);
        Assert.Contains(value, refused.Message);
    }

    [Fact]
    public void TwoBatchesShareOneBatchsMemory()
    {
        using var env = MotifSettings.Push((MotifSettings.ParserMemoryLimit, null), (MotifSettings.ParserBatches, "2"));
        var physical = PanGlossMemoryLimit.PhysicalMemoryBytes();

        Assert.Equal(PanGlossMemoryLimit.Resolve(null, physical, PanGlossMemoryLimit.DefaultFraction / 2),
            PanGlossMemoryLimit.FromEnvironment(PanGlossJobClass.Batch));
        Assert.Equal(PanGlossMemoryLimit.Resolve(null, physical, PanGlossMemoryLimit.SmallFraction),
            PanGlossMemoryLimit.FromEnvironment(PanGlossJobClass.Small));
    }

    // A batch that holds its slots until told to finish, as another process with its own setting would.
    private sealed class Run : IDisposable
    {
        private readonly MachinePanGlossQueue _queue;
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _running;

        internal Run(string[] slots, string? batches)
        {
            using var env = MotifSettings.Push((MotifSettings.ParserBatches, batches));
            _queue = new MachinePanGlossQueue(slots);
            _running = _queue.RunAsync("corpus", (_, _) =>
            {
                _started.TrySetResult();
                return _release.Task;
            }, CancellationToken.None, waiting => { if (waiting) _waiting.TrySetResult(); });
        }

        internal Task Started => _started.Task;
        internal Task Waiting => _waiting.Task;

        internal Task FinishAsync()
        {
            _release.TrySetResult(0);
            return Wait.Bound(_running, "the run ended");
        }

        public void Dispose()
        {
            _release.TrySetResult(0);
            _queue.Dispose();
        }
    }
}
