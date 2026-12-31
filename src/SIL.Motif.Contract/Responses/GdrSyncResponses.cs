using System.Text.Json.Serialization;
using SIL.Motif.Contract.Baselines;

namespace SIL.Motif.Contract.Responses;

/// <summary>The finding codes of the Guide check (ADR 0005). Every finding is a warning.</summary>
public static class GdrSyncCodes
{
    /// <summary>The list is still named "Grammar Design Records", which Motif reads until it is renamed "Grammar Guide".</summary>
    public const string ListOldName = "guide.list-old-name";

    /// <summary>The project has rules or affix processes and no Grammar Guide section at all.</summary>
    public const string NoRecords = "guide.no-records";

    /// <summary>Rules or affix processes of one kind that no Grammar Guide section links.</summary>
    public const string ObjectUncovered = "guide.object-uncovered";

    /// <summary>A link in a Grammar Guide section names an object that is no longer in the project.</summary>
    public const string CitesMissingObject = "guide.cites-missing-object";

    /// <summary>An interlinear example names a morpheme that no lexical form matches.</summary>
    public const string InterlinearUnknownMorpheme = "guide.interlinear-unknown-morpheme";

    /// <summary>An interlinear example's lines do not pair up, token for token or morpheme for gloss.</summary>
    public const string InterlinearMisaligned = "guide.interlinear-misaligned";

    /// <summary>A word an Examples section shows as parsing has no analysis in the latest rows.</summary>
    public const string ExampleNotParsing = "guide.example-not-parsing";

    /// <summary>In a Trial, a word an Examples section shows as parsing did before the change and does not with it.</summary>
    public const string ExampleStopsParsing = "guide.example-stops-parsing";

    /// <summary>A word parses, but no analysis uses the morphemes its example row cites.</summary>
    public const string ExampleAnalysisChanged = "guide.example-analysis-changed";

    /// <summary>A word a section shows as not parsing now parses.</summary>
    public const string ExampleNowParses = "guide.example-now-parses";

    /// <summary>A query block's saved table was made from another Baseline, or its rows differ from a live run of the query.</summary>
    public const string SavedTableOutOfDate = "guide.saved-table-out-of-date";

    /// <summary>No stored Trial or Assessment row settles the word, so the example cannot be checked.</summary>
    public const string ExampleUnverified = "guide.example-unverified";

    /// <summary>A <c>motif-query</c> block has a problem the block parser found, or its run line was refused or failed; the block shows nothing.</summary>
    public const string QueryRefused = "guide.query-refused";

    /// <summary>A <c>motif-query</c> block needs a parse index that is not built; nothing was built, and the finding names the command that builds it.</summary>
    public const string QueryNotBuilt = "guide.query-not-built";

    /// <summary>A <c>motif-query</c> block started and did not finish: it threw, or ran past the per-block timeout.</summary>
    public const string QueryFailed = "guide.query-failed";

    /// <summary>A <c>motif-query</c> block's run line is not in NFC, the form Query matches in; Query composes it, but the block should be saved in the corpus's form.</summary>
    public const string QueryNotNormalized = "guide.query-not-normalized";

    /// <summary>A <c>motif-query</c> block's row count is outside the count its <c>expect</c> key declares.</summary>
    public const string QueryCountMismatch = "guide.query-count-mismatch";

    /// <summary>The Guide has no Frame part, and the grammar has word classes, slots, classes, phonemes or glosses to name in it. It is advisory: it is reported but does not make the check out of sync.</summary>
    public const string FrameMissing = "guide.frame-missing";

    /// <summary>Grammar objects of one kind that the Frame does not name.</summary>
    public const string FrameObjectUnnamed = "guide.frame-object-unnamed";

    /// <summary>Frame entries of one kind that name no object in the grammar.</summary>
    public const string FrameEntryNoObject = "guide.frame-entry-no-object";

    /// <summary>The Frame lists the slots of an affix template in a different order than the template has them.</summary>
    public const string FrameSlotOrder = "guide.frame-slot-order";

