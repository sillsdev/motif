using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The store records the Proposal as applied but the project's own applied log does not hold it, so a repeat Apply would write ungated.</summary>
    public const string ApplyAppliedNotInProject = "apply.applied-not-in-project";
    public const string ApplyAppliedContentMismatch = "apply.applied-content-mismatch";
    public const string ApplyChangeNoLongerFits = "apply.change-no-longer-fits";
    public const string ApplyChangeUncertain = "apply.change-uncertain";
    public const string ApplyChangesChanged = "apply.changes-changed";
    public const string ApplyDrift = "apply.drift";
    /// <summary>The Proposal introduced grammar the parser dropped with only a warning, so it is not ready to apply.</summary>
    public const string ApplyDroppedGrammar = "apply.dropped-grammar";
    public const string ApplyDryRunMissing = "apply.dry-run-missing";
    public const string ApplyAutonomousForce = "apply.autonomous-force";
    public const string ApplyMessageInvalid = "apply.message-invalid";
    public const string ApplyMessageRequired = "apply.message-required";
    public const string ApplyNoteUnavailable = "apply.note-unavailable";
    /// <summary>The save returned but the project file does not hold the change, so nothing was recorded as applied.</summary>
    public const string ApplyNotSaved = "apply.not-saved";
    public const string ApplyPendingChanges = "apply.pending-changes";
    /// <summary>The assistant asked for a Correction of a person's decision and no person has recorded it.</summary>
    public const string ApplyPendingCorrections = "apply.pending-corrections";
    /// <summary>An operation of an Answer remains in the Proposal after its record was removed.</summary>
    public const string ApplyOrphanedAnswerOperations = "apply.orphaned-answer-operations";
    /// <summary>The project has not declared an Autonomous Apply gate.</summary>
    public const string ApplyGateUndeclared = "apply.gate-undeclared";
    /// <summary>The newest Trial has no current green gate for Autonomous Apply.</summary>
    public const string ApplyTrialGate = "apply.trial-gate";
    /// <summary>The Proposal would leave an ambiguity pattern dangling or unreadable that the project did not hold so; only retiring it clears it.</summary>
    public const string ApplyDanglingLinks = "apply.dangling-links";
    /// <summary>The Proposal would leave an ambiguity pattern stale, or touch one already stale, without a reaffirm in it; one <c>guide reaffirm</c> with a reason clears it.</summary>
    public const string ApplyStaleLinks = "apply.stale-links";
    public const string ApplyNotReady = "apply.not-ready";
    public const string ApplyPreconditionFailed = "apply.precondition-failed";
    public const string ApplyProjectInUse = "apply.project-in-use";
    public const string ApplyReconciliationNeeded = "apply.reconciliation-needed";
    public const string ApplyRegression = "apply.regression";
    public const string ApplyReopenFailed = "apply.reopen-failed";
    /// <summary>Another Apply is already running for this project.</summary>
    public const string ApplyInProgress = "apply.in-progress";
    /// <summary>The Proposal has not been tried, so it cannot be applied.</summary>
    public const string ApplyTrialMissing = "apply.trial-missing";
    /// <summary>The Proposal or the project changed since it was tried.</summary>
    public const string ApplyTrialStale = "apply.trial-stale";
    /// <summary>The newest Trial left words with no saved Baseline parse, so they were never measured.</summary>
    public const string ApplyUnmeasuredWords = "apply.unmeasured-words";
    /// <summary>The newest Trial was limited by <c>--max-words</c>, leaving words not parsed, so it cannot authorize an Apply.</summary>
    public const string ApplyTrialLimited = "apply.trial-limited";
    /// <summary>The Trial was made by another Motif source or PanGloss version than the build Apply runs on, or records no build; run the Trial again.</summary>
    public const string ApplyTrialBuildDiffers = "apply.trial-build-differs";
    /// <summary>The Trial receipt Apply was asked to honour is missing, unreadable, altered or not a passing receipt.</summary>
    public const string ApplyReceiptInvalid = "apply.receipt-invalid";
    /// <summary>The Trial receipt names another Proposal revision, Baseline, Trial or gate code than the ones Apply would use now.</summary>
    public const string ApplyReceiptStale = "apply.receipt-stale";
    /// <summary>An agent asked to apply a Proposal that holds approvals a person staged and has not applied; the person applies it.</summary>
    public const string ApplyPersonApprovalsNeedPerson = "apply.person-approvals-need-person";
    /// <summary>An agent asked to apply a Proposal that holds an agent's grammar change citing no Grammar Guide section.</summary>
    public const string ApplyAgentChangesUncited = "apply.agent-changes-uncited";

    /// <summary>A Proposal cites a Grammar Guide section that is no longer in the project and that the Proposal does not create.</summary>
    public const string ApplyGuideSectionMissing = "apply.guide-section-missing";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsApply() =>
    [
        Spec(RefusalCodes.ApplyAppliedContentMismatch, FailureReason.Refused),
        Spec(RefusalCodes.ApplyAppliedNotInProject, FailureReason.Refused),
        Spec(RefusalCodes.ApplyChangeNoLongerFits, FailureReason.Refused),
        Spec(RefusalCodes.ApplyChangeUncertain, FailureReason.Refused),
        Spec(RefusalCodes.ApplyChangesChanged, FailureReason.Refused),
        Spec(RefusalCodes.ApplyDrift, FailureReason.StoreInconsistent),
        Spec(RefusalCodes.ApplyDroppedGrammar, FailureReason.Refused),
        Spec(RefusalCodes.ApplyDryRunMissing, FailureReason.Refused),
        Spec(RefusalCodes.ApplyAutonomousForce, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ApplyMessageInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ApplyMessageRequired, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ApplyNoteUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.ApplyPendingChanges, FailureReason.Refused),
        Spec(RefusalCodes.ApplyPersonApprovalsNeedPerson, FailureReason.Refused, NextStep.PersonStep()),
        Spec(RefusalCodes.ApplyAgentChangesUncited, FailureReason.Refused, Command("guide list", Caller("project"))),
        Spec(RefusalCodes.ApplyGuideSectionMissing, FailureReason.Refused, Command("guide list", Caller("project"))),
        Spec(RefusalCodes.ApplyPendingCorrections, FailureReason.Refused),
        Spec(RefusalCodes.ApplyOrphanedAnswerOperations, FailureReason.Refused),
        Spec(RefusalCodes.ApplyGateUndeclared, FailureReason.Refused, NextStep.PersonStep()),
        Spec(RefusalCodes.ApplyTrialGate, FailureReason.Refused, NextStep.PersonStep()),
        Spec(RefusalCodes.ApplyStaleLinks, FailureReason.Refused, Command("guide reaffirm", Caller("project"), ("reason", NextArg.Literal("<why they still hold>")))),
        Spec(RefusalCodes.ApplyDanglingLinks, FailureReason.Refused, Command("guide pattern retire", Caller("project"), ("pattern", NextArg.Fact("pattern")))),
        Spec(RefusalCodes.ApplyNotReady, FailureReason.Refused),
        Spec(RefusalCodes.ApplyNotSaved, FailureReason.Refused),
        Spec(RefusalCodes.ApplyPreconditionFailed, FailureReason.Refused),
        Spec(RefusalCodes.ApplyProjectInUse, FailureReason.Busy),
        Spec(RefusalCodes.ApplyReconciliationNeeded, FailureReason.StoreInconsistent),
        Spec(RefusalCodes.ApplyRegression, FailureReason.Refused),
        Spec(RefusalCodes.ApplyReopenFailed, FailureReason.Refused),
        Spec(RefusalCodes.ApplyInProgress, FailureReason.Busy),
        Spec(RefusalCodes.ApplyTrialMissing, FailureReason.Refused),
        Spec(RefusalCodes.ApplyTrialStale, FailureReason.Refused),
        Spec(RefusalCodes.ApplyUnmeasuredWords, FailureReason.Refused),
        Spec(RefusalCodes.ApplyTrialLimited, FailureReason.Refused),
        Spec(RefusalCodes.ApplyTrialBuildDiffers, FailureReason.Refused),
        Spec(RefusalCodes.ApplyReceiptInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ApplyReceiptStale, FailureReason.Refused),
    ];
}
