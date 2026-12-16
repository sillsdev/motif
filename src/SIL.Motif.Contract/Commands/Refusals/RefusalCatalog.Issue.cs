using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsIssue() =>
    [
        Spec(RefusalCodes.IssueAmbiguous, FailureReason.Refused),
        Spec(RefusalCodes.IssueInvalid, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.IssueNotFound, FailureReason.NotFound, Command("issue list", Caller("project"))),
        Spec(RefusalCodes.IssueCycle, FailureReason.Refused, Command("issue list", Caller("project"))),
        Spec(RefusalCodes.IssueCloseOutcomeRequired, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.IssueParentOpenChild, FailureReason.Refused, Command("issue list", Caller("project"))),
        Spec(RefusalCodes.IssueAlreadyClosed, FailureReason.Refused, Command("issue add", Caller("project"))),
        Spec(RefusalCodes.IssueNotYours, FailureReason.Refused, Command("issue list", Caller("project"))),
        Spec(RefusalCodes.IssueInterpretationRequired, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.IssueValueHasLineBreak, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.IssueDataMalformed, FailureReason.Refused),
        Spec(RefusalCodes.IssueSchemaMissing, FailureReason.Refused, Command("project initialize", Caller("project"))),
    ];
}
