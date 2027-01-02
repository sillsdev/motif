using System.Collections.Generic;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Diagnostics;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Contract.Responses;

/// <summary>One suggested action on a short <c>check</c> summary page.</summary>
public sealed record CheckPageAnswer(string Say, string Command);

/// <summary>One decision item shown at the top of a short <c>check</c> summary page.</summary>
public sealed record CheckPageDecision(string Ask, IReadOnlyList<CheckPageAnswer> Answers);

/// <summary>One-screen plain-words summary of a <c>check</c> result.</summary>
public sealed record CheckPageSummary(
    string Heading,
    IReadOnlyList<CheckPageDecision> Decisions,
    IReadOnlyList<string> Changes,
    IReadOnlyList<string> Notes,
    string FullReport)
{
    /// <summary>Renders this summary page as lines capped to one screen.</summary>
    public IReadOnlyList<string> ToLines()
    {
        var lines = new List<string> { Heading };
        var number = 0;
        foreach (var decision in Decisions)
        {
            lines.Add($"{ShortPageLines.Number(++number)}. {decision.Ask}");
            foreach (var answer in decision.Answers)
                lines.Add($"   {answer.Say}: {answer.Command}");
        }
        if (Changes.Count > 0)
        {
            lines.Add("What this Draft does:");
            foreach (var change in Changes)
                lines.Add("- " + change);
        }
        foreach (var note in Notes)
            lines.Add(note);
        lines.Add(FullReport);
        return lines;
    }
}

/// <summary>What one word's readings did; each reading is written as <c>form:gloss + form:gloss</c>.</summary>
public sealed record CheckReadings(string Word, IReadOnlyList<string> Readings);

/// <summary>A reading that gave way to another of the same entries, senses and categories.</summary>
public sealed record CheckReplaced(string Word, string Before, string After);

/// <summary>The readings a word gained, with how many it had before and has with the Draft.</summary>
public sealed record CheckGained(string Word, IReadOnlyList<string> Readings, int Before, int After)
{
    /// <summary>Why the before side had no reading to compare, or null when it was read normally.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; init; }
}

/// <summary>A gained word that belongs to one or more declared negative review word sets.</summary>
/// <param name="Word">The word that gained readings.</param>
/// <param name="SetIds">The declared negative review word set id(s) containing the word, sorted ordinally.</param>
/// <param name="Readings">The readings the word gained.</param>
public sealed record CheckNegativeConflict(string Word, IReadOnlyList<string> SetIds, IReadOnlyList<string> Readings);

/// <summary>A word a Trial would hold for <c>--expect-gold-doubled</c>, with its reading counts.</summary>
public sealed record CheckDoubled(string Word, int Before, int After);

/// <summary>An inflection class, feature or slot dropped when a Draft changed an analysis's part of speech.</summary>
/// <param name="AnalysisId">The canonical id of the analysis whose category changed.</param>
/// <param name="Stem">The stem headword (or analysis id when unnamed).</param>
/// <param name="ItemKind">The kind of dropped item (<c>inflection class</c>, <c>feature</c>, or <c>slot</c>).</param>
/// <param name="Name">The dropped item's name.</param>
/// <param name="Value">The dropped feature's value name when known; null otherwise.</param>
public sealed record CheckCategoryMoveDrop(
    string AnalysisId,
    string Stem,
    string ItemKind,
    string Name,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Value = null);

/// <summary>A word where a guessed root was refused because it matched a listed stem.</summary>
/// <param name="Word">The word.</param>
/// <param name="Stems">The distinct refused guessed stem surface form(s), in order.</param>
public sealed record CheckRefusedGuess(string Word, IReadOnlyList<string> Stems)
{
    /// <summary>Whether the word had no reading after the guess was refused.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool NoReading { get; init; }
}

/// <summary>A word whose answer is not known on one side.</summary>
/// <param name="Word">The word.</param>
/// <param name="Side"><c>before</c>, <c>after</c> or <c>both</c>.</param>
/// <param name="Why">
/// <c>capped</c>, <c>timed-out</c>, <c>not-segmentable</c>, <c>rule-not-loaded</c> (the parser skipped a rule, named in
/// <see cref="CheckResponse.ParserWarnings"/>) or <c>no-answer</c>. In
/// <see cref="CheckResponse.AlreadyBuiltNotTold"/> also <c>phrase</c>, <c>no-default-vernacular-form</c>,
/// <c>abstract-component</c>, <c>category-unknown</c>, <c>related-category</c> or <c>over-limit</c>.
/// </param>
public sealed record CheckUnknown(string Word, string Side, string Why);

