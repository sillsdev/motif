namespace SIL.Motif.Contract.Responses;

/// <summary>What a restore of the last Apply's restore point put back.</summary>
/// <param name="FwDataPath">The project file that was replaced with its pre-Apply copy.</param>
/// <param name="StorePath">The store whose Proposal and Receipt rows were put back.</param>
/// <param name="ProposalId">The Proposal whose Apply wrote the restore point.</param>
/// <param name="PointCreatedUtc">When the restore point was taken, just before that Apply changed anything.</param>
/// <param name="RestoredUtc">When this restore finished.</param>
/// <param name="FwDataBytes">The size of the restored project file.</param>
/// <param name="ProposalRows">How many Proposal rows were put back.</param>
/// <param name="KeptProjectFile">The replaced project file, kept when it held issue changes made since the Apply.</param>
public sealed record StoreRestorePointResponse(string FwDataPath, string StorePath, string ProposalId,
    DateTimeOffset PointCreatedUtc, DateTimeOffset RestoredUtc, long FwDataBytes, int ProposalRows,
    string? KeptProjectFile = null);
