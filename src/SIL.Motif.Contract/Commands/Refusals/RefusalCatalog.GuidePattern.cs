using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsGuidePattern() =>
    [
        Spec(RefusalCodes.GuidePatternInvalid, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.GuidePatternNotFound, FailureReason.NotFound, Command("query guide", Caller("project"))),
        Spec(RefusalCodes.GuidePatternNotYours, FailureReason.Refused, Command("query guide", Caller("project"))),
        Spec(RefusalCodes.GuidePatternApprovedPersonOnly, FailureReason.Refused, Command("query guide", Caller("project"))),
        Spec(RefusalCodes.GuidePatternReasonRequired, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.GuidePatternNothingStale, FailureReason.Refused, Command("query guide", Caller("project"))),
    ];
}