/// <summary>Never-forms tested in this check that are not in any active negative review word set.</summary>
/// <param name="Count">How many tested never-forms are not in any active negative set.</param>
/// <param name="Words">The unkept never-forms, sorted ordinally.</param>
/// <param name="KeepCommand">The command that registers and activates a negative review word set for them.</param>
public sealed record CheckUnkeptNeverForms(int Count, IReadOnlyList<string> Words, string KeepCommand);

/// <summary>The forms that must not parse.</summary>
/// <param name="Named">How many were named.</param>
/// <param name="Judged">How many the parser finished, so their answer is known.</param>
/// <param name="Parsing">Those that parse with the Draft in.</param>
/// <param name="Unknown">Those whose answer is not known; none of them counts as rejected.</param>
public sealed record CheckNever(int Named, int Judged, IReadOnlyList<CheckReadings> Parsing,
    IReadOnlyList<CheckUnknown> Unknown)
{
    /// <summary>Tested never-forms not in any active negative review word set; omitted when none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CheckUnkeptNeverForms? Unkept { get; init; }
}

/// <summary>Parser work over the words whose search finished both before and after, summed as a Trial sums it.</summary>
public sealed record CheckParserWork(long Before, long After, int Words, ParserWorkLeftOut LeftOut, bool GrammarLoadedInPart);

/// <summary>A complex form the Draft adds without <c>abstract</c> that the grammar already builds.</summary>
/// <param name="Word">The new entry's lexeme form.</param>
/// <param name="Components">The headword of each component.</param>
/// <param name="Reading">A reading of the word, with the Draft in, made of the components and inflectional affixes, in its category.</param>
public sealed record CheckAlreadyBuilt(string Word, IReadOnlyList<string> Components, string Reading);

/// <summary>Stems the Draft adds with no value for a feature that nearly every like stem of the grammar has one for.</summary>
/// <param name="PartOfSpeech">The part of speech of the stems.</param>
/// <param name="InflectionClass">
/// Their inflection class, the part of speech's default where a stem names none; null when neither names one.
/// </param>
/// <param name="Feature">The feature, a nested one as <c>outer.inner</c>.</param>
/// <param name="Stems">How many other live stems of that part of speech and class there are.</param>
/// <param name="WithValue">How many of those have a value for the feature.</param>
/// <param name="Added">How many added entries have none.</param>
/// <param name="Entries">Their headwords, at most <see cref="NamesShown"/>.</param>
public sealed record CheckMissingValue(string PartOfSpeech, string? InflectionClass, string Feature, int Stems,
    int WithValue, int Added, IReadOnlyList<string> Entries)
{
    /// <summary>The most headwords one row names.</summary>
    public const int NamesShown = 10;
}

/// <summary>
/// A listed form or variant entry added by the Draft whose bare form gets multiple readings differing only in
/// values of one inflection feature because the entry names no value for that feature.
/// </summary>
/// <param name="Word">The word (surface form).</param>
/// <param name="Feature">The inflection feature name (nested features joined with <c>.</c>).</param>
/// <param name="Values">The distinct feature values seen across those bare-form readings, sorted ordinally.</param>
/// <param name="ReadingCount">How many bare-form readings differed only in that feature.</param>
/// <param name="EntryId">The canonical id of the added or linked entry.</param>
public sealed record CheckUnmarkedVariant(
    string Word,
    string Feature,
    IReadOnlyList<string> Values,
    int ReadingCount,
    string EntryId);

/// <summary>One unlisted gold or approved word that lost a reading or stopped parsing under the Draft.</summary>
/// <param name="Word">The word.</param>
/// <param name="Kind"><c>stopped-parsing</c>, <c>lost-approved</c>, or <c>lost-reading</c>.</param>
/// <param name="LostReadings">The readings that were lost (or the before readings when it stopped parsing).</param>
/// <param name="RemainingReadings">The readings that remain with the Draft in; empty when it stopped parsing.</param>
public sealed record CheckUnlistedGoldLoss(
    string Word,
    string Kind,
    IReadOnlyList<string> LostReadings,
    IReadOnlyList<string> RemainingReadings);

