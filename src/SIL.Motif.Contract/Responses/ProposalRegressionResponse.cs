namespace SIL.Motif.Contract.Responses;

/// <summary>One word a Proposal lists for the Regression Selection.</summary>
/// <param name="Word">The word, in NFD.</param>
/// <param name="Reason">Why it is listed; null for a word only measured.</param>
/// <param name="ListedBy">Who listed it.</param>
/// <param name="ListedUtc">When it was listed.</param>
/// <param name="AppliedUtc">When Apply carried it out; null until then.</param>
public sealed record ProposalRegressionWordView(string Word, string? Reason, string ListedBy, string ListedUtc, string? AppliedUtc);

/// <summary>
/// What a Proposal says about the Regression Selection. The lists reach it only when the Proposal is Applied; a Proposal
/// that closes without being applied leaves the Regression Selection as it was.
/// </summary>
/// <param name="Add">Words Apply adds.</param>
/// <param name="SetAside">Active words Apply sets aside.</param>
/// <param name="Remove">Words Apply deletes.</param>
/// <param name="Measure">Words measured and not added.</param>
/// <param name="WorkingSet">The words a Trial of the Proposal measures in addition to the Regression Selection that Apply has not yet carried out: the added and the measured words.</param>
public sealed record ProposalRegressionView(
    IReadOnlyList<ProposalRegressionWordView> Add, IReadOnlyList<ProposalRegressionWordView> SetAside,
    IReadOnlyList<ProposalRegressionWordView> Remove, IReadOnlyList<ProposalRegressionWordView> Measure,
    IReadOnlyList<string> WorkingSet);

/// <summary>The Proposal's lists after an edit.</summary>
/// <param name="ProposalId">The Proposal.</param>
/// <param name="Listed">The words the edit listed, in the order given.</param>
/// <param name="Dropped">The words the edit took off the lists.</param>
/// <param name="Lists">The Proposal's lists now.</param>
public sealed record ProposalRegressionResponse(string ProposalId, IReadOnlyList<string> Listed, IReadOnlyList<string> Dropped,
    ProposalRegressionView Lists);
