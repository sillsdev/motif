using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>What a lane promises its callers, proved on the real lane (threads) and the stepped lane (no threads).</summary>
public sealed class TimingLaneContractTests
{
    private static readonly TimeSpan BoundedWait = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task ARealWatchTicksOnItsOwnNamedThreadNotThePool()
    {
        using var stop = new CancellationTokenSource();
        (bool OnPool, string? Name) ticked = default;
        var ticks = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var watching = RealLane.Instance.Watch("cwatch", TimeSpan.FromMilliseconds(10), () =>
        {
            ticked = (Thread.CurrentThread.IsThreadPoolThread, Thread.CurrentThread.Name);
            ticks.TrySetResult();
            return true;
        }, stop.Token);
        await Wait.Bound(ticks.Task, "the real watch ticked", BoundedWait);
        stop.Cancel();
        await Wait.Bound(watching, "the real watch stopped after cancel", BoundedWait);

        Assert.False(ticked.OnPool);
        Assert.Equal("mt-cwatch", ticked.Name);
    }

    [Fact]
    public async Task ARealBlockRunsOffThePoolAndReturnsItsValue()
    {
        (bool OnPool, string? Name) called = default;
        var block = RealLane.Instance.Block("cblock", () =>
        {
            called = (Thread.CurrentThread.IsThreadPoolThread, Thread.CurrentThread.Name);
            return 7;
        });
        var result = await Wait.Bound(block, "the real block completed", BoundedWait);

        Assert.Equal(7, result);
        Assert.False(called.OnPool);
        Assert.Equal("mt-cblock", called.Name);
    }

    [Fact]
    public async Task ARealAfterFiresOnItsOwnNamedThreadNotThePool()
    {
        (bool OnPool, string? Name) fired = default;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var timer = RealLane.Instance.After(TimeSpan.FromMilliseconds(10), () =>
        {
            fired = (Thread.CurrentThread.IsThreadPoolThread, Thread.CurrentThread.Name);
            done.SetResult();
        });
        await Wait.Bound(done.Task, "the real after timer fired", BoundedWait);

        Assert.False(fired.OnPool);
        Assert.Equal("mt-fire", fired.Name);
    }

    [Fact]
    public async Task ARealAfterThatThrowsLeavesTheTimerThreadServingTheNext()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var first = RealLane.Instance.After(TimeSpan.FromMilliseconds(5), () => throw new InvalidOperationException());
        using var second = RealLane.Instance.After(TimeSpan.FromMilliseconds(20), done.SetResult);

