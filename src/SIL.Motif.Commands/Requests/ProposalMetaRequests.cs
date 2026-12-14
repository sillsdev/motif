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
