using System.Text.Json.Serialization;
using SIL.Motif.Contract.Parsimony;

namespace SIL.Motif.Contract.Responses;

/// <summary>One finding in a Trial's comparison. Only the first new ones are named.</summary>
public sealed record TrialParsimonyFinding(string FindingId, string EvidenceDigest,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null);

/// <summary>
/// One check's change from the saved grammar to the Proposal's. A count is null when the check could not say, never
/// zero. <paramref name="Limitation"/> says why the findings of the two sides could not be compared.
/// </summary>
public sealed record TrialParsimonyCheck(string MeasureId, string Unit, string Tier, ParsimonyMeasureStatus Status,
    long? Before, long? After, long Limit, bool? OverLimit, string? Limitation,
    IReadOnlyList<TrialParsimonyFinding> Added, IReadOnlyList<TrialParsimonyFinding> Removed,
    IReadOnlyList<TrialParsimonyFinding> EvidenceChanged, IReadOnlyList<TrialParsimonyFinding> Unchanged);

/// <summary>What Parsimony said about one Trial's Proposal, or why it said nothing.</summary>
/// <param name="NotAvailableReason">Why no check ran, or null when the checks ran.</param>
/// <param name="Checks">Each check's change.</param>
/// <param name="Warnings">One line for each count that rose, and one counting the checks that could not be compared.</param>
public sealed record TrialParsimony(string? NotAvailableReason, IReadOnlyList<TrialParsimonyCheck> Checks,
    IReadOnlyList<string> Warnings);
