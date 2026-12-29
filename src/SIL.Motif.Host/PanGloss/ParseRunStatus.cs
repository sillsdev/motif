using System.Globalization;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Timing;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// One line on where a run's parse stands. <paramref name="Repeated"/> marks the last line said again, so that a long
/// silence is not taken for a run that died.
/// </summary>
internal sealed record ParseStatusLine(string Text, int Done, int Total, bool Repeated);

/// <summary>
/// Where the parse of the runs in this async flow stands, said at most once an interval: words done, the wait for the
/// parser, or standing aside. Every surface that reports a long parse takes its lines from here.
/// </summary>
/// <remarks>Pinned by <c>ParseRunStatusTests</c>.</remarks>
internal sealed class ParseRunStatus : IDisposable
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>An unchanged line is said again after this many intervals.</summary>
    internal const int IntervalsBeforeRepeat = 6;

    private static readonly AsyncLocal<ParseRunStatus?> Ambient = new();

    private readonly object _gate = new();
    private readonly Action<ParseStatusLine> _say;
    private readonly ITimingLane _lane;
    private readonly TimeSpan _interval;
    private readonly object? _output = InvocationOutput.Capture();
    private readonly ParseRunStatus? _previous;
    private IDisposable? _givingWay;
    private IDisposable? _timer;
    private int _done;
    private int _total;
    private bool _waiting;
    private int? _ahead;
    private bool _aside;
    private string? _said;
    private int _silent;
    private bool _disposed;

    private ParseRunStatus(Action<ParseStatusLine> say, ITimingLane lane)
    {
        _say = say;
        _lane = lane;
        _interval = TestPoints.StatusIntervalMilliseconds.Value is > 0 and var milliseconds
            ? TimeSpan.FromMilliseconds(milliseconds) : Interval;
        _previous = Ambient.Value;
    }

    /// <summary>The status of this async flow, or null when nothing reports it.</summary>
    internal static ParseRunStatus? Current => Ambient.Value;

    /// <summary>Reports the runs of this async flow to <paramref name="say"/> until disposed.</summary>
    internal static ParseRunStatus Begin(Action<ParseStatusLine> say, ITimingLane? lane = null)
    {
        var status = new ParseRunStatus(say, lane ?? TimingLanes.Current);
        Ambient.Value = status;
        status._givingWay = PanGlossSlotWait.ObserveGiveWay(status.Aside);
        status.Arm();
        return status;
    }

    internal void Words(int done, int total)
    {
        lock (_gate) (_done, _total, _waiting) = (done, total, false);
    }

    /// <summary>The run waits for the parser with <paramref name="ahead"/> runs before it, or an unknown number.</summary>
    internal void Waiting(int? ahead)
    {
        lock (_gate) (_waiting, _ahead) = (true, ahead ?? (_waiting ? _ahead : null));
    }

    internal void Admitted()
    {
        lock (_gate) _waiting = false;
    }

    private void Aside(bool away)
    {
        lock (_gate) (_aside, _waiting) = (away, false);
    }

    private string? Line()
    {
        if (_aside) return "motif: standing aside for a short run.";
        if (_waiting)
            return _ahead is { } ahead
                ? string.Create(CultureInfo.InvariantCulture, $"motif: waiting for the parser, {ahead} ahead.")
                : "motif: waiting for the parser.";
        if (_total > 0)
            return string.Create(CultureInfo.InvariantCulture, $"motif: {_done} of {_total} words parsed.");
        return _said is null ? null : "motif: parsing.";
    }

    private void Arm()
    {
        lock (_gate)
        {
            if (!_disposed) _timer = _lane.After(_interval, Tick);
        }
    }

    // Said under the lock, so that no line follows disposal; a sink must not block.
    private void Tick()
    {
        try
        {
            lock (_gate)
            {
                if (_disposed || Line() is not { } line) return;
                var repeated = line == _said;
                if (repeated && ++_silent < IntervalsBeforeRepeat) return;
                (_said, _silent) = (line, 0);
                using var output = InvocationOutput.Reinstate(_output);
                _say(new ParseStatusLine(line, _done, _total, repeated));
            }
        }
        finally { Arm(); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
        }
        _givingWay?.Dispose();
        Ambient.Value = _previous;
    }
}