/// <summary>
/// Early warning for gold and approved words not listed in <c>--words</c> that the Draft can touch.
/// Advisory: changes neither <see cref="CheckResponse.Verdict"/> nor the exit code.
/// </summary>
/// <param name="TotalUnlisted">How many unlisted gold or approved words exist in the project.</param>
/// <param name="Checked">How many of them were parsed and compared.</param>
/// <param name="Skipped">How many were not parsed due to an unbounded Affected Set or the check word limit.</param>
/// <param name="Selection">How the checked subset was chosen: <c>affected-set</c>, <c>direct-words</c>, <c>all-bounded</c>, <c>skipped-unbounded</c>, or <c>skipped-limit</c>.</param>
/// <param name="Losses">Unlisted gold or approved words that stopped parsing, lost an approved reading, or lost a reading.</param>
/// <param name="Causes">The Trial gate's lost-reading cause lines (same format as <c>--expect-lost-reading</c>), ordered by approval and word count.</param>
public sealed record CheckUnlistedGold(
    int TotalUnlisted,
    int Checked,
    int Skipped,
    string Selection,
    IReadOnlyList<CheckUnlistedGoldLoss> Losses,
    IReadOnlyList<TrialLostCause> Causes)
{
    /// <summary>Why narrowing by the Affected Set fell back or skipped words; null when the Affected Set bounded them cleanly.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; init; }
}

/// <summary>One list of a check: every row, with its count.</summary>
public sealed record CheckRows<T>(int Total, IReadOnlyList<T> Rows);

