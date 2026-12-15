using SIL.Motif.Host.Timing;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>A lane with no threads: its watches and deadlines are timers on one <see cref="SteppedClock"/>, so advancing that clock runs them inline.</summary>
public sealed class SteppedLane : ITimingLane, IDisposable
{
    private readonly bool _ownsClock;
    private readonly List<OneShot> _shots = [];

    public SteppedLane(SteppedClock clock)
    {
        Clock = clock;
    }

    public SteppedLane(DateTimeOffset start) : this(new SteppedClock(start))
    {
        _ownsClock = true;
    }

    public SteppedClock Clock { get; }

    TimeProvider ITimingLane.Clock => Clock;

    public Task Watch(string name, TimeSpan interval, Func<bool> tick, CancellationToken stop, bool tickFirst = true,
        Action? last = null)
    {
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        var watcher = new Watcher(tick, last, stop);
        stop.Register(watcher.Stop);
        if (tickFirst) watcher.Step();
        if (!watcher.Done.Task.IsCompleted) watcher.Start(Clock.CreateTimer(_ => watcher.Step(), null, interval, interval));
        return watcher.Done.Task;
    }

    /// <summary>The call runs inline, so a test passes only calls that return.</summary>
    public Task<T> Block<T>(string name, Func<T> call)
    {
        try { return Task.FromResult(call()); }
        catch (Exception exception) { return Task.FromException<T>(exception); }
    }

    /// <summary>Runs inline when the clock reaches the due time.</summary>
    public IDisposable After(TimeSpan delay, Action fire)
    {
        var shot = new OneShot(fire);
        if (delay <= TimeSpan.Zero) shot.Run();
        else
        {
            shot.Start(Clock.CreateTimer(_ => shot.Run(), null, delay, Timeout.InfiniteTimeSpan));
            lock (_shots) _shots.Add(shot);
        }
        return shot;
    }

    /// <summary>The one-shot timers still armed, so a test can advance the clock only once the code under test has set its deadline.</summary>
    public int ArmedTimers
    {
        get { lock (_shots) return _shots.Count(shot => !shot.Spent); }
    }

    public void Advance(TimeSpan elapsed) => Clock.Advance(elapsed);

    public void Dispose()
    {
        if (_ownsClock) Clock.Dispose();
    }

    private sealed class OneShot(Action fire) : IDisposable
    {
        private int _spent;
        private ITimer? _timer;

        internal bool Spent => Volatile.Read(ref _spent) != 0;

        internal void Start(ITimer timer) => _timer = timer;

        internal void Run()
        {
            if (Interlocked.Exchange(ref _spent, 1) == 0) fire();
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _spent, 1);
            _timer?.Dispose();
        }
    }

    private sealed class Watcher(Func<bool> tick, Action? last, CancellationToken stop)
    {
        private int _finished;
        private ITimer? _timer;

        internal TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Start(ITimer timer) => _timer = timer;

        internal void Stop() => Finish(null);

        internal void Step()
        {
            if (Volatile.Read(ref _finished) != 0) return;
            try
            {
                if (stop.IsCancellationRequested || !tick()) Finish(null);
            }
            catch (Exception exception) { Finish(exception); }
        }

        private void Finish(Exception? failure)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1) return;
            _timer?.Dispose();
            if (failure is null)
            {
                try { last?.Invoke(); }
                catch (Exception exception) { failure = exception; }
            }
            if (failure is null) Done.TrySetResult();
            else Done.TrySetException(failure);
        }
    }
}
