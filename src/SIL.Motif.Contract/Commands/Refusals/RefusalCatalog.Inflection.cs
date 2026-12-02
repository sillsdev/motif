using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsInflection() =>
    [
        Spec(RefusalCodes.InflectionStemNameOnAffix, FailureReason.Refused),
        Spec(RefusalCodes.InflectionStemNameWrongCategory, FailureReason.Refused),
        Spec(RefusalCodes.InflectionUnknownCategory, FailureReason.Refused),
        Spec(RefusalCodes.InflectionUnknownFeature, FailureReason.Refused),
        Spec(RefusalCodes.InflectionUnknownFeatureValue, FailureReason.Refused),
        Spec(RefusalCodes.InflectionUnknownStemName, FailureReason.Refused),
    ];
}
