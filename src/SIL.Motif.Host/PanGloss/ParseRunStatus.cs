using System.Globalization;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Timing;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// One line on where a run's parse stands. <paramref name="State"/> stays the same while only the word count moves.
/// <paramref name="Repeated"/> marks the last line said again, so that a long silence is not taken for a run that died.
/// </summary>
internal sealed record ParseStatusLine(string Text, string State, int Done, int Total, bool Repeated);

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

    /// <summary>How often standard error that is not a terminal gets a line while the state stays the same.</summary>
    internal static readonly TimeSpan RedirectedInterval = TimeSpan.FromMinutes(2);

    private static readonly AsyncLocal<ParseRunStatus?> Ambient = new();

    private readonly object _gate = new();
    private readonly Action<ParseStatusLine> _say;
    private readonly ITimingLane _lane;
    private readonly TimeSpan _interval;
    private readonly object? _output = InvocationOutput.Capture();
    private readonly ParseRunStatus? _previous;
    private IDisposable? _givingWay;
    private IDisposable? _timer;
    private Task _saying = Task.CompletedTask;
    private volatile bool _sinkFailed;
    private volatile bool _disposed;
    private string? _side;
    private int _done;
    private int _total;
    private bool _waiting;
    private int? _ahead;
    private bool _aside;
    private string? _said;
    private int _silent;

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

    /// <summary>The last line handed to the sink, which is complete once the sink has returned or thrown.</summary>
    internal Task Saying
    {
        get { lock (_gate) return _saying; }
    }

    /// <summary>
    /// The command line's sink. Every new line reaches a terminal; standard error that is not one is read whole, often
    /// by an agent that pays for each line, so it gets a change of state at once and else one line in
    /// <see cref="RedirectedInterval"/>.
    /// </summary>
    internal static Action<ParseStatusLine> CommandLineSink(Action<string> write, bool terminal, TimeProvider clock)
    {
        string? state = null;
        long written = 0;
        return line =>
        {
            if (terminal)
            {
                if (!line.Repeated) write(line.Text);
                return;
            }
            if (line.State == state && clock.GetElapsedTime(written) < RedirectedInterval) return;
            (state, written) = (line.State, clock.GetTimestamp());
            write(line.Text);
        };
    }

    /// <summary>The side of a Trial that a run queued under <paramref name="purpose"/> parses, or null.</summary>
    internal static string? SideOf(string? purpose) => purpose switch
    {
        "trial before-assess" => "Before",
        "trial after-assess" => "After",
        _ => null,
    };

    internal void Words(int done, int total, string? side = null)
    {
        lock (_gate) (_done, _total, _side, _waiting) = (done, total, side, false);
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

    private (string Text, string State)? Line()
    {
        if (_aside) return ("motif: standing aside for a short run.", "aside");
        if (_waiting)
            return _ahead is { } ahead
                ? (string.Create(CultureInfo.InvariantCulture, $"motif: waiting for the parser, {ahead} ahead."),
                    string.Create(CultureInfo.InvariantCulture, $"waiting {ahead}"))
                : ("motif: waiting for the parser.", "waiting");
        var parsing = "parsing " + _side;
        if (_total > 0)
        {
            var side = _side is null ? "" : _side + ": ";
            return (string.Create(CultureInfo.InvariantCulture, $"motif: {side}{_done:N0} of {_total:N0} words parsed."),
                parsing);
        }
        return _said is null ? null : ("motif: parsing.", parsing);
    }

    private void Arm()
    {
        lock (_gate)
        {
            if (!_disposed) _timer = _lane.After(_interval, Tick);
        }
    }

    // The timer thread also fires every deadline of the process, so it never calls the sink, which can block.
    private void Tick()
    {
        try
        {
            lock (_gate)
            {
                // A line still being written means this one is dropped.
                if (_disposed || _sinkFailed || !_saying.IsCompleted || Line() is not { } next) return;
                var (text, state) = next;
                var repeated = text == _said;
                if (repeated && ++_silent < IntervalsBeforeRepeat) return;
                (_said, _silent) = (text, 0);
                var line = new ParseStatusLine(text, state, _done, _total, repeated);
                // Its own thread, since a blocked write may never give it back.
                _saying = Task.Factory.StartNew(() => Say(line), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
        }
        finally { Arm(); }
    }

    private void Say(ParseStatusLine line)
    {
        if (_disposed) return;
        try
        {
            using var output = InvocationOutput.Reinstate(_output);
            _say(line);
        }
        // Status is advisory: a closed terminal or pipe silences it and leaves the run alone.
        catch (Exception exception)
        {
            _sinkFailed = true;
            System.Diagnostics.Trace.WriteLine($"parse status stopped: {exception.Message}");
        }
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
