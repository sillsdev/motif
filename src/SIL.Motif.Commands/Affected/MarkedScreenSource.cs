using System.Text;
using System.Text.Json;
using SIL.Motif.Commands.Screen;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Commands.Affected;

/// <summary>
/// The marked screen backend: one <c>pangloss screen --query</c> run on the Baseline and one on the after-grammar, each answering the
/// Proposal's queries for every word, merged by word. A word is in the set unless both runs answer no.
/// </summary>
internal sealed class MarkedScreenSource(IPanGlossInvoker invoker, bool ownsInvoker = false) : IMarkedScreenSource, IDisposable
{
    /// <summary>The pinned parser's screen, or a backend that says the parser is missing.</summary>
    public static IMarkedScreenSource Default() => PanGlossExecutable.TryLocate() is { } path
        ? new MarkedScreenSource(new PanGlossInvoker(path), ownsInvoker: true)
        : new NoMarkedScreenSource($"{AffectedFallbacks.ScreenUnavailable}:parser-not-found");

    public void Dispose()
    {
        if (ownsInvoker && invoker is IDisposable disposable) disposable.Dispose();
    }

    /// <summary>The name this backend gives its results.</summary>
    public const string Name = "pangloss screen --query";

    private static readonly UTF8Encoding Utf8 = new(false);

