using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class PausableBudgetTests
{
    [Fact]
    public void PausedSlotWaitDoesNotConsumeActiveBudget()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var budget = new PausableBudget(TimeSpan.FromSeconds(60), lane: lane);

        lane.Advance(TimeSpan.FromSeconds(25));
        budget.BeginWait();
        lane.Advance(TimeSpan.FromMinutes(45));
        Assert.False(budget.IsCancellationRequested);
        Assert.Equal(TimeSpan.FromSeconds(25), budget.ActiveElapsed);
        Assert.Equal(TimeSpan.FromMinutes(45), budget.WaitElapsed);

        budget.EndWait();
        Assert.Equal(TimeSpan.FromSeconds(35), budget.Remaining);

        lane.Advance(TimeSpan.FromSeconds(34));
        Assert.False(budget.IsCancellationRequested);

        lane.Advance(TimeSpan.FromSeconds(1));
        Assert.True(budget.IsCancellationRequested);
    }

    [Fact]
    public void NestedWaitsStayPausedUntilEveryWaitEnds()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var budget = new PausableBudget(TimeSpan.FromSeconds(60), lane: lane);

        lane.Advance(TimeSpan.FromSeconds(10));
        budget.ObserveAdmissionWait(true);
        budget.ObserveAdmissionWait(true);
        lane.Advance(TimeSpan.FromMinutes(30));
        budget.ObserveAdmissionWait(false);
        lane.Advance(TimeSpan.FromMinutes(30));
        Assert.False(budget.IsCancellationRequested);

        budget.ObserveAdmissionWait(false);
        Assert.Equal(TimeSpan.FromSeconds(50), budget.Remaining);
        lane.Advance(TimeSpan.FromSeconds(50));
        Assert.True(budget.IsCancellationRequested);
    }

    [Fact]
    public void WaitScopeIgnoresDuplicatesAndReleasesOnDispose()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var budget = new PausableBudget(TimeSpan.FromSeconds(60), lane: lane);

        using (var scope = budget.CreateWaitScope())
        {
            scope.Observe(true);
            scope.Observe(true);
            lane.Advance(TimeSpan.FromMinutes(10));
            Assert.False(budget.IsCancellationRequested);
        }

        Assert.Equal(TimeSpan.FromSeconds(60), budget.Remaining);
        lane.Advance(TimeSpan.FromSeconds(60));
        Assert.True(budget.IsCancellationRequested);
    }

    [Fact]
    public void CancelCancelsImmediatelyWhilePaused()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var budget = new PausableBudget(TimeSpan.FromSeconds(60), lane: lane);

        budget.BeginWait();
        budget.Cancel();

        Assert.True(budget.IsCancellationRequested);
    }

    [Fact]
    public void AlreadyElapsedBudgetCancelsOnConstruction()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var budget = new PausableBudget(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60), lane);

        Assert.True(budget.IsCancellationRequested);
        Assert.Equal(TimeSpan.Zero, budget.Remaining);
    }

    [Fact]
    public void InfiniteBudgetTracksWaitAndActiveElapsedWithoutCancelling()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var budget = new PausableBudget(Timeout.InfiniteTimeSpan, lane: lane);

        Assert.False(budget.IsCancellationRequested);
        Assert.Equal(Timeout.InfiniteTimeSpan, budget.Remaining);
        lane.Advance(TimeSpan.FromSeconds(12));
        budget.BeginWait();
        lane.Advance(TimeSpan.FromMinutes(3));
        Assert.False(budget.IsCancellationRequested);
        Assert.Equal(TimeSpan.FromSeconds(12), budget.ActiveElapsed);
        Assert.Equal(TimeSpan.FromMinutes(3), budget.WaitElapsed);

        budget.EndWait();
        lane.Advance(TimeSpan.FromSeconds(8));
        Assert.False(budget.IsCancellationRequested);
        Assert.Equal(TimeSpan.FromSeconds(20), budget.ActiveElapsed);
        Assert.Equal(TimeSpan.FromMinutes(3), budget.WaitElapsed);
        Assert.Equal(Timeout.InfiniteTimeSpan, budget.Remaining);
    }

    [Fact]
    public async Task WaitScopeConcurrentObserveAndDisposeNeverLeavesBudgetPaused()
    {
        for (var iteration = 0; iteration < 200; iteration++)
        {
            using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
            using var budget = new PausableBudget(TimeSpan.FromSeconds(10), lane: lane);
            using var scope = budget.CreateWaitScope();
            var start = new ManualResetEventSlim(false);
            var observe = Task.Run(() =>
            {
                start.Wait();
                scope.Observe(true);
            });
            var dispose = Task.Run(() =>
            {
                start.Wait();
                scope.Dispose();
            });
            start.Set();
            await Task.WhenAll(observe, dispose);

            lane.Advance(TimeSpan.FromSeconds(10));
            Assert.True(budget.IsCancellationRequested, $"budget remained paused on iteration {iteration}");
        }
    }
}
