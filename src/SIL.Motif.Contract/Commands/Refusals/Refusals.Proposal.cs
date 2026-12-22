using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string ProposalClosed = "proposal.closed";
    public const string ProposalCommentInvalid = "proposal.comment-invalid";
    /// <summary>The Comment is a note Motif wrote into the Proposal's history; nobody edits or deletes it.</summary>
    public const string ProposalCommentSystem = "proposal.comment-system";
    public const string ProposalPictureInvalid = "proposal.picture-invalid";
    public const string ProposalRationaleEmpty = "proposal.rationale-empty";
    /// <summary>The Proposal has no Black record: neither a mechanism-ladder record nor a stated exemption.</summary>
    public const string ProposalBlackRecordMissing = "proposal.black-record-missing";
    /// <summary>A Black record is malformed: a rung out of range, a lower rung untried, or an empty reason.</summary>
    public const string ProposalBlackRecordInvalid = "proposal.black-record-invalid";
    /// <summary>An operation does more than the Black exemption the Proposal states allows.</summary>
    public const string ProposalBlackExemptionViolated = "proposal.black-exemption-violated";
    /// <summary>A bug-fix exemption names no Proposal or item, or one that does not exist.</summary>
    public const string ProposalBlackBugFixTarget = "proposal.black-bug-fix-target";
    /// <summary>A bug-fix Proposal creates a grammar object, so it needs the Mechanism record.</summary>
    public const string ProposalBlackBugFixCreates = "proposal.black-bug-fix-creates";
    public const string ProposalRationaleFindings = "proposal.rationale-findings";
    public const string ProposalRationaleUnchecked = "proposal.rationale-unchecked";
    public const string ProposalRationaleStale = "proposal.rationale-stale";
    /// <summary>The Proposal was already applied.</summary>
    public const string ProposalAlreadyApplied = "proposal.already-applied";
    /// <summary>--applied or --composer was combined with a status other than applied.</summary>
    public const string ProposalAppliedStatusConflict = "proposal.applied-status-conflict";
    /// <summary>--composer was given but blank.</summary>
    public const string ProposalComposerBlank = "proposal.composer-blank";
    /// <summary>--composer names no known composer verb.</summary>
    public const string ProposalUnknownComposer = "proposal.unknown-composer";
    /// <summary>An applied Proposal and its Receipts cannot be deleted.</summary>
    public const string ProposalAppliedFinal = "proposal.applied-final";
    /// <summary>The Proposal's Assessment results are still pinned, retained or cited, so it is kept with them.</summary>
    public const string ProposalEvidenceRetained = "proposal.evidence-retained";
    /// <summary>The Proposal has an open Draft that must be finalized or discarded first.</summary>
    public const string ProposalHasDraft = "proposal.has-draft";
    /// <summary>A Draft failed Proposal validation.</summary>
    public const string ProposalInconsistent = "proposal.inconsistent";
    /// <summary>A Proposal id is not a Motif id.</summary>
    public const string ProposalInvalidId = "proposal.invalid-id";
    /// <summary>The Proposal cannot move to the requested status from its current one.</summary>
    public const string ProposalInvalidStatus = "proposal.invalid-status";
    /// <summary>Only a declined, superseded or withdrawn Proposal can be deleted.</summary>
    public const string ProposalNotClosed = "proposal.not-closed";
    /// <summary>The Proposal's status no longer allows changing it.</summary>
    public const string ProposalNotEditable = "proposal.not-editable";
    /// <summary>The store holds no Proposal with that id.</summary>
    public const string ProposalNotFound = "proposal.not-found";
    /// <summary>The Proposal is the user's own pending changes and is handled on Review changes.</summary>
    public const string ProposalPendingChanges = "proposal.pending-changes";
    /// <summary>A Phonology Example Set revision still cites the Proposal, so it cannot be deleted.</summary>
    public const string ProposalRetainedByExampleSet = "proposal.retained-by-example-set";
    /// <summary>A split assigns one operation to more than one group.</summary>
    public const string ProposalSplitDuplicateOperation = "proposal.split-duplicate-operation";
    /// <summary>A Proposal was named as its own replacement.</summary>
    public const string ProposalSupersedeSelf = "proposal.supersede-self";
    /// <summary>The Proposal was replaced by another one.</summary>
    public const string ProposalSuperseded = "proposal.superseded";
    /// <summary>A Trial of the Proposal is running, so it cannot be deleted.</summary>
    public const string ProposalTrialRunning = "proposal.trial-running";
    /// <summary>The Proposal was asked to show its records but holds no record import.</summary>
    public const string ProposalNoRecordImport = "proposal.no-record-import";
    /// <summary>Show was asked to select something it cannot, or with a flag it cannot combine with.</summary>
    public const string ProposalSelectInvalid = "proposal.select-invalid";
    /// <summary>The Proposal holds changes no <c>compose-batch</c> intent made, so its intents cannot replay it.</summary>
    public const string ProposalIntentsUnreplayable = "proposal.intents-unreplayable";
    /// <summary>The Proposal's intents are larger than a reply may be; they go to a file with <c>--out</c>.</summary>
    public const string ProposalIntentsOverBudget = "proposal.intents-over-budget";
    /// <summary>The file for a Proposal's intents exists already or cannot be written.</summary>
    public const string ProposalIntentsOutUnwritable = "proposal.intents-out-unwritable";
    /// <summary>The records of a Proposal were sorted by an order that does not exist.</summary>
    public const string ProposalRecordSortUnknown = "proposal.record-sort-unknown";
    /// <summary>A Proposal list was filtered by a status that does not exist.</summary>
    public const string ProposalUnknownStatus = "proposal.unknown-status";
    /// <summary>The stored content of a Proposal or Draft does not parse as a Proposal, so it was not used.</summary>
    public const string ProposalUnreadable = "proposal.unreadable";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsProposal() =>
    [
        Spec(RefusalCodes.ProposalAlreadyApplied, FailureReason.Refused),
        Spec(RefusalCodes.ProposalAppliedFinal, FailureReason.Refused),
        Spec(RefusalCodes.ProposalEvidenceRetained, FailureReason.Refused),
        Spec(RefusalCodes.ProposalClosed, FailureReason.Refused),
        Spec(RefusalCodes.ProposalHasDraft, FailureReason.Refused),
        Spec(RefusalCodes.ProposalInconsistent, FailureReason.Refused),
        Spec(RefusalCodes.ProposalInvalidId, FailureReason.InvalidArgument,
            Command("proposals", Caller("project"))),
        Spec(RefusalCodes.ProposalInvalidStatus, FailureReason.Refused),
        Spec(RefusalCodes.ProposalNotClosed, FailureReason.Refused),
        Spec(RefusalCodes.ProposalNotEditable, FailureReason.Refused),
        Spec(RefusalCodes.ProposalCommentInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProposalCommentSystem, FailureReason.Refused,
            Command("proposal comment add", Caller("project"), ("proposalId", NextArg.Fact("proposalId")))),
        Spec(RefusalCodes.ProposalPictureInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProposalNotFound, FailureReason.NotFound,
            Command("proposals", Caller("project"))),
        Spec(RefusalCodes.ProposalPendingChanges, FailureReason.Refused),
        Spec(RefusalCodes.ProposalRationaleEmpty, FailureReason.InvalidArgument,
            Command("proposal rationale", Caller("project"), ("proposal", NextArg.Fact("proposalId")))),
        Spec(RefusalCodes.ProposalBlackRecordMissing, FailureReason.InvalidArgument,
            Command("proposal black", Caller("project"), ("proposal", NextArg.Fact("proposalId")))),
        Spec(RefusalCodes.ProposalBlackRecordInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProposalBlackExemptionViolated, FailureReason.Refused,
            Command("proposal black", Caller("project"), ("proposal", NextArg.Fact("proposalId")))),
        Spec(RefusalCodes.ProposalBlackBugFixTarget, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProposalBlackBugFixCreates, FailureReason.Refused,
            Command("proposal black", Caller("project"), ("proposal", NextArg.Fact("proposalId")))),
        Spec(RefusalCodes.ProposalRationaleFindings, FailureReason.Refused,
            Command("proposal rationale", Caller("project"), ("proposal", NextArg.Fact("proposalId")))),
        Spec(RefusalCodes.ProposalRationaleStale, FailureReason.Refused, NextStep.Repeat()),
        Spec(RefusalCodes.ProposalRationaleUnchecked, FailureReason.Refused, NextStep.Repeat()),
        Spec(RefusalCodes.ProposalNoRecordImport, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProposalRecordSortUnknown, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProposalSelectInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProposalIntentsUnreplayable, FailureReason.Refused),
        Spec(RefusalCodes.ProposalIntentsOverBudget, FailureReason.Refused),
        Spec(RefusalCodes.ProposalIntentsOutUnwritable, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProposalRetainedByExampleSet, FailureReason.Refused),
        Spec(RefusalCodes.ProposalSplitDuplicateOperation, FailureReason.Refused),
        Spec(RefusalCodes.ProposalSupersedeSelf, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProposalSuperseded, FailureReason.Refused),
        Spec(RefusalCodes.ProposalTrialRunning, FailureReason.Refused),
        Spec(RefusalCodes.ProposalUnknownStatus, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProposalUnknownComposer, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProposalComposerBlank, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProposalAppliedStatusConflict, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProposalUnreadable, FailureReason.Refused),
    ];
}
