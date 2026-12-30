using System.Globalization;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Host.Parser;

/// <summary>What happened to one word. Kept distinct because a grammar coverage figure that merges them is not a
/// figure about the grammar.</summary>
public enum WordOutcome
{
    /// <summary>The search completed with at least one analysis.</summary>
    Analysed,

    /// <summary>The parser found no analysis. **This is the real signal** — a genuine gap in the grammar.</summary>
    NoAnalysis,

    /// <summary>
    /// The per-word deadline expired. Partial findings do not establish that the search completed.
    /// </summary>
    TimedOut,

    /// <summary>The analysis-attempt or derived search-work limit was reached; findings remain partial evidence.</summary>
    Capped,

    /// <summary>The parser reached its memory limit for the word; findings remain partial evidence.</summary>
    MemoryCapped,

    /// <summary>The parser declined to attempt the word — not an analysis result at all.</summary>
    Skipped,
}

/// <summary>
/// The one place a <see cref="WordOutcome"/> and an <see cref="Assess.AssessedWord"/>'s stored <c>Outcome</c>
/// string ever change into each other, the same discipline <see cref="Assess.AssessmentKindNames"/> applies
/// to <see cref="Assess.AssessmentKind"/>. A writer cites <see cref="ToStoredOutcome"/> and a reader cites
/// <see cref="TryParseStoredOutcome"/>, so the two vocabularies can never drift the way two independently
/// hand-written switches could.
/// </summary>
public static class StoredWordOutcomeNames
{
    /// <summary>The spelling this outcome is written under in a stored <c>Outcome</c> value.</summary>
    public static string ToStoredOutcome(this WordOutcome outcome) => outcome switch
    {
        WordOutcome.Analysed => "analysed",
        WordOutcome.NoAnalysis => "no-analysis",
        WordOutcome.TimedOut => "timed-out",
        WordOutcome.Capped => "capped",
        WordOutcome.MemoryCapped => "memory-capped",
        WordOutcome.Skipped => "skipped",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
    };

    /// <summary>Reads a stored <c>Outcome</c> value back, or reports it unrecognised rather than guessing.</summary>
    public static bool TryParseStoredOutcome(this string stored, out WordOutcome outcome)
    {
        switch (stored)
        {
            case "analysed": outcome = WordOutcome.Analysed; return true;
            case "no-analysis": outcome = WordOutcome.NoAnalysis; return true;
            case "timed-out": outcome = WordOutcome.TimedOut; return true;
            case "capped": outcome = WordOutcome.Capped; return true;
            case "memory-capped": outcome = WordOutcome.MemoryCapped; return true;
            case "skipped": outcome = WordOutcome.Skipped; return true;
            default: outcome = default; return false;
        }
    }
}

/// <summary>One row of a batch run.</summary>
public sealed record WordAnalysis(int Index, string Word, int ElapsedMs, WordOutcome Outcome, string Signature)
{
    public SIL.Motif.Contract.Responses.ParseWordEvidence? Morphology { get; init; }
    public SIL.Motif.Contract.Responses.WordCorrectness? Correctness { get; init; }

    /// <summary>
    /// The word whose lowercase second pass produced this row, or null for a word that was asked for. Such a row is a
    /// wordform of its own with its own readings; the original keeps the readings of its own parse.
    /// </summary>
    public string? LowercaseOf { get; init; }

    /// <summary>Whether this row replaced a timed-out first-pass row with a retry result.</summary>
    public bool WasRetried { get; init; }

    /// <summary>The total parser work in the final per-word evidence, or null when that evidence supplied none.</summary>
    public long? ParserWork { get; init; }

    /// <summary>Whether the PanGloss sound screen rejected this word without running a full parse (<c>SCREENED</c>).</summary>
    public bool Screened { get; init; }
}

/// <summary>
/// A completed batch run, with the provenance a grammar coverage figure is required to carry
/// (ADR 0019 §8).
/// </summary>
/// <remarks>Batch termination does not establish completion of every word's search.</remarks>
public sealed record BatchAnalysis(
    IReadOnlyList<WordAnalysis> Words,
    int? PerWordTimeoutMs,
    string ProjectPath,
    IReadOnlyList<string> Warnings)
{
    /// <summary>The recorded per-word analysis-parser work limit, or null when the evidence does not name one.</summary>
    public ParserWorkLimit? PerWordParserWorkLimit { get; init; }

    public int Analysed => Words.Count(w => w.Outcome == WordOutcome.Analysed);
    public int NoAnalysis => Words.Count(w => w.Outcome == WordOutcome.NoAnalysis);
    public int TimedOut => Words.Count(w => w.Outcome == WordOutcome.TimedOut);
    public int Capped => Words.Count(w => w.Outcome is WordOutcome.Capped or WordOutcome.MemoryCapped);
    public int Skipped => Words.Count(w => w.Outcome == WordOutcome.Skipped);
    public int Incomplete => TimedOut + Capped;

    /// <summary>
    /// Words the parser actually reached a verdict on — the only honest denominator for grammar coverage, since a
    /// capped, timed-out or skipped words do not have completed searches.
    /// </summary>
    public int Adjudicated => Analysed + NoAnalysis;

    /// <summary>
    /// Whether any attempted word's search stopped at the work limit or the time safety net.
    /// </summary>
    public bool IsIncomplete => Incomplete > 0;
}

