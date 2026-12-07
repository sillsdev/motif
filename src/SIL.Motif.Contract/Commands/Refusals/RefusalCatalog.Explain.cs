using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsExplain() =>
    [
        Spec(RefusalCodes.ExplainRequestInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ExplainExpectInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ExplainAllomorphPinUnsupported, FailureReason.Refused),
        Spec(RefusalCodes.ExplainParserUnsupported, FailureReason.Refused),
        Spec(RefusalCodes.ExplainInputRefused, FailureReason.Refused),
        Spec(RefusalCodes.ExplainMalformed, FailureReason.Refused),
        Spec(RefusalCodes.ExplainUnfinished, FailureReason.Refused),
        Spec(RefusalCodes.ExplainVsInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ExplainIncomparable, FailureReason.Refused),
        Spec(RefusalCodes.ExplainMorphemeInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ExplainFormsParserUnsupported, FailureReason.Refused),
        Spec(RefusalCodes.ExplainMorphemeUnresolved, FailureReason.NotFound),
        Spec(RefusalCodes.ExplainMorphemeAmbiguous, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ExplainFormsParserRefused, FailureReason.Refused),
        Spec(RefusalCodes.ExplainFormsMalformed, FailureReason.Refused),
        Spec(RefusalCodes.ExplainFormsUnfinished, FailureReason.Refused),
        Spec(RefusalCodes.ExplainNoReading, FailureReason.NotFound),
        Spec(RefusalCodes.ExplainPathsInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ExplainPathsUnsupported, FailureReason.Refused),
        Spec(RefusalCodes.ExplainPathsCaptureRefused, FailureReason.Refused),
        Spec(RefusalCodes.ExplainPathsMalformed, FailureReason.Refused),
        Spec(RefusalCodes.ExplainPathsCaptureLimit, FailureReason.Refused),
    ];

    private static IEnumerable<string> WindowCodesExplain() =>
    [
        RefusalCodes.ExplainExpectInvalid,
        RefusalCodes.ExplainParserUnsupported,
        RefusalCodes.ExplainInputRefused,
        RefusalCodes.ExplainMalformed,
        RefusalCodes.ExplainUnfinished,
        RefusalCodes.ExplainVsInvalid,
        RefusalCodes.ExplainIncomparable,
        RefusalCodes.ExplainMorphemeInvalid,
        RefusalCodes.ExplainFormsParserUnsupported,
        RefusalCodes.ExplainMorphemeUnresolved,
        RefusalCodes.ExplainMorphemeAmbiguous,
        RefusalCodes.ExplainFormsParserRefused,
        RefusalCodes.ExplainFormsMalformed,
        RefusalCodes.ExplainFormsUnfinished,
        RefusalCodes.ExplainNoReading,
        RefusalCodes.ExplainPathsInvalid,
        RefusalCodes.ExplainPathsUnsupported,
        RefusalCodes.ExplainPathsCaptureRefused,
        RefusalCodes.ExplainPathsMalformed,
        RefusalCodes.ExplainPathsCaptureLimit,
    ];
}
