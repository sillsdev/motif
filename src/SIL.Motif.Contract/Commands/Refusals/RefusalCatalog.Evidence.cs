using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsEvidence() =>
    [
        Spec(RefusalCodes.EvidenceUnknownTier, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.EvidenceOutUnwritable, FailureReason.InvalidArgument),
        Spec(RefusalCodes.EvidenceMissing, FailureReason.Refused),
        Spec(RefusalCodes.EvidenceWrongTarget, FailureReason.Refused),
        Spec(RefusalCodes.EvidenceFormInvalid, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.EvidenceGuideMissing, FailureReason.InvalidArgument, Command("guide list", Caller("project"))),
        Spec(RefusalCodes.EvidenceGuideUnresolved, FailureReason.NotFound, Command("guide list", Caller("project"))),
        Spec(RefusalCodes.EvidenceSourceMissing, FailureReason.Refused, Command("guide source list", Caller("project"))),
        Spec(RefusalCodes.EvidenceNotYours, FailureReason.Refused, Command("wordform expect list", Caller("project"))),
        Spec(RefusalCodes.EvidenceFileInvalid, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.EvidenceTrialUnavailable, FailureReason.NotFound, Command("trial", Caller("project"))),
        Spec(RefusalCodes.EvidenceTrialStale, FailureReason.Refused, Command("trial", Caller("project"))),
        Spec(RefusalCodes.EvidenceTrialReadingMissing, FailureReason.Refused, NextStep.Repeat()),
    ];
}
