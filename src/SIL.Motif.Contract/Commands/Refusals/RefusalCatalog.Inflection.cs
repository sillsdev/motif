using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsInflection() =>
    [
        Spec(RefusalCodes.InflectionAffixOutsideStemName, FailureReason.Refused),
        Spec(RefusalCodes.InflectionAffixConflictsWithStem, FailureReason.Refused),
        Spec(RefusalCodes.InflectionAllomorphWithoutEntry, FailureReason.Refused),
        Spec(RefusalCodes.InflectionEntryWithoutStemCategory, FailureReason.Refused),
        Spec(RefusalCodes.InflectionFeatureConflict, FailureReason.Refused),
        Spec(RefusalCodes.InflectionRepeatedAllomorph, FailureReason.Refused),
        Spec(RefusalCodes.InflectionRepeatedFeature, FailureReason.Refused),
        Spec(RefusalCodes.InflectionSlotCopySourceWrongCategory, FailureReason.Refused, Command("query objects", Caller("project"))),
        Spec(RefusalCodes.InflectionStemNameChanged, FailureReason.Refused, Command("query objects", Caller("project"))),
        Spec(RefusalCodes.InflectionStemNameConflict, FailureReason.Refused),
        Spec(RefusalCodes.InflectionStemNameInUse, FailureReason.Refused, Command("query objects", Caller("project"))),
        Spec(RefusalCodes.InflectionStemNameRegionInvalid, FailureReason.Refused, Command("query objects", Caller("project"))),
        Spec(RefusalCodes.InflectionStemNameOnAffix, FailureReason.Refused),
        Spec(RefusalCodes.InflectionStemNameWrongCategory, FailureReason.Refused, NextStep.Repeat()),
        Spec(RefusalCodes.InflectionUnknownAffixMsa, FailureReason.Refused),
        Spec(RefusalCodes.InflectionUnknownAllomorph, FailureReason.Refused),
        Spec(RefusalCodes.InflectionUnknownCategory, FailureReason.Refused),
        Spec(RefusalCodes.InflectionUnknownFeature, FailureReason.Refused),
        Spec(RefusalCodes.InflectionUnknownFeatureValue, FailureReason.Refused),
        Spec(RefusalCodes.InflectionUnknownStemName, FailureReason.Refused, NextStep.Repeat()),
    ];
}
