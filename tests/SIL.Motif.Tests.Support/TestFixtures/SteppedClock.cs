namespace SIL.Motif.Tests.TestFixtures;

/// <summary>The one test clock: it moves only when a test advances it, and timestamps, elapsed times and timers follow the same instant.</summary>
public sealed class SteppedClock(DateTimeOffset now, TimeZoneInfo? localTimeZone = null, TimeSpan readStep = default)
    : TimeProvider, IDisposable
{
    private readonly object _gate = new();
    private readonly List<SteppedTimer> _timers = [];
    // TimeProvider.GetLocalNow shifts GetUtcNow's clock time by the zone offset, so it must carry offset zero.
    private DateTimeOffset _now = now.ToUniversalTime();
    private readonly List<(int Count, TaskCompletionSource Reached)> _timerWaiters = [];
    private int _timersCreated;

    /// <summary>The zone local times are read in; UTC unless the test names one.</summary>
    public override TimeZoneInfo LocalTimeZone { get; } = localTimeZone ?? TimeZoneInfo.Utc;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            var read = _now;
            _now += readStep;
            return read;
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            var read = _now.UtcTicks;
            _now += readStep;
            return read;
        }
    }

    public void SetTo(DateTimeOffset instant)
    {
        TimeSpan elapsed;
        lock (_gate) elapsed = instant - _now;
        Advance(elapsed);
    }

    /// <summary>Moves the clock on, firing each timer at its own due time, so a period that elapses twice fires twice.</summary>
    public void Advance(TimeSpan elapsed)
    {
        DateTimeOffset end;
        lock (_gate) end = _now + elapsed;
        while (true)
        {
            List<(TimerCallback Callback, object? State)> ready = [];
            lock (_gate)
            {
                var due = _timers.Select(timer => timer.DueAt).Where(at => at is { } instant && instant <= end).Min();
                if (due is not { } next)
                {
                    _now = end;
                    return;
                }
                if (next > _now) _now = next;
                foreach (var timer in _timers.ToArray())
                    if (timer.TakeDue(_now, out var callback, out var state))
                        ready.Add((callback, state));
            }
            foreach (var (callback, state) in ready) callback(state);
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state,
        TimeSpan dueTime, TimeSpan period)
    {
        var timer = new SteppedTimer(this, callback, state);
        List<TaskCompletionSource> reached;
        lock (_gate)
        {
            timer.Schedule(_now, dueTime, period);
            _timers.Add(timer);
            _timersCreated++;
            reached = [.. _timerWaiters.Where(waiter => waiter.Count <= _timersCreated).Select(waiter => waiter.Reached)];
            _timerWaiters.RemoveAll(waiter => waiter.Count <= _timersCreated);
        }
        foreach (var waiter in reached) waiter.TrySetResult();
        return timer;
    }

    /// <summary>Steps the clocks one poll at a time, each while it has a timer armed, until the condition holds; fails naming what was awaited.</summary>
    /// <remarks>
    /// One large <see cref="Advance"/> over re-armed timers can end before the code re-arms the next, which then lands past the clock.
    /// </remarks>
    public static async Task StepUntilAsync(IReadOnlyCollection<SteppedClock> clocks, TimeSpan step, Func<bool> done,
        string awaited, int maxSteps = 2000)
    {
        for (var round = 0; !done(); round++)
        {
            if (round >= maxSteps)
                Xunit.Assert.Fail($"The clocks were stepped {maxSteps} times by {step} and still did not reach: {awaited}.");
            await Wait.UntilAsync(() => done() || clocks.Any(clock => clock.PendingTimers > 0), awaited);
            foreach (var clock in clocks)
                if (!done() && clock.PendingTimers > 0) clock.Advance(step);
        }
    }

    /// <summary>How many timers this clock has created in all.</summary>
    public int TimersCreated { get { lock (_gate) return _timersCreated; } }

    /// <summary>How many created timers are still armed, that is, waiting for the clock to reach them.</summary>
    public int PendingTimers { get { lock (_gate) return _timers.Count(timer => timer.DueAt is not null); } }

    /// <summary>Completes once this clock has created <paramref name="count"/> timers in all, so a test advances after the code under test is waiting.</summary>
    public Task WaitForTimersAsync(int count)
    {
        TaskCompletionSource reached;
        lock (_gate)
        {
            if (_timersCreated >= count) return Task.CompletedTask;
            reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _timerWaiters.Add((count, reached));
        }
        return Wait.Bound(reached.Task, $"{count} timers were created");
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

        internal DateTimeOffset? DueAt => IsDisposed ? null : _dueAt;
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
