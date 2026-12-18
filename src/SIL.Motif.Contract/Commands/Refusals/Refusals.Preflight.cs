using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string PreflightUnavailable = "preflight.unavailable";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsPreflight() =>
    [
        Spec(RefusalCodes.PreflightUnavailable, FailureReason.Refused),
    ];
}
