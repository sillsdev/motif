namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string TrialChangesChanged = "trial.changes-changed";
    public const string TrialMeasurementIncomplete = "trial.measurement-incomplete";
    /// <summary>The newest Trial identity cannot fit the compact live response.</summary>
    public const string TrialLatestTooLarge = "trial.latest-too-large";
    public const string TrialNothingPending = "trial.nothing-pending";
    /// <summary>The Baseline changed after the Trial's review inputs were captured.</summary>
    public const string TrialReviewBaselineChanged = "trial.review-baseline-changed";
    /// <summary>The <c>--out</c> file of a Trial's rows could not be written.</summary>
    public const string TrialRowsOutUnwritable = "trial.rows-out-unwritable";
    /// <summary>A loss flag's word rows are partial, unavailable or short of the report's count, so <c>--out</c> writes no file.</summary>
    public const string TrialLossListIncomplete = "trial.loss-list-incomplete";
    /// <summary>The retained export's cases are missing, short or unreadable, so <c>--out</c> writes no witness rows and no file.</summary>
    public const string TrialWitnessListIncomplete = "trial.witness-list-incomplete";
    /// <summary>The exact Trial has no readable retained evidence export.</summary>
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
    /// <summary>A Trial without the base sample was asked for with no word list, or with options that contradict it.</summary>
    public const string TrialNoBaseSampleInvalid = "trial.no-base-sample-invalid";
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
    /// <summary><c>--touched</c> was asked without a word list, or with all words, so there is no list to add the touched words to.</summary>
    public const string TrialTouchedNeedsWords = "trial.touched-needs-words";
    /// <summary>Both <c>--touched</c> and <c>--no-touched</c> were given.</summary>
    public const string TrialTouchedContradiction = "trial.touched-contradiction";
    /// <summary><c>--touched</c> found no stored Baseline Assessment matching the current Baseline to read analyses from.</summary>
    public const string TrialTouchedNoBaseline = "trial.touched-no-baseline";
    /// <summary><c>--touched</c> found no edited object that reaches a word of the Baseline.</summary>
    public const string TrialTouchedNoObjects = "trial.touched-no-objects";
    /// <summary>The sibling options contradict each other, name no corpus-types file, need a word list that was not given, or the file cannot be read.</summary>
    public const string TrialSiblingsInvalid = "trial.siblings-invalid";
    /// <summary>The sibling sample is empty: no touched form was found, or no corpus word shares one that the word list does not already hold.</summary>
    public const string TrialSiblingsNone = "trial.siblings-none";
    /// <summary>The Proposal has not been tried yet.</summary>
    public const string TrialNone = "trial.none";
    /// <summary>The Trial's scratch project was removed, so the trace cannot be reopened.</summary>
    public const string TrialScratchGone = "trial.scratch-gone";
    /// <summary>The receipt file could not be written to the requested path.</summary>
    public const string TrialReceiptUnwritable = "trial.receipt-unwritable";
}
