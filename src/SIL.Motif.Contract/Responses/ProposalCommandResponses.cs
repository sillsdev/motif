using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>One operation an authoring or composing verb added, as it is echoed back to the caller.</summary>
public sealed record OperationSummary(string OperationId, string Kind, string? EntityId = null);

/// <summary>A freshly created Draft, not yet finalized.</summary>
public sealed record DraftCreatedResponse(string DraftName, string ProposalId, string? Label);

/// <summary>A <c>lexical/lexSense/setGloss</c> value authored in a Draft by <c>add-set-gloss</c>.</summary>
public sealed record SetGlossAddedResponse(
    string DraftName,
    string OperationId,
    string Target,
    string Ws,
    string Text,
    IReadOnlyList<string> DependsOn,
    int OperationCount,
    bool ReplacedPriorValue = false);

/// <summary>A <c>lexical/lexEntry/deleteLexemeForm</c> operation appended by <c>add-delete-lexeme-form</c>.</summary>
public sealed record DeleteLexemeFormAddedResponse(
    string DraftName, string OperationId, string Target, int OperationCount);

/// <summary>One existing grammar object affected by a composed slot change.</summary>
/// <param name="Kind">What sort of object it is.</param>
/// <param name="Id">Its canonical identity.</param>
/// <param name="Name">Its display name and what the change does to it.</param>
/// <param name="Where">Where in the object the change reaches; null unless the object is a newly met rule.</param>
public sealed record ComposedRelatedObject(string Kind, string Id, string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Where = null);

/// <summary>
/// A phonological rule that a merged phoneme meets after the merge and its source phoneme never met, found by
/// comparing the rule's input and environment classes; the caller judges whether the rule should fire on it.
/// </summary>
/// <param name="RuleId">The rule's canonical identity.</param>
/// <param name="RuleName">The rule's name.</param>
/// <param name="Where">Each place the target now matches, such as the input or an environment, and what matches there.</param>
public sealed record NewlyMetRule(string RuleId, string RuleName, IReadOnlyList<string> Where);

/// <summary>
/// A phonological rule that a merge could not be checked against statically, because its input or an environment uses a
/// feature-based natural class with alpha feature variable constraints or unsupported/incomplete feature specifications.
/// </summary>
/// <param name="RuleId">The rule's canonical identity.</param>
/// <param name="RuleName">The rule's name.</param>
/// <param name="Reason">Why the rule was not checked.</param>
public sealed record UncheckedRule(string RuleId, string RuleName, string Reason);

/// <summary>One language-project object a composer actually creates.</summary>
/// <param name="Id">The object's canonical identity, taken from its creating operation.</param>
/// <param name="Kind">The semantic kind of the operation that creates the object.</param>
public sealed record CreatedObject(string Id, string Kind);

/// <summary>
/// The operations one composer resolved and appended to a Draft. <c>Outcome</c> is written only when
/// nothing was staged because the request was already recorded (<c>already-recorded</c>).
/// </summary>
public sealed record ComposedOperationsResponse(
    string DraftName, string ComposerName, IReadOnlyList<OperationSummary> Operations, int OperationCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<ComposedRelatedObject>? RelatedObjects = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Outcome = null)
{
    /// <summary>Rules the merged phoneme newly meets; null when the composer reports none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<NewlyMetRule>? NewlyMetRules { get; init; }

    /// <summary>Rules whose contexts could not be checked statically (alpha variables or unsupported feature specifications); null when there are none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<UncheckedRule>? UncheckedRules { get; init; }

    /// <summary>The canonical identities of objects the returned operations create.</summary>
    public IReadOnlyList<CreatedObject> CreatedObjects { get; init; } = [];

    /// <summary>Entries that nearly repeat an existing one and were composed anyway; null when there are none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ComposeAdvisory>? Advisories { get; init; }

    /// <summary>The most operations one compose response lists; a composer that adds more reports its total.</summary>
    public const int ListedOperationLimit = 25;

    /// <summary>The operations this composer added, when <see cref="Operations"/> lists only the first few; null when it lists all.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OperationTotal { get; init; }

    /// <summary>Previous Draft operations this compose call dropped and replaced; null when it replaced none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<OperationSummary>? ReplacedOperations { get; init; }
}

