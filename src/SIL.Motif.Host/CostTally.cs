using System.Diagnostics;
using System.Globalization;

namespace SIL.Motif.Host;

/// <summary>
/// Counts the project loads, grammar exports, and additive sub-stage timings made by work started inside one
/// <see cref="Start"/> scope, for the per-command limits (ADR 0050) and timing receipts. Outside a scope nothing is counted.
/// </summary>
internal sealed class CostTally : IDisposable
{
    private static readonly AsyncLocal<CostTally?> Ambient = new();
    private readonly CostTally? _previous;
    private readonly bool _mergeIntoOuter;
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _stageTicks = new(StringComparer.Ordinal);
    private readonly List<string> _stageOrder = [];
    private int _projectLoads;
    private int _grammarExports;
    private int _disposed;

    private CostTally(CostTally? previous, bool mergeIntoOuter)
    {
        _previous = previous;
        _mergeIntoOuter = mergeIntoOuter;
    }

    internal static CostTally? Current => Ambient.Value;

    internal int ProjectLoads => Volatile.Read(ref _projectLoads);
    internal int GrammarExports => Volatile.Read(ref _grammarExports);

    internal static CostTally Start(bool mergeIntoOuter = false)
    {
        var tally = new CostTally(Ambient.Value, mergeIntoOuter);
        Ambient.Value = tally;
        return tally;
    }

    internal static void CountProjectLoad() { if (Ambient.Value is { } tally) Interlocked.Increment(ref tally._projectLoads); }

    internal static void RecordProjectLoad(long elapsedTicks)
    {
        if (Ambient.Value is not { } tally) return;
        Interlocked.Increment(ref tally._projectLoads);
        tally.AddStage("liblcm-load", elapsedTicks);
    }

    internal static void RecordStage(string name, long elapsedTicks)
    {
        if (Ambient.Value is { } tally) tally.AddStage(name, elapsedTicks);
    }

    internal static T Time<T>(string name, Func<T> action)
    {
        if (Ambient.Value is null) return action();
        var started = Stopwatch.GetTimestamp();
        try { return action(); }
        finally { RecordStage(name, Stopwatch.GetTimestamp() - started); }
    }

    internal static void Time(string name, Action action)
    {
        if (Ambient.Value is null)
        {
            action();
            return;
        }
        var started = Stopwatch.GetTimestamp();
        try { action(); }
        finally { RecordStage(name, Stopwatch.GetTimestamp() - started); }
    }

    internal void AddStage(string name, long elapsedTicks)
    {
        if (elapsedTicks <= 0) return;
        lock (_gate)
        {
            if (!_stageTicks.ContainsKey(name)) _stageOrder.Add(name);
            _stageTicks[name] = _stageTicks.GetValueOrDefault(name) + elapsedTicks;
        }
    }

    internal IReadOnlyDictionary<string, double> SnapshotStages()
    {
        lock (_gate)
        {
            var result = new Dictionary<string, double>(_stageOrder.Count, StringComparer.Ordinal);
            foreach (var name in _stageOrder)
                result[name] = Math.Round(_stageTicks[name] / (double)Stopwatch.Frequency, 3);
            return result;
        }
    }

    internal string Describe()
    {
        var stages = SnapshotStages();
        var parts = stages.Select(pair => string.Create(CultureInfo.InvariantCulture, $"{pair.Key} {pair.Value:0.000} s"));
        return string.Create(CultureInfo.InvariantCulture, $"projectLoads {ProjectLoads}") +
            (stages.Count == 0 ? string.Empty : "; " + string.Join("; ", parts));
    }

    internal static void CountGrammarExport() { if (Ambient.Value is { } tally) Interlocked.Increment(ref tally._grammarExports); }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Ambient.Value = _previous;
        if (_mergeIntoOuter && _previous is not null)
        {
            var loads = Volatile.Read(ref _projectLoads);
            var exports = Volatile.Read(ref _grammarExports);
            if (loads != 0) Interlocked.Add(ref _previous._projectLoads, loads);
            if (exports != 0) Interlocked.Add(ref _previous._grammarExports, exports);
        }
    }
}
