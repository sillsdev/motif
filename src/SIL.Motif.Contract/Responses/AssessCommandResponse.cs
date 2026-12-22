using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// What a synchronous <c>assess</c> run produced (design decision 4): the Baseline it measured, the
/// Selection it composed, every Assessment id it recorded, and a summary of the batch statistics.
/// </summary>
public sealed record AssessCommandResponse(
    BaselineCaptureResponse Baseline,
    SelectionProjection Selection,
    IReadOnlyList<string> AssessmentIds,
    string SummaryMarkdown)
{
    /// <summary>The immutable retained result identity for this successful Assessment.</summary>
    public string InvocationId { get; init; } = string.Empty;
    /// <summary>The complete caller request and resolved Selection provenance for this result.</summary>
    public SelectionDescriptor? SelectionDescriptor { get; init; }
    /// <summary>The population this run measured: its name, word count and source, as a Trial reports its own.</summary>
    public WordPopulation? Population { get; init; }
    /// <summary>The per-word time safety net, in milliseconds, this run measured under; null when it had none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? PerWordTimeLimitMs { get; init; }
    /// <summary>The per-word parser work limit this run measured under, as <c>TrialRecord.Limits</c> reports it for a Trial.</summary>
    public Assess.ParserWorkLimit PerWordParserWorkLimit { get; init; } = Assess.ParserWorkLimit.Default;
    public IReadOnlyList<AssessmentWordResult> Words { get; init; } = new AssessmentWordResult[0];
    /// <summary>The words the caller gave: every row except the lowercase forms the second pass added.</summary>
    public int InputWords => Words.Count(word => word.LowercaseOf is null);
    /// <summary>The rows the lowercase second pass added; <see cref="Words"/> counts them as well.</summary>
    public int LowercaseWords => Words.Count(word => word.LowercaseOf is not null);
    /// <summary>Words per outcome, and among analysed words how many are accepted or guess-only.</summary>
    public AssessmentCounts Counts => AssessmentCounts.Of(Words);
    public IReadOnlyList<ProducedAssessmentReference> Measurements { get; init; } = new ProducedAssessmentReference[0];
    /// <summary>Stored Coverage re-runs to apply, in order, over this result's original word timings.</summary>
    public IReadOnlyList<string> TimingOverrideAssessmentIds { get; init; } = Array.Empty<string>();
    public string CompletionSummary { get; init; } = string.Empty;
    public string CorrectnessStatus { get; init; } = "Correctness unavailable: authoritative analysis identities are not supplied.";
    public IReadOnlyList<string>? GrammarWarnings { get; init; }
    /// <summary>
    /// Set when Text words have no spelling in the default vernacular writing system, so they are left out of the
    /// parse until forms transduce fills it. Null when every Text word has one.
    /// </summary>
    public string? CorpusWritingSystemWarning { get; init; }
    /// <summary>The ids in <see cref="AssessmentIds"/> that an earlier run measured; the rest were measured by this run.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public IReadOnlyList<string> ServedAssessmentIds { get; init; } = [];
    /// <summary>True when an earlier run's stored measurement served this result, so nothing was parsed again.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReusedEvidence { get; init; }
    /// <summary>How many words an earlier measurement served and how many were parsed, and why earlier evidence was refused.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ParseReuseReport? ParseReuse { get; init; }
    /// <summary>Milliseconds this run queued behind another parse of the project before it started; null when it did not wait.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? WaitedMs { get; init; }
}

/// <summary>What an earlier measurement saved one Assess run.</summary>
/// <param name="ReusedWords">The words served from stored evidence.</param>
/// <param name="ParsedWords">The words parsed afresh.</param>
/// <param name="Refusal">Why the closest earlier evidence was not used; null when it was used.</param>
public sealed record ParseReuseReport(int ReusedWords, int ParsedWords, string? Refusal)
{
    /// <summary>The sentence a job detail shows.</summary>
    public string Describe() => $"{ReusedWords} words reused, {ParsedWords} parsed" +
        (Refusal is null ? string.Empty : $"; reuse refused: {Refusal}");
}

