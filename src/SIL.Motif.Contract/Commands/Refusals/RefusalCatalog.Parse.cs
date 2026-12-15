using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsParse() =>
    [
        Spec(RefusalCodes.ParseAlreadyRunning, FailureReason.Busy,
            NextStep.Repeat()),
    ];
}
