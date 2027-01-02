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

    /// <summary>Measuring the value means scanning the project, which this event did not have open.</summary>
    public const string NeedsScan = "needs-a-project-scan";

    /// <summary>The project declares no corpus and has no default Selection, so there is no word list to cover.</summary>
    public const string NoWordList = "no-word-list";

    /// <summary>The word list has no place counts, so tokens cannot be weighed.</summary>
    public const string NoWordCounts = "no-word-counts";

    /// <summary>The Trial recorded no grammar digests, or the applied grammar is not the one it measured.</summary>
    public const string GrammarNotTrialled = "grammar-differs-from-trial";

    /// <summary>No whole-list measurement of the grammar before this change is held, under this parser and these limits.</summary>
    public const string NoBase = "no-whole-list-measurement-before";

    /// <summary>A word of the list was neither parsed by the Trial nor inside the words its screen covered.</summary>
    public const string WordsUnmeasured = "words-without-a-parse";

    /// <summary>A canary word changed, or the canary could not be compared, so unaffected words cannot be carried over.</summary>
    public const string CanaryChanged = "canary-changed";

    /// <summary>A figure carried from an earlier parse would include a word that stopped at a time or memory limit.</summary>
    public const string StoppedByClock = "stopped-at-time-or-memory";

    /// <summary>No word of the list parsed, so there is no doubled share to take.</summary>
    public const string NoParsedWord = "no-parsed-word";

    /// <summary>The version of Motif that recorded the row did not count these.</summary>
    public const string NotRecorded = "not-recorded-by-that-version";

    /// <summary>The caller passed none.</summary>
    public const string NotSupplied = "not-supplied";
}

/// <summary>Object counts of one grammar, or the change in them.</summary>
/// <param name="Entries">Lexical entries.</param>
/// <param name="PhonRules">Phonological rules.</param>
/// <param name="MorphRules">Compound rules and affix grammatical analyses (inflectional, derivational, step and unclassified).</param>
/// <param name="Allomorphs">Forms of entries: lexeme forms, alternate forms and affix processes.</param>
public sealed record ProgressGrammarCounts(int Entries, int PhonRules, int MorphRules, int Allomorphs)
{
    /// <summary>
    /// Ad hoc co-prohibitions, disabled ones included, as measure 10 of <c>grammar progress</c> counts them; they are
    /// not in <see cref="MorphRules"/>. This and the counts below are null in a row recorded before Motif counted them.
    /// </summary>
    public int? AdHocRules { get; init; }

    /// <summary>Affix templates.</summary>
    public int? Templates { get; init; }

    /// <summary>Affix slots.</summary>
    public int? Slots { get; init; }

    /// <summary>Natural classes.</summary>
    public int? NaturalClasses { get; init; }

    /// <summary>Phonological environments.</summary>
    public int? Environments { get; init; }

    /// <summary>Phonemes.</summary>
    public int? Phonemes { get; init; }

    /// <summary>Inflection classes, subclasses included.</summary>
    public int? InflectionClasses { get; init; }

    /// <summary>Stem names.</summary>
    public int? StemNames { get; init; }

    /// <summary>Features of the morphosyntactic feature system.</summary>
    public int? InflectionFeatures { get; init; }

    /// <summary>Features of the phonological feature system.</summary>
    public int? PhonologicalFeatures { get; init; }
}

/// <summary>Where the coverage figures of a <see cref="ProgressEvent"/> came from.</summary>
public static class ProgressCoverageSource
{
    /// <summary>The Trial parsed every word of the list.</summary>
    public const string WholeCorpus = "whole-corpus";

    /// <summary>
    /// The Trial parsed the words the change can affect; the others are carried from a whole-list measurement of the
    /// grammar before, on the parser's guarantee that the change cannot alter their analyses.
    /// </summary>
    public const string BaselineAndAffectedTrial = "baseline+affected-trial";
}

/// <summary>The word counts behind the coverage and doubled-word figures of one Apply.</summary>
/// <param name="Basis">One of <see cref="ProgressCoverageSource"/>.</param>
/// <param name="AppliesSinceWholeList">Applies whose figures were composed since every word was last parsed; 0 for one.</param>
/// <param name="Words">Words of the list.</param>
/// <param name="Measured">Words the Trial parsed.</param>
/// <param name="Carried">Words carried from the earlier measurement.</param>
/// <param name="CountedWords">Words whose search completed, the denominator of type coverage.</param>
/// <param name="CountedTokens">Tokens of those words, the denominator of token coverage; null without counts.</param>
/// <param name="StoppedAtLimit">Words that stopped at a limit; kept in the Apply share's total when <see cref="IncludesStoppedInTotal"/> is true.</param>
/// <param name="Skipped">Words the parser skipped, in neither share.</param>
public sealed record ProgressCoverageFacts(string Basis, int AppliesSinceWholeList, int Words, int Measured, int Carried,
    int CountedWords, long? CountedTokens, int StoppedAtLimit, int Skipped)
{
    /// <summary>
    /// A digest of the word list and its counts. Figures over different digests do not compare. Null on a row recorded
    /// without it, which also lacks <see cref="Parser"/> and the limits.
    /// </summary>
    public string? ListHash { get; init; }

    /// <summary>The rule that split folder Sources into words; null when the list read no folder.</summary>
    public string? WordSplitting { get; init; }

    /// <summary>The sha256 of the parser build.</summary>
    public string? Parser { get; init; }

    /// <summary>The per-word parser work limit, null when unbounded.</summary>
    public long? WorkLimit { get; init; }

    /// <summary>The per-word time limit in milliseconds, null when it had none.</summary>
    public int? TimeLimitMs { get; init; }

    /// <summary>True when stopped words stay in the Apply share's total; null on older rows that left them out.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? IncludesStoppedInTotal { get; init; }
}

