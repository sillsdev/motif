namespace SIL.Motif.Host.Timing;

/// <summary>
/// A run time budget backed by an <see cref="ITimingLane"/> that pauses while waiting for PanGloss
/// parser slots and resumes with its remaining active time once slots are acquired.
/// </summary>
internal sealed class PausableBudget : IDisposable
{
    private readonly object _gate = new();
    private readonly ITimingLane _lane;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _limit;
    private readonly CancellationTokenSource _source = new();
    private IDisposable? _timer;
    private long _activeStarted;
    private TimeSpan _activeSpent;
    private long _waitStarted;
    private TimeSpan _waitSpent;
    private int _waitDepth;
    private long _generation;
    private bool _cancelled;
    private bool _disposed;

    /// <summary>Starts the budget with <paramref name="limit"/> minus any <paramref name="initialElapsed"/>.</summary>
    internal PausableBudget(TimeSpan limit, TimeSpan initialElapsed = default, ITimingLane? lane = null)
    {
        _lane = lane ?? TimingLanes.Current;
        _clock = _lane.Clock;
        _limit = limit;
        _activeSpent = initialElapsed < TimeSpan.Zero ? TimeSpan.Zero : initialElapsed;
        _activeStarted = _clock.GetTimestamp();
        bool fireNow;
        lock (_gate) fireNow = ArmTimerLocked();
        if (fireNow) CancelSourceSafe();
    }

    internal CancellationToken Token => _source.Token;

    internal bool IsCancellationRequested => _source.IsCancellationRequested;

    internal TimeSpan Limit => _limit;

    internal TimeSpan ActiveElapsed
    {
        get { lock (_gate) return ActiveElapsedLocked(); }
    }

    internal TimeSpan WaitElapsed
    {
        get { lock (_gate) return WaitElapsedLocked(); }
    }

    internal TimeSpan Remaining
    {
        get { lock (_gate) return RemainingLocked(); }
    }

    /// <summary>Balances one admission-wait notification (<c>true</c> pauses, <c>false</c> resumes).</summary>
    internal void ObserveAdmissionWait(bool waiting)
    {
        if (waiting) BeginWait();
        else EndWait();
    }

    /// <summary>Pauses the budget clock; nested calls are reference-counted.</summary>
    internal void BeginWait()
    {
        lock (_gate)
        {
            if (_disposed || _cancelled) return;
            if (_waitDepth++ > 0) return;
            var now = _clock.GetTimestamp();
            _activeSpent += _clock.GetElapsedTime(_activeStarted, now);
            _waitStarted = now;
            _generation++;
            _timer?.Dispose();
            _timer = null;
        }
    }

    /// <summary>Resumes the budget clock once every matching <see cref="BeginWait"/> has ended.</summary>
    internal void EndWait()
    {
        bool fireNow;
        lock (_gate)
        {
            if (_disposed || _cancelled || _waitDepth == 0) return;
            if (--_waitDepth > 0) return;
            var now = _clock.GetTimestamp();
            _waitSpent += _clock.GetElapsedTime(_waitStarted, now);
            _activeStarted = now;
            fireNow = ArmTimerLocked();
        }
        if (fireNow) CancelSourceSafe();
    }

    /// <summary>Cancels the budget immediately regardless of whether it is paused.</summary>
    internal void Cancel()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _cancelled = true;
            _generation++;
            _timer?.Dispose();
            _timer = null;
        }
        CancelSourceSafe();
    }

    /// <summary>
    /// Creates a scoped admission-wait observer that guarantees any unmatched <c>true</c> notification is
    /// released when disposed and ignores duplicate notifications of the same state.
    /// </summary>
    internal WaitScope CreateWaitScope() => new(this);

    private TimeSpan ActiveElapsedLocked() =>
        _activeSpent + (_waitDepth > 0 ? TimeSpan.Zero : _clock.GetElapsedTime(_activeStarted));

    private TimeSpan WaitElapsedLocked() =>
        _waitSpent + (_waitDepth > 0 ? _clock.GetElapsedTime(_waitStarted) : TimeSpan.Zero);

    private TimeSpan RemainingLocked()
    {
        if (_limit == Timeout.InfiniteTimeSpan) return Timeout.InfiniteTimeSpan;
        var remaining = _limit - ActiveElapsedLocked();
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private bool ArmTimerLocked()
    {
        _timer?.Dispose();
        _timer = null;
        if (_disposed || _cancelled || _waitDepth > 0 || _limit == Timeout.InfiniteTimeSpan) return false;
        var remaining = RemainingLocked();
        if (remaining <= TimeSpan.Zero)
        {
            _cancelled = true;
            return true;
        }
        var generation = ++_generation;
        _timer = _lane.After(remaining, () => OnDeadline(generation));
        return false;
    }

    private void OnDeadline(long generation)
    {
        lock (_gate)
        {
            if (_disposed || _cancelled || _waitDepth > 0 || generation != _generation) return;
            var remaining = RemainingLocked();
            if (remaining > TimeSpan.Zero)
            {
                _timer = _lane.After(remaining, () => OnDeadline(generation));
                return;
            }
            _cancelled = true;
            _timer = null;
        }
        CancelSourceSafe();
    }

    private void CancelSourceSafe()
    {
        try { _source.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        IDisposable? timer;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _generation++;
            timer = _timer;
            _timer = null;
        }
        timer?.Dispose();
        _source.Dispose();
    }

    internal sealed class WaitScope(PausableBudget owner) : IDisposable
    {
        private readonly object _gate = new();
        private bool _waiting;
        private bool _disposed;

        internal void Observe(bool waiting)
        {
            lock (_gate)
            {
                if (_disposed || _waiting == waiting) return;
                _waiting = waiting;
                owner.ObserveAdmissionWait(waiting);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                if (!_waiting) return;
                _waiting = false;
                owner.EndWait();
            }
        }
    }
}
