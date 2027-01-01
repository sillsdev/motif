using System;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using System.Collections.Generic;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Model.AppliedLog;
using SIL.Motif.Model.Effects;

namespace SIL.Motif.Model.Receipts;

/// <summary>One record file of an applied record-import Proposal, with the record's base digest as the saved project held it right after Apply.</summary>
/// <param name="Sha256">The sha256 of the file text the Proposal was made from, lower-case hex.</param>
/// <param name="Record">The canonical id of the record the file edits.</param>
/// <param name="Post">The base digest of a fresh export of that record after the Apply was saved.</param>
public sealed record AppliedRecordFile(
    [property: System.Text.Json.Serialization.JsonPropertyName("sha256")] string Sha256,
    [property: System.Text.Json.Serialization.JsonPropertyName("record")] string Record,
    [property: System.Text.Json.Serialization.JsonPropertyName("post")] string Post);

/// <summary>The objects one composer changed in an Apply, kept in the Receipt so "which changes did this verb make" outlives the Draft.</summary>
/// <param name="Composer">The composer's recorded name; <c>unknown</c> for effects no composer recorded.</param>
/// <param name="ChangeIds">The pending changes the composer recorded for these effects, in order.</param>
/// <param name="ObjectIds">The canonical ids of the objects it changed, in the order the Apply made them.</param>
public sealed record AppliedComposer(string Composer, IReadOnlyList<string> ChangeIds, IReadOnlyList<string> ObjectIds);

/// <summary>The Proposal's Trial as it stood when Apply ran, kept in the Receipt because Apply releases the Trial jobs.</summary>
/// <param name="JobId">The Trial's job id.</param>
/// <param name="Standing">Where the Trial stood.</param>
/// <param name="Reason">Why it needed another try; null otherwise.</param>
/// <param name="Gate">The Trial report's gate, as <c>gate.state</c> writes it; null when the Trial had no report.</param>
/// <param name="CompletedUtc">When the Trial finished; null when it had not.</param>
public sealed record AppliedTrial(
    string JobId,
    [property: System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<TrialStandingKind>))]
    TrialStandingKind Standing,
    [property: System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<TrialStaleReason>))]
    TrialStaleReason? Reason,
    string? Gate,
    DateTimeOffset? CompletedUtc);

/// <summary>
/// The result of <c>ProposalApplier.Apply</c>: a minimal slice of the full Application Receipt,
/// which is emitted only after all operations, read-back, and invariant validation succeed and the
/// unit of work commits. Stage D populates exactly these fields; later stages add per-operation
/// outcomes, canonical-ID-to-storage-GUID mappings, and accepted-warnings/version-matrix fields to
/// this same record.
/// </summary>
/// <param name="ProposalId">The Proposal's stable, frozen id (see "Proposal identity vs content digest").</param>
/// <param name="IntentDigest">
/// The full <c>sha256:</c>-prefixed intent digest of the Proposal applied to the project. The
/// <see cref="AppliedLogEntry"/> stores the same digest without the prefix.
/// </param>
/// <param name="AlreadyApplied">
/// <c>true</c> when <see cref="ProposalId"/> was already present in the applied-change log: Apply
/// did nothing. This is the log's idempotence check — presence of a Proposal's GUID means Motif
/// already applied it at some point; it does not mean that apply's effects are still present, only
/// that this apply call is a no-op.
/// </param>
/// <param name="BaselineNote">
/// Human-readable description of the footprint-scoped baseline the effects were read back
/// against, or (when <see cref="AlreadyApplied"/>) a note that no baseline was read because the
/// idempotence check short-circuited before any unit of work opened.
/// </param>
/// <param name="ResultNote">
/// Human-readable summary of what was applied, or that the same content was already applied.
/// </param>
/// <param name="ActualEffects">
/// The actual effect closure: the observed effects, read back from LibLCM after commit — as
/// distinct from an DryRun's expected effects. Empty when <see cref="AlreadyApplied"/>, because
/// no mutation happened.
/// </param>
/// <param name="EffectDigest"><see cref="ExpectedEffectSetDigest.Compute"/> over <see cref="ActualEffects"/>.</param>
/// <param name="AppliedLogEntry">
/// The applied-change-log entry this Proposal is recorded under: the one just written (a fresh
/// apply) or the one found already present (<see cref="AlreadyApplied"/>).
/// </param>
public sealed record Receipt(
    CanonicalId ProposalId,
    string IntentDigest,
    bool AlreadyApplied,
    string BaselineNote,
    string ResultNote,
    IReadOnlyList<ExpectedEffect> ActualEffects,
    string EffectDigest,
    AppliedLogEntry AppliedLogEntry)
{
    /// <summary>
    /// The edited record files of a record-import Proposal and the digest each record had once the Apply was saved, so a
    /// later import of the same file text can tell its edits were already applied. Null for any other Proposal.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("recordFiles")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AppliedRecordFile>? RecordFiles { get; init; }

    /// <summary>
    /// The composers whose operations made the effects, with the objects each changed. It is provenance: no digest covers it,
    /// and a Receipt recorded before composers were kept has none, which reads as <c>unknown</c>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AppliedComposer>? Composers { get; init; }

    /// <summary>The Trial gate losses an Autonomous Apply let through as declared intended; null when it waived none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TrialGateWaiver? TrialGateWaiver { get; init; }

    /// <summary>
    /// When the Proposal's first Trial job was created, kept here because Apply releases the Trial jobs; null for a Proposal
    /// applied without a Trial, and for a Receipt recorded before this was kept.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("firstTrialUtc")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FirstTrialUtc { get; init; }

    /// <summary>The Trial as it stood at this Apply; null for a Proposal applied without a Trial.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("trial")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AppliedTrial? Trial { get; init; }

    /// <summary>What <c>--force</c> went past; null when the Apply was not forced, and on an older Receipt.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("forced")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Responses.AppliedForce? Forced { get; init; }

    /// <summary>How the Proposal was applied: <c>person</c>, <c>autonomous</c>, or <c>unknown</c> for legacy entries without a mode.</summary>
    public string Mode => AppliedLogEntry.Mode;

    /// <summary>The message recorded with the Apply: the person's, or the Proposal's label by default.</summary>
    public string Message => AppliedLogEntry.Description;
}

