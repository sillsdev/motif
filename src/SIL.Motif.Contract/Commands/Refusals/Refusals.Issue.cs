using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>Two issue records hold the number the request named, so it names no one issue until a renumber.</summary>
    public const string IssueAmbiguous = "issue.ambiguous";
    public const string IssueInvalid = "issue.invalid";
    public const string IssueNotFound = "issue.not-found";
    public const string IssueCycle = "issue.cycle";
    public const string IssueCloseOutcomeRequired = "issue.close-outcome-required";
    public const string IssueParentOpenChild = "issue.parent-open-child";
    public const string IssueAlreadyClosed = "issue.already-closed";
    public const string IssueNotYours = "issue.not-yours";
    /// <summary>The number an add asked for is already held.</summary>
    public const string IssueNumberTaken = "issue.number-taken";
    /// <summary>An agent's write names no interpretation: how it read the request and what it did.</summary>
    public const string IssueInterpretationRequired = "issue.interpretation-required";
    /// <summary>A value an issue's data block would hold has a line break, which the block cannot carry.</summary>
    public const string IssueValueHasLineBreak = "issue.value-has-line-break";
    /// <summary>An issue's data block is malformed, so a write that would change it is refused rather than repair it.</summary>
    public const string IssueDataMalformed = "issue.data-malformed";
    /// <summary>The project lacks the issue fields, the Notebook or the issue record type.</summary>
    public const string IssueSchemaMissing = "issue.schema-missing";
    /// <summary>One or more lines of a batch of issue changes were refused, so nothing was written.</summary>
    public const string IssueBatchRefused = "issue.batch-refused";
}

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
        Spec(RefusalCodes.IssueNumberTaken, FailureReason.Refused, Command("issue list", Caller("project"))),
        Spec(RefusalCodes.IssueInterpretationRequired, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.IssueValueHasLineBreak, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.IssueDataMalformed, FailureReason.Refused),
        Spec(RefusalCodes.IssueSchemaMissing, FailureReason.Refused, Command("project initialize", Caller("project"))),
        Spec(RefusalCodes.IssueBatchRefused, FailureReason.Refused, NextStep.Repeat()),
    ];
}
