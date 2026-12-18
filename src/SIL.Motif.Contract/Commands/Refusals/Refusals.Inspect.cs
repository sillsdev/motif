using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>An inspect request named no subject.</summary>
    public const string InspectInvalidRequest = "inspect.invalid-request";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsInspect() =>
    [
        Spec(RefusalCodes.InspectInvalidRequest, FailureReason.InvalidArgument),
    ];
}