/// <summary>The operations one intent of a batch resolved to, by its position in the batch.</summary>
public sealed record ComposedIntentResult(
    int Index, string Verb, string ComposerName, IReadOnlyList<OperationSummary> Operations,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<ComposedRelatedObject>? RelatedObjects = null)
{
    /// <summary>Rules the merged phoneme newly meets; null when the intent reports none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<NewlyMetRule>? NewlyMetRules { get; init; }

    /// <summary>Rules whose contexts could not be checked statically (alpha variables or unsupported feature specifications); null when there are none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<UncheckedRule>? UncheckedRules { get; init; }

    /// <summary>The canonical identities this batch intent's operations create.</summary>
    public IReadOnlyList<CreatedObject> CreatedObjects { get; init; } = [];

    /// <summary>The operations this intent added, when <see cref="Operations"/> lists only some of them; null when it lists all.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OperationTotal { get; init; }
}

/// <summary>
/// A Motif observation about composed intents that points at a likely better model, such as an inflection class or a
/// phonological rule in place of many copies. The batch that raises it still composes, pinned by
/// `FiveIntentsAddingTheSameAnalysisAreAdvisedTowardAClassOrAffix`; the codes are <see cref="ComposeAdvisoryCodes"/>.
/// </summary>
/// <param name="Code">A stable code a script can match.</param>
/// <param name="Message">What was seen, what it usually means and what to use instead.</param>
/// <param name="Intents">The positions of the intents it is about, counting expanded forEach intents.</param>
public sealed record ComposeAdvisory(string Code, string Message, IReadOnlyList<int> Intents);

/// <summary>The stable codes of <see cref="ComposeAdvisory"/>.</summary>
public static class ComposeAdvisoryCodes
{
    /// <summary>Five or more intents add the same analysis, or give forms one environment spelled with literal sounds.</summary>
    public const string RepeatedCondition = "compose.repeated-condition";

    /// <summary>An environment with a word boundary on both sides and only literal sounds between them.</summary>
    public const string WholeWordEnvironment = "compose.whole-word-environment";

    /// <summary>
    /// An environment with two or more literal phoneme segments and no natural class or boundary. Combining marks
    /// such as virama do not count as separate segments. Advisory only.
    /// </summary>
    public const string LiteralStemEnvironment = "compose.literal-stem-environment";

    /// <summary>
    /// A compound rule whose non-head member's category holds an entry with a stem-named allomorph, which HermitCrab
    /// checks against the whole compound word (sillsdev/machine#663).
    /// </summary>
    public const string CompoundNonHeadStemName = "compose.compound-nonhead-stem-name";

    /// <summary>A compound rule member's exception features that no stem of its category carries.</summary>
    public const string CompoundFeatureNoStem = "compose.compound-feature-no-stem";

    /// <summary>An inflection class that a composed intent assigns and that then has exactly one stem.</summary>
    public const string OneStemInflectionClass = "compose.one-stem-inflection-class";

    /// <summary>
    /// An intent edits an allomorph, or adds an alternate to an entry, that PanGloss's shadowed-alternates report from the
    /// Baseline's grammar check marks shadowed (a definite warning) or possibly shadowed (a softer note); it names the
    /// earlier alternate responsible. Advisory only.
    /// </summary>
    public const string ShadowedAlternate = "compose.shadowed-alternate";

    /// <summary>
    /// An entry merge intent whose entries have equal-text forms that differ in some field, such as morph type, so the merge
    /// keeps them apart as separate allomorphs. The same pairs the Dry Run lists as <c>keptApart</c>.
    /// </summary>
    public const string KeptApart = "compose.kept-apart";

    /// <summary>
    /// A new entry with the form, morph type, category and gloss of an existing entry, but a different slot, inflection
    /// class, feature or environment; it stays a separate analysis, and this names the entry and where it is.
    /// </summary>
    public const string NearDuplicateEntry = "compose.near-duplicate-entry";

    /// <summary>A <c>compose-set-max-roots</c> intent asked for the count the parser already uses.</summary>
    public const string NothingStaged = "compose.nothing-staged";

    /// <summary>A new complex form has the same components, in the same order, as an entry already there.</summary>
    public const string SameComponentsEntry = "compose.same-components-entry";

    /// <summary>
    /// A regular rewrite rule with <c>simultaneous</c> direction whose multi-token focus sites may overlap, causing
    /// PanGloss's Affected Set screen to fall back to whole-corpus Trial parsing
    /// (<c>construct.overlapping-simultaneous-multi-token-focus</c>), pinned by
    /// <c>AuthorSimultaneousOverlappingMultiTokenRuleSucceedsAndWarns</c>.
    /// </summary>
    public const string OverlappingSimultaneousMultiTokenFocus = "compose.overlapping-simultaneous-multi-token-focus";

