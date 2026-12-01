using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsFormsTransduce() =>
    [
        Spec(RefusalCodes.FormsTransduceRequestInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.FormsTransduceUnknownConverter, FailureReason.InvalidArgument),
        Spec(RefusalCodes.FormsTransduceRulesInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.FormsTransduceWritingSystemMissing, FailureReason.NotFound),
    ];
}
