using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string BaselineBusy = "baseline.busy";
    public const string BaselineCopyUnloadable = "baseline.copy-unloadable";
    public const string BaselineOwnedRootViolation = "baseline.owned-root-violation";
    public const string BaselineNewerLayout = "baseline.newer-layout";
    public const string BaselineSourceIncomplete = "baseline.source-incomplete";
    public const string BaselineTextWordsUnreadable = "baseline.text-words-unreadable";
    /// <summary>A command that needs a Baseline found none for the project.</summary>
    public const string BaselineMissing = "baseline.missing";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsBaseline() =>
    [
        Spec(RefusalCodes.BaselineBusy, FailureReason.Busy),
        Spec(RefusalCodes.BaselineCopyUnloadable, FailureReason.InvalidArgument),
        Spec(RefusalCodes.BaselineOwnedRootViolation, FailureReason.StoreInconsistent),
        Spec(RefusalCodes.BaselineNewerLayout, FailureReason.Refused),
        Spec(RefusalCodes.BaselineSourceIncomplete, FailureReason.InvalidArgument),
        Spec(RefusalCodes.BaselineTextWordsUnreadable, FailureReason.StoreInconsistent),
        Spec(RefusalCodes.BaselineMissing, FailureReason.NotFound,
            Command("baseline capture", Caller("project"))),
    ];
}
