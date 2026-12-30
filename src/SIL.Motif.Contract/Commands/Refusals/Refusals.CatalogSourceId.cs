using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The target id is missing, unknown, or not a supported class for CatalogSourceId.</summary>
    public const string CatalogSourceIdInvalidTarget = "catalog-source-id.invalid-target";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsCatalogSourceId() =>
    [
        Spec(RefusalCodes.CatalogSourceIdInvalidTarget, FailureReason.InvalidArgument),
    ];
}
