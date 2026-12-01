using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsInventory() =>
    [
        Spec(RefusalCodes.InventoryUnknownKind, FailureReason.InvalidArgument),
        Spec(RefusalCodes.InventoryBaselineUnavailable, FailureReason.StoreInconsistent),
    ];
}
