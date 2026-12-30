using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>What happened to a Proposal in a <see cref="ProgressEvent"/>.</summary>
public static class ProgressOutcome
{
    /// <summary>The Proposal was applied to the project.</summary>
    public const string Applied = "applied";

    /// <summary>A Draft was discarded.</summary>
    public const string Discarded = "discarded";

    /// <summary>Its author took an open Proposal back.</summary>
    public const string Withdrawn = "withdrawn";

    /// <summary>A Proposal was declined.</summary>
    public const string Rejected = "rejected";

    /// <summary>A Proposal was replaced by another.</summary>
    public const string Superseded = "superseded";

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

    /// <summary>The Proposal had no Trial.</summary>
    public const string NoTrial = "no-trial";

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

    /// <summary>One of <see cref="ProgressOutcome"/>.</summary>
    public string Outcome { get; init; } = "";

    /// <summary>The Proposal this one redoes: what it superseded, or itself after an undo.</summary>
    public string? BacktrackOf { get; init; }

    /// <summary>Seconds of the Apply up to the writing of its Receipt.</summary>
    public double? ApplySeconds { get; init; }

    /// <summary>Seconds of the Proposal's completed Trials that the store still held.</summary>
    public double? TrialSeconds { get; init; }

    /// <summary><see cref="ApplySeconds"/> plus <see cref="TrialSeconds"/>; for another event, the Trial seconds.</summary>
    public double? WallSeconds { get; init; }

    /// <summary>Trial jobs of the Proposal the store held when the event was recorded.</summary>
    public int? TrialsBeforeApply { get; init; }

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

    /// <summary>The Trial's parse-after seconds per word parsed, in milliseconds.</summary>
    public double? MsPerWord { get; init; }

    /// <summary>The Trial report's parser work after over before.</summary>
    public double? ParserWorkRatio { get; init; }

    /// <summary>Words the Trial report counts at the parser's work cap.</summary>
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