    /// <summary>
    /// An authored lexeme or alternate form cannot be segmented into the project's phoneme graphemes in its writing
    /// system, or repeats an identical combining mark/virama not matched as a single grapheme. Advisory only.
    /// </summary>
    public const string UnsegmentableForm = "compose.unsegmentable-form";

    /// <summary>
    /// A stem analysis moved to a new inflection class still carries closed <c>MsFeatures</c> that none of that
    /// class's restricted affixes accept. Advisory only.
    /// </summary>
    public const string StemClassFeatureConflict = "compose.stem-class-feature-conflict";

    /// <summary>
    /// An intent clears the path of a Source that is still Active, so Finalize is refused until the Draft gives it a path
    /// or sets it Removed.
    /// </summary>
    public const string SourcePathNeeded = "compose.source-path-needed";

    /// <summary>
    /// An intent stores an absolute Source path, making the Source machine-local and not copied with the project.
    /// Advisory only.
    /// </summary>
    public const string SourceMachineLocalPath = "compose.source-machine-local-path";

    /// <summary>
    /// Appending an alternate form at the end of <c>AlternateForms</c> separates an unconditioned <c>AF[-1]</c> from a
    /// lexeme form sharing inflection classes with it, breaking HermitCrab free-variation adjacency so <c>AF[-1]</c>
    /// shadows the lexeme form. Advisory only.
    /// </summary>
    public const string AlternateFormBreaksFreeVariation = "compose.alternate-form-breaks-free-variation";

    /// <summary>
    /// A <c>compose-edit-inflectional-affix</c> intent leaves an inflectional affix in no slot (<c>"slots": []</c>),
    /// so it attaches freely outside templates. Advisory only.
    /// </summary>
    public const string UnslottedInflectionalAffix = "compose.unslotted-inflectional-affix";

    /// <summary>
    /// Moving a stem analysis to a new part of speech drops an inflection class, feature or slot that the new category
    /// cannot keep. Advisory only.
    /// </summary>
    public const string CategoryMoveDropsMetadata = "compose.category-move-drops-metadata";
}

/// <summary>
/// Every intent of one <c>compose-batch</c> call, all appended to the Draft together; <c>OperationCount</c> is the
/// Draft's operation count afterwards.
/// </summary>
public sealed record ComposedBatchResponse(
    string DraftName, IReadOnlyList<ComposedIntentResult> Intents, int OperationCount)
{
    /// <summary>The most operations a bounded response lists across all its intents.</summary>
    public const int ListedOperationLimit = 25;

    /// <summary>True when the call was a validate-only run: every item composed cleanly and nothing was saved.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Validated { get; init; }

    /// <summary>The intents the call composed, when <see cref="Intents"/> is cut; null when it lists all of them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? IntentTotal { get; init; }

    /// <summary>The operations the call added across all its intents, when the listing is cut; null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OperationsAdded { get; init; }

    /// <summary>How to read what the cut left out; null when nothing was cut.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextStep { get; init; }

    /// <summary>Patterns in these intents that usually belong in a different model; null when there are none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ComposeAdvisory>? Advisories { get; init; }

    /// <summary>
    /// The first <paramref name="operationLimit"/> operations and intents, in intent order. A listed intent keeps its
    /// index, verb and operation count, and the totals name what was cut; the Draft's own operations page through <c>show</c>.
    /// </summary>
    public ComposedBatchResponse Bounded(int operationLimit = ListedOperationLimit)
    {
        var added = Intents.Sum(intent => intent.Operations.Count);
        if (added <= operationLimit && Intents.Count <= operationLimit) return this;
        var budget = operationLimit;
        var kept = new List<ComposedIntentResult>(operationLimit);
        foreach (var intent in Intents.Take(operationLimit))
        {
            var operations = intent.Operations.Take(budget).ToArray();
            budget -= operations.Length;
            var cut = operations.Length < intent.Operations.Count;
            kept.Add(intent with
            {
                Operations = operations,
                OperationTotal = cut ? intent.Operations.Count : null,
                CreatedObjects = cut ? intent.CreatedObjects.Take(operations.Length).ToArray() : intent.CreatedObjects,
                RelatedObjects = cut ? null : intent.RelatedObjects,
                NewlyMetRules = cut ? null : intent.NewlyMetRules,
                UncheckedRules = cut ? null : intent.UncheckedRules,
            });
        }
        return this with
        {
            Intents = kept, IntentTotal = Intents.Count, OperationsAdded = added,
            NextStep = $"Listed {kept.Sum(intent => intent.Operations.Count)} of {added} operations in {kept.Count} of " +
                $"{Intents.Count} intents. Read the rest with: " +
                $"motif show {DraftName} --project <fwdata> --all, or repeat this command with --json for every operation.",
        };
    }
}

