using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The machine store of Known projects could not be read consistently.</summary>
    public const string MachineStoreInconsistent = "machine-store.inconsistent";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsMachineStore() =>
    [
        Spec(RefusalCodes.MachineStoreInconsistent, FailureReason.StoreInconsistent),
    ];
}
