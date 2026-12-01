using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>The applied-change-log entry an Apply just wrote (or found already present), for display.</summary>
public sealed record AppliedLogEntrySummary(
    string ProposalId, string TimestampUtc, string User, string IntentDigest,
    string Mode = "person", string Message = "");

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
        OperationKinds, Effects.Count, Warnings, effectsFile: EffectsFile);
}

/// <summary>What Apply did with the Trial's after-evidence so the next Trial can reuse it.</summary>
/// <param name="Bound">True when the evidence was bound as the next before-evidence.</param>
/// <param name="Words">The words the bound evidence covers.</param>
/// <param name="LimitMs">The per-word time limit the bound evidence was parsed under.</param>
/// <param name="AssessmentId">The bound assessment.</param>
/// <param name="Reason">Why nothing was bound; null when bound.</param>
public sealed record BeforeEvidenceReport(
    [property: JsonPropertyName("bound")] bool Bound,
    [property: JsonPropertyName("words"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Words = null,
    [property: JsonPropertyName("limitMs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? LimitMs = null,
    [property: JsonPropertyName("assessmentId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AssessmentId = null,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null)
{
    public static BeforeEvidenceReport Unbound(string reason) => new(false, Reason: reason);
}
