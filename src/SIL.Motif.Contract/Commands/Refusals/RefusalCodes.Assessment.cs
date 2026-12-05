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
