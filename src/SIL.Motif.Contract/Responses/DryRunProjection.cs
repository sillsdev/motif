using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// The <c>dry-run</c> report: the effects a Proposal would have, read back from a live baseline
/// without mutating it.
/// </summary>
public sealed record DryRunProjection(
    string ProposalId,
    string IntentDigest,
    string BaselineNote,
    IReadOnlyList<EffectView> Effects,
    string EffectDigest,
    string FootprintDigest)
{
    /// <summary>
    /// The digest of the Proposal's Answers, canonically ordered. <c>intentDigest</c> covers the Proposal's grammar operations
    /// only; Answers are excluded from it, so recording one never makes a Trial or Dry Run stale.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AnswersDigest { get; init; }

    /// <summary>The Guide sections this Proposal affects (#1282); null when not asked or not read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GuideSectionsAffected? GuideSections { get; init; }

    /// <summary>The ambiguity patterns this Proposal reaffirms, each with who and why (#1459); null when it reaffirms none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GuideReaffirmations? Reaffirmations { get; init; }

    public SIL.Motif.Contract.Baselines.BaselineToken? Baseline { get; init; }

    public bool EvidenceCurrent { get; init; }

    /// <summary>The Proposal's operations in declared dependency order, with prerequisites named explicitly.</summary>
    public IReadOnlyList<ProposalOperationView> Operations { get; init; } = [];

    /// <summary>Warnings attached to the completed Dry Run.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>The file containing the complete effects list, when one was written.</summary>
    [JsonIgnore]
    public string? EffectsFile { get; init; }

    /// <summary>The operation counts, warnings, project hash and effects-file path for this result.</summary>
    public OperationEffectSummary EffectsSummary => OperationEffectSummary.Create(
        Operations.Select(operation => operation.Kind), Effects.Count, Warnings,
        Baseline?.SemanticSnapshotDigest, effectsFile: EffectsFile) with
    {
        KeptApart = KeptApartSummary.From(Effects.SelectMany(effect => KeptApartPair.FromPreview(effect.Preview)).ToArray()),
    };
}

/// <summary>Stable openings and phrases of Dry Run warnings that later readers, such as a Trial's stop report, look for.</summary>
public static class DryRunWarningMarkers
{
    /// <summary>Appears in the warning for a phonological rule whose alpha variables range over many feature values.</summary>
    public const string AlphaRuleExpansion = "alpha variable(s) over";

    /// <summary>Opens the warning for a Text deletion: only a person may Apply it, and what goes with the Text.</summary>
    public const string TextDeletion = "dry-run.text-delete";

    /// <summary>
    /// Opens the warning for an entry merge that keeps equal-text forms apart. It is the first coded Dry Run warning: the
    /// <c>dry-run.*</c> codes mirror the <c>compose.*</c> advisory codes, so a later coded warning follows this family.
    /// </summary>
    public const string KeptApart = "dry-run.kept-apart";

    /// <summary>
    /// Opens the warning for two alternate forms of one affix entry with equal constraints and several environments each, where
    /// the later form is blocked in at least one environment. The effect's payload carries this code with <c>entry</c>, <c>blocked</c>,
    /// <c>blockedId</c>, <c>blockedBy</c>, <c>blockedById</c>, <c>cause</c> and <c>nextSteps</c> (runnable commands).
    /// </summary>
    public const string AlternateFormBlocked = "dry-run.alternate-form-blocked";

    /// <summary>Opens the warning for removed segments that hold a translation, a note or a chosen analysis.</summary>
    public const string RemovedSegmentWork = "dry-run.removed-segment-work";

    /// <summary>A kept sentence loses a word choice, or a text tag or chart cell is removed.</summary>
    public const string RemovedWordWork = "dry-run.removed-word-work";
}