/// <summary>The result of <c>check</c>. It is not evidence: nothing is stored and nothing may be applied from it.</summary>
/// <param name="Draft">The Draft name or Proposal id checked.</param>
/// <param name="Revision">The digest of the Draft's content as checked.</param>
/// <param name="ComparedWith"><c>baseline</c>, or <c>saved-project</c> when the project has no Baseline.</param>
/// <param name="Words">How many distinct words were named.</param>
/// <param name="BeforeFromStore">How many words took their before readings from stored evidence.</param>
/// <param name="Gained">Readings a word has with the Draft and had not before, outside <see cref="SameReading"/>.</param>
/// <param name="Lost">
/// Other readings a word had before and has not with the Draft: not in <see cref="SameReading"/>, not approved, and on
/// a word that still parses. Reported only.
/// </param>
/// <param name="SameTextOtherObjects">Words whose readings read the same but now name other project objects, as after a merge.</param>
/// <param name="Doubled">Words a Trial would hold for an undeclared further reading, by the Trial's own rule.</param>
/// <param name="Never">The forms that must not parse.</param>
/// <param name="Unknown">Named words with no complete answer on some side; they are in neither Gained nor Lost.</param>
/// <param name="ParserWork">Parser work before and after.</param>
/// <param name="NoReading">Named words the parser finished with no reading after, and no reading or not segmentable before.</param>
/// <param name="ParserWarnings">
/// The warnings that leave words unknown because the parser skipped a rule, after one line when the project's active
/// parser is not HC, and one for each affix template the Draft adds without a slot.
/// </param>
/// <param name="Seconds">How long the check took.</param>
/// <param name="MegabytesWritten">What this process and the parsers it ran wrote to disk; null where the system does not say.</param>
public sealed record CheckResponse(string Draft, string Revision, string ComparedWith, int Words, int BeforeFromStore,
    CheckRows<CheckGained> Gained, CheckRows<CheckReadings> Lost, int SameTextOtherObjects,
    CheckRows<CheckDoubled> Doubled, CheckNever Never, CheckRows<CheckUnknown> Unknown,
    CheckRows<string> NoReading, IReadOnlyList<string> ParserWarnings, CheckParserWork ParserWork, double Seconds, double? MegabytesWritten)
{
    /// <summary>The most rows any list shows in the text answer; the JSON answer carries every row.</summary>
    public const int RowsShown = 100;

    /// <summary>Words that had a reading before and have none with the Draft; a Trial of it would be a loss.</summary>
    public CheckRows<CheckReadings> StoppedParsing { get; init; } = new(0, []);

    /// <summary>Words that lost an approved or reference reading, as a Trial's gate judges it, with those readings.</summary>
    public CheckRows<CheckReadings> LostApproved { get; init; } = new(0, []);

    /// <summary>Readings replaced one for one by a reading of the same entries, senses and categories.</summary>
    public CheckRows<CheckReplaced> SameReading { get; init; } = new(0, []);

    /// <summary>Words whose readings swapped only an affix allomorph (not a lost reading); omitted when none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CheckRows<AllomorphChangeGroup>? AllomorphChanges { get; init; }

    /// <summary>Words whose readings narrowed unresolved stem senses (not a lost reading); omitted when none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CheckRows<SenseReducedGroup>? SenseReduced { get; init; }

    /// <summary>
    /// Gold or approved words with no reading before or after. A Trial holds on them unless <c>--expect-open</c>
    /// declares them; <c>check</c> only lists them, because the Draft did not cause it.
    /// </summary>
    public CheckRows<string> OpenWords { get; init; } = new(0, []);

    /// <summary>
    /// Gate sets named by a Selection that were not read, because the project has no Baseline: their words are judged
    /// only by their approvals.
    /// </summary>
    public IReadOnlyList<string> GateSetsNotRead { get; init; } = [];

    /// <summary>
    /// Advice: complex forms the Draft adds without <c>abstract</c> that the grammar already builds from their
    /// components, so the parser reads each twice. Changes neither <see cref="Verdict"/> nor the exit code.
    /// </summary>
    public CheckRows<CheckAlreadyBuilt> AlreadyBuilt { get; init; } = new(0, []);

    /// <summary>Such complex forms that could not be judged, each with why.</summary>
    public CheckRows<CheckUnknown> AlreadyBuiltNotTold { get; init; } = new(0, []);

    /// <summary>
    /// Advice: features the Draft's new stems leave without a value although the stems like them have one; null when there
    /// is none. Changes neither <see cref="Verdict"/> nor the exit code.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CheckRows<CheckMissingValue>? MissingValues { get; init; }

    /// <summary>
    /// Advice: inflection classes, features or slots dropped when the Draft changed an analysis's part of speech; null
    /// when nothing was dropped. Changes neither <see cref="Verdict"/> nor the exit code.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CheckRows<CheckCategoryMoveDrop>? CategoryMoveDrops { get; init; }

    /// <summary>
    /// Advice: listed forms or variant entries the Draft adds whose bare form reads as multiple values of one inflection
    /// feature because the entry names no value for that feature; null when none. Changes neither <see cref="Verdict"/>
    /// nor the exit code.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CheckRows<CheckUnmarkedVariant>? UnmarkedVariants { get; init; }

    /// <summary>
    /// Words where a guessed root was refused because it matched a listed stem; omitted when none.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CheckRows<CheckRefusedGuess>? RefusedListedStemGuesses { get; init; }

    /// <summary>
    /// Gained words that belong to a declared negative review word set in <c>.motif.toml</c>, each naming its set id(s).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CheckRows<CheckNegativeConflict>? NegativeSetConflicts { get; init; }

    /// <summary>Says that ambiguity patterns could not be read, so a double one covers is listed; null when nothing was missed.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PatternsNotRead { get; init; }

    /// <summary>
    /// The grammar the parser drops because of the Draft, judged as a Trial judges it, or why that could not be told;
    /// <see cref="Responses.DroppedGrammar.PreExisting"/> only counts what the Baseline already dropped.
    /// </summary>
    public DroppedGrammar? DroppedGrammar { get; init; }

    /// <summary>The forms the Draft puts out of HermitCrab's reach; advice that changes no verdict, null when none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HermitCrabDrops? HermitCrabDrops { get; init; }

    /// <summary>
    /// Informational summary of project words reading through senses or entries removed or gloss-shortened by the Draft;
    /// omitted when none. Changes neither <see cref="Verdict"/> nor the exit code.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public MeaningLossSummary? MeaningLosses { get; init; }

    /// <summary>
    /// Early warning: gold or approved words not listed in <c>--words</c> that the Draft can touch and any readings they
    /// lost. Omitted when the project has no unlisted gold or approved words, or when the Draft changes nothing the
    /// parser reads. Changes neither <see cref="Verdict"/> nor the exit code.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CheckUnlistedGold? UnlistedGold { get; init; }

    /// <summary>Why a Trial of the Draft on these words would not be green although nothing is lost, or null.</summary>
    public string? Hold { get; init; }

    /// <summary>
    /// The verdict a Trial's gate would reach on what the Draft changes: a loss, dropped grammar, unmeasured when a
    /// word holds or something was not measured, else green. A never-form that parses counts as a loss. Unlike the
    /// gate, <see cref="OpenWords"/> do not count, and without a Baseline dropped grammar that could not be told does
    /// not either.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public TrialGateState Verdict =>
        StoppedParsing.Total > 0 || LostApproved.Total > 0 || Never.Parsing.Count > 0 || NegativeSetConflicts is { Total: > 0 }
            ? TrialGateState.Loss
        : DroppedGrammar is { Introduced.Count: > 0 } ? TrialGateState.DroppedGrammar
        : Hold is not null || Unknown.Total > 0 || Never.Judged < Never.Named || DroppedGrammarUnchecked
            ? TrialGateState.Unmeasured
        : TrialGateState.Green;

    private bool DroppedGrammarUnchecked => ComparedWith == "baseline" && DroppedGrammar is { Checked: false, CheckNotNeeded: false };

    /// <summary>Concise one-line closing summary naming every concerning count above zero, or confirming all words read cleanly.</summary>
    public string Summary
    {
        get
        {
            var issues = new List<string>();
            if (StoppedParsing.Total > 0) issues.Add($"{StoppedParsing.Total} stopped parsing");
            if (LostApproved.Total > 0) issues.Add($"{LostApproved.Total} lost an approved reading");
            if (UnlistedGold is { Losses.Count: > 0 } unlistedGold)
                issues.Add($"{unlistedGold.Losses.Count} unlisted gold/approved {(unlistedGold.Losses.Count == 1 ? "word" : "words")} lost a reading");
            if (Lost.Total > 0) issues.Add($"{Lost.Total} lost other {(Lost.Total == 1 ? "reading" : "readings")}");
            if (Never.Parsing.Count > 0)
                issues.Add($"{Never.Parsing.Count} {(Never.Parsing.Count == 1 ? "never-form" : "never-forms")} parsed");
            if (Never.Judged < Never.Named)
            {
                var unjudged = Never.Named - Never.Judged;
                issues.Add($"{unjudged} {(unjudged == 1 ? "never-form" : "never-forms")} not judged");
            }
            if (DroppedGrammar is { Introduced.Count: > 0 } dropped)
            {
                var count = dropped.Introduced.Count + dropped.OmittedFindings;
                issues.Add($"{count} dropped grammar {(count == 1 ? "finding" : "findings")}");
            }
            if (DroppedGrammarUnchecked) issues.Add("dropped grammar not checked");
            if (Hold is not null) issues.Add("held");
            if (Doubled.Total > 0) issues.Add($"{Doubled.Total} with a further reading a Trial would hold");
            if (NegativeSetConflicts is { Total: > 0 } conflicts)
                issues.Add($"{conflicts.Total} negative-set {(conflicts.Total == 1 ? "conflict" : "conflicts")} " +
                    "(change the Draft, or correct the list)");
            if (Unknown.Total > 0) issues.Add($"{Unknown.Total} unknown");
            if (OpenWords.Total > 0) issues.Add($"{OpenWords.Total} open");
            if (NoReading.Total > 0)
                issues.Add($"{NoReading.Total} of {Words} {(Words == 1 ? "word" : "words")} you gave {(NoReading.Total == 1 ? "has" : "have")} no reading before or after");
            if (issues.Count == 0)
                return Words == 0
                    ? "No words were checked."
                    : Words == 1
                        ? "All 1 word has a reading and nothing is lost."
                        : $"All {Words} words have a reading and nothing is lost.";
            var joined = string.Join("; ", issues) + ".";
            return char.ToUpperInvariant(joined[0]) + joined[1..];
        }
    }

    /// <summary>The line every check ends on.</summary>
    public string Authorizes { get; init; } = "Nothing was stored; this check authorizes nothing.";

    /// <summary>Per-step wall timings for this check; <see cref="CheckPhaseNames.Waiting"/> overlaps parsing and checks.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TrialPhase>? Phases { get; init; }

    /// <summary>Expanded word forms actually sent to PanGloss on the before side (0 when all were reused).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? WordsParsedBefore { get; init; }

    /// <summary>Expanded word forms sent to PanGloss on the after side.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? WordsParsedAfter { get; init; }

    /// <summary>Expanded word forms served from stored Assessments or the check-before cache on the before side.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? WordsReusedBefore { get; init; }

    /// <summary>Why before-side reuse missed or was partial; null when all before-side forms were reused.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BeforeReuseReason { get; init; }

    /// <summary>One-screen plain-words summary of this check; omitted when not built.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CheckPageSummary? Page { get; init; }

    /// <summary>Informational approved-analysis match totals separated by person and agent authorities.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ApprovedAnalysisSummary? ApprovedMatches { get; init; }

    /// <summary>Informational surface-echo gloss summary including newly read echoing words.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SurfaceEchoSummary? SurfaceEchoes { get; init; }

    /// <summary>Informational summary of <c>invalid_shape</c> words grouped by grapheme cause.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UnsegmentableAuditSummary? Unsegmentable { get; init; }
}
