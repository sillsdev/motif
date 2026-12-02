using System.Collections.Generic;
using System.Linq;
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

    /// <summary>
    /// The declared sets an Autonomous Apply used, read from the gate Trial's saved report and never from Apply's own flags;
    /// absent when the Trial declared none.
    /// </summary>
    [JsonPropertyName("declaredSets"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeclaredSetsEcho? DeclaredSets { get; init; }

    /// <summary>Whether the applied grammar is the grammar the Trial measured; absent when the Apply had no Trial after-evidence.</summary>
    [JsonPropertyName("parity"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GrammarParityReport? Parity { get; init; }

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
public sealed record BeforeEvidenceReport(
    [property: JsonPropertyName("bound")] bool Bound,
    [property: JsonPropertyName("words"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Words = null,
    [property: JsonPropertyName("limitMs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? LimitMs = null,
    [property: JsonPropertyName("assessmentId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AssessmentId = null,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null)
{
    public static BeforeEvidenceReport Unbound(string reason) => new(false, Reason: reason);
}

/// <summary>
/// The applied project's grammar semantic digest beside the one the Trial's after-side grammar had. Equal digests mean
/// the Trial's after-evidence is the live project's evidence, with no re-parse.
/// </summary>
/// <param name="TrialGrammarDigest">The semantic digest of the grammar the Trial parsed; null when it could not be read.</param>
/// <param name="AppliedGrammarDigest">The semantic digest of the applied project.</param>
/// <param name="Equal">True when both digests are present and the same.</param>
/// <param name="Reason">Why the Trial's digest could not be measured; null otherwise.</param>
/// <param name="DifferingObjects">Canonical ids that differ, at most 20, when the digests differ and the walk was cheap.</param>
public sealed record GrammarParityReport(
    [property: JsonPropertyName("trialGrammarDigest"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? TrialGrammarDigest,
    [property: JsonPropertyName("appliedGrammarDigest"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? AppliedGrammarDigest,
    [property: JsonPropertyName("equal")] bool Equal,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null,
    [property: JsonPropertyName("differingObjects"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? DifferingObjects = null)
{
    /// <summary>The most differing objects listed.</summary>
    public const int ObjectLimit = 20;

    /// <summary>What an equal digest does not prove, so a consumer does not read equality as more than it is.</summary>
    [JsonPropertyName("excluded")]
    public IReadOnlyList<string> Excluded { get; init; } = ExcludedFromDigest;

    /// <summary>Inputs outside the semantic digest: the parser build, its limits, and writing-system data the parser does not read.</summary>
    public static readonly IReadOnlyList<string> ExcludedFromDigest =
    [
        "parser-binary-and-version",
        "parse-time-and-work-limits",
        "writing-system-ldml-other-than-character-sets-and-list-order",
        "files-outside-the-project-model",
    ];
}

/// <summary>The declared sets an Apply used, as recorded on the gate Trial, with a digest over them.</summary>
/// <param name="ReportId">The saved Trial report whose gate was judged.</param>
/// <param name="ReportDigest">That report's digest.</param>
/// <param name="ExpectedLosses">The words declared as intended losses.</param>
/// <param name="GoldDoubled">The gold words declared as allowed to gain a Reading, each as the word, a tab and the reason.</param>
/// <param name="ExpectedCapped">The declared words that stopped at the parser work limit and were let through (expected-capped).</param>
/// <param name="Digest">A digest of the report digest and every declared set; the same value is saved in the Receipt.</param>
public sealed record DeclaredSetsEcho(string ReportId, string ReportDigest, IReadOnlyList<string> ExpectedLosses,
    IReadOnlyList<string> GoldDoubled, IReadOnlyList<string> ExpectedCapped, string Digest);
