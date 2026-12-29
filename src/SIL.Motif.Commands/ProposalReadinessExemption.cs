using System.Collections.Generic;
using System.Linq;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;

namespace SIL.Motif.Commands;

/// <summary>Why a bound Dry Run shows that a Proposal needs no Assessment, or null when it needs one.</summary>
internal static class ProposalReadinessExemption
{
    public static string? For(Proposal content, IReadOnlyList<ExpectedEffect> expected,
        System.Func<OperationEnvelope, bool>? isGdrTitle = null)
    {
        // What a Dry Run lists only for a person to see never decides whether the parser must measure the change.
        var effects = expected.Where(effect => !IsReportOnly(effect)).ToArray();
        return JudgmentOnlyProposalReadiness.ExemptionFor(content, effects) ??
            ProseOnlyProposalReadiness.ExemptionFor(content, effects, isGdrTitle) ??
            SourceOnlyProposalReadiness.ExemptionFor(content, effects) ??
            WritingSystemAddOnlyReadiness.ExemptionFor(content, effects) ??
            (ActiveParserOnlyProposal.Matches(content.Operations) ? ActiveParserOnlyProposal.ExemptionReason : null);
    }

    private static bool IsReportOnly(ExpectedEffect effect) =>
        effect.Field is RemovedObjectViews.Field or RemovedSegmentViews.Field or ParagraphAnnotationViews.LostWordChoices or
            ParagraphAnnotationViews.RemovedTextTags or ParagraphAnnotationViews.RemovedChartCells or
            ParagraphAnnotationViews.ChangedTextTags or ParagraphAnnotationViews.ChangedChartCells ||
        effect.Field == ExpectedEffect.WarningField && effect.After.TryGetValue("warning", out var warning) &&
        (warning.StartsWith(DryRunWarningMarkers.RemovedSegmentWork, System.StringComparison.Ordinal) ||
            warning.StartsWith(DryRunWarningMarkers.RemovedWordWork, System.StringComparison.Ordinal) ||
            warning.StartsWith(DryRunWarningMarkers.TextDeletion, System.StringComparison.Ordinal));
}