/// <summary>One word's completion is independent of whatever findings the parser returned.</summary>
public sealed record AssessmentWordResult(
    string Word, string Outcome, bool IsIncomplete, string CompletionStatus, int? ElapsedMs, string? RawSignature)
{
    /// <summary>The listed word whose lowercase form this row is; null for a word the caller gave.</summary>
    public string? LowercaseOf { get; init; }

    /// <summary>The actual writing-system tag; null for composed, non-language or unresolved text.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public string? WordWritingSystem { get; init; }

    /// <summary>The word's spelling in the project's other vernacular writing system, read from the same wordform; null when it has none.</summary>
    public string? ScriptSpelling { get; init; }

    /// <summary>The shared comparison supplied by the command, including analysis matches and meaning identity.</summary>
    public WordComparison? Comparison { get; init; }

    /// <summary>Analysis identities and opinions captured against the measured Baseline.</summary>
    public WordAnalysisComparison? AnalysisComparison { get; init; }

    /// <summary>Whether Baseline analyses were read, including a word with no stored analyses.</summary>
    public bool StoredAnalysesAvailable { get; init; }

    public ParseWordEvidence? Morphology { get; init; }
    /// <summary><see cref="ParseWordEvidence.Analyses"/>, reading for reading, as forms, glosses and categories.</summary>
    public IReadOnlyList<ParserReading>? Readings { get; init; }
    /// <summary>Every analysis the project held when this Assessment ran, with its morphology and opinion.</summary>
    public IReadOnlyList<ParserReading> StoredAnalyses { get; init; } = [];
    /// <summary>
    /// A <c>silfw:</c> link selecting this word in FieldWorks' Word Analyses, where Parser ▸ Try a Word opens
    /// with it entered; <see langword="null"/> when the project has no wordform spelled this way.
    /// </summary>
    public string? TryWordLink { get; init; }
    /// <summary>
    /// <see langword="true"/> only when the project's wordforms were read and none is spelled this way; it stays
    /// <see langword="false"/> when a wordform exists without a link (several share the spelling, or the saved
    /// project no longer matches) and when the wordforms were not read.
    /// </summary>
    public bool HasNoWordform { get; init; }
    public WordCorrectness? Correctness { get; init; }
    /// <summary>
    /// One grade per entry of <see cref="Readings"/>, in the same order: <c>approved</c> when the reading is an
    /// analysis the project approves, <c>disapproved</c> when it is one the project rejected, <c>candidate</c> when
    /// it is one the project holds without a human verdict, and <c>no-opinion</c> when the project holds nothing
    /// like it. <see langword="null"/> when the project's analyses were not read.
    /// </summary>
    public IReadOnlyList<string>? ReadingGrades { get; init; }
    /// <summary>
    /// What the project held for this word when it was assessed, as one of the <see cref="Responses.ProjectStanding"/>
    /// values; <see langword="null"/> when the project's analyses were not read.
    /// </summary>
    public string? ProjectStanding { get; init; }
    /// <summary>Approved analyses of this word the parser did not produce, as morphs a person reads.</summary>
    public IReadOnlyList<ParserReading>? MissedApproved { get; init; }
    /// <summary>The one stored project analysis selected as this word's expected analysis.</summary>
    public ParserReading? ExpectedAnalysis { get; init; }
    /// <summary>How many rule applications and lexical lookups the parser attempted for this word, when measured.</summary>
    public int? Attempts { get; init; }
    /// <summary>
    /// The total parser work reserved for this word across all phases, when PanGloss reported it; deterministic
    /// for a grammar, word and PanGloss version, unlike elapsed time.
    /// </summary>
    public long? ParserWork { get; init; }
    /// <summary>
    /// In a Trial, the same word's parser work on the Baseline side, set only when the Baseline and Trial Assessments
    /// are comparable. Never published: the projection turns it into a share of the Baseline's total work.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long? BaselineWorkUnits { get; init; }
    /// <summary>
    /// Which limit ended a stopped word's search, from its outcome and the parser's evidence together:
    /// <see cref="ParseEnding.Work"/> for the deterministic step or work cap, <see cref="ParseEnding.Time"/> for the
    /// wall-clock safety net, <see cref="ParseEnding.Both"/> when both fired, or <see langword="null"/> for a word
    /// that was not stopped.
    /// </summary>
    public string? StoppedBy => ParseEnding.Of(Outcome, Morphology).StoppedBy;
    /// <summary>The run that measured this word; a composite result can have a different origin per word.</summary>
    public WordMeasurementOrigin? Origin { get; init; }
    /// <summary>How many chosen Text occurrences this word represents in the run's resolved Selection.</summary>
    public int? OccurrenceCount { get; init; }
    /// <summary>The command's Fix these first priority, or <see langword="null"/> outside that panel.</summary>
    public FixFirstPriority? FixFirst { get; init; }
    public bool HasUnavailableEvidence => Morphology?.Unavailable is { Count: > 0 };
    public string EvidenceStatus => Morphology switch
    {
        null => "Morphology evidence unavailable.",
        { InvalidShape: true } => "Morphology evidence unavailable: invalid shape.",
        { Capped: true } or { TimedOut: true } => "Partial morphology evidence; search incomplete.",
        { Unavailable.Count: > 0 } => "Some morphology evidence is unavailable.",
        { Analyses.Count: 0 } => "No parser readings were returned.",
        { Analyses.Count: 1 } => "1 parser reading.",
        { Analyses.Count: var count } => $"{count} parser readings.",
    };
    public string CorrectnessStatus => Correctness == null ? "Correctness unavailable"
        : Correctness.Matched + "/" + Correctness.Expected + " approved readings matched; " + Correctness.Status +
          (Correctness.Unavailable.Count == 0 ? string.Empty : "; comparison unavailable: " + string.Join("; ", Correctness.Unavailable));
}