        await Wait.Bound(done.Task, "the second after timer fired after the first threw", BoundedWait);
    }

    [Fact]
    public async Task AFireThatBlocksForeverDoesNotDelayTheNextAfter()
    {
        var release = new ManualResetEventSlim();
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using var first = RealLane.Instance.After(TimeSpan.FromMilliseconds(5), () => release.Wait());
            using var next = RealLane.Instance.After(TimeSpan.FromMilliseconds(30), second.SetResult);

            await Wait.Bound(second.Task, "the second after timer fired while the first blocked", BoundedWait);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task ADelayPastTheLongestWaitThrowsNothingAndLeavesTheTimerServing()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var longest = RealLane.Instance.After(TimeSpan.FromSeconds(4_294_967), () => { });
        using var next = RealLane.Instance.After(TimeSpan.FromMilliseconds(10), done.SetResult);

        await Wait.Bound(done.Task, "the next after timer fired after an oversized delay", BoundedWait);
    }

    [Fact]
    public void ADisposedAfterNoLongerHoldsItsAction()
    {
        var held = NewHeldTarget(out var timer);
        timer.Dispose();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(held.IsAlive);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference NewHeldTarget(out IDisposable timer)
    {
        var target = new object();
        timer = RealLane.Instance.After(TimeSpan.FromHours(1), () => GC.KeepAlive(target));
        return new WeakReference(target);
    }

    [Fact]
    public void ADisposedAfterNeverFires()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        var fired = 0;

        lane.After(TimeSpan.FromSeconds(5), () => fired++).Dispose();
        lane.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal(0, fired);
    }

    [Fact]
    public void ASteppedAfterFiresOnceWhenItsDelayHasPassed()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        var fired = 0;

        using var timer = lane.After(TimeSpan.FromSeconds(5), () => fired++);
        lane.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(0, fired);
        lane.Advance(TimeSpan.FromSeconds(1));
        lane.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal(1, fired);
    }

    [Fact]
    public void AnAfterWithNoDelayFiresAtOnceOnTheCaller()
    {
        var fired = false;

        using var timer = RealLane.Instance.After(TimeSpan.Zero, () => fired = true);

        Assert.True(fired);
    }

    [Fact]
    public void ADeadlineCancelsItsTokenWhenItsDelayHasPassed()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var parent = new CancellationTokenSource();
        using var deadline = new Deadline(lane, TimeSpan.FromSeconds(3), parent.Token);

        lane.Advance(TimeSpan.FromSeconds(2));
        Assert.False(deadline.IsCancellationRequested);
        lane.Advance(TimeSpan.FromSeconds(1));
        Assert.True(deadline.IsCancellationRequested);
        Assert.False(parent.IsCancellationRequested);
    }

    [Fact]
    public void ADeadlineFollowsItsParentAndAnInfiniteOneNeverFires()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var parent = new CancellationTokenSource();
        using var deadline = new Deadline(lane, Timeout.InfiniteTimeSpan, parent.Token);

        lane.Advance(TimeSpan.FromDays(30));
        Assert.False(deadline.IsCancellationRequested);
        parent.Cancel();
        Assert.True(deadline.IsCancellationRequested);
    }

    [Fact]
    public async Task ABlockThatThrowsFaultsItsTask()
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Wait.Bound(RealLane.Instance.Block<int>("contract-fault", () => throw new InvalidOperationException("boom")),
                "the faulting block settled", BoundedWait));

        Assert.Equal("boom", failure.Message);
    }

    [Fact]
    public async Task AWatchEndsWhenATickReturnsFalseThenRunsLastOnce()
    {
        var ticks = 0;
        var lasts = 0;

        await Wait.Bound(RealLane.Instance.Watch("contract-end", TimeSpan.FromMilliseconds(1), () => ++ticks < 3, CancellationToken.None,
            last: () => lasts++), "the watch finished after returning false", BoundedWait);

        Assert.Equal(3, ticks);
        Assert.Equal(1, lasts);
    }

    [Fact]
    public async Task AWatchThatWaitsFirstDoesNotTickWhenStoppedBeforeItsInterval()
    {
        using var stop = new CancellationTokenSource();
        var ticks = 0;
        var lasts = 0;
        var watching = RealLane.Instance.Watch("contract-wait-first", Timeout.InfiniteTimeSpan, () => { ticks++; return true; },
            stop.Token, tickFirst: false, last: () => lasts++);

        stop.Cancel();
        await Wait.Bound(watching, "the wait-first watch stopped on cancel", BoundedWait);

        Assert.Equal(0, ticks);
        Assert.Equal(1, lasts);
    }

    [Fact]
    public async Task ARealWatchThatWaitsFirstTicksOnceTheIntervalHasPassed()
    {
        using var stop = new CancellationTokenSource();
        var ticks = 0;
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watching = RealLane.Instance.Watch("cwaitfirst", TimeSpan.FromMilliseconds(10), () =>
        {
            if (Interlocked.Increment(ref ticks) == 2) second.TrySetResult();
            return true;
        }, stop.Token, tickFirst: false);

        await Wait.Bound(second.Task, "the wait-first watch ticked twice", BoundedWait);
        stop.Cancel();
        await Wait.Bound(watching, "the wait-first watch stopped after cancel", BoundedWait);

        Assert.True(ticks >= 2);
    }

    [Fact]
    public void ASteppedLaneRefusesAnIntervalThatCouldNeverAdvance()
    {
        using var lane = new SteppedLane(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = lane.Watch("zero", TimeSpan.Zero, () => true, CancellationToken.None);
        });
    }

    [Fact]
    public async Task AWatchWhoseTickThrowsFaultsItsTask()
    {
        var watching = RealLane.Instance.Watch("contract-throw", TimeSpan.FromMilliseconds(1),
            () => throw new InvalidOperationException("tick"), CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Wait.Bound(watching, "the throwing watch faulted", BoundedWait));
    }

    [Fact]
    public void ASteppedLaneTicksOnlyAsTimeIsAdvanced()
    {
        using var lane = new SteppedLane(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        using var stop = new CancellationTokenSource();
        var ticks = 0;
        var watching = lane.Watch("stepped", TimeSpan.FromSeconds(2), () => { ticks++; return true; }, stop.Token,
            tickFirst: false);

        lane.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0, ticks);
        lane.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, ticks);
        lane.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(3, ticks);
        stop.Cancel();

        Assert.True(watching.IsCompletedSuccessfully);
        lane.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(3, ticks);
    }
}
