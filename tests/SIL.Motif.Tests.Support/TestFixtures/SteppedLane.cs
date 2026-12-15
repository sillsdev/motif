using SIL.Motif.Host.Timing;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>A lane with no threads: <see cref="Advance"/> moves its clock and runs every watch tick that fell due, inline.</summary>
public sealed class SteppedLane(DateTimeOffset start) : ITimingLane, IDisposable
{
    private readonly SteppedClock _clock = new(start);
    private readonly List<Watcher> _watchers = [];
    private readonly List<OneShot> _shots = [];

    public TimeProvider Clock => _clock;

    public Task Watch(string name, TimeSpan interval, Func<bool> tick, CancellationToken stop, bool tickFirst = true,
        Action? last = null)
    {
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        var watcher = new Watcher(interval, tick, last, stop);
        lock (_watchers) _watchers.Add(watcher);
        stop.Register(watcher.Stop);
        if (tickFirst) watcher.Step(_clock.GetUtcNow());
        else watcher.DueAt = _clock.GetUtcNow() + interval;
        return watcher.Done.Task;
    }

    /// <summary>The call runs inline, so a test passes only calls that return.</summary>
    public Task<T> Block<T>(string name, Func<T> call)
    {
        try { return Task.FromResult(call()); }
        catch (Exception exception) { return Task.FromException<T>(exception); }
    }

    /// <summary>Runs inline in <see cref="Advance"/> once the clock reaches the due time.</summary>
    public IDisposable After(TimeSpan delay, Action fire)
    {
        var timer = new OneShot(fire);
        if (delay <= TimeSpan.Zero) timer.Run();
        else
        {
            timer.DueAt = _clock.GetUtcNow() + delay;
            lock (_watchers) _shots.Add(timer);
        }
        return timer;
    }

    /// <summary>The one-shot timers still armed, so a test can advance the clock only once the code under test has set its deadline.</summary>
    public int ArmedTimers
    {
        get { lock (_watchers) return _shots.Count(shot => !shot.Spent); }
    }

    public void Advance(TimeSpan elapsed)
    {
        var end = _clock.GetUtcNow() + elapsed;
        while (true)
        {
            Watcher[] live;
            OneShot[] pending;
            lock (_watchers)
            {
                live = [.. _watchers.Where(watcher => !watcher.Done.Task.IsCompleted)];
                _shots.RemoveAll(shot => shot.Spent);
                pending = [.. _shots];
            }
            var next = live.Select(watcher => watcher.DueAt).Concat(pending.Select(shot => shot.DueAt))
                .Where(due => due <= end).DefaultIfEmpty().Min();
            if (next == default) break;
            _clock.SetTo(next);
            foreach (var watcher in live.Where(watcher => watcher.DueAt <= next)) watcher.Step(next);
            foreach (var shot in pending.Where(shot => shot.DueAt <= next)) shot.Run();
        }
        _clock.SetTo(end);
    }

    public void Dispose() => _clock.Dispose();

    private sealed class OneShot(Action fire) : IDisposable
    {
        private int _spent;

        internal DateTimeOffset DueAt { get; set; }
        internal bool Spent => Volatile.Read(ref _spent) != 0;

        internal void Run()
        {
            if (Interlocked.Exchange(ref _spent, 1) == 0) fire();
        }

        public void Dispose() => Interlocked.Exchange(ref _spent, 1);
    }

    private sealed class Watcher(TimeSpan interval, Func<bool> tick, Action? last, CancellationToken stop)
    {
        private int _finished;

        internal TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal DateTimeOffset DueAt { get; set; }

        internal void Stop() => Finish(null);

        internal void Step(DateTimeOffset now)
        {
            try
            {
                if (stop.IsCancellationRequested || !tick()) Finish(null);
                else DueAt = now + interval;
            }
            catch (Exception exception) { Finish(exception); }
        }

        private void Finish(Exception? failure)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1) return;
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
