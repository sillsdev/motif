namespace SIL.Motif.Commands.Requests;

public sealed record ShowConfigRequest(string FwDataPath, string ProductVersion);

/// <summary>Converts ids between the canonical form a Proposal names and the guid form a project file stores.</summary>
/// <param name="Ids">Each id, in either form.</param>
public sealed record IdConvertRequest(IReadOnlyList<string> Ids);