    /// <summary>Affix templates order shared slots in a cycle, so no Frame can match them all. It is advisory: it is reported but does not make the check out of sync.</summary>
    public const string FrameSlotConflict = "guide.frame-slot-conflict";

    /// <summary>A section links one or more phonological rules without citing a typed source or stating "our own analysis". Advisory: it does not make the check out of sync.</summary>
    public const string SoundRuleNoSource = "guide.sound-rule-no-source";

    /// <summary>The first top-level Guide part is not the sounds part. Advisory: it does not make the check out of sync.</summary>
    public const string SoundsPartNotFirst = "guide.sounds-part-not-first";

    /// <summary>One or more applied Proposals changed objects a section describes (or added siblings of the same kind) after its last text change. Appending a decision record does not count as a text change. Advisory: it does not make the check out of sync.</summary>
    public const string SectionStale = "guide.section-stale";

    /// <summary>A Guide link targets an ad hoc rule whose visible link text names none of that rule's members. Advisory: it does not make the check out of sync.</summary>
    public const string AdhocLinkMemberMismatch = "guide.adhoc-link-member-mismatch";

    /// <summary>A <c>motif-query</c> or <c>motif-show</c> block is malformed (a bad line, key, id or value).</summary>
    public const string QueryBlockInvalid = "guide.query-block-invalid";

    /// <summary>A <c>motif-claim</c> block is malformed, or its words block or predicate was refused.</summary>
    public const string ClaimInvalid = "guide.claim-invalid";

    /// <summary>A <c>motif-claim</c> block could not be run: it was refused, failed, timed out, or needs a parse index that is not built.</summary>
    public const string ClaimNotRun = "guide.claim-not-run";

    /// <summary>A word a section lists under Examples does not fit its claim, or one listed under Exceptions does.</summary>
    public const string ClaimExampleMismatch = "guide.claim-example-mismatch";

    /// <summary>A form a claim says it must never fit does fit it.</summary>
    public const string ClaimNeverAccepted = "guide.claim-never-accepted";

    /// <summary>An approved word of a claim's words does not fit it and no Exceptions line lists it.</summary>
    public const string ClaimDoesNotFit = "guide.claim-does-not-fit";
}

/// <summary>The status words of <see cref="GdrQueryBlockRun.Status"/>.</summary>
public static class GdrQueryBlockStatus
{
    /// <summary>The query ran and answered.</summary>
    public const string Ok = "ok";
    /// <summary>The query was refused, with a code, or the block's run line is not a read-only query line.</summary>
    public const string Refused = "refused";
    /// <summary>The query needs a parse index that is not built.</summary>
    public const string NotBuilt = "not-built";
    /// <summary>The query threw or timed out.</summary>
    public const string Failed = "failed";
    /// <summary>The check was asked not to run blocks.</summary>
    public const string Skipped = "skipped";
}

/// <summary>What the Guide check found for one <c>motif-query</c> block.</summary>
/// <param name="Id">The block's id.</param>
/// <param name="Gdr">The section number of the record holding it.</param>
/// <param name="Section">The heading it sits under; null before the first heading.</param>
/// <param name="Status">A <see cref="GdrQueryBlockStatus"/> value.</param>
/// <param name="Code">The refusal code, for a refused or not-built block.</param>
/// <param name="Message">The reason or the headline, in a sentence; for a not-built block, the command that builds the index.</param>
/// <param name="Rows">The word types (or groups) the query answered; null when it gave no answer.</param>
/// <param name="Complete">False when <paramref name="Rows"/> is a lower bound ("at least"); null when there is no count.</param>
/// <param name="Milliseconds">How long the run took; 0 when it did not run.</param>
/// <param name="BuildCommand">For a not-built block, the exact shell line that builds the parse index.</param>
/// <param name="Words">For a group-by block, the word types the groups cover (<paramref name="Rows"/> then counts the groups); null otherwise.</param>
/// <param name="Tokens">The tokens of the matching words, when the run totalled them.</param>
/// <param name="IndexBuilt">True when this check built the parse index the block needed.</param>
/// <param name="Expected">The block's <c>expect</c> text, when it declares one; null otherwise.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GdrQueryBlockRun(
    string Id, string? Gdr, string? Section, string Status, string? Code, string Message, long? Rows, bool? Complete, double Milliseconds,
    string? BuildCommand = null, long? Words = null, long? Tokens = null, bool IndexBuilt = false, string? Expected = null);

