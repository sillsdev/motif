namespace SIL.Motif.Host.Timing;

/// <summary>The lane a deadline joins when its caller names none: the real lane, or the one a test installed for its own async flow.</summary>
internal static class TimingLanes
{
    private static readonly AsyncLocal<ITimingLane?> Installed = new();

    internal static ITimingLane Current => Installed.Value ?? RealLane.Instance;

    /// <summary>Makes <paramref name="lane"/> the current lane for this async flow until the result is disposed.</summary>
    internal static IDisposable Use(ITimingLane lane)
    {
        var before = Installed.Value;
        Installed.Value = lane;
        return new Restore(before);
    }

    private sealed class Restore(ITimingLane? before) : IDisposable
    {
        public void Dispose() => Installed.Value = before;
    }
}