/// <summary>The exact measurement recorded by this call, with its kind and shared invocation identity.</summary>
public sealed record ProducedAssessmentReference(string AssessmentId, string Kind, string InvocationId);

/// <summary>The one class of word a person should inspect first in the Matrix.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FixFirstCategory>))]
public enum FixFirstCategory
{
    /// <summary>An approved analysis was not produced.</summary>
    ApprovedNoParse,
    /// <summary>A different reading was produced while an approved analysis was missed.</summary>
    ApprovedNoMatch,
    /// <summary>The parser produced an analysis the project rejected.</summary>
    RejectedRebuilt,
    /// <summary>The parser produced no reading for a candidate.</summary>
    CandidateNoParse,
}

/// <summary>The command's rank and short explanation for one Fix these first row.</summary>
/// <param name="Category">The cell condition this row represents.</param>
/// <param name="Rank">Its position among the four ordered conditions.</param>
/// <param name="Label">The short cell name shown with the word.</param>
/// <param name="Explanation">A single sentence explaining why the word is listed.</param>
public sealed record FixFirstPriority(FixFirstCategory Category, int Rank, string Label, string Explanation);

/// <summary>
/// How one word's parse ended, read once from its stored outcome and the parser's evidence: finished, stopped at the
/// work, time or memory limit, or left without evidence to rely on. A word that returned readings before a limit
/// fired still counts as stopped.
/// </summary>
public readonly record struct ParseEnding
{
    /// <summary>The <see cref="StoppedBy"/> name of the deterministic analysis-attempt or search-work cap.</summary>
    public const string Work = "work-limit";

    /// <summary>The <see cref="StoppedBy"/> name of the parser's memory limit for the word.</summary>
    public const string Memory = "memory-limit";

    /// <summary>The <see cref="StoppedBy"/> name of the per-word wall-clock safety net; it depends on this computer's speed.</summary>
    public const string Time = "time-safety-net";

    /// <summary>The <see cref="StoppedBy"/> name for the work limit and the time safety net both firing inside one search.</summary>
    public const string Both = "both";

    private ParseEnding(bool hitMemory, bool hitWork, bool hitTime, bool hasCompleteEvidence)
    {
        HitMemoryLimit = hitMemory;
        HitWorkLimit = hitWork;
        HitTimeLimit = hitTime;
        HasCompleteEvidence = hasCompleteEvidence;
    }

    /// <summary>Whether the parser reached its memory limit for the word.</summary>
    public bool HitMemoryLimit { get; }

    /// <summary>Whether the work limit stopped the search; false for a memory stop, which the parser also reports as capped.</summary>
    public bool HitWorkLimit { get; }

    /// <summary>Whether the time safety net stopped the search.</summary>
    public bool HitTimeLimit { get; }

    /// <summary>
    /// Whether the search finished and left evidence to rely on: analysed or not, with a readable shape and nothing
    /// the parser reported unavailable. A refused, invalid or unevidenced word is not.
    /// </summary>
    public bool HasCompleteEvidence { get; }

    /// <summary>Whether any limit stopped the search.</summary>
    public bool Stopped => HitMemoryLimit || HitWorkLimit || HitTimeLimit;

    /// <summary>The limit that stopped the search, as written into Assess and Trial JSON, or null when none did.</summary>
    public string? StoppedBy => HitMemoryLimit ? Memory
        : HitWorkLimit && HitTimeLimit ? Both : HitWorkLimit ? Work : HitTimeLimit ? Time : null;

    /// <summary>Reads how a word's parse ended.</summary>
    /// <param name="outcome">The word's stored outcome, such as <c>capped</c> or <c>analysed</c>.</param>
    /// <param name="evidence">The parser's evidence for the word, when it returned any.</param>
    public static ParseEnding Of(string outcome, ParseWordEvidence? evidence)
    {
        var limits = Of(outcome, evidence?.Capped == true, evidence?.TimedOut == true);
        var complete = !limits.Stopped && outcome is "analysed" or "no-analysis" &&
            evidence is { InvalidShape: false, Unavailable.Count: 0 };
        return new(limits.HitMemoryLimit, limits.HitWorkLimit, limits.HitTimeLimit, complete);
    }

    /// <summary>
    /// Reads the limits from a stored outcome and the two evidence flags alone, for a row read without its evidence;
    /// <see cref="HasCompleteEvidence"/> is false.
    /// </summary>
    public static ParseEnding Of(string outcome, bool capped, bool timedOut)
    {
        var memory = outcome == "memory-capped";
        return new(memory, !memory && (capped || outcome == "capped"), timedOut || outcome == "timed-out", false);
    }
}