/// <summary>
/// What <c>guide check --claims</c> found for one <c>motif-claim</c> block. The five counts add up to <paramref name="Words"/>, the word types its
/// <c>words</c> block lists. <paramref name="Fits"/> counts words with an approved reading that meets the claim; <paramref name="FitsUnverified"/>
/// counts words a parsed reading meets while no approved reading settles which reading it is, a candidate and never evidence.
/// </summary>
/// <param name="Id">The claim's id.</param>
/// <param name="Gdr">The section number of the record holding it.</param>
/// <param name="Section">The heading it sits under; null before the first heading.</param>
/// <param name="Status">A <see cref="GdrQueryBlockStatus"/> value.</param>
/// <param name="Code">The refusal code, for a refused or not-built claim.</param>
/// <param name="Message">The reason or the one-line headline.</param>
/// <param name="Words">The word types the claim's words block lists; null when it did not run.</param>
/// <param name="Complete">False when the parse behind the counts is incomplete, so the counts are lower bounds and some unknown words may fit; null when not run.</param>
/// <param name="Fits">Words with an approved reading that meets the claim, and no unapproved reading to confuse it with.</param>
/// <param name="FitsUnverified">Words a parsed reading meets while the approvals do not settle which reading that is.</param>
/// <param name="DoesNotFit">Words with an approved reading and no reading that meets the claim.</param>
/// <param name="UnknownPredicted">Words with no approved reading and no reading that meets the claim, whose stem (the <c>stem</c> group of the words pattern) is itself a word of the corpus.</param>
/// <param name="Unknown">The other words with no approved reading and no reading that meets the claim.</param>
/// <param name="Support">The approved fitting words the claim asks for before it may back a rule.</param>
/// <param name="Supported">Whether <paramref name="Fits"/> reaches <paramref name="Support"/>; null when not run.</param>
/// <param name="NeverChecked">How many <c>never</c> forms were tried; 0 when the claim has none.</param>
/// <param name="NeverAccepted">The <c>never</c> forms that do fit.</param>
/// <param name="Milliseconds">How long the run took.</param>
/// <param name="Approvals">Where the approved readings came from: <c>file</c> (<c>--approved</c>), <c>project</c> (the analyses the Baseline holds) or <c>none</c>; null when not run.</param>
/// <param name="Outside">Approved words outside the words block that a parsed reading meets <c>expect</c> for, so the pattern is too narrow; the Outside check, reported and never a failure. Null when it did not run.</param>
/// <param name="OutsideExamples">At most five of the <paramref name="Outside"/> words.</param>
/// <param name="OutsideNotChecked">Why the Outside check could not run (a refusal, a timeout or an unreadable approvals file); null when it ran or had no approvals to use.</param>
/// <param name="Tokens">The tokens of the words the claim's words block lists; null when it did not run.</param>
/// <param name="OutsideComplete">False when more approved words were left outside than the check tried, or the parse behind it is incomplete, so <paramref name="Outside"/> is a lower bound.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GdrClaimRun(
    string Id, string? Gdr, string? Section, string Status, string? Code, string Message, long? Words, bool? Complete,
    long Fits, long FitsUnverified, long DoesNotFit, long UnknownPredicted, long Unknown, int Support, bool? Supported, int NeverChecked,
    IReadOnlyList<string> NeverAccepted, double Milliseconds, string? Approvals = null, long? Outside = null,
    IReadOnlyList<string>? OutsideExamples = null, bool? OutsideComplete = null, string? OutsideNotChecked = null, long? Tokens = null);