/// <summary>
/// Parses <c>pangloss batch</c>'s TSV output. Deliberately separate from the process invocation so the
/// mapping from the parser's vocabulary to Motif's can be tested against captured real output with no
/// executable present.
/// </summary>
public static class BatchTsvParser
{
    /// <summary>
    /// Reads <c>idx\tword\tms\tstatus\tsignature</c> rows. Unknown statuses throw rather than defaulting:
    /// silently bucketing an unrecognised status as a failure would shift a grammar coverage number
    /// without anyone noticing, so a new parser status must break the build loudly instead.
    /// </summary>
    public static IReadOnlyList<WordAnalysis> Parse(string tsv)
    {
        var results = new List<WordAnalysis>();
        foreach (var row in ReadLines(ReadStringLines(tsv))) results.Add(row);
        return results;
    }

    /// <summary>Streams <c>idx\tword\tms\tstatus\tsignature</c> rows from a TSV file without buffering the full file.</summary>
    public static IEnumerable<WordAnalysis> ReadFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var reader = new StreamReader(path, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        foreach (var row in ReadLines(EnumerateReaderLines(reader))) yield return row;
    }

    /// <summary>Reads one TSV line at a time while preserving the header's <c>work_steps</c> column.</summary>
    internal sealed class HeaderAwareParser
    {
        private bool _hasHeader;
        private int? _parserWorkColumn;

        internal WordAnalysis? ParseLine(string raw)
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) return null;
            var columns = line.Split('\t');
            if (IsHeader(columns))
            {
                _hasHeader = true;
                _parserWorkColumn = Array.IndexOf(columns, "work_steps") is var work and >= 0 ? work : null;
                return null;
            }
            return ParseRow(columns, _hasHeader, _parserWorkColumn);
        }
    }

    private static IEnumerable<WordAnalysis> ReadLines(IEnumerable<string> lines)
    {
        var parser = new HeaderAwareParser();
        foreach (var raw in lines)
            if (parser.ParseLine(raw) is { } row) yield return row;
    }

    private static WordAnalysis? ParseRow(string[] columns, bool hasHeader, int? parserWorkColumn)
    {
        if (columns.Length < 5) return null; // the STARTED progress marker

        // The STARTED marker reuses the row shape with a non-numeric elapsed column.
        if (!int.TryParse(columns[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var elapsedMs))
            return null;

        if (!int.TryParse(columns[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            return null;

        var status = columns[3];
        return new WordAnalysis(
            Index: index,
            Word: columns[1],
            ElapsedMs: elapsedMs,
            Outcome: ToOutcome(status, columns[4]),
            Signature: columns[4])
        {
            ParserWork = ReadCounter(columns, parserWorkColumn ?? (!hasHeader && columns.Length is 6 ? 5 : null)),
            Screened = status == "SCREENED",
        };
    }

    private static IEnumerable<string> ReadStringLines(string tsv)
    {
        var start = 0;
        while (start <= tsv.Length)
        {
            var nl = tsv.IndexOf('\n', start);
            if (nl < 0)
            {
                if (start < tsv.Length) yield return tsv[start..];
                yield break;
            }
            yield return tsv[start..nl];
            start = nl + 1;
        }
    }

    private static IEnumerable<string> EnumerateReaderLines(StreamReader reader)
    {
        while (reader.ReadLine() is { } line) yield return line;
    }

    private static bool IsHeader(string[] columns) =>
        columns.Length >= 5 && columns[0] is "index" or "idx" && Array.IndexOf(columns, "word") == 1 &&
        Array.IndexOf(columns, "elapsed_ms") == 2;

    private static long? ReadCounter(string[] columns, int? column) =>
        column is { } index && index < columns.Length &&
        long.TryParse(columns[index], NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static WordOutcome ToOutcome(string status, string signature) => status switch
    {
        "ok" => signature == "-" ? WordOutcome.NoAnalysis : WordOutcome.Analysed,
        "TIMEOUT" => WordOutcome.TimedOut,
        "CAP" => WordOutcome.Capped,
        "MEMCAP" => WordOutcome.MemoryCapped,
        "SKIPPED" => WordOutcome.Skipped,
        "SCREENED" => WordOutcome.NoAnalysis,
        "none" or "NONE" or "no-analysis" => WordOutcome.NoAnalysis,
        _ => throw new InvalidOperationException(
            $"Unrecognised parser status '{status}' (signature '{signature}'). Add it to " +
            $"{nameof(BatchTsvParser)} deliberately: bucketing an unknown status as a failure would move " +
            "grammar coverage numbers silently."),
    };
}
