using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string ActivityLogUnreadable = "activity.log-unreadable";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsActivity() =>
    [
        Spec(RefusalCodes.ActivityLogUnreadable, FailureReason.NotFound),
    ];
}
