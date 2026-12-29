using System.Diagnostics;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// Accumulates non-overlapping wall time spent waiting for parser or small-lane slots so enclosing phase timers can
/// subtract waits and keep phase sums within total elapsed time.
/// </summary>
internal sealed class SlotWaitTimer
{
    private readonly object _gate = new();
    private readonly TimeProvider? _clock;
    private readonly Func<bool>? _shouldIgnore;
    private int _depth;
    private int _ignoredDepth;
    private long _waitingSince;
    private double _elapsedSeconds;

    internal SlotWaitTimer(Func<bool>? shouldIgnore = null, TimeProvider? clock = null)
    {
        _shouldIgnore = shouldIgnore;
        _clock = clock;
    }

    /// <summary>Total accumulated slot-wait seconds, including any wait still in progress.</summary>
    internal double ElapsedSeconds
    {
        get
        {
            lock (_gate)
            {
                return _depth > 0 ? _elapsedSeconds + Since(_waitingSince) : _elapsedSeconds;
            }
        }
    }

    /// <summary>Records one balanced <c>waiting = true</c> / <c>waiting = false</c> transition.</summary>
    internal void Observe(bool waiting)
    {
        lock (_gate)
        {
            if (waiting)
            {
                if (_depth == 0 && _shouldIgnore?.Invoke() == true)
                {
                    _ignoredDepth++;
                    return;
                }
                if (_depth == 0) _waitingSince = Now();
                _depth++;
                return;
            }
            if (_ignoredDepth > 0 && _depth == 0)
            {
                _ignoredDepth--;
                return;
            }
            if (_depth == 0) return;
            if (--_depth == 0)
            {
                _elapsedSeconds += Since(_waitingSince);
                _waitingSince = 0;
            }
        }
    }

    private long Now() => _clock?.GetTimestamp() ?? Stopwatch.GetTimestamp();

    private double Since(long started) =>
        (_clock is null ? Stopwatch.GetElapsedTime(started) : _clock.GetElapsedTime(started)).TotalSeconds;
}
