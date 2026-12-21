using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Stops a <c>pangloss batch</c> that has gone silent: each check looks at whether the files it writes grew since the last one, and cancels
/// the run once neither has for the whole <c>window</c>. It never looks at how long the batch has run in all, and its first check, made
/// once the child exists, starts the silence clock, so waiting to start is not silence. The <c>--analyses</c> file is watched too: PanGloss
/// writes it after the last result row.
/// </summary>
internal sealed class BatchStallWatch(TimeProvider clock, TimeSpan window, string outPath, string analysesPath, IReadOnlyList<string> words,
    CancellationTokenSource stop)
{
    /// <summary>How often the files are looked at; the stop lands within this of the window's end.</summary>
    internal static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(5);

    private (long Rows, long Analyses) _lengths = (-1, -1);
    private long _lastChange;

    /// <summary>The silence that stopped the batch, or null while it has not been stopped.</summary>
    internal (TimeSpan Silent, int Completed)? Stalled { get; private set; }

    /// <summary>One look at the files; false ends the watch because the batch was stopped.</summary>
    internal bool Check()
    {
        var lengths = (Length(outPath), Length(analysesPath));
        var now = clock.GetTimestamp();
        if (lengths != _lengths)
        {
            _lengths = lengths;
            _lastChange = now;
            return true;
        }
        var silent = clock.GetElapsedTime(_lastChange, now);
        if (silent < window) return true;
        Stalled = (silent, new BatchProgressReader(words).Read(outPath)?.Completed ?? 0);
        stop.Cancel();
        return false;
    }

    private static long Length(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
}
