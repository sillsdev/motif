using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsCategoryEdits() =>
    [
        Spec(RefusalCodes.EditPartOfSpeechParentCycle, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.EditPartOfSpeechParentSameParent, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.SetStemPartOfSpeechByQueryNeedsCondition, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.SetStemPartOfSpeechByQueryMatchesNothing, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.SetStemPartOfSpeechByQueryAlreadyThere, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.SetStemPartOfSpeechByQueryCountDiffers, FailureReason.InvalidArgument, NextStep.Repeat()),
    ];
}
