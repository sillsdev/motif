using System.Diagnostics;

namespace SIL.Motif.Host.Timing;

/// <summary>
/// The one thread that orders every deadline. It only signals: each fire runs on its own short-lived thread, so a fire that
/// blocks (a kill waiting for a group to be gone) cannot hold back the next deadline, including the one that would end its wait.
/// </summary>
internal static class Timers
{
    private static readonly object Gate = new();
    private static readonly SortedSet<Entry> Due = new(Comparer<Entry>.Create((a, b) =>
        a.DueAt != b.DueAt ? a.DueAt.CompareTo(b.DueAt) : a.Sequence.CompareTo(b.Sequence)));
    private static readonly TimeSpan LongestWait = TimeSpan.FromHours(1);
    private static bool _started;
    private static long _sequence;

    internal static IDisposable Add(TimeSpan delay, Action fire)
    {
        var entry = new Entry(fire);
        if (delay <= TimeSpan.Zero)
        {
            entry.Run();
            return entry;
        }
        entry.DueAt = Stopwatch.GetTimestamp() + (long)(Math.Min(delay.TotalSeconds, TimeSpan.FromDays(3650).TotalSeconds) * Stopwatch.Frequency);
        lock (Gate)
        {
            entry.Sequence = ++_sequence;
            Due.Add(entry);
            if (!_started)
            {
                _started = true;
                // UnsafeStart keeps the caller's ambient lane out of every later fire.
                new Thread(Loop) { IsBackground = true, Name = "mt-after" }.UnsafeStart();
            }
            Monitor.Pulse(Gate);
        }
        return entry;
    }

    private static void Loop()
    {
        while (true)
        {
            Entry ready;
            lock (Gate)
            {
                while (true)
                {
                    var head = Due.Min;
                    if (head is null) { Monitor.Wait(Gate); continue; }
                    var left = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), head.DueAt);
                    if (left <= TimeSpan.Zero) { Due.Remove(head); ready = head; break; }
                    // Monitor.Wait throws above int.MaxValue milliseconds, so a long delay is waited out in steps.
                    Monitor.Wait(Gate, left < LongestWait ? left : LongestWait);
                }
            }
            new Thread(ready.Run) { IsBackground = true, Name = "mt-fire" }.UnsafeStart();
        }
    }

    internal sealed class Entry(Action fire) : IDisposable
    {
        private Action? _fire = fire;

        internal long DueAt { get; set; }

        internal long Sequence { get; set; }

        internal void Run()
        {
            // A fire that throws must not end its thread with an unhandled exception.
            try { Interlocked.Exchange(ref _fire, null)?.Invoke(); }
            catch (Exception) { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _fire, null) is null) return;
            lock (Gate) Due.Remove(this);
        }
    }
}
