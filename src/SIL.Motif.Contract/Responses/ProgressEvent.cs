using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// The outcomes of a <see cref="ProgressEvent"/> that are no Proposal status. An Apply or a status change records the
/// name of the status the Proposal moved to, as the Proposal lifecycle spells it.
/// </summary>
public static class ProgressOutcome
{
    /// <summary>A Draft was discarded.</summary>
    public const string Discarded = "discarded";

    /// <summary>An applied Proposal was undone from the restore point.</summary>
    public const string Reverted = "reverted";
}

/// <summary>Why a <see cref="ProgressEvent"/> field has no value; the key of <see cref="ProgressEvent.Unavailable"/>.</summary>
public static class ProgressUnavailable
{
    /// <summary>The event did not open the project, so nothing was counted.</summary>
    public const string ProjectNotOpen = "project-not-open";

    /// <summary>Counting or reading the value failed.</summary>
    public const string ReadFailed = "read-failed";

    /// <summary>The Apply was recorded later from the project's applied log, so its before and after were not seen.</summary>
    public const string Recovered = "recovered-from-applied-log";

    /// <summary>The event is not an Apply.</summary>
    public const string NotAnApply = "not-an-apply";

    /// <summary>The store holds no Trial of the Proposal; it cannot tell whether none ran or they were removed.</summary>
    public const string NoTrialHeld = "no-trial-held";

    /// <summary>The store holds no completed Trial of the revision that was applied or closed.</summary>
    public const string NoTrialOfRevision = "no-trial-of-this-revision";

    /// <summary>No Trial of the Proposal that the store holds has completed.</summary>
    public const string NoCompletedTrial = "no-completed-trial";

    /// <summary>The only completed Trials of the revision measured a chosen word list.</summary>
    public const string WordListTrialOnly = "word-list-trial-only";

    /// <summary>The Trial had no word to parse, so it has no parse time per word.</summary>
    public const string NothingToParse = "no-words-to-parse";

    /// <summary>The caller passed a number outside the range an event holds.</summary>
    public const string OutOfRange = "out-of-range";

    /// <summary>The Trial took every word from stored parses, so it has no parse time per word.</summary>
    public const string ReusedParses = "reused-parses";

    /// <summary>The project already held the change, so this Apply saw no difference of its own.</summary>
    public const string AlreadyApplied = "already-applied";

    /// <summary>No recorded Apply holds the value for this undo to take back.</summary>
    public const string NoRecordedApply = "no-recorded-apply";

    /// <summary>The Trial did not record the value.</summary>
    public const string NotInTrial = "not-recorded-by-trial";

    /// <summary>No parse of the whole corpus with the resulting grammar exists when the event is written.</summary>
    public const string NoCorpusParse = "no-corpus-parse-of-this-grammar";

    /// <summary>No existing measure gives the value.</summary>
    public const string NoMeasure = "no-measure";

    /// <summary>Measuring the value means scanning the project, which recording never does.</summary>
    public const string NeedsScan = "needs-a-project-scan";

    /// <summary>The caller passed none.</summary>
    public const string NotSupplied = "not-supplied";
}

/// <summary>Object counts of one grammar, or the change in them.</summary>
/// <param name="Entries">Lexical entries.</param>
/// <param name="PhonRules">Phonological rules.</param>
/// <param name="MorphRules">Compound rules and affix grammatical analyses (inflectional, derivational, step and unclassified).</param>
/// <param name="Allomorphs">Forms of entries: lexeme forms, alternate forms and affix processes.</param>
public sealed record ProgressGrammarCounts(int Entries, int PhonRules, int MorphRules, int Allomorphs);

/// <summary>
/// One recorded Proposal event: the effort it took and what it changed. A value Motif did not have at hand is null and
/// named under its reason in <see cref="Unavailable"/>; it is never zero in its place. The row holds no words, prompts
/// or names.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
public sealed record ProgressEvent
{
    /// <summary>The number of the Proposal in the order the store first recorded one of its events, from 1.</summary>
    public int ProposalNumber { get; init; }

