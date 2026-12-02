namespace SIL.Motif.Contract.Requests;

/// <summary>
/// Lists on a Proposal the words it adds to the Regression Selection, sets aside, removes, and only measures, or drops
/// words from those lists. Nothing reaches the Regression Selection until the Proposal is Applied.
/// </summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="ProposalId">The open Proposal that carries the lists.</param>
/// <param name="Add">Words Apply adds to the Regression Selection; a Trial of the Proposal measures them as its working set.</param>
/// <param name="SetAside">Active Regression Selection words Apply sets aside.</param>
/// <param name="Remove">Regression Selection words Apply deletes for good.</param>
/// <param name="Measure">Words a Trial of the Proposal measures that Apply does not add.</param>
/// <param name="Drop">Words to take off the Proposal's lists again.</param>
/// <param name="Reason">Why the added, set-aside and removed words are listed; kept with each word. Required with any of those three.</param>
/// <param name="By">The person or lane listing them; defaults to the signed-in user.</param>
public sealed record ProposalRegressionRequest(string ProjectPath, string ProposalId, IReadOnlyList<string>? Add = null,
    IReadOnlyList<string>? SetAside = null, IReadOnlyList<string>? Remove = null, IReadOnlyList<string>? Measure = null,
    IReadOnlyList<string>? Drop = null, string? Reason = null, string? By = null);
