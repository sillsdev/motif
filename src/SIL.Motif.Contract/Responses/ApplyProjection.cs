using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>The applied-change-log entry an Apply just wrote (or found already present), for display.</summary>
public sealed record AppliedLogEntrySummary(
    string ProposalId, string TimestampUtc, string User, string IntentDigest,
    string Mode, string Message);

/// <summary>
/// The <c>apply</c> report: whether the Proposal actually mutated the project (idempotent no-op
/// otherwise), the resulting effects, and the applied-change-log entry it is recorded under. Cited operation rows
/// are read from the Applied Proposal's provenance and are absent when no operation cites a source, pinned by
/// <c>Citations_ListsEveryAppliedOperationWithItsSource_AndCanListOnlyTheUncitedOnes</c>.
/// </summary>
public sealed record ApplyProjection(
    string ProposalId,
    bool AlreadyApplied,
    string ResultNote,
    IReadOnlyList<EffectView> Effects,
    string EffectDigest,
    AppliedLogEntrySummary AppliedLogEntry,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReadinessProjection? Readiness = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CitedOperationRow>? Citations = null)
{
    /// <summary>Whether the Trial's after-evidence was bound as the next before-evidence, and why not when it was not.</summary>
    [JsonPropertyName("beforeEvidence"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BeforeEvidenceReport? BeforeEvidence { get; init; }

    /// <summary>
    /// The lost words an Autonomous Apply let through because the Trial's report declared them as intended losses;
    /// absent when none were declared.
    /// </summary>
    [JsonPropertyName("waivedLosses"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? WaivedLosses { get; init; }

    /// <summary>
    /// The declared sets an Autonomous Apply used, read from the gate Trial's saved report and never from Apply's own flags;
    /// absent when the Trial declared none.
    /// </summary>
    [JsonPropertyName("declaredSets"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeclaredSetsEcho? DeclaredSets { get; init; }

    /// <summary>Whether Apply wrote its pre-Apply restore point beside the project, and why not when it did not.</summary>
    [JsonPropertyName("restorePoint"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RestorePointReport? RestorePoint { get; init; }

    /// <summary>The operation kinds in the applied Proposal.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> OperationKinds { get; init; } = [];

    /// <summary>Warnings reported with the applied effects.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>The file containing the complete effects list, when one was written.</summary>
    [JsonIgnore]
    public string? EffectsFile { get; init; }

    /// <summary>The operation counts, warning previews and effects-file path for this result.</summary>
    public OperationEffectSummary EffectsSummary => OperationEffectSummary.Create(
        OperationKinds, Effects.Count, Warnings, effectsFile: EffectsFile,
        effectComposers: Effects.Select(effect => effect.Composer));
}

/// <summary>What Apply did with the Trial's after-evidence so the next Trial can reuse it.</summary>
/// <param name="Bound">True when the evidence was bound as the next before-evidence.</param>
/// <param name="Words">The words the bound evidence covers.</param>
/// <param name="LimitMs">The per-word time limit the bound evidence was parsed under.</param>
/// <param name="AssessmentId">The bound assessment.</param>
/// <param name="Reason">Why nothing was bound; null when bound.</param>
/// <param name="Unbound">The Trial's runs that were not bound, each with why; null when every run was bound.</param>
public sealed record BeforeEvidenceReport(
    [property: JsonPropertyName("bound")] bool Bound,
    [property: JsonPropertyName("words"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Words = null,
    [property: JsonPropertyName("limitMs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? LimitMs = null,
    [property: JsonPropertyName("assessmentId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AssessmentId = null,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null,
    [property: JsonPropertyName("unbound"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<UnboundBeforeRun>? Unbound = null)
{
    public static BeforeEvidenceReport NotBound(string reason) => new(false, Reason: reason);

    /// <summary>True when the Apply had no Trial evidence to keep, so nothing was lost by not binding.</summary>
    [JsonIgnore]
    public bool NoTrial { get; init; }
}

/// <summary>What Apply wrote to the project's restore point folder, or why it did not.</summary>
/// <param name="Written">True when the restore point for this Apply was promoted into place.</param>
/// <param name="Id">The restore point folder name (<c>rp-*</c>); null when not written.</param>
/// <param name="ProposalId">The canonical Proposal id the restore point belongs to; null when not written.</param>
/// <param name="Schema">The store schema version recorded in the restore point; null when not written.</param>
/// <param name="Bytes">The combined size in bytes of the restore point's project copy and rows database; null when not written.</param>
/// <param name="Reason">Why no restore point was written; null when written.</param>
public sealed record RestorePointReport(
    [property: JsonPropertyName("written")] bool Written,
    [property: JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Id = null,
    [property: JsonPropertyName("proposalId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProposalId = null,
    [property: JsonPropertyName("schema"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Schema = null,
    [property: JsonPropertyName("bytes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Bytes = null,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null)
{
    /// <summary>Builds a report stating why no restore point was written.</summary>
    public static RestorePointReport NotWritten(string reason) => new(false, Reason: reason);
}

/// <summary>One of the Trial's runs that the Apply did not bind.</summary>
/// <param name="AssessmentId">The run's assessment.</param>
/// <param name="Words">The words that run covers; null when the run is no longer stored.</param>
/// <param name="Reason">Why it was not bound.</param>
public sealed record UnboundBeforeRun(
    [property: JsonPropertyName("assessmentId")] string AssessmentId,
    [property: JsonPropertyName("words"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Words,
    [property: JsonPropertyName("reason")] string Reason);

/// <summary>The declared sets an Apply used, as recorded on the gate Trial, with a digest over them.</summary>
/// <param name="ReportId">The saved Trial report whose gate was judged.</param>
/// <param name="ReportDigest">That report's digest.</param>
/// <param name="ExpectedLosses">The words declared as intended losses.</param>
/// <param name="GoldDoubled">The gold words declared as allowed to gain a Reading, each as the word, a tab and the reason.</param>
/// <param name="ExpectedCapped">The declared words that stopped on a parser budget (work limit, memory limit or compound depth) and were let through (expected-capped).</param>
/// <param name="ExpectedOpen">The words declared as meant to stay without a reading, each as the word, a tab and the reason; null when none.</param>
/// <param name="ExpectedWork">The declared reason for parser work above the limit; null when nothing needed one.</param>
/// <param name="LostReadings">The declared causes of lost gold-word readings, each with its number of words; null when none.</param>
/// <param name="ExpectedSplitListed">The declared reason for new second readings that split a listed word; null when nothing needed one.</param>
/// <param name="Digest">A digest of the report digest and every declared set; the same value is saved in the Receipt.</param>
/// <param name="LaterDeclarations">What was declared after the Trial finished, and by whom; null when nothing was.</param>
public sealed record DeclaredSetsEcho(string ReportId, string ReportDigest, IReadOnlyList<string> ExpectedLosses,
    IReadOnlyList<string> GoldDoubled, IReadOnlyList<string> ExpectedCapped, string Digest,
    IReadOnlyList<SIL.Motif.Contract.Review.TrialLaterDeclaration>? LaterDeclarations = null,
    IReadOnlyList<string>? ExpectedOpen = null, string? ExpectedWork = null,
    IReadOnlyList<SIL.Motif.Contract.Review.TrialLostCause>? LostReadings = null,
    string? ExpectedSplitListed = null);
