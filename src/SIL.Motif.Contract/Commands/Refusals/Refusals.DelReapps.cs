using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A deletion-reapplication count outside 0 to 10.</summary>
    public const string DelReappsInvalidCount = "del-reapps.invalid-count";
    /// <summary>The project no longer holds the deletion-reapplication count the intent expected.</summary>
    public const string DelReappsStale = "del-reapps.stale";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsDelReapps() =>
    [
        Spec(RefusalCodes.DelReappsInvalidCount, FailureReason.Refused),
        Spec(RefusalCodes.DelReappsStale, FailureReason.Refused),
    ];
}
