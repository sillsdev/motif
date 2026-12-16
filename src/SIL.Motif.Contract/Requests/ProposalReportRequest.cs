namespace SIL.Motif.Contract.Requests;

/// <summary>Reads one Proposal's single report: its grammar change, its latest Trial's word changes, parser work and open warnings.</summary>
/// <param name="ProjectPath">The FieldWorks project whose Motif store holds the Proposal.</param>
/// <param name="ProposalId">The Proposal to report on.</param>
/// <param name="Format"><c>md</c> (the default) or <c>json</c>.</param>
/// <param name="Words">How many items each list shows, 1 to 50; counts are never cut.</param>
/// <param name="Parsimony">Whether to add the latest Parsimony Report's summary.</param>
public sealed record ProposalReportRequest(string ProjectPath, string ProposalId, string? Format = null, int? Words = null, bool Parsimony = false)
{
    /// <summary>The default for <see cref="Words"/>.</summary>
    public const int DefaultWords = 10;

    /// <summary>The most words one list may show.</summary>
    public const int MaximumWords = 50;
}