    public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken)
    {
        var started = DateTime.UtcNow;
        var scratch = Directory.CreateTempSubdirectory("motif-affected-screen").FullName;
        try
        {
            var wordsPath = Path.Combine(scratch, "words.tsv");
            File.WriteAllText(wordsPath, string.Concat(input.Words.Select(word => word + "\t1\n")), Utf8);
            var fallbacks = new List<MarkedFallback>();
            var gates = new List<MarkedEnvGate>();
            var sides = new List<IReadOnlyList<PanGlossScreenRow>>();
            foreach (var (side, grammar, after) in new[] { ("before", input.BaselinePath, false), ("after", input.AfterPath, true) })
            {
                notice($"Screening the {side} grammar for {input.Words.Count} words.");
                var run = RunSide(side, grammar, after, input, wordsPath, scratch, cancellationToken);
                if (run.Whole is not null) return Whole(run.Whole, started);
                fallbacks.AddRange(run.Fallbacks);
                gates.AddRange(run.EnvGates);
                sides.Add(run.Rows!);
            }
            return new MarkedScreenRun(Merge(input.Words, sides[0], sides[1]), fallbacks, null, Name, (DateTime.UtcNow - started).TotalSeconds)
            { EnvGates = gates };
        }
        finally
        {
            try { Directory.Delete(scratch, recursive: true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed record Side(IReadOnlyList<PanGlossScreenRow>? Rows, IReadOnlyList<MarkedFallback> Fallbacks, string? Whole)
    {
        public IReadOnlyList<MarkedEnvGate> EnvGates { get; init; } = [];
    }

    private Side RunSide(string side, string grammar, bool after, MarkedScreenInput input, string wordsPath, string scratch, CancellationToken cancellationToken)
    {
        var queriesPath = Path.Combine(scratch, $"queries-{side}.json");
        var rowsPath = Path.Combine(scratch, $"rows-{side}.jsonl");
        var summaryPath = Path.Combine(scratch, $"summary-{side}.json");
        File.WriteAllText(queriesPath, QueriesFile(input.Marks, after), Utf8);
        var outcome = invoker.RunAsync(new PanGlossRequest.Screen(grammar, wordsPath, queriesPath, rowsPath, summaryPath), "affected-" + side,
            cancellationToken, WallClockCap(input.Words.Count, input.Marks.Queries.Count())).GetAwaiter().GetResult();
        if (outcome is not PanGlossOutcome.Completed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (outcome is PanGlossOutcome.Cancelled) throw new OperationCanceledException(cancellationToken);
        }
        if (outcome is not PanGlossOutcome.Completed)
            return new Side(null, [], FailureReason(side, outcome));
        try
        {
            using var summary = JsonDocument.Parse(File.ReadAllText(summaryPath));
            var root = summary.RootElement;
            if (root.TryGetProperty("build", out var build) && build.TryGetProperty("status", out var status) && status.GetString() == "refused")
                return new Side(null, [], $"build-refused:{side}:{(build.TryGetProperty("reason", out var why) ? why.GetString() : "unknown")}");
            if (!(root.TryGetProperty("guessRoots", out var guess) && guess.ValueKind == JsonValueKind.Object
                  && guess.TryGetProperty("effective", out var effective) && effective.ValueKind == JsonValueKind.False))
                return new Side(null, [], $"{AffectedFallbacks.ScreenGuessRoots}:{side}");
            var refused = new List<MarkedFallback>();
            var gates = new List<MarkedEnvGate>();
            if (root.TryGetProperty("queries", out var queries) && queries.ValueKind == JsonValueKind.Object)
                foreach (var query in queries.EnumerateObject())
                {
                    if (query.Value.TryGetProperty("status", out var state) && state.GetString() == "refused")
                        refused.Add(new MarkedFallback(query.Name, side, query.Value.TryGetProperty("code", out var code) ? code.GetString() ?? "unknown" : "unknown"));
                    if (query.Value.TryGetProperty("envGate", out var gate) && gate.ValueKind == JsonValueKind.Object)
                        gates.Add(new MarkedEnvGate(query.Name, side,
                            gate.TryGetProperty("status", out var gateStatus) ? gateStatus.GetString() ?? "unknown" : "unknown",
                            gate.TryGetProperty("reason", out var gateReason) ? gateReason.GetString() : null));
                }
            var rows = PanGlossScreenRows.Read(File.ReadLines(rowsPath), input.Words);
            return new Side(rows, refused, null) { EnvGates = gates };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ScreenRowException)
        {
            return new Side(null, [], $"{AffectedFallbacks.ScreenUnavailable}:{side}-unreadable");
        }
    }

    /// <summary>The parser's default time limit, which every side's cap starts from.</summary>
    internal static readonly TimeSpan CapBase = PanGlossInvoker.DefaultWallClockCap;

    /// <summary>Milliseconds each word adds to a side's cap.</summary>
    internal const double CapMillisecondsPerWord = 5.0;

    /// <summary>The queries one unit of the per-word time covers; more queries than this multiply it.</summary>
    internal const int CapQueriesPerUnit = 50;

    /// <summary>
    /// The longest one side may run: <see cref="CapBase"/> plus <see cref="CapMillisecondsPerWord"/> per word, times max(1, queries / <see cref="CapQueriesPerUnit"/>).
    /// PanGloss bounds space but not time, and it answers its queries one after another, so time grows with queries times words (a replay
    /// took over 1,400 s on 154,004 words at 1,400 queries). A cap too long for a timer is none; the caller's cancellation still ends a run.
    /// </summary>
    internal static TimeSpan WallClockCap(int words, int queries)
    {
        var milliseconds = CapBase.TotalMilliseconds + CapMillisecondsPerWord * words * Math.Max(1.0, queries / (double)CapQueriesPerUnit);
        return milliseconds >= int.MaxValue ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(milliseconds);
    }

    /// <summary>Why a side's run gave no answer, as a <c>screen-unavailable:&lt;side&gt;-&lt;kind&gt;</c> reason: <c>timed-out</c>, <c>memory-killed</c> or <c>run-failed</c> for any other end.</summary>
    internal static string FailureReason(string side, PanGlossOutcome outcome) => $"{AffectedFallbacks.ScreenUnavailable}:{side}-" + outcome switch
    {
        PanGlossOutcome.TimedOut => "timed-out",
        PanGlossOutcome.MemoryLimit => "memory-killed",
        _ => "run-failed",
    };

    private static string QueriesFile(AffectedMarks marks, bool after) =>
        "{\"schema\":\"pangloss.screen-queries\",\"schemaVersion\":1,\"queries\":" + marks.QueriesJson(after) + "}";

    // Maybe if either run says so, else undecided if either does, else no.
    internal static IReadOnlyList<MarkedWord> Merge(IReadOnlyList<string> words, IReadOnlyList<PanGlossScreenRow> before, IReadOnlyList<PanGlossScreenRow> after)
    {
        var merged = new MarkedWord[words.Count];
        for (var at = 0; at < merged.Length; at++)
        {
            var pair = new[] { before[at], after[at] }.Select(row => row.Outcome == ScreenOutcomes.Undecided && row.Affected == MarkedAnswers.No ? row with { Affected = MarkedAnswers.Undecided } : row).ToArray();
            var uses = pair.SelectMany(row => row.Uses).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (pair.Any(row => row.Affected == MarkedAnswers.Maybe))
                merged[at] = new MarkedWord(words[at], MarkedAnswers.Maybe, uses, null);
            else if (pair.Any(row => row.Affected == MarkedAnswers.Undecided))
                merged[at] = new MarkedWord(words[at], MarkedAnswers.Undecided, [],
                    pair.Where(row => row.Affected == MarkedAnswers.Undecided)
                        .Select(row => row.QueryReasons.Values.OrderBy(value => value, StringComparer.Ordinal).FirstOrDefault() ?? row.Reason).FirstOrDefault()
                    ?? PanGlossScreenRows.NoRowReason);
            else merged[at] = new MarkedWord(words[at], MarkedAnswers.No, [], null);
        }
        return merged;
    }

    private static MarkedScreenRun Whole(string reason, DateTime started) =>
        new([], [], reason, Name, (DateTime.UtcNow - started).TotalSeconds);
}