/// <summary>The status words of <see cref="GdrSectionCoverage.Status"/>.</summary>
public static class GdrSectionStatus
{
    /// <summary>The section has no <c>motif-claim</c> block, so the engine measures nothing about it.</summary>
    public const string Unclaimed = "unclaimed";
    /// <summary>A claim of the section was refused, failed, timed out, needs a parse index or was not run, and no finding names the section.</summary>
    public const string NotRun = "not-run";
    /// <summary>The check has at least one finding about the section: the Guide and the grammar disagree, so the section is stale against the grammar.</summary>
    public const string Stale = "stale";
    /// <summary>Every claim ran and the check has no finding about the section.</summary>
    public const string Current = "current";
}

/// <summary>The words of <see cref="GdrSectionCoverage.Decision"/>: whether a person's judgement calls are recorded in the section or staged.</summary>
public static class GdrSectionDecision
{
    /// <summary>The section records no judgement call in the Baseline, and no open Draft stages one.</summary>
    public const string None = "none";
    /// <summary>
    /// The decision is in the Baseline: the section's Decisions heading holds entries and no open Draft stages another. It does not mean the section links an
    /// object it governs; #1275 plans that link-based meaning, which would repoint this value.
    /// </summary>
    public const string Recorded = "recorded";
    /// <summary>An open Draft (or the pending changes) stages at least one judgement call the Baseline does not hold yet.</summary>
    public const string Staged = "staged";
}

/// <summary>
/// What <c>guide check --claims</c> found for one Grammar Guide section (a GDR), rolled up over its claims. The class counts add the claims' counts, so a
/// word two claims of the section speak of is counted once for each. A section's claims that did not run contribute no word.
/// </summary>
/// <param name="Gdr">The section number of the section.</param>
/// <param name="Title">The section's title.</param>
/// <param name="Claims">How many <c>motif-claim</c> blocks the section holds.</param>
/// <param name="ClaimsRun">How many of them ran and answered; the others are in <paramref name="ClaimsNotRun"/>, whose words are unknown.</param>
/// <param name="ClaimsNotRun">How many were refused, failed, timed out, need a parse index or were skipped.</param>
/// <param name="Words">The word types of the claims' words blocks that ran.</param>
/// <param name="Tokens">Their tokens.</param>
/// <param name="Fits">Words with an approved reading that meets the claim.</param>
/// <param name="FitsUnverified">Words a parsed reading meets while no approval settles which reading that is.</param>
/// <param name="DoesNotFit">Words with an approved reading and no reading that meets the claim.</param>
/// <param name="UnknownPredicted">Words with no approved reading and no reading that meets the claim, whose stem is itself a word of the corpus.</param>
/// <param name="Unknown">The other words with no reading that meets the claim.</param>
/// <param name="Findings">How many findings of this check name the section.</param>
/// <param name="Status">A <see cref="GdrSectionStatus"/> value.</param>
/// <param name="Decisions">How many judgement calls the Baseline's section records under its Decisions heading, so they are recorded.</param>
/// <param name="DecisionsStaged">How many more an open Draft stages (the most any one Draft adds), not in the Baseline yet.</param>
/// <param name="Decision">A <see cref="GdrSectionDecision"/> value: <c>staged</c> when <paramref name="DecisionsStaged"/> is above zero, else <c>recorded</c> when <paramref name="Decisions"/> is, else <c>none</c>.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GdrSectionCoverage(
    string Gdr, string Title, int Claims, int ClaimsRun, int ClaimsNotRun, long Words, long Tokens, long Fits, long FitsUnverified, long DoesNotFit,
    long UnknownPredicted, long Unknown, int Findings, string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Decisions = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int DecisionsStaged = 0, string Decision = GdrSectionDecision.None);

