using SIL.Motif.Host.Timing;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>A lane with no threads: <see cref="Advance"/> moves its clock and runs every watch tick that fell due, inline.</summary>
public sealed class SteppedLane(DateTimeOffset start) : ITimingLane, IDisposable
{
    private readonly SteppedClock _clock = new(start);
    private readonly List<Watcher> _watchers = [];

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

    public void Advance(TimeSpan elapsed)
    {
        var end = _clock.GetUtcNow() + elapsed;
        while (true)
        {
            Watcher[] live;
            lock (_watchers) live = [.. _watchers.Where(watcher => !watcher.Done.Task.IsCompleted)];
            var next = live.Select(watcher => watcher.DueAt).Where(due => due <= end).DefaultIfEmpty().Min();
            if (next == default) break;
            _clock.SetTo(next);
            foreach (var watcher in live.Where(watcher => watcher.DueAt <= next)) watcher.Step(next);
        }
        _clock.SetTo(end);
    }

    public void Dispose() => _clock.Dispose();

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
