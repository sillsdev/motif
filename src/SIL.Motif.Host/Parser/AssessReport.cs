namespace SIL.Motif.Host.Parser;

/// <summary>One analysis the parser found, with every key resolved to the FieldWorks GUID it names.</summary>
/// <param name="CategoryGuid">The word's category, or null when the parser assigned none.</param>
/// <param name="MorphemeGuids">The morphemes in order — entries and rules, by GUID.</param>
/// <param name="RootIndex">Which morpheme is the root.</param>
/// <param name="IdentityDigest">The parser's own digest of this identity, for comparing across runs.</param>
public sealed record ParsedAnalysis(
    string? CategoryGuid,
    IReadOnlyList<string> MorphemeGuids,
    int RootIndex,
    string IdentityDigest);

/// <summary>One word and what the parser made of it.</summary>
/// <param name="ElapsedMs">How long this word took to parse, when the producing run recorded a time.</param>
public sealed record AssessedWord(
    string Word, string Outcome, IReadOnlyList<ParsedAnalysis> Analyses, int? ElapsedMs = null)
{
    public SIL.Motif.Contract.Responses.ParseWordEvidence? Morphology { get; init; }
    /// <summary>The word's attempt count of its producing run.</summary>
    public int? Attempts { get; init; }
    /// <summary>The total parser work for the word, when PanGloss reported it; null otherwise.</summary>
    public long? ParserWork { get; init; }
    /// <summary>The producing run, attached when its stored words are selected as evidence.</summary>
    public SIL.Motif.Contract.Responses.WordMeasurementOrigin? Origin { get; init; }

    /// <summary>
    /// Whether the word gave the same result as in the run this one was stored over, so that its time in this run was
    /// not kept and <see cref="ElapsedMs"/> is null.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool TimeNotKept { get; init; }
    public SIL.Motif.Contract.Responses.WordCorrectness? Correctness { get; init; }
    public string? ProjectStanding { get; init; }
    public int? OccurrenceCount { get; init; }
    public IReadOnlyList<string>? ReadingGrades { get; init; }

    /// <summary>Every matched analysis identity and opinion captured against the measured Baseline.</summary>
    public SIL.Motif.Contract.Responses.WordAnalysisComparison? AnalysisComparison { get; init; }
    public int? MissedApprovedCount { get; init; }

    /// <summary>
    /// The approved analyses the parser did not produce, named with the forms, glosses and categories the project
    /// gave them when the word was assessed, so a later read words them as the run did. <see langword="null"/> when
    /// the run did not compare the word with its approved analyses.
    /// </summary>
    public IReadOnlyList<SIL.Motif.Contract.Responses.ParserReading>? MissedApproved { get; init; }

    public bool IsIncomplete { get; init; }

    /// <summary>The listed word whose lowercase second pass produced this row; null for a word the caller gave.</summary>
    public string? LowercaseOf { get; init; }
}

/// <summary>
/// A parsed assessment report, with the provenance a grammar coverage figure must carry.
/// </summary>
/// <param name="GrammarSourceSha256">
/// The parser's hash of the grammar source it read. This is the "grammar identity" half of
/// ADR 0019 §8's provenance requirement, and it
/// comes free — no need for Motif to hash anything itself.
/// </param>
/// <param name="DiagnosticCount">
/// How many warnings the parser raised. Non-zero is normal — one measured project produced 137 — but a grammar coverage figure
/// computed while these were ignored is not a figure about the grammar, so the count travels with the report.
/// </param>
public sealed record AssessReport(
    IReadOnlyList<AssessedWord> Words,
    string OutcomeDigest,
    string SemanticDigest,
    string GrammarSourceSha256,
    string ModelFingerprint,
    string Pipeline,
    int DiagnosticCount);
