namespace SIL.Motif.Contract.Jobs;

/// <summary>Completed searches and the latest started word that has not completed in a batch.</summary>
/// <param name="Completed">The number of distinct word results received so far.</param>
/// <param name="Total">The number of words requested for the batch.</param>
/// <param name="CurrentWord">The latest started unfinished word observed, or <see langword="null"/> if none remain.</param>
public sealed record TrialWordProgress(int Completed, int Total, string? CurrentWord)
{
    public IReadOnlyList<StoppedParseWord> StoppedWords { get; init; } = Array.Empty<StoppedParseWord>();
    public ParseWordTiming? SlowestWord { get; init; }
    public int? PerWordLimitMs { get; init; }

    /// <summary>Whether the counts are those of the second pass over the words a limit stopped.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SecondPass { get; init; }

    /// <summary>The second pass's per-word parser work limit; null for the first pass.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Assess.ParserWorkLimit? PerWordParserWorkLimit { get; init; }
}

/// <summary>A completed word's measured search time, in milliseconds, and the parser work it took.</summary>
public sealed record ParseWordTiming(string Word, double ElapsedMs)
{
    /// <summary>The parser work the word took, or <see langword="null"/> when the parser gave no count.</summary>
    public long? ParserWork { get; init; }
}

/// <summary>A flushed word result whose search stopped at a declared limit.</summary>
public sealed record StoppedParseWord(string Word, string Reason, double ElapsedMs)
{
    /// <summary>The parser work the word took before it stopped, or <see langword="null"/> when none were counted.</summary>
    public long? ParserWork { get; init; }
}