/// <summary>
/// The attested words no section's words block covers: the phenomena the Guide's checklist does not yet name. It is read from the corpus the claims'
/// words blocks read, as one query (<c>not</c> of each words block's <c>where</c>), so no word list is held in memory.
/// </summary>
/// <param name="CorpusTypes">The word types of the corpus the claims read; null when not checked.</param>
/// <param name="CorpusTokens">Their tokens.</param>
/// <param name="Types">The word types that no claim's words block returns; null when not checked.</param>
/// <param name="Tokens">Their tokens.</param>
/// <param name="ClaimsCounted">How many claims' words blocks were excluded from the remainder.</param>
/// <param name="ClaimsNotCounted">How many claims did not run, so their words are still in the remainder.</param>
/// <param name="Complete">False when the parse behind the counts is incomplete, so they are lower bounds; null when not checked.</param>
/// <param name="NotChecked">Why the remainder could not be read (no claim ran, claims read different corpora, a refusal or a cold parse index); null when it was.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GdrGuideRemainder(
    long? CorpusTypes, long? CorpusTokens, long? Types, long? Tokens, int ClaimsCounted, int ClaimsNotCounted, bool? Complete, string? NotChecked);

/// <summary>
/// One claim a Trial's changed words touch (a changed word matches the claim's <c>words</c> block), as the Trial prints it: a bounded line, advisory only.
/// </summary>
/// <param name="Id">The claim's id.</param>
/// <param name="Gdr">The section number of the record holding it.</param>
/// <param name="Section">The heading it sits under.</param>
/// <param name="Words">How many changed words match the claim's words block.</param>
/// <param name="Examples">At most three of them.</param>
/// <param name="Line">The one printed line.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GdrClaimTouch(string Id, string? Gdr, string? Section, long Words, IReadOnlyList<string> Examples, string Line);

/// <summary>One thing out of sync between the Grammar Guide and the grammar.</summary>
/// <param name="Code">A <see cref="GdrSyncCodes"/> value.</param>
/// <param name="Message">What is wrong and what to do, in a sentence.</param>
/// <param name="Gdr">The section number (or title) of the record concerned; null for a rule no record names.</param>
/// <param name="Section">The section heading concerned; null when the finding is about the whole record or none.</param>
/// <param name="Kind">The kind of object concerned, in a person's words; null for an example.</param>
/// <param name="Count">How many objects or examples the finding stands for.</param>
/// <param name="Subjects">The names of the objects or words concerned, at most ten.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GdrSyncFinding(
    string Code, string Message, string? Gdr, string? Section, string? Kind, int Count, IReadOnlyList<string> Subjects);

/// <summary>How many objects of one kind the project holds and how many a Grammar Guide section links.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GdrCoverageKind(string Kind, int Objects, int Covered);

/// <summary>What the check read, so a clean result can be told from an empty one.</summary>
/// <param name="Records">Grammar Guide read.</param>
/// <param name="Sections">Sections (headings) read across them.</param>
/// <param name="Links">Links to project objects read across them.</param>
/// <param name="Examples">Distinct example words read from Examples and false-parse sections.</param>
/// <param name="ExamplesChecked">Examples settled by a stored Trial or Assessment row.</param>
/// <param name="EvidenceAssessments">The stored Assessments the example rows came from, newest first.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GdrSyncCounts(
    int Records, int Sections, int Links, int Examples, int ExamplesChecked, IReadOnlyList<string> EvidenceAssessments);

/// <summary>Time spent: opening the Baseline copy, then the check itself.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GdrSyncTiming(long LoadMilliseconds, long CheckMilliseconds);

/// <summary>One wording the don't-use rules refuse, in one place of the Guide.</summary>
/// <param name="Rule">The id of the rule that matched.</param>
/// <param name="Text">The text that matched.</param>
/// <param name="Section">The Guide section's number, or the file name when a file was scanned.</param>
/// <param name="Line">The first line of the section's Markdown where it matched; 0 for the section's title.</param>
/// <param name="Count">How many times the same text matched in the same place.</param>
/// <param name="Reason">Why the wording is refused.</param>
/// <param name="Instead">The wording to use.</param>
/// <param name="Severity"><c>refuse</c> when a write with this wording is refused, <c>warn</c> when it is only reported.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GdrWordingHit(string Rule, string Text, string Section, int Line, int Count, string Reason, string Instead, string Severity);

