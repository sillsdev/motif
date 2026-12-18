using System;
using System.IO;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class BusyRetryTests
{
    private static IDisposable ShortBackoff() => Contention.OverrideBackoff(
        Contention.Budgets.StoreRetryName,
        TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1));

    [Fact]
    public void ALockThatClearsWithinTheBoundLetsTheStepFinish()
    {
        using var backoff = ShortBackoff();
        var calls = 0;
        Contention.RunStore(Contention.Budgets.StoreRetry, () =>
        {
            if (++calls < 3) throw new SqliteException("database is locked", 5);
        });
        Assert.Equal(3, calls);
    }

    [Fact]
    public void ALockWrappedInAnIoExceptionIsRetriedToo()
    {
        using var backoff = ShortBackoff();
        var calls = 0;
        Contention.RunStore(Contention.Budgets.StoreRetry, () =>
        {
            if (++calls < 2) throw new IOException("store", new SqliteException("database is locked", 5));
        });
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ALockThatOutlastsTheBoundIsRethrownAfterTheRetries()
    {
        using var backoff = ShortBackoff();
        var calls = 0;
        Assert.Throws<SqliteException>(() =>
            Contention.RunStore(Contention.Budgets.StoreRetry, () =>
            {
                calls++;
                throw new SqliteException("database is locked", 5);
            }));
        Assert.Equal(4, calls);
    }

    [Fact]
    public void AnotherFailureIsNotRetried()
    {
        using var backoff = ShortBackoff();
        var calls = 0;
        Assert.Throws<IOException>(() => Contention.RunStore(Contention.Budgets.StoreRetry, () =>
        {
            calls++;
            throw new IOException("disk");
        }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AwaitUsesTimingLaneClockAndReportsHeldOrRefusedWithWaitedMs()
    {
        var clock = new SteppedClock(DateTimeOffset.UnixEpoch, readStep: TimeSpan.FromMilliseconds(150));
        using var lane = new SteppedLane(clock);
        using var installed = TimingLanes.Use(lane);
        var budget = ContentionBudget.WithDeadline("test-wait", TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(100));

        var attempts = 0;
        var firstWaitCalls = 0;
        var waitTask = Task.Run(() => Contention.Await(
            ContentionResource.StoreWrite,
            budget,
            () => ++attempts >= 2,
            RefusalCodes.ProjectBusy,
            CancellationToken.None,
            () => firstWaitCalls++));

        // Let the first attempt arm its timer on SteppedLane, then advance past one poll interval.
        await Wait.Bound(clock.WaitForTimersAsync(1), "first contention poll timer");
        lane.Advance(TimeSpan.FromMilliseconds(100));

        var held = Assert.IsType<ContentionResult.Held>(await Wait.Bound(waitTask, "awaited resource released"));
        Assert.Equal(2, attempts);
        Assert.Equal(1, firstWaitCalls);
        Assert.True(held.WaitedMs > 0);

        var alwaysBusy = Contention.Await(
            ContentionResource.StoreWrite,
            ContentionBudget.WithDeadline("zero", TimeSpan.Zero, TimeSpan.FromMilliseconds(50)),
            () => false,
            RefusalCodes.ProjectBusy,
            CancellationToken.None);
        var refused = Assert.IsType<ContentionResult.Refused>(alwaysBusy);
        Assert.Equal(RefusalCodes.ProjectBusy, refused.Code);
    }

    [Fact]
    public void RunStoreOutcomeRetriesBusyRefusalUpToBackoffCount()
    {
        using var backoff = ShortBackoff();
        var calls = 0;

        var outcome = Contention.RunStoreOutcome(Contention.Budgets.StoreRetry, () =>
        {
            calls++;
            return calls < 3
                ? CommandOutcome<string>.Refused(new Refusal(RefusalCodes.ProjectBusy, FailureReason.Busy, "Busy."))
                : CommandOutcome<string>.Success("ok");
        });

        Assert.True(outcome.Succeeded);
        Assert.Equal("ok", outcome.Value);
        Assert.Equal(3, calls);
    }

    [Fact]
    public void DeadlineBudgetRejectsNonPositivePollIntervalAndAwaitRejectsBackoffBudget()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ContentionBudget.WithDeadline("bad-poll", TimeSpan.FromSeconds(1), TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => Contention.Await(
            ContentionResource.StoreWrite,
            Contention.Budgets.StoreRetry,
            () => false,
            RefusalCodes.ProjectBusy,
            CancellationToken.None));
    }

    [Fact]
    public async Task RunStoreWithinAsyncClampsPollDelayToRemainingTimeout()
    {
        var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        using var lane = new SteppedLane(clock);
        using var installed = TimingLanes.Use(lane);
        var budget = ContentionBudget.WithDeadline("clamp-test", TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(100));
        var attempts = 0;

        var waitTask = Contention.RunStoreWithinAsync(
            () =>
            {
                attempts++;
                return CommandOutcome<string>.Refused(new Refusal(RefusalCodes.ProjectBusy, FailureReason.Busy, "Busy."));
            },
            budget,
            () => CommandOutcome<string>.Refused(new Refusal(RefusalCodes.AssessmentCancelled, FailureReason.Cancelled, "Cancelled.")),
            limit => CommandOutcome<string>.Refused(new Refusal(RefusalCodes.JobWaitTimeout, FailureReason.Busy, $"Timed out after {limit.TotalMilliseconds}ms.")),
            CancellationToken.None,
            clock);

        // Two 100 ms polls leave 50 ms remaining; the third timer must clamp to 50 ms.
        await Wait.Bound(clock.WaitForTimersAsync(1), "first poll timer");
        lane.Advance(TimeSpan.FromMilliseconds(100));
        await Wait.Bound(clock.WaitForTimersAsync(2), "second poll timer");
        lane.Advance(TimeSpan.FromMilliseconds(100));
        await Wait.Bound(clock.WaitForTimersAsync(3), "clamped third poll timer");
        Assert.False(waitTask.IsCompleted);

        lane.Advance(TimeSpan.FromMilliseconds(50));
        var outcome = await Wait.Bound(waitTask, "timed out after clamped remaining delay");

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.JobWaitTimeout, outcome.Refusal!.Code);
        Assert.Equal(TimeSpan.FromMilliseconds(250), clock.GetUtcNow() - DateTimeOffset.UnixEpoch);
        Assert.Equal(4, attempts);
    }
}
