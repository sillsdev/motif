using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A workset request has a cap, sample size or hypothesis id that cannot be used.</summary>
    public const string WorksetRequestInvalid = "workset.request-invalid";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsWorkset() =>
    [
        Spec(RefusalCodes.WorksetRequestInvalid, FailureReason.InvalidArgument),
    ];
}
