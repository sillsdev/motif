using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsGuideSource() =>
    [
        Spec(RefusalCodes.GuideSourceKindUnknown, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.GuideSourceFieldMissing, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.GuideSourceInvalid, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.GuideSourceExists, FailureReason.Refused, Command("guide source list", Caller("project"))),
        Spec(RefusalCodes.GuideSourceNotFound, FailureReason.NotFound, Command("guide source list", Caller("project"))),
        Spec(RefusalCodes.GuideSourceAmbiguous, FailureReason.Refused, Command("guide source list", Caller("project"))),
        Spec(RefusalCodes.GuideSourceListAmbiguous, FailureReason.Refused, NextStep.PersonStep()),
    ];
}
