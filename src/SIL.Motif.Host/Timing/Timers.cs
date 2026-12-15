using System.Diagnostics;

namespace SIL.Motif.Host.Timing;

/// <summary>The one thread that runs every deadline, so a kill or a stage bound never queues behind pool work.</summary>
internal static class Timers
{
    private static readonly object Gate = new();
    private static readonly PriorityQueue<Entry, long> Due = new();
    private static bool _started;

    internal static IDisposable Add(TimeSpan delay, Action fire)
    {
        var entry = new Entry(fire);
        if (delay <= TimeSpan.Zero)
        {
            entry.Run();
            return entry;
        }
        var due = Stopwatch.GetTimestamp() + (long)(delay.TotalSeconds * Stopwatch.Frequency);
        lock (Gate)
        {
            Due.Enqueue(entry, due);
            if (!_started)
            {
                _started = true;
                new Thread(Loop) { IsBackground = true, Name = "mt-after" }.Start();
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
                    if (!Due.TryPeek(out var head, out var due)) { Monitor.Wait(Gate); continue; }
                    if (head.Cancelled) { Due.Dequeue(); continue; }
                    var left = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due);
                    if (left <= TimeSpan.Zero) { ready = Due.Dequeue(); break; }
                    Monitor.Wait(Gate, left);
                }
            }
            ready.Run();
        }
    }

    internal sealed class Entry(Action fire) : IDisposable
    {
        private int _state;

        internal bool Cancelled => Volatile.Read(ref _state) != 0;

        internal void Run()
        {
            if (Interlocked.Exchange(ref _state, 1) != 0) return;
            // A fire that throws must not end the one timer thread.
            try { fire(); }
            catch (Exception) { }
        }

        public void Dispose() => Interlocked.Exchange(ref _state, 1);
    }
}
