using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string ChangeAnalysisIdentityRequired = "change.analysis-identity-required";
    public const string ChangeAnalysisOwnerInvalid = "change.analysis-owner-invalid";
    public const string ChangeAssessmentIncomplete = "change.assessment-incomplete";
    public const string ChangeAssessmentKind = "change.assessment-kind";
    public const string ChangeAssessmentMissing = "change.assessment-missing";
    public const string ChangeAssessmentRequired = "change.assessment-required";
    public const string ChangeAssessmentStale = "change.assessment-stale";
    public const string ChangeAssessmentWordMissing = "change.assessment-word-missing";
    public const string ChangeBaselineMissing = "change.baseline-missing";
    public const string ChangeCannotCompose = "change.cannot-compose";
    public const string ChangeInvalidIdentity = "change.invalid-identity";
    public const string ChangeNoEffect = "change.no-effect";
    public const string ChangeNotFound = "change.not-found";
    public const string ChangeProjectSaving = "change.project-saving";
    public const string ChangeOccurrenceUnavailable = "change.occurrence-unavailable";
    public const string ChangeOccurrenceWordformMismatch = "change.occurrence-wordform-mismatch";
    public const string ChangeReconfirmNotAllowed = "change.reconfirm-not-allowed";
    public const string ChangeReconfirmUnneeded = "change.reconfirm-unneeded";
    public const string ChangeReadingMissing = "change.reading-missing";
    public const string ChangeRefreshRequired = "change.refresh-required";
    /// <summary>The record of an agent's use of a grant could not be written, so the removal was not made.</summary>
    public const string ChangeHistoryUnwritable = "change.history-unwritable";
    public const string ChangeRevisionConflict = "change.revision-conflict";
    public const string ChangeScopeInvalid = "change.scope-invalid";
    public const string ChangeSlotOccupied = "change.slot-occupied";
    public const string ChangeStoredAnalysisMissing = "change.stored-analysis-missing";
    public const string ChangeTextUnavailable = "change.text-unavailable";
    public const string ChangeWordformAmbiguous = "change.wordform-ambiguous";
    public const string ChangeWordformChanged = "change.wordform-changed";
    public const string ChangeWordformMissing = "change.wordform-missing";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsChange() =>
    [
        Spec(RefusalCodes.ChangeAnalysisIdentityRequired, FailureReason.Refused),
        Spec(RefusalCodes.ChangeAnalysisOwnerInvalid, FailureReason.Refused),
        Spec(RefusalCodes.ChangeAssessmentIncomplete, FailureReason.Refused),
        Spec(RefusalCodes.ChangeAssessmentKind, FailureReason.Refused),
        Spec(RefusalCodes.ChangeAssessmentMissing, FailureReason.Refused),
        Spec(RefusalCodes.ChangeAssessmentRequired, FailureReason.Refused),
        Spec(RefusalCodes.ChangeAssessmentStale, FailureReason.Refused),
        Spec(RefusalCodes.ChangeAssessmentWordMissing, FailureReason.Refused),
        Spec(RefusalCodes.ChangeBaselineMissing, FailureReason.Refused),
        Spec(RefusalCodes.ChangeCannotCompose, FailureReason.Refused),
        Spec(RefusalCodes.ChangeInvalidIdentity, FailureReason.Refused),
        Spec(RefusalCodes.ChangeNoEffect, FailureReason.Refused),
        Spec(RefusalCodes.ChangeNotFound, FailureReason.Refused),
        Spec(RefusalCodes.ChangeProjectSaving, FailureReason.Busy,
            NextStep.Repeat()),
        Spec(RefusalCodes.ChangeOccurrenceUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.ChangeOccurrenceWordformMismatch, FailureReason.Refused),
        Spec(RefusalCodes.ChangeReconfirmNotAllowed, FailureReason.Refused),
        Spec(RefusalCodes.ChangeReconfirmUnneeded, FailureReason.Refused),
        Spec(RefusalCodes.ChangeReadingMissing, FailureReason.Refused),
        Spec(RefusalCodes.ChangeRefreshRequired, FailureReason.Refused),
        Spec(RefusalCodes.ChangeHistoryUnwritable, FailureReason.Refused, NextStep.PersonStep()),
        Spec(RefusalCodes.ChangeRevisionConflict, FailureReason.Refused),
        Spec(RefusalCodes.ChangeScopeInvalid, FailureReason.Refused),
        Spec(RefusalCodes.ChangeSlotOccupied, FailureReason.Refused),
        Spec(RefusalCodes.ChangeStoredAnalysisMissing, FailureReason.Refused),
        Spec(RefusalCodes.ChangeTextUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.ChangeWordformAmbiguous, FailureReason.Refused),
        Spec(RefusalCodes.ChangeWordformChanged, FailureReason.Refused),
        Spec(RefusalCodes.ChangeWordformMissing, FailureReason.Refused),
    ];
}
