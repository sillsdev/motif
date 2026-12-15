namespace SIL.Motif.Host.PanGloss;

/// <summary>Shares a tracked job's remaining cancellation budget with the parser operations it owns.</summary>
internal sealed class PanGlossCleanupScope
{
    private static readonly AsyncLocal<PanGlossCleanupScope?> Active = new();
    private long _deadline = long.MaxValue;
    private int _unconfirmed;

    internal static PanGlossCleanupScope? Current => Active.Value;
    internal bool Unconfirmed => Volatile.Read(ref _unconfirmed) != 0;

    internal void SetDeadline(long? timestamp)
    {
        if (timestamp is { } deadline) Volatile.Write(ref _deadline, deadline);
    }

    internal void MarkUnconfirmed() => Interlocked.Exchange(ref _unconfirmed, 1);

    internal static IDisposable Use(PanGlossCleanupScope? scope)
    {
        var previous = Active.Value;
        Active.Value = scope;
        return new RestoreScope(previous);
    }

    private sealed class RestoreScope(PanGlossCleanupScope? previous) : IDisposable
    {
        public void Dispose() => Active.Value = previous;
    }
}
