using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string AssessmentStoppedByBudget = "assessment.stopped-by-budget";
    public const string AssessmentCancelled = "assessment.cancelled";
    /// <summary>Previously selected Assessment evidence is no longer retained.</summary>
    public const string AssessmentExpired = "assessment.expired";
    /// <summary>An Assessment's stored evidence could not be read.</summary>
    public const string AssessmentInvalidEvidence = "assessment.invalid-evidence";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsAssessment() =>
    [
        Spec(RefusalCodes.AssessmentCancelled, FailureReason.Cancelled),
        Spec(RefusalCodes.AssessmentStoppedByBudget, FailureReason.StoppedByBudget),
        Spec(RefusalCodes.AssessmentExpired, FailureReason.NotFound),
        Spec(RefusalCodes.AssessmentInvalidEvidence, FailureReason.Refused),
    ];
}
