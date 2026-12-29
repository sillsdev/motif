using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The newest Trial identity cannot fit the compact live response.</summary>
    public const string TrialLatestTooLarge = "trial.latest-too-large";
    /// <summary>The Baseline changed after the Trial's review inputs were captured.</summary>
    public const string TrialReviewBaselineChanged = "trial.review-baseline-changed";
    /// <summary>The <c>--out</c> file of a Trial's rows could not be written.</summary>
    public const string TrialRowsOutUnwritable = "trial.rows-out-unwritable";
    /// <summary>A loss flag's word rows are partial, unavailable or short of the report's count, so <c>--out</c> writes no file.</summary>
    public const string TrialLossListIncomplete = "trial.loss-list-incomplete";
    /// <summary>The Trial's retained inputs or assessments are missing, short or unreadable, so <c>--out</c> writes no witness rows and no file.</summary>
    public const string TrialWitnessListIncomplete = "trial.witness-list-incomplete";
    /// <summary>The exact Trial has no readable retained reading delta evidence.</summary>
    public const string TrialExportUnavailable = "trial.export-unavailable";
    /// <summary>A Trial check names an expectation file that cannot be read, or a cap outside its range.</summary>
    public const string TrialCheckInvalid = "trial.check-invalid";
    /// <summary>A Trial summary or check result with every list whole does not fit the read budget, so it is refused and never cut.</summary>
    public const string TrialSummaryOverBudget = "trial.summary-over-budget";
    /// <summary>A grouping the Reading identity cannot support (rule), or one the Baseline cannot name (slot without a readable project).</summary>
    public const string TrialDeltaGroupUnsupported = "trial.delta-group-unsupported";
    /// <summary>Some forms were not measured on both sides or have no complete Reading identity, so no check or manifest is exact.</summary>
    public const string TrialCheckIncomplete = "trial.check-incomplete";
    /// <summary>A manifest file could not be written to the requested directory.</summary>
    public const string TrialDeltaManifestUnwritable = "trial.delta-manifest-unwritable";
    /// <summary>The Trial was queued with an expect-gold-doubled line that is not a word, a tab and a reason.</summary>
    public const string TrialGoldDoubledWaiversUnreadable = "trial.gold-doubled-waivers-unreadable";
    /// <summary>A refresh named a declared-sets digest that differs from the one the Trial gated.</summary>
    public const string TrialDeclaredSetsMismatch = "trial.declared-sets-mismatch";
    /// <summary>The Trial's frozen review inputs could not be captured or read.</summary>
    public const string TrialReviewInputUnavailable = "trial.review-input-unavailable";
    /// <summary>A completed Trial's Proposal content is missing, damaged or from another build.</summary>
    public const string TrialContentUnreadable = "trial.content-unreadable";
    /// <summary>A working-set Trial measured only a chosen word list, so it cannot gate, apply or be compared with a full Trial.</summary>
    public const string TrialWorkingSetNotAGate = "trial.working-set-not-a-gate";
    /// <summary>The exact inputs needed for a report-bound diagnostic trace are unavailable.</summary>
    public const string TrialTraceUnavailable = "trial.trace-unavailable";
    /// <summary>The Proposal or its Draft was discarded, deleted or finalized while its Trial was being queued.</summary>
    public const string TrialProposalGone = "trial.proposal-gone";
    /// <summary>The Trial's gate needs its before side and measuring it failed, so the Trial was refused before queuing its after side.</summary>
    public const string TrialBaselineUnavailable = "trial.baseline-unavailable";
    /// <summary>A Motif update is being installed, so no Trial can be queued until it finishes.</summary>
    public const string TrialUpdateInProgress = "trial.update-in-progress";
    /// <summary><c>--scope</c> named something other than <c>auto</c>, <c>affected</c> or <c>all</c>.</summary>
    public const string TrialScopeInvalid = "trial.scope-invalid";
    /// <summary>The Proposal has not been tried yet.</summary>
    public const string TrialNone = "trial.none";
    /// <summary>The Trial's scratch project was removed, so the trace cannot be reopened.</summary>
    public const string TrialScratchGone = "trial.scratch-gone";
    /// <summary>The Trial's report does not record which words have no reading, so no list of them can be written.</summary>
    public const string TrialOpenWordsNotRecorded = "trial.open-words-not-recorded";
    /// <summary>The receipt file could not be written to the requested path.</summary>
    public const string TrialReceiptUnwritable = "trial.receipt-unwritable";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsTrial() =>
    [
        Spec(RefusalCodes.TrialLatestTooLarge, FailureReason.Refused),
        Spec(RefusalCodes.TrialProposalGone, FailureReason.NotFound),
        Spec(RefusalCodes.TrialReviewBaselineChanged, FailureReason.Refused),
        Spec(RefusalCodes.TrialRowsOutUnwritable, FailureReason.InvalidArgument),
        Spec(RefusalCodes.TrialLossListIncomplete, FailureReason.Refused),
        Spec(RefusalCodes.TrialWitnessListIncomplete, FailureReason.Refused),
        Spec(RefusalCodes.TrialExportUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.TrialCheckInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.TrialSummaryOverBudget, FailureReason.Refused),
        Spec(RefusalCodes.TrialDeltaGroupUnsupported, FailureReason.Refused),
        Spec(RefusalCodes.TrialCheckIncomplete, FailureReason.Refused),
        Spec(RefusalCodes.TrialGoldDoubledWaiversUnreadable, FailureReason.InvalidArgument),
        Spec(RefusalCodes.TrialDeclaredSetsMismatch, FailureReason.Refused),
        Spec(RefusalCodes.TrialDeltaManifestUnwritable, FailureReason.InvalidArgument),
        Spec(RefusalCodes.TrialReceiptUnwritable, FailureReason.InvalidArgument),
        Spec(RefusalCodes.TrialReviewInputUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.TrialWorkingSetNotAGate, FailureReason.Refused),
        Spec(RefusalCodes.TrialContentUnreadable, FailureReason.Refused),
        Spec(RefusalCodes.TrialTraceUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.TrialUpdateInProgress, FailureReason.Busy),
        Spec(RefusalCodes.TrialBaselineUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.TrialScopeInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.TrialNone, FailureReason.NotFound),
        Spec(RefusalCodes.TrialScratchGone, FailureReason.NotFound),
        Spec(RefusalCodes.TrialOpenWordsNotRecorded, FailureReason.Refused),
    ];
}
