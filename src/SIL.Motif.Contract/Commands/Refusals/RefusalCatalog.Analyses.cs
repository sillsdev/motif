using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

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
