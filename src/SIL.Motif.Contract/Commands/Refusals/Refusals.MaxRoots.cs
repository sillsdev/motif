using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A stem count outside 1 to 10.</summary>
    public const string MaxRootsInvalidCount = "max-roots.invalid-count";
    /// <summary>The project no longer holds the stem count the intent expected.</summary>
    public const string MaxRootsStale = "max-roots.stale";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsMaxRoots() =>
    [
        Spec(RefusalCodes.MaxRootsInvalidCount, FailureReason.Refused),
        Spec(RefusalCodes.MaxRootsStale, FailureReason.Refused),
    ];
}
