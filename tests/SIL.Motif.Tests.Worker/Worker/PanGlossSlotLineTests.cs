using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>A freed parser slot goes to whoever has waited longest, and a stuck waiter only delays the others.</summary>
public sealed class PanGlossSlotLineTests : IDisposable
{
    private readonly SteppedLane _lane = new(DateTimeOffset.UnixEpoch);
    private readonly string _slot = "Local\\MotifSlotLineTests-" + Guid.NewGuid().ToString("N");

    public void Dispose() => _lane.Dispose();

    [Fact]
    public void PlacesAreCountedInTheOrderTheyWereTakenAndGivenUpOnesDropOut()
    {
        var line = new PanGlossSlotLine([_slot]);
        using var first = line.Join(out _)!;
        using var second = line.Join(out _)!;

        Assert.Equal(0, line.Ahead(first, out _));
        Assert.Equal(1, line.Ahead(second, out _));
        Assert.Equal(2, line.Ahead(null, out _));

        first.Dispose();

        Assert.Equal(0, line.Ahead(second, out _));
        Assert.Equal(1, line.Ahead(null, out _));
    }

    [Fact]
    public void TheFirstWaiterTakesAPlaceWhereNothingHasBeenWrittenYet()
    {
        using var scope = AmbientEnvironment.Push(new Dictionary<string, string?>
            { [MotifSettings.MachineScope] = Guid.NewGuid().ToString("N") });
        var line = new PanGlossSlotLine([_slot]);

        using var place = line.Join(out var failed);

        Assert.False(failed);
        Assert.NotNull(place);
        Assert.Equal(1, line.Ahead(null, out _));
    }

    [Fact]
    public async Task AWaiterThatDoesNotTakeAFreeSlotIsPassedOverAfterThirtySeconds()
    {
        using var stuck = new PanGlossSlotLine([_slot]).Join(out _)!;
        using var installed = TimingLanes.Use(_lane);
        using var queue = new MachinePanGlossQueue([_slot]);
        var waiting = Signal();
        queue.SlotWaitStarted = _ => waiting.TrySetResult();

        var run = queue.RunAsync("later", (_, _) => Task.FromResult(1), CancellationToken.None);
        await Wait.Bound(waiting.Task, "the later run to leave the free slot to the older place");
        await StepAsync(TimeSpan.FromSeconds(29), run);
        Assert.False(run.IsCompleted);

        await StepAsync(TimeSpan.FromSeconds(2), run);

        Assert.Equal(1, await Wait.Bound(run, "the later run to take the slot"));
    }

    [Fact]
    public async Task TwoQueuesTakeAFreedSlotInTheOrderTheyBeganToWait()
    {
        using var held = new WorkerMutexOwner(_slot, machineWide: true);
        Assert.True(held.TryAcquire());
        using var installed = TimingLanes.Use(_lane);
        using var first = new MachinePanGlossQueue([_slot]);
        using var second = new MachinePanGlossQueue([_slot]);
        var order = new List<string>();
        var firstWaiting = Signal();
        var secondWaiting = Signal();
        first.SlotWaitStarted = _ => firstWaiting.TrySetResult();
        second.SlotWaitStarted = _ => secondWaiting.TrySetResult();
        var earlier = first.RunAsync("first", (_, _) => Note(order, "first"), CancellationToken.None);
        await Wait.Bound(firstWaiting.Task, "the first run to wait");
        var line = new PanGlossSlotLine([_slot]);
        await Wait.UntilAsync(() => line.Ahead(null, out _) == 1, "the first run to take its place");
        var later = second.RunAsync("second", (_, _) => Note(order, "second"), CancellationToken.None);
        await Wait.Bound(secondWaiting.Task, "the second run to wait");
        await Wait.UntilAsync(() => line.Ahead(null, out _) == 2, "the second run to take its place");

        held.Release();
        var both = Task.WhenAll(earlier, later);
        // Time moves only once every run still waiting has armed its next look, so none is left behind the clock.
        int Waiting() => new[] { earlier, later }.Count(run => !run.IsCompleted);
        while (!both.IsCompleted)
        {
            await Wait.UntilAsync(() => both.IsCompleted || _lane.Clock.PendingTimers >= Waiting(),
                "each waiting run to arm its next look");
            var armed = _lane.Clock.TimersCreated;
            var waiting = Waiting();
            if (waiting == 0) break;
            _lane.Advance(TimeSpan.FromMilliseconds(250));
            await Wait.UntilAsync(() => both.IsCompleted || _lane.Clock.TimersCreated > armed || Waiting() < waiting,
                "a run to look again or to finish");
        }
        await Wait.Bound(both, "both runs to have the slot");

        Assert.Equal(["first", "second"], order);
    }

    private static Task<int> Note(List<string> order, string name)
    {
        lock (order) order.Add(name);
        return Task.FromResult(0);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // A waiter looks again only when the clock reaches its next poll, so the time passes a second at a time.
    private async Task StepAsync(TimeSpan time, Task run)
    {
        for (var passed = TimeSpan.Zero; passed < time && !run.IsCompleted; passed += TimeSpan.FromSeconds(1))
        {
            await Wait.UntilAsync(() => _lane.Clock.PendingTimers >= 1 || run.IsCompleted, "the waiter to arm its poll");
            var armed = _lane.Clock.TimersCreated;
            _lane.Advance(TimeSpan.FromSeconds(1));
            await Wait.UntilAsync(() => _lane.Clock.TimersCreated > armed || run.IsCompleted, "the waiter to look again");
        }
    }
}
