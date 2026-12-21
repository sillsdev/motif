namespace SIL.Motif.Contract.Responses;

/// <summary>A lower rung of the mechanism ladder that a Proposal's author tried first, and why it did not work.</summary>
/// <param name="Rung">The rung, counting from 1 at "categories and co-occurrence".</param>
/// <param name="WhyFailed">Why that rung could not do the job.</param>
public sealed record BlackRungTried(int Rung, string WhyFailed);

/// <summary>
/// What a Proposal says about Andy Black's mechanism ladder: the rung it uses, or why the ladder does not apply. The
/// record is kept with the Proposal and carried across store upgrades as person-written data.
/// </summary>
/// <param name="Kind"><c>mechanism</c> or <c>not-applicable</c>.</param>
/// <param name="Rung">For a mechanism, the rung used, 1 to 6.</param>
/// <param name="Section">For a mechanism, the section of Black's text that supports the rung.</param>
/// <param name="Tried">For a mechanism, every lower rung with why it failed.</param>
/// <param name="Category">For not-applicable, one of <c>bug-fix</c>, <c>cleanup</c>, <c>lexicon</c>, <c>senses</c>, <c>glosses</c> or <c>guide</c>.</param>
/// <param name="Reason">For not-applicable, a line saying why the ladder does not apply.</param>
/// <param name="Corrects">For a bug-fix, the applied Proposal it corrects.</param>
public sealed record BlackRecordView(
    string Kind, int? Rung, string? Section, IReadOnlyList<BlackRungTried> Tried, string? Category, string? Reason, string? Corrects);

/// <summary>The Black record of one Proposal or Draft as it now stands.</summary>
/// <param name="ProposalId">The Proposal the record belongs to.</param>
/// <param name="Record">The record.</param>
/// <param name="Note">What changed, in a sentence.</param>
public sealed record BlackRecordResponse(string ProposalId, BlackRecordView Record, string Note);