/// <summary>
/// A <c>lexical/lexSense/setGloss</c> operation appended by <c>promote-gloss</c>, evidenced by a
/// stored corpus.
/// </summary>
public sealed record PromoteGlossAddedResponse(
    string DraftName,
    string OperationId,
    string Target,
    string Ws,
    string Text,
    string CorpusId,
    string? Licence,
    int OperationCount);

/// <summary>One kept version of a Proposal's Rationale, which a person may restore while the Proposal is open.</summary>
/// <param name="RevisionId">The version's id, larger for a later one.</param>
/// <param name="Markdown">The Rationale as it was saved.</param>
/// <param name="AuthorLabel">What the agent that wrote it called itself; null when a person wrote it.</param>
/// <param name="PersonName">The person it was by or for; empty when unknown.</param>
/// <param name="CreatedUtc">When it was saved, as a round-trip UTC timestamp.</param>
public sealed record RationaleRevisionView(long RevisionId, string Markdown, string? AuthorLabel, string PersonName, string CreatedUtc);

/// <summary>A Proposal's Rationale or the person's note written or cleared.</summary>
/// <param name="ProposalId">The Proposal the text belongs to.</param>
/// <param name="Field">Which text changed: <c>rationale</c> or <c>note</c>.</param>
/// <param name="UpdatedUtc">When the text was written; null when a note was cleared.</param>
/// <param name="CommentsChanged">Whether a person's Comment is now newer than the Rationale.</param>
public sealed record ProposalTextChangedResponse(string ProposalId, string Field, string? UpdatedUtc, bool CommentsChanged)
{
    /// <summary>
    /// What a reader would see as wrong in the Rationale as saved (ADR 0006); empty when it is clean. A Draft's
    /// Rationale saves with findings, but the Draft cannot be finalized until they are fixed.
    /// </summary>
    public IReadOnlyList<TextFinding> Findings { get; init; } = [];

    /// <summary>
    /// The Rationale as stored: the text written, tidied when it is clean (ADR 0006). The base for its next edit;
    /// null for a note.
    /// </summary>
    public string? Text { get; init; }

    /// <summary>Problems in a <c>motif-query</c> or <c>motif-show</c> block of the Rationale, which is stored as written all the same; empty when there are none.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>The non-mutating check result for a Rationale read as FieldWorks Markdown.</summary>
/// <param name="Clean">Whether the text has no findings a reader would see as wrong.</param>
/// <param name="Findings">The findings with 1-based line and column; empty when clean.</param>
/// <param name="Warnings">Advisory warnings from <c>motif-query</c> or <c>motif-show</c> blocks.</param>
/// <param name="Text">The text as it would be stored when clean (with automatic blank lines before lists, escaped raw angle brackets, LF endings, trimmed trailing whitespace, and link GUIDs).</param>
/// <param name="Normalized">Whether the stored text would differ from the input text.</param>
public sealed record ProposalTextCheckResponse(
    bool Clean,
    IReadOnlyList<TextFinding> Findings,
    IReadOnlyList<string> Warnings,
    string Text,
    bool Normalized);

/// <summary>A Comment was added, edited or deleted on a Proposal.</summary>
/// <param name="ProposalId">The Proposal the Comment is on.</param>
/// <param name="CommentId">The Comment's number.</param>
/// <param name="Change"><c>added</c>, <c>edited</c> or <c>deleted</c>.</param>
/// <param name="CommentsChanged">Whether a person's Comment is now newer than the builder's last write.</param>
public sealed record ProposalCommentChangedResponse(string ProposalId, long CommentId, string Change, bool CommentsChanged)
{
    /// <summary>What a reader would see as wrong in the Comment as saved; Comments save with findings and never block.</summary>
    public IReadOnlyList<TextFinding> Findings { get; init; } = [];
}

/// <summary>
/// Something a reader would see as wrong in a Rationale or Comment read as FieldWorks Markdown: unreadable markup, a
/// link to an object not in the project, an unknown writing system or style (ADR 0006 decision 6).
/// </summary>
/// <param name="Id">The checker's stable finding id, such as <c>fwmd.link.not-found</c>.</param>
/// <param name="Line">The 1-based line of the text the finding starts on.</param>
/// <param name="Column">The 1-based column, in UTF-16 code units.</param>
/// <param name="Message">What is wrong, in a reader's words.</param>
public sealed record TextFinding(string Id, int Line, int Column, string Message)
{
    /// <summary>The text the finding is about, when the checker names it.</summary>
    public string? Observed { get; init; }