/// <summary>What a Trial measured under, so that its Apply can compose coverage without parsing.</summary>
/// <param name="GrammarBefore">The grammar digest of the Baseline the Trial started from.</param>
/// <param name="GrammarAfter">The grammar digest of the changed grammar it measured.</param>
/// <param name="Parser">The sha256 of the parser build.</param>
/// <param name="WorkLimit">The per-word parser work limit, null when unbounded.</param>
/// <param name="TimeLimitMs">The per-word time limit in milliseconds, null when it had none.</param>
public sealed record TrialCoverageIdentity(string GrammarBefore, string GrammarAfter, string Parser, long? WorkLimit,
    int? TimeLimitMs)
{
    /// <summary>The changed project's Sources, so a forecast reads the word list without opening a project; null when not read.</summary>
    public IReadOnlyList<TrialSource>? Sources { get; init; }
}

/// <summary>What choosing the word list needs of one Source.</summary>
/// <param name="Id">The Source id.</param>
/// <param name="Kind">The Source kind's name.</param>
/// <param name="Status">The Source status's name.</param>
/// <param name="Error">Why the Source cannot be used, or null.</param>
/// <param name="Path">The path it keeps, empty when it has none.</param>
public sealed record TrialSource(string Id, string Kind, string Status, string? Error, string Path);

/// <summary>Structure debt of one grammar, as measure 10 of <c>grammar progress</c> counts it.</summary>
public sealed record StructureDebt(int AdhocProhibitions, int DisabledAdhocProhibitions, int Lexemes, int DuplicateMsas,
    int EntriesWithDuplicateMsas, int ListedAlternates, int LexemesWithAlternates, int MaxAlternatesPerLexeme,
    double MeanAlternatesPerLexeme, int ClasslessEntries);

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

    /// <summary>Every object count of the project after the event.</summary>
    public ProgressGrammarCounts? Inventory { get; init; }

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

    /// <summary>
    /// Word types that went from unparsed before to parsed after in the report of a Trial of this revision
    /// (<c>summary.gains.attestedGained + summary.gains.generatedGained</c>).
    /// </summary>
    public int? WordsGained { get; init; }

    /// <summary>
    /// Word types that went from parsed before to no parse after in the report of a Trial of this revision
    /// (<c>summary.wordforms.newNoParseWords</c>).
    /// </summary>
    public int? WordsLost { get; init; }

    /// <summary>Share of corpus tokens parsed.</summary>
    public double? TokenCoverage { get; init; }

    /// <summary>Share of corpus word types parsed.</summary>
    public double? TypeCoverage { get; init; }

    /// <summary>Completeness of the grammar.</summary>
    public double? GrammarCompleteness { get; init; }

    /// <summary>Completeness of the lexicon.</summary>
    public double? LexicalCompleteness { get; init; }

    /// <summary>Share of parsed word types with two or more readings.</summary>
    public double? DoubledStock { get; init; }

    /// <summary>The word counts and basis of the coverage and doubled-word figures; null when none was recorded.</summary>
    public ProgressCoverageFacts? Coverage { get; init; }

    /// <summary>The key of the per-word state a later Apply composes on; null when none was recorded.</summary>
    public string? CoverageState { get; init; }

    /// <summary>The state behind <see cref="CoverageState"/>, stored with the event and never serialized.</summary>
    [JsonIgnore]
    public byte[]? CoverageStatePayload { get; init; }

    /// <summary>What the Apply's answer says when it recorded no coverage; not part of the row.</summary>
    [JsonIgnore]
    public string? CoverageNotice { get; init; }

    /// <summary>Structure debt of the project after the Apply.</summary>
    public StructureDebt? StructureDebt { get; init; }

    /// <summary>Input tokens the caller said the work took.</summary>
    public long? InputTokens { get; init; }

    /// <summary>Output tokens the caller said the work took.</summary>
    public long? OutputTokens { get; init; }

    /// <summary>For each reason of <see cref="ProgressUnavailable"/>, the fields it left without a value.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Unavailable { get; init; }
}