/// <summary>
/// The intended losses an Autonomous Apply let through, and the saved Trial report whose gate it judged.
/// </summary>
/// <param name="ReportId">The report the gate was read from; Apply releases that report afterwards, so it names a record that no longer exists.</param>
/// <param name="ReportDigest">That report's digest.</param>
/// <param name="Losses">Each waived word.</param>
/// <param name="GoldDoubled">The gold words declared as allowed to gain a Reading, each as the word, a tab and the reason; null when none.</param>
/// <param name="DeclaredSetsDigest">A digest of the report digest and every declared set the Apply used, so a lane can check them.</param>
/// <param name="ExpectedCapped">The declared words that stopped on a parser budget (work limit, memory limit or compound depth) and were let through (expected-capped); null when none.</param>
/// <param name="LaterDeclarations">What was declared after the Trial finished, and by whom; null when nothing was.</param>
/// <param name="ExpectedOpen">The words declared as meant to stay without a reading, each as the word, a tab and the reason; null when none.</param>
/// <param name="ExpectedWork">The declared reason for parser work above the limit; null when nothing needed one.</param>
/// <param name="LostReadings">The declared causes of lost gold-word readings, each with its number of words; null when none.</param>
/// <param name="ExpectedSplitListed">The declared reason for new second readings that split a listed word; null when nothing needed one.</param>
public sealed record TrialGateWaiver(string ReportId, string ReportDigest, IReadOnlyList<WaivedLoss> Losses,
    IReadOnlyList<string>? GoldDoubled = null, string? DeclaredSetsDigest = null, IReadOnlyList<string>? ExpectedCapped = null,
    IReadOnlyList<TrialLaterDeclaration>? LaterDeclarations = null, IReadOnlyList<string>? ExpectedOpen = null,
    string? ExpectedWork = null, IReadOnlyList<SIL.Motif.Contract.Review.TrialLostCause>? LostReadings = null,
    string? ExpectedSplitListed = null);

/// <summary>One waived word: when it was declared, what was named and which Readings the Trial saw it lose.</summary>
/// <param name="Word">The waived word.</param>
/// <param name="Source"><c>start-time</c> when the Trial was queued with it, <c>after-trial</c> when declared on the saved Trial.</param>
/// <param name="DeclaredUtc">When an after-trial declaration was first made; null for a start-time word.</param>
/// <param name="AnalysisIds">The analysis ids the declaration named; empty for a whole-word waiver.</param>
/// <param name="LostReadingIds">The Reading identities the Trial's retained rows show the word losing.</param>
public sealed record WaivedLoss(string Word, string Source, string? DeclaredUtc,
    IReadOnlyList<string> AnalysisIds, IReadOnlyList<string> LostReadingIds);
