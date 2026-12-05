using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsAnalyses() =>
    [
        Spec(RefusalCodes.AnalysesEmptyWord, FailureReason.InvalidArgument),
        Spec(RefusalCodes.AnalysisDecisionRationaleRequired, FailureReason.InvalidArgument),
        Spec(RefusalCodes.AnalysisDecisionChangeNotInTrial, FailureReason.Refused),
        Spec(RefusalCodes.AnalysisDecisionEndorsePersonOnly, FailureReason.Refused),
        Spec(RefusalCodes.ComposeApprovePersonOnly, FailureReason.Refused),
        Spec(RefusalCodes.ComposeSpellingPersonOnly, FailureReason.Refused),
        Spec(RefusalCodes.AnalysisDecisionNothingToEndorse, FailureReason.Refused),
    ];
}
