namespace SIL.Motif.Contract.Responses;

/// <summary>The labels and links a Draft or Proposal carries.</summary>
/// <param name="ProposalId">The Proposal's canonical id.</param>
/// <param name="Labels">The labels on the Proposal.</param>
/// <param name="Links">The Proposal's own links, each with its kind and reference.</param>
/// <param name="Blocked">Whether an open blocked-by link holds the Proposal; a flag only.</param>
public sealed record ProposalMetaView(string ProposalId, IReadOnlyList<string> Labels, IReadOnlyList<BacklogLinkItem> Links, bool Blocked);

/// <summary>The answer of every verb that changes a Proposal's labels or links.</summary>
/// <param name="Proposal">The Proposal's labels and links as they stand now.</param>
/// <param name="Note">What changed, in a sentence, or null.</param>
public sealed record ProposalMetaResponse(ProposalMetaView Proposal, string? Note = null);
