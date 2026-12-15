namespace SIL.Motif.Tests.TestFixtures;

/// <summary>A clock and timer source that moves only when a test advances it.</summary>
    public sealed class SteppedClock(DateTimeOffset now) : TimeProvider, IDisposable
{
    private readonly object _gate = new();
    private readonly List<SteppedTimer> _timers = [];
    private DateTimeOffset _now = now;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate) return _now;
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_gate) return _now.UtcTicks;
    }

    public void SetTo(DateTimeOffset instant) => Advance(instant - GetUtcNow());

    public void Advance(TimeSpan elapsed)
    {
        List<(TimerCallback Callback, object? State)> ready = [];
        lock (_gate)
        {
            _now += elapsed;
            foreach (var timer in _timers)
                if (timer.TakeDue(_now, out var callback, out var state))
                    ready.Add((callback, state));
        }
        foreach (var (callback, state) in ready) callback(state);
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state,
        TimeSpan dueTime, TimeSpan period)
    {
        var timer = new SteppedTimer(this, callback, state);
        lock (_gate)
        {
            timer.Schedule(_now, dueTime, period);
            _timers.Add(timer);
        }
        return timer;
    }

    private bool Change(SteppedTimer timer, TimeSpan dueTime, TimeSpan period)
    {
        lock (_gate)
        {
            if (timer.IsDisposed) return false;
            timer.Schedule(_now, dueTime, period);
            return true;
        }
    }

    private void Dispose(SteppedTimer timer)
    {
        lock (_gate) timer.MarkDisposed();
    }

    public void Dispose()
    {
        lock (_gate)
            foreach (var timer in _timers) timer.MarkDisposed();
    }

    private sealed class SteppedTimer(SteppedClock owner, TimerCallback callback, object? state) : ITimer
    {
        private DateTimeOffset? _dueAt;
        private TimeSpan _period;

        internal bool IsDisposed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period) => owner.Change(this, dueTime, period);

        public void Dispose() => owner.Dispose(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        internal void Schedule(DateTimeOffset now, TimeSpan dueTime, TimeSpan period)
        {
            _dueAt = dueTime == Timeout.InfiniteTimeSpan ? null : now + dueTime;
            _period = period;
        }

        internal bool TakeDue(DateTimeOffset now, out TimerCallback timerCallback, out object? timerState)
        {
            timerCallback = callback;
            timerState = state;
            if (IsDisposed || _dueAt is not { } dueAt || dueAt > now) return false;
            _dueAt = _period > TimeSpan.Zero ? dueAt + _period : null;
            return true;
        }

        internal void MarkDisposed()
        {
            IsDisposed = true;
            _dueAt = null;
        }
    }
}
