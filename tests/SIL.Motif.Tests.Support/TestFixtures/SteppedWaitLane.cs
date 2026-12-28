using SIL.Motif.Host.Timing;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>
/// Elapsed time and one-shot deadlines follow a stepped clock while polls and watches stay real, so a test lets hours
/// pass for a waiter that goes on looking.
/// </summary>
public sealed class SteppedWaitLane : ITimingLane, IDisposable
{
    private readonly SteppedLane _stepped = new(DateTimeOffset.UnixEpoch);
    private readonly ElapsedOnly _clock;

    public SteppedWaitLane() => _clock = new ElapsedOnly(_stepped.Clock);

    TimeProvider ITimingLane.Clock => _clock;

    public void Advance(TimeSpan elapsed) => _stepped.Advance(elapsed);

    /// <summary>Completes once a waiter has read the time several times over, or <paramref name="run"/> has ended.</summary>
    public Task LookedAgainAsync(Task run)
    {
        var enough = _clock.Reads + 12;
        return Wait.UntilAsync(() => run.IsCompleted || _clock.Reads >= enough, "the waiter to look at the time again");
    }

    public IDisposable After(TimeSpan delay, Action fire) => _stepped.After(delay, fire);

    public Task Watch(string name, TimeSpan interval, Func<bool> tick, CancellationToken stop, bool tickFirst = true,
        Action? last = null) => RealLane.Instance.Watch(name, interval, tick, stop, tickFirst, last);

    public Task<T> Block<T>(string name, Func<T> call) => RealLane.Instance.Block(name, call);

    public void Dispose() => _stepped.Dispose();

    private sealed class ElapsedOnly(SteppedClock stepped) : TimeProvider
    {
        private long _reads;

        internal long Reads => Interlocked.Read(ref _reads);

        public override long TimestampFrequency => stepped.TimestampFrequency;

        public override long GetTimestamp()
        {
            Interlocked.Increment(ref _reads);
            return stepped.GetTimestamp();
        }
    }
}
