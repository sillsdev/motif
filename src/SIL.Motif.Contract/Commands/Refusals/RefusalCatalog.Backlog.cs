using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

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
