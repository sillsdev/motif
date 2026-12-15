namespace SIL.Motif.Host.Timing;

/// <summary>
/// Where wall-time work runs: periodic loops and blocking calls get their own named threads, so a busy thread pool
/// cannot delay a kill, a lease renewal or a progress sample. Tests swap in a lane that runs them without threads.
/// </summary>
internal interface ITimingLane
{
    TimeProvider Clock { get; }

    /// <summary>
    /// Runs <paramref name="tick"/> every <paramref name="interval"/> until it returns false or <paramref name="stop"/> is set,
    /// then runs <paramref name="last"/> once; the task completes after that. A throwing tick faults the task and ends the loop.
    /// </summary>
    Task Watch(string name, TimeSpan interval, Func<bool> tick, CancellationToken stop, bool tickFirst = true,
        Action? last = null);

    /// <summary>Runs one blocking call off the pool; the task completes (asynchronously to its waiters) when the call returns or throws.</summary>
    Task<T> Block<T>(string name, Func<T> call);

    /// <summary>
    /// Runs <paramref name="fire"/> once, <paramref name="delay"/> from now, on the lane's one timer thread; disposing the result
    /// before then cancels it. A delay of zero or less fires at once on the caller, and a throwing fire is dropped.
    /// </summary>
    IDisposable After(TimeSpan delay, Action fire);
}

internal static class TimingLaneExtensions
{
    internal static Task Block(this ITimingLane lane, string name, Action call) =>
        lane.Block<bool>(name, () =>
        {
            call();
            return true;
        });
}

/// <summary>A cancellation that fires on the lane's timer thread, so a deadline never waits for a free pool thread.</summary>
internal sealed class Deadline : IDisposable
{
    private readonly CancellationTokenSource _source;
    private readonly IDisposable _timer;

    internal Deadline(ITimingLane lane, TimeSpan delay, CancellationToken parent = default)
    {
        _source = CancellationTokenSource.CreateLinkedTokenSource(parent);
        _timer = delay == Timeout.InfiniteTimeSpan ? NoTimer.Instance : lane.After(delay, _source.Cancel);
    }

    internal CancellationToken Token => _source.Token;

    internal bool IsCancellationRequested => _source.IsCancellationRequested;

    public void Dispose()
    {
        _timer.Dispose();
        _source.Dispose();
    }
}

internal sealed class NoTimer : IDisposable
{
    internal static NoTimer Instance { get; } = new();

    public void Dispose()
    {
    }
}
