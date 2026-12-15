using SIL.Motif.Worker;
using Xunit;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Worker;

/// <summary>
/// Covers <see cref="WorkerLifetime"/> in isolation: idleness is a predicate the caller supplies — the
/// sweep's own finding, in production — rather than a cached lease, so these drive that predicate
/// directly instead of standing up a runner.
/// </summary>
public sealed class WorkerLifetimeTests
{
    [Fact]
    public async Task IdleWithNothingQueuedExitsWithinItsTimeout()
    {
        using var shutdown = new CancellationTokenSource();
        using var clock = new SteppedClock(DateTimeOffset.UnixEpoch);

        var running = new WorkerLifetime(clock).RunUntilIdleAsync(
            TimeSpan.FromMilliseconds(100), () => false, shutdown.Token);

        await clock.WaitForTimersAsync(1);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await Wait.Bound(running, "the idle lifetime ended", TimeSpan.FromSeconds(5));
        Assert.True(running.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task StaysAliveWhileWorkIsActiveAndDoesNotExitMidJob()
    {
        using var shutdown = new CancellationTokenSource();
        using var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        var busy = 1;

        var running = new WorkerLifetime(clock).RunUntilIdleAsync(
            TimeSpan.FromMilliseconds(100), () => Volatile.Read(ref busy) == 1, shutdown.Token);

        await clock.WaitForTimersAsync(1);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await clock.WaitForTimersAsync(2);
        Assert.False(running.IsCompleted);
        Interlocked.Exchange(ref busy, 0);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await clock.WaitForTimersAsync(3);
        clock.Advance(TimeSpan.FromMilliseconds(100));

        await Wait.Bound(running, "the idle lifetime ended", TimeSpan.FromSeconds(5));
        Assert.True(running.IsCompletedSuccessfully);
    }
}
