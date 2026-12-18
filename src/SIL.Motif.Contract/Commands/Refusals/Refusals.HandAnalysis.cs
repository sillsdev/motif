using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string HandAnalysisStale = "hand-analysis.stale";
    public const string HandAnalysisAmbiguousWordform = "hand-analysis.ambiguous-wordform";
    public const string HandAnalysisInvalidLink = "hand-analysis.invalid-link";
    public const string HandAnalysisTypeMismatch = "hand-analysis.type-mismatch";
    public const string HandAnalysisDisapproved = "hand-analysis.disapproved";
    public const string HandAnalysisRequestIdReused = "hand-analysis.request-id-reused";
    public const string HandAnalysisBusy = "hand-analysis.busy";
    public const string HandAnalysisStoreUnavailable = "hand-analysis.store-unavailable";
    public const string HandAnalysisOutcomeUnknown = "hand-analysis.outcome-unknown";
    public const string HandAnalysisSnapshotExpired = "hand-analysis.snapshot-expired";
    public const string HandAnalysisIndexUnavailable = "hand-analysis.index-unavailable";
    public const string HandAnalysisSourceUnavailable = "hand-analysis.source-unavailable";
    public const string HandAnalysisInvalidBuffer = "hand-analysis.invalid-buffer";
    public const string HandAnalysisIncompleteReferences = "hand-analysis.incomplete-references";
    public const string HandAnalysisStaleReadSet = "hand-analysis.stale-read-set";
    public const string HandAnalysisReferenced = "hand-analysis.referenced";
    public const string HandAnalysisDeletionPlanMismatch = "hand-analysis.deletion-plan-mismatch";
    public const string HandAnalysisUnsupportedOperation = "hand-analysis.unsupported-operation";
    public const string HandAnalysisIdentityMismatch = "hand-analysis.identity-mismatch";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsHandAnalysis() =>
    [
        Spec(RefusalCodes.HandAnalysisStale, FailureReason.Refused),
        Spec(RefusalCodes.HandAnalysisAmbiguousWordform, FailureReason.Refused),
        Spec(RefusalCodes.HandAnalysisInvalidLink, FailureReason.Refused),
        Spec(RefusalCodes.HandAnalysisTypeMismatch, FailureReason.Refused),
        Spec(RefusalCodes.HandAnalysisDisapproved, FailureReason.Refused),
        Spec(RefusalCodes.HandAnalysisRequestIdReused, FailureReason.Refused),
        Spec(RefusalCodes.HandAnalysisBusy, FailureReason.Busy),
        Spec(RefusalCodes.HandAnalysisStoreUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.HandAnalysisOutcomeUnknown, FailureReason.StoreInconsistent),
        Spec(RefusalCodes.HandAnalysisSnapshotExpired, FailureReason.Refused),
        Spec(RefusalCodes.HandAnalysisIndexUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.HandAnalysisSourceUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.HandAnalysisInvalidBuffer, FailureReason.InvalidArgument),
        Spec(RefusalCodes.HandAnalysisIncompleteReferences, FailureReason.Refused),
        Spec(RefusalCodes.HandAnalysisStaleReadSet, FailureReason.Refused),
        Spec(RefusalCodes.HandAnalysisReferenced, FailureReason.Refused),
        Spec(RefusalCodes.HandAnalysisDeletionPlanMismatch, FailureReason.Refused),
        Spec(RefusalCodes.HandAnalysisUnsupportedOperation, FailureReason.InvalidArgument),
        Spec(RefusalCodes.HandAnalysisIdentityMismatch, FailureReason.Refused),
    ];
}
