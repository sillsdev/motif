using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string JobWaitCancelled = "job.wait-cancelled";
    /// <summary>The supplied job is outside the wait's project, kind or Proposal.</summary>
    public const string JobWaitIdentityMismatch = "job.wait-identity-mismatch";
    /// <summary>The job kind has no execution lease for a terminal wait to confirm.</summary>
    public const string JobWaitKindUnsupported = "job.wait-kind-unsupported";
    public const string JobWaitCleanupUnconfirmed = "job.wait-cleanup-unconfirmed";
    public const string JobWaitTimeout = "job.wait-timeout";
    /// <summary>The wait could not read the project store; the job itself was not ended.</summary>
    public const string JobWaitFailed = "job.wait-failed";
    /// <summary>The job already finished, so there is nothing to cancel.</summary>
    public const string JobAlreadyFinished = "job.already-finished";
    /// <summary>A job recorded an Assessment that is missing from the project store.</summary>
    public const string JobAssessmentsInconsistent = "job.assessments-inconsistent";
    /// <summary>The Dry Run job finished without completing.</summary>
    public const string JobDryRunIncomplete = "job.dry-run-incomplete";
    /// <summary>A job id is missing or not valid.</summary>
    public const string JobInvalidId = "job.invalid-id";
    /// <summary>A job was asked to move before itself.</summary>
    public const string JobInvalidMove = "job.invalid-move";
    /// <summary>A supplied Baseline Assessment was not measured on the project's current Baseline, or the project has none.</summary>
    public const string JobBaselineAssessmentMismatch = "job.baseline-assessment-mismatch";
    /// <summary>Trial words are blank or carry surrounding whitespace.</summary>
    public const string JobInvalidWords = "job.invalid-words";
    /// <summary>The job to move before is not an active job.</summary>
    public const string JobMoveTargetNotFound = "job.move-target-not-found";
    /// <summary>The parser a queued job was pinned to can no longer be started, so the job was failed.</summary>
    public const string JobParserUnavailable = "job.parser-unavailable";
    /// <summary>A Dry Run could not hard-link its Baseline into a private staging folder on the same volume.</summary>
    public const string JobBaselineStagingUnavailable = "job.baseline-staging-unavailable";
    /// <summary>The Proposal content a job was queued with is missing or damaged, or another build queued it.</summary>
    public const string JobProposalContentUnavailable = "job.proposal-content-unavailable";
    /// <summary>The job recorded no Assessments.</summary>
    public const string JobNoAssessments = "job.no-assessments";
    /// <summary>The job is still running, so it cannot be requeued.</summary>
    public const string JobNotFinished = "job.not-finished";
    /// <summary>The project records no job with that id.</summary>
    public const string JobNotFound = "job.not-found";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsJob() =>
    [
        Spec(RefusalCodes.JobParserUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.JobBaselineStagingUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.JobWaitIdentityMismatch, FailureReason.InvalidArgument),
        Spec(RefusalCodes.JobWaitKindUnsupported, FailureReason.InvalidArgument),
        Spec(RefusalCodes.JobWaitCleanupUnconfirmed, FailureReason.Busy),
        Spec(RefusalCodes.JobWaitCancelled, FailureReason.Cancelled,
            NextStep.Repeat(("job", NextArg.Fact("jobId")))),
        Spec(RefusalCodes.JobWaitTimeout, FailureReason.Busy,
            NextStep.Repeat(("job", NextArg.Fact("jobId")))),
        Spec(RefusalCodes.JobWaitFailed, FailureReason.Busy),
        Spec(RefusalCodes.JobAlreadyFinished, FailureReason.Refused),
        Spec(RefusalCodes.JobAssessmentsInconsistent, FailureReason.StoreInconsistent),
        Spec(RefusalCodes.JobDryRunIncomplete, FailureReason.Refused,
            Command("dry-run", Caller("project"))),
        Spec(RefusalCodes.JobBaselineAssessmentMismatch, FailureReason.Refused),
        Spec(RefusalCodes.JobInvalidId, FailureReason.InvalidArgument),
        Spec(RefusalCodes.JobInvalidMove, FailureReason.InvalidArgument),
        Spec(RefusalCodes.JobInvalidWords, FailureReason.InvalidArgument),
        Spec(RefusalCodes.JobMoveTargetNotFound, FailureReason.NotFound),
        Spec(RefusalCodes.JobNoAssessments, FailureReason.Refused),
        Spec(RefusalCodes.JobProposalContentUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.JobNotFinished, FailureReason.Refused),
        Spec(RefusalCodes.JobNotFound, FailureReason.NotFound),
    ];
}
