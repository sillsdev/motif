namespace SIL.Motif.Commands.Requests;

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">A Draft name or the exact canonical identity of a Draft or finalized Proposal.</param>
/// <param name="Labels">Labels to put on the Proposal; each must be defined with <c>backlog label define</c>.</param>
public sealed record AddProposalLabelRequest(string FwDataPath, string ProductVersion, string ProposalId, IReadOnlyList<string> Labels);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">A Draft name or the exact canonical identity of a Draft or finalized Proposal.</param>
/// <param name="Labels">Labels to take off the Proposal.</param>
public sealed record RemoveProposalLabelRequest(string FwDataPath, string ProductVersion, string ProposalId, IReadOnlyList<string> Labels);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">A Draft name or the exact canonical identity of a Draft or finalized Proposal.</param>
/// <param name="Resolves">An item, as <c>BI-n</c>, that the Proposal closes as Done when it is applied.</param>
/// <param name="BlockedBy">An item or external reference that blocks the Proposal, such as <c>BI-3</c> or <c>pangloss#891</c>; a flag only.</param>
/// <param name="FoundDuring">The item, Proposal or external reference the Proposal was found during.</param>
/// <param name="FollowUpOf">The item this Proposal follows up.</param>
/// <param name="Guide">A Guide section the Proposal cites, as section number.</param>
/// <param name="NeedsDecision">The role that has to decide, such as <c>owner</c>; needs <paramref name="Question"/>.</param>
/// <param name="Question">With needs-decision: the question the role decides.</param>
public sealed record LinkProposalRequest(
    string FwDataPath, string ProductVersion, string ProposalId, string? Resolves = null, string? BlockedBy = null,
    string? FoundDuring = null, string? FollowUpOf = null, string? Guide = null, string? NeedsDecision = null, string? Question = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">A Draft name or the exact canonical identity of a Draft or finalized Proposal.</param>
/// <param name="Resolves">The item whose resolves link to remove.</param>
/// <param name="BlockedBy">The blocker to remove.</param>
/// <param name="FoundDuring">The found-during link to remove.</param>
/// <param name="FollowUpOf">The follow-up-of link to remove.</param>
/// <param name="Guide">The Guide link to remove.</param>
/// <param name="NeedsDecision">The role whose decision is now made; <c>any</c> or empty clears every open one.</param>
/// <param name="Answer">With needs-decision: the decision, recorded on the cleared link.</param>
public sealed record UnlinkProposalRequest(
    string FwDataPath, string ProductVersion, string ProposalId, string? Resolves = null, string? BlockedBy = null,
    string? FoundDuring = null, string? FollowUpOf = null, string? Guide = null, string? NeedsDecision = null, string? Answer = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">A Draft name or the exact canonical identity of a Draft or finalized Proposal.</param>
/// <param name="Rung">Mechanism record: the rung of Black's mechanism ladder the Proposal uses, 1 to 6.</param>
/// <param name="Section">Mechanism record: the section of Black's text that supports the rung, such as <c>3.1</c>.</param>
/// <param name="Tried">Mechanism record: each lower rung tried and why it failed, one <c>rung:why</c> text per rung.</param>
/// <param name="NotApplicable">Exemption record: <c>bug-fix</c>, <c>cleanup</c>, <c>lexicon</c>, <c>senses</c>, <c>glosses</c> or <c>guide</c>.</param>
/// <param name="Reason">Exemption record: one line saying why the ladder does not apply.</param>
/// <param name="Corrects">Exemption record for a bug-fix: the applied Proposal it corrects, by id.</param>
public sealed record SetBlackRecordRequest(
    string FwDataPath, string ProductVersion, string ProposalId, int? Rung = null, string? Section = null,
    IReadOnlyList<string>? Tried = null, string? NotApplicable = null, string? Reason = null, string? Corrects = null);
