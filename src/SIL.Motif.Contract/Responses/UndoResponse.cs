using System;

namespace SIL.Motif.Contract.Responses;

/// <summary>The result of <c>motif undo</c> reverting the most recent Apply from its restore point.</summary>
/// <param name="FwDataPath">The restored FieldWorks <c>.fwdata</c> project path.</param>
/// <param name="ProposalId">The applied Proposal that was undone.</param>
/// <param name="PointCreatedUtc">When the restore point was captured before the Apply.</param>
/// <param name="RestoredUtc">When the restore completed.</param>
/// <param name="ProposalRows">Number of Proposal rows restored in the Motif store.</param>
/// <param name="KeptProjectFile">Optional path of a replaced project file kept aside, if any.</param>
public sealed record UndoResponse(
    string FwDataPath,
    string ProposalId,
    DateTimeOffset PointCreatedUtc,
    DateTimeOffset RestoredUtc,
    int ProposalRows,
    string? KeptProjectFile = null);
