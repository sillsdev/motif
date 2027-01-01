using System.Diagnostics;
using System.Globalization;

namespace SIL.Motif.Host;

/// <summary>
/// Counts the project loads, grammar exports, parser work, and additive sub-stage timings made by work started inside one
/// <see cref="Start"/> scope, for the per-command limits (ADR 0050) and timing receipts. Outside a scope nothing is counted.
/// </summary>
internal sealed class CostTally : IDisposable
{
    internal const string ParserProcessesKey = "parserProcesses";
    internal const string WordsParsedKey = "wordsParsed";
    internal const string WordsScreenedKey = "wordsScreened";
    internal const string ScreenQueriesKey = "screenQueries";

    private static readonly AsyncLocal<CostTally?> Ambient = new();
    private readonly CostTally? _previous;
    private readonly bool _mergeIntoOuter;
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _stageTicks = new(StringComparer.Ordinal);
    private readonly List<string> _stageOrder = [];
    private int _projectLoads;
    private int _grammarExports;
    private int _parserProcesses;
    private long _wordsParsed;
    private long _wordsScreened;
    private long _screenQueries;
    private int _disposed;

    private CostTally(CostTally? previous, bool mergeIntoOuter)
    {
        _previous = previous;
        _mergeIntoOuter = mergeIntoOuter;
    }

    internal static CostTally? Current => Ambient.Value;

    internal int ProjectLoads => Volatile.Read(ref _projectLoads);
    internal int GrammarExports => Volatile.Read(ref _grammarExports);
    internal int ParserProcesses => Volatile.Read(ref _parserProcesses);
    internal long WordsParsed => Volatile.Read(ref _wordsParsed);
    internal long WordsScreened => Volatile.Read(ref _wordsScreened);
    internal long ScreenQueries => Volatile.Read(ref _screenQueries);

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
        var parts = stages.Select(pair => string.Create(CultureInfo.InvariantCulture, $"{pair.Key} {pair.Value:0.000} s")).ToList();
        var processes = ParserProcesses;
        var parsed = WordsParsed;
        var screened = WordsScreened;
        var queries = ScreenQueries;
        if (processes != 0 || parsed != 0 || screened != 0 || queries != 0)
            parts.Add(string.Create(CultureInfo.InvariantCulture,
                $"{ParserProcessesKey} {processes}, {WordsParsedKey} {parsed}, {WordsScreenedKey} {screened}, {ScreenQueriesKey} {queries}"));
        return string.Create(CultureInfo.InvariantCulture, $"projectLoads {ProjectLoads}") +
            (parts.Count == 0 ? string.Empty : "; " + string.Join("; ", parts));
    }

    internal static void CountGrammarExport() { if (Ambient.Value is { } tally) Interlocked.Increment(ref tally._grammarExports); }

    internal static void CountParserProcess() { Ambient.Value?.AddParserProcess(); }

    internal void AddParserProcess() => Interlocked.Increment(ref _parserProcesses);

    internal void AddWordsParsed(long count)
    {
        if (count > 0) Interlocked.Add(ref _wordsParsed, count);
    }

    internal void AddScreen(long words, long queries)
    {
        if (words > 0) Interlocked.Add(ref _wordsScreened, words);
        if (queries > 0) Interlocked.Add(ref _screenQueries, queries);
    }

    internal IReadOnlyDictionary<string, long>? SnapshotParserCounts(IReadOnlyDictionary<string, long>? excluding = null)
    {
        long Subtract(string key, long value) => excluding is not null && excluding.TryGetValue(key, out var sub)
            ? Math.Max(0, value - sub) : value;
        var processes = Subtract(ParserProcessesKey, ParserProcesses);
        var parsed = Subtract(WordsParsedKey, WordsParsed);
        var screened = Subtract(WordsScreenedKey, WordsScreened);
        var queries = Subtract(ScreenQueriesKey, ScreenQueries);
        if (processes == 0 && parsed == 0 && screened == 0 && queries == 0) return null;
        return new Dictionary<string, long>(StringComparer.Ordinal)
        {
            [ParserProcessesKey] = processes,
            [WordsParsedKey] = parsed,
            [WordsScreenedKey] = screened,
            [ScreenQueriesKey] = queries,
        };
    }

    internal static IReadOnlyDictionary<string, long>? MakeParserCounts(
        long processes, long parsed, long screened, long queries) =>
        processes == 0 && parsed == 0 && screened == 0 && queries == 0 ? null :
            new Dictionary<string, long>(StringComparer.Ordinal)
            {
                [ParserProcessesKey] = processes,
                [WordsParsedKey] = parsed,
                [WordsScreenedKey] = screened,
                [ScreenQueriesKey] = queries,
            };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Ambient.Value = _previous;
        if (_mergeIntoOuter && _previous is not null)
        {
            var loads = Volatile.Read(ref _projectLoads);
            var exports = Volatile.Read(ref _grammarExports);
            var processes = Volatile.Read(ref _parserProcesses);
            var parsed = Volatile.Read(ref _wordsParsed);
            var screened = Volatile.Read(ref _wordsScreened);
            var queries = Volatile.Read(ref _screenQueries);
            if (loads != 0) Interlocked.Add(ref _previous._projectLoads, loads);
            if (exports != 0) Interlocked.Add(ref _previous._grammarExports, exports);
            if (processes != 0) Interlocked.Add(ref _previous._parserProcesses, processes);
            if (parsed != 0) Interlocked.Add(ref _previous._wordsParsed, parsed);
            if (screened != 0) Interlocked.Add(ref _previous._wordsScreened, screened);
            if (queries != 0) Interlocked.Add(ref _previous._screenQueries, queries);
        }
    }
}