    /// <summary>The Proposal.</summary>
    public string ProposalId { get; init; } = "";

    /// <summary>When the event was recorded, UTC.</summary>
    public string Ts { get; init; } = "";

    /// <summary>The status an Apply or a status change moved the Proposal to, or one of <see cref="ProgressOutcome"/>.</summary>
    public string Outcome { get; init; } = "";

    /// <summary>The Proposal this one redoes: what it superseded, or itself after an undo.</summary>
    public string? BacktrackOf { get; init; }

    /// <summary>Seconds of the Apply up to the writing of its Receipt.</summary>
    public double? ApplySeconds { get; init; }

    /// <summary>
    /// Seconds during which a completed Trial of the Proposal, of any revision, that the store still held was underway,
    /// each moment counted once. A lower bound: Trials removed by a store upgrade, a purge or an eviction are not in it.
    /// </summary>
    public double? TrialSecondsAtLeast { get; init; }

    /// <summary>
    /// <see cref="ApplySeconds"/> plus <see cref="TrialSecondsAtLeast"/>, a lower bound for the same reason; for another
    /// event, the Trial seconds.
    /// </summary>
    public double? WallSecondsAtLeast { get; init; }

    /// <summary>Trial jobs of the Proposal the store held when the event was recorded; more may have run.</summary>
    public int? TrialsAtLeast { get; init; }

    /// <summary>Operations in the Proposal.</summary>
    public int? OperationCount { get; init; }

    /// <summary>Net change in the grammar's object counts.</summary>
    public ProgressGrammarCounts? Delta { get; init; }

    /// <summary>Lexical entries in the project after the event.</summary>
    public int? LexicalEntries { get; init; }

    /// <summary>Phonological rules in the project after the event.</summary>
    public int? PhonologicalRules { get; init; }

    /// <summary>Morphological rules in the project after the event, counted as <see cref="ProgressGrammarCounts.MorphRules"/>.</summary>
    public int? MorphologicalRules { get; init; }

    /// <summary>
    /// The parse-after seconds of a Trial of this revision per word of <see cref="WordsParsed"/>, in milliseconds; none
    /// when every word was reused.
    /// </summary>
    public double? MsPerWord { get; init; }

    /// <summary>Words that Trial parsed after the change, those stopped at a limit included.</summary>
    public int? WordsParsed { get; init; }

    /// <summary>Words that Trial took from stored parses instead; they are not in <see cref="MsPerWord"/>.</summary>
    public int? WordsReused { get; init; }

    /// <summary>Parser work after over before, over the words the report of a Trial of this revision compared.</summary>
    public double? ParserWorkRatio { get; init; }

    /// <summary>Words the report of a Trial of this revision counts at the parser's work cap.</summary>
    public int? WordsAtWorkCap { get; init; }

    /// <summary>Share of corpus tokens parsed.</summary>
    public double? TokenCoverage { get; init; }

    /// <summary>Share of corpus word types parsed.</summary>
    public double? TypeCoverage { get; init; }

    /// <summary>Completeness of the grammar.</summary>
    public double? GrammarCompleteness { get; init; }

    /// <summary>Completeness of the lexicon.</summary>
    public double? LexicalCompleteness { get; init; }

    /// <summary>Stock held twice.</summary>
    public double? DoubledStock { get; init; }

    /// <summary>Structure debt.</summary>
    public double? StructureDebt { get; init; }

    /// <summary>Input tokens the caller said the work took.</summary>
    public long? InputTokens { get; init; }

    /// <summary>Output tokens the caller said the work took.</summary>
    public long? OutputTokens { get; init; }

    /// <summary>For each reason of <see cref="ProgressUnavailable"/>, the fields it left without a value.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Unavailable { get; init; }
}