    /// <summary>One exact replacement of <see cref="Observed"/> that fixes the finding, or null when there is none.</summary>
    public string? Replacement { get; init; }
}

/// <summary>The Draft field <c>label</c> set to a new value.</summary>
public sealed record DraftFieldChangedResponse(string DraftName, string Field, string Value);

/// <summary>A Draft committed as a Proposal revision, either its first (Finalized) or a later one (Amended).</summary>
/// <param name="DraftName">The Draft that was finalized.</param>
/// <param name="ProposalId">The Proposal it became.</param>
/// <param name="IntentDigest">The digest of the finalized content.</param>
/// <param name="OperationCount">How many operations the Proposal holds.</param>
/// <param name="IsAmend">Whether this replaced an earlier revision.</param>
/// <param name="TrackedBy">The issue the Proposal resolves, filed or already linked; null for the person's own pending changes.</param>
/// <param name="ItemFiled">Whether finalize filed <paramref name="TrackedBy"/> because the Proposal resolved none.</param>
/// <param name="TrackingProblem">Why the finalized Proposal could not be tracked, and what to run; null when it was.</param>
/// <param name="Warnings">What a person should look at before Apply; null when there is nothing. Nothing here refused.</param>
public sealed record ProposalFinalizedResponse(
    string DraftName, string ProposalId, string IntentDigest, int OperationCount, bool IsAmend,
    string? TrackedBy = null, bool ItemFiled = false, string? TrackingProblem = null,
    IReadOnlyList<string>? Warnings = null)
{
    /// <summary>Guidance-only size context: running words changed, largest open issue, and finished Drafts that could join it; null when empty.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SizeGuidance? SizeGuidance { get; init; }
}

/// <summary>A Draft removed from the store, never committed.</summary>
public sealed record DraftDiscardedResponse(string DraftName, bool WasReopened);

/// <summary>A finalized Proposal's content reopened as an editable Draft under its own id.</summary>
public sealed record ReopenedResponse(
    string ProposalId, string DraftName, string? CurrentIntentDigest, int OperationCount);

/// <summary>One operation removed only because it depended on an operation the caller asked to remove.</summary>
public sealed record RemovedDependent(string OperationId, string Kind);

/// <summary>The operations removed from a Draft, and any dependent operations <c>--force</c> also removed.</summary>
public sealed record OperationsRemovedResponse(
    string DraftName,
    IReadOnlyList<string> RemovedOperationIds,
    IReadOnlyList<RemovedDependent> ForcedDependents,
    int OperationCount)
{
    /// <summary>The unknown-author operation ids an agent removed under the project's <c>[agents] may-remove-unknown-author</c> setting; null otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RemovedUnknownAuthorOperationIds { get; init; }
}

/// <summary>One new Draft <c>split</c> produced from a source Proposal's operations.</summary>
public sealed record SplitDraftResult(string DraftName, string ProposalId, int OperationCount);

/// <summary>A Proposal moved to a new status (<c>defer</c>, <c>reject</c>, or <c>supersede</c>).</summary>
/// <param name="ProposalId">The Proposal that moved.</param>
/// <param name="Status">The status it moved to.</param>
/// <param name="RelatedProposalId">The Proposal that replaced it on <c>supersede</c>; null otherwise.</param>
/// <param name="CancelledJobIds">The queued Dry Run and Trial jobs a decline or withdrawal cancelled; null when none.</param>
/// <param name="CancelRequestedJobIds">The running ones it asked to stop; they end Cancelled once their runner acts.</param>
/// <param name="CancelFailedJobIds">The ones it could not cancel, so a person can run `jobs cancel`; null when none.</param>
/// <param name="CancelWarning">Why a job could not be cancelled or found, for example the store was busy; else null.</param>
public sealed record ProposalStatusChangedResponse(string ProposalId, string Status, string? RelatedProposalId,
    IReadOnlyList<string>? CancelledJobIds = null, IReadOnlyList<string>? CancelRequestedJobIds = null,
    IReadOnlyList<string>? CancelFailedJobIds = null, string? CancelWarning = null);

/// <summary>One picture attached to a Proposal, without its bytes.</summary>
/// <param name="PictureId">The picture's number, which a remove or a read names.</param>
/// <param name="CommentId">The Comment the picture is attached to; null when it is attached to the Proposal itself.</param>
/// <param name="MediaType"><c>image/webp</c>, <c>image/png</c> or <c>image/jpeg</c>.</param>
/// <param name="Width">The picture's width in pixels.</param>
/// <param name="Height">The picture's height in pixels.</param>
/// <param name="ByteCount">How many bytes the stored picture takes, counted in the store's size budget.</param>
/// <param name="CreatedUtc">When it was added.</param>
/// <param name="Caption">The one-line caption the person gave it; null when it has none.</param>
public sealed record PictureView(
    long PictureId, long? CommentId, string MediaType, int Width, int Height, int ByteCount, string CreatedUtc,
    string? Caption = null);

/// <summary>A picture added to or removed from a Proposal.</summary>
/// <param name="ProposalId">The Proposal's id.</param>
/// <param name="PictureId">The picture's number.</param>
/// <param name="Change"><c>added</c> or <c>removed</c>.</param>
/// <param name="Picture">The picture just added; null after a removal.</param>
public sealed record ProposalPictureChangedResponse(string ProposalId, long PictureId, string Change, PictureView? Picture);

/// <summary>A Proposal's pictures, and the bytes of one of them when it was asked for.</summary>
/// <param name="ProposalId">The Proposal's id.</param>
/// <param name="Pictures">Every picture on the Proposal, oldest first.</param>
/// <param name="DataBase64">The bytes of the asked-for picture, Base64; null when none was asked for.</param>
public sealed record ProposalPicturesResponse(
    string ProposalId, IReadOnlyList<PictureView> Pictures, string? DataBase64 = null);

/// <summary>A Source change staged in the pending changes.</summary>
/// <param name="Source">The Source id as the change names it.</param>
/// <param name="DraftName">The pending-changes Draft that now holds the change.</param>
/// <param name="Operations">The operations staged.</param>
/// <param name="Folder">The folder recorded on this machine by the same command; null when none was given.</param>
/// <param name="Diagnostics">What the person should know about the staged Source; null when there is nothing.</param>
public sealed record SourceStageResponse(
    string Source, string DraftName, IReadOnlyList<OperationSummary> Operations,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Folder = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SourceStageDiagnostic>? Diagnostics = null);

/// <summary>A structured note on a staged Source, such as that its path exists only on this machine.</summary>
/// <param name="Code">The stable code, such as <c>source.machine-local-path</c>.</param>
/// <param name="Message">The sentence, with its next step.</param>
/// <param name="Path">The path the note is about.</param>
public sealed record SourceStageDiagnostic(string Code, string Message, string Path);

/// <summary>The stable codes of <see cref="SourceStageDiagnostic"/>.</summary>
public static class SourceStageDiagnosticCodes
{
    /// <summary>The Source path is absolute, so the Source exists only on this machine.</summary>
    public const string MachineLocalPath = "source.machine-local-path";
}

/// <summary>What staging an approval or a clear at Occurrences of a Source did, counted before anything is applied.</summary>
/// <param name="Source">The Source id.</param>
/// <param name="DraftName">The pending Draft the operations were staged in.</param>
/// <param name="Approved">The Occurrences the Draft now approves.</param>
/// <param name="Cleared">The Occurrences the Draft now clears.</param>
/// <param name="Chapters">The chapters those Occurrences are in.</param>
/// <param name="AlreadyApproved">The Occurrences left alone because they already have this analysis.</param>
/// <param name="ApprovedOtherwise">The Occurrences left alone because another analysis is approved there.</param>
/// <param name="Stale">The Occurrences left alone because their earlier approval is stale.</param>
/// <param name="Conflicts">The Occurrences approved while their analysis is Disapproved, which is left as it is.</param>
/// <param name="Operations">The operations staged.</param>
public sealed record SourceApprovalStageResponse(
    string Source, string DraftName, int Approved, int Cleared, int Chapters, int AlreadyApproved,
    int ApprovedOtherwise, int Stale, IReadOnlyList<string> Conflicts, IReadOnlyList<OperationSummary> Operations)
{
    /// <summary>Whether applying these changes also adds the approvals field, because the project does not have it yet.</summary>
    public bool AddsApprovalsField { get; init; }
}