/// <summary>What the wording scan found; the hits are the first of them in Guide order and <c>HitsOmitted</c> counts the rest.</summary>
/// <param name="Scanned">How many sections, or files, were read.</param>
/// <param name="HitCount">How many distinct hits there are in all.</param>
/// <param name="Hits">The hits, at most <see cref="GdrWordingScan.Shown"/>.</param>
/// <param name="HitsOmitted">How many hits are not listed.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GdrWordingScan(int Scanned, int HitCount, IReadOnlyList<GdrWordingHit> Hits, int HitsOmitted)
{
    /// <summary>The most hits a reply lists.</summary>
    public const int Shown = 20;
}

/// <summary>One thing a Guide check did not measure.</summary>
/// <param name="What">What is missing, as a sentence.</param>
/// <param name="Command">The command that measures it.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GdrNotMeasured(string What, string Command);

/// <summary>The sync check of the Grammar Guide against the grammar in the current Baseline.</summary>
/// <param name="HasBaseline">Whether the project has a Baseline to check.</param>
/// <param name="InSync">True when the check measured everything and found nothing but the advisory-only findings (<see cref="GdrSyncCodes.FrameMissing"/>, <see cref="GdrSyncCodes.FrameSlotConflict"/>, <see cref="GdrSyncCodes.SoundRuleNoSource"/>, <see cref="GdrSyncCodes.SoundsPartNotFirst"/>, <see cref="GdrSyncCodes.SectionStale"/> and <see cref="GdrSyncCodes.AdhocLinkMemberMismatch"/>); false when it found the Guide out of step; null when it could not tell, because something was not measured.</param>
/// <param name="Coverage">Each kind that needs a section, with the counts.</param>
/// <param name="Findings">The warnings.</param>
/// <param name="Counts">What was read.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GdrCheckResponse(
    bool HasBaseline, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool? InSync, IReadOnlyList<GdrCoverageKind> Coverage, IReadOnlyList<GdrSyncFinding> Findings,
    GdrSyncCounts Counts)
{
    /// <summary><c>in-sync</c>, <c>out-of-step</c> or <c>not-measured</c>, as <see cref="InSync"/> is true, false or null.</summary>
    public string State => InSync switch { true => InSyncState, false => OutOfStepState, null => NotMeasuredState };

    public const string InSyncState = "in-sync";
    public const string OutOfStepState = "out-of-step";
    public const string NotMeasuredState = "not-measured";

    /// <summary>What the check could not measure, each with the command that measures it; empty when it measured everything.</summary>
    public IReadOnlyList<GdrNotMeasured> NotMeasured { get; init; } = [];

    /// <summary>The Baseline the check read.</summary>
    public BaselineToken? Baseline { get; init; }

    /// <summary>Whether the live file has been saved since that Baseline.</summary>
    public bool IsStale { get; init; }

    /// <summary>Load and check time; null when the check did not run.</summary>
    public GdrSyncTiming? Timing { get; init; }

    /// <summary>The wording scan; null unless the check was asked for wording, and then nothing else of the response is filled in.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GdrWordingScan? Wording { get; init; }

    /// <summary>One entry per <c>motif-query</c> block, in Guide order; null when the response did not look at blocks (the Trial advisory).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GdrQueryBlockRun>? QueryBlocks { get; init; }

    /// <summary>One entry per <c>motif-claim</c> block, in Guide order; null unless the check was asked for claims.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GdrClaimRun>? Claims { get; init; }

    /// <summary>One entry per Guide section in Guide order, rolled up over its claims; null unless the check was asked for claims. When paged, the page's sections.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GdrSectionCoverage>? Sections { get; init; }

    /// <summary>The attested words no section covers; null unless the check was asked for claims.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GdrGuideRemainder? Remainder { get; init; }

    /// <summary>How many sections the Guide holds when <see cref="Sections"/> is one page; null when the answer is whole.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SectionsTotal { get; init; }

    /// <summary>The cursor that starts the next page of sections; null at the end or when this is not a page.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }

    /// <summary>The command that reads the next page with the caller's own flags; null at the end or when not set.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextStep { get; init; }

    /// <summary>How many findings of the whole check this page leaves out so the answer fits the read budget; the file <c>out</c> writes holds them all. Zero when none are left out.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int FindingsOmitted { get; init; }

    /// <summary>The most bytes of a page's answer its findings may take, so the sections keep the rest of the read budget.</summary>
    public const int FindingBytes = 4096;

    /// <summary>The file holding every section, when <c>out</c> asked for one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OutReceipt? Out { get; init; }

    /// <summary>This page with the command for the next one, built from its cursor; unchanged at the end.</summary>
    public GdrCheckResponse WithNextStep(Func<string, string> step) => NextCursor is { } next ? this with { NextStep = step(next) } : this;

    /// <summary>
    /// One page of <see cref="Sections"/> from <paramref name="offset"/>: those sections, and only the claims and query blocks of their records. The
    /// findings are capped on each page, so the exit code and the count of warnings do not depend on the page.
    /// </summary>
    public GdrCheckResponse Window(int offset, int limit) => Window(offset, limit, capFindings: false);

    /// <summary>
    /// <see cref="Window(int, int)"/> for a reply: with <paramref name="capFindings"/>, the findings are those naming the page's records or no record, in order, as many as fit in
    /// <see cref="FindingBytes"/>, and <see cref="FindingsOmitted"/> counts the rest of the whole check's findings. The exit code reads the whole check, not this page.
    /// </summary>
    public GdrCheckResponse Window(int offset, int limit, bool capFindings)
    {
        var all = Sections ?? [];
        var page = all.Skip(offset).Take(limit).ToArray();
        var named = page.Select(section => section.Gdr).ToHashSet(StringComparer.Ordinal);
        var findings = Findings;
        var omitted = 0;
        if (capFindings)
        {
            var kept = new List<GdrSyncFinding>();
            var used = 0;
            foreach (var finding in Findings.Where(finding => finding.Gdr is null || named.Contains(finding.Gdr)))
            {
                used += System.Text.Encoding.UTF8.GetByteCount(ProjectionJson.Serialize(finding)) + 4;
                if (used > FindingBytes) break;
                kept.Add(finding);
            }
            findings = kept;
            omitted = Findings.Count - kept.Count;
        }
        return this with
        {
            Findings = findings, FindingsOmitted = omitted,
            Sections = page, SectionsTotal = all.Count,
            Claims = Claims?.Where(claim => claim.Gdr is { } gdr && named.Contains(gdr)).ToArray(),
            QueryBlocks = QueryBlocks?.Where(block => block.Gdr is { } gdr && named.Contains(gdr)).ToArray(),
            NextCursor = ResultPaging.NextCursor(offset, page.Length, all.Count),
        };
    }

    /// <summary>What <c>--at</c> read: <c>baseline</c>, or <c>after Proposal &lt;id&gt;</c> with how that grammar was made (a current Trial copy or a scratch build); null without <c>--at</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? At { get; init; }

    /// <summary>In a Trial's Guide check: one bounded line per claim the Trial's changed words touch, at most <see cref="ClaimTouchLimit"/>; null when there are none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GdrClaimTouch>? ClaimsTouched { get; init; }

    /// <summary>The most touched-claim lines a Trial prints; the rest are counted in <see cref="ClaimsTouchedMore"/>.</summary>
    public const int ClaimTouchLimit = 5;

    /// <summary>How many touched claims <see cref="ClaimsTouched"/> leaves out.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ClaimsTouchedMore { get; init; }
}
