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
