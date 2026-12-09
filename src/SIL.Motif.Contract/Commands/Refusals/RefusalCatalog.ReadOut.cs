using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsReadOut() =>
    [
        Spec(RefusalCodes.ReadOutOutsideAllowedRoots, FailureReason.Refused, NextStep.Repeat()),
        Spec(RefusalCodes.ReadOutNotMotifFile, FailureReason.Refused, NextStep.Repeat()),
        Spec(RefusalCodes.ReadOutIsDirectory, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.ReadOutReservedName, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.ReadOutLedgerUnwritable, FailureReason.Refused, NextStep.Repeat()),
    ];
}
