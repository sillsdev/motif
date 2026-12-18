using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string BacklogInvalid = "backlog.invalid";
    /// <summary>The Backlog export is larger than a reply may be; it goes to a file with <c>--out</c>.</summary>
    public const string BacklogExportOverBudget = "backlog.export-over-budget";
    public const string BacklogNotFound = "backlog.not-found";
    public const string BacklogCycle = "backlog.cycle";
    public const string BacklogCloseOutcomeRequired = "backlog.close-outcome-required";
    public const string BacklogParentOpenChild = "backlog.parent-open-child";
    public const string BacklogAlreadyClosed = "backlog.already-closed";
    public const string BacklogNotYours = "backlog.not-yours";
    public const string BacklogLabelUnknown = "backlog.label-unknown";
    public const string BacklogIdConflict = "backlog.id-conflict";
    public const string BacklogFileInvalid = "backlog.file-invalid";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsBacklog() =>
    [
        Spec(RefusalCodes.BacklogInvalid, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.BacklogExportOverBudget, FailureReason.Refused),
        Spec(RefusalCodes.BacklogNotFound, FailureReason.NotFound, Command("backlog list", Caller("project"))),
        Spec(RefusalCodes.BacklogCycle, FailureReason.Refused, Command("backlog list", Caller("project"))),
        Spec(RefusalCodes.BacklogCloseOutcomeRequired, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.BacklogParentOpenChild, FailureReason.Refused, Command("backlog list", Caller("project"))),
        Spec(RefusalCodes.BacklogAlreadyClosed, FailureReason.Refused, Command("backlog add", Caller("project"))),
        Spec(RefusalCodes.BacklogNotYours, FailureReason.Refused, Command("backlog list", Caller("project"))),
        Spec(RefusalCodes.BacklogLabelUnknown, FailureReason.InvalidArgument, Command("backlog label define", Caller("project"))),
        Spec(RefusalCodes.BacklogIdConflict, FailureReason.Refused, Command("backlog list", Caller("project"))),
        Spec(RefusalCodes.BacklogFileInvalid, FailureReason.InvalidArgument, NextStep.Repeat()),
    ];
}
