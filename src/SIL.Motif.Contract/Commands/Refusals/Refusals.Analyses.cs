using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>An Answer to a change that overturns a person's decision gave no rationale.</summary>
    public const string AnalysisDecisionRationaleRequired = "analysis-decision.rationale-required";

    /// <summary>An Answer named a change or group that the Proposal's newest Trial does not hold.</summary>
    public const string AnalysisDecisionChangeNotInTrial = "analysis-decision.change-not-in-trial";

    /// <summary>The Motif assistant asked to promote; only a person promotes.</summary>
    public const string AnalysisDecisionPromotePersonOnly = "analysis-decision.promote-person-only";

    /// <summary>An agent's compose call would write the default user's evaluation or a Source occurrence approval; approving words is a person's action.</summary>
    public const string ComposeApprovePersonOnly = "compose.approve-person-only";

    /// <summary>An agent's compose call would set or clear a wordform's FieldWorks spelling status; marking a spelling is a person's action.</summary>
    public const string ComposeSpellingPersonOnly = "compose.spelling-person-only";

    /// <summary>A Promote named a change on which the assistant holds no Agent Approval.</summary>
    public const string AnalysisDecisionNothingToPromote = "analysis-decision.nothing-to-promote";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsAnalyses() =>
    [
        Spec(RefusalCodes.AnalysisDecisionRationaleRequired, FailureReason.InvalidArgument),
        Spec(RefusalCodes.AnalysisDecisionChangeNotInTrial, FailureReason.Refused),
        Spec(RefusalCodes.AnalysisDecisionPromotePersonOnly, FailureReason.Refused),
        Spec(RefusalCodes.ComposeApprovePersonOnly, FailureReason.Refused),
        Spec(RefusalCodes.ComposeSpellingPersonOnly, FailureReason.Refused),
        Spec(RefusalCodes.AnalysisDecisionNothingToPromote, FailureReason.Refused),
    ];
}
