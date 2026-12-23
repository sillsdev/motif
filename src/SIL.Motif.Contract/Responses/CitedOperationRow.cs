namespace SIL.Motif.Contract.Responses;

/// <summary>One Applied operation and the source it cites.</summary>
/// <param name="ProposalId">The Applied Proposal holding the operation.</param>
/// <param name="Label">The Proposal's short description, when it has one.</param>
/// <param name="OperationId">The operation's identity within the Proposal.</param>
/// <param name="Kind">The operation kind.</param>
/// <param name="Target">The existing entity the operation changed, when it has a target.</param>
/// <param name="EntityId">The entity the operation created, when it created one.</param>
/// <param name="Citation">The source the operation cites, or <c>null</c> when it cites none.</param>
public sealed record CitedOperationRow(
    string ProposalId,
    string? Label,
    string OperationId,
    string Kind,
    string? Target,
    string? EntityId,
    CitationView? Citation);
