using System.Text.Json.Nodes;

namespace SIL.Motif.Contract.Responses;

/// <summary>One Proposal's report as the document and as the text a person reads.</summary>
/// <param name="Report">The <c>motif.proposal.report.v1</c> document.</param>
/// <param name="Text">The report in the format asked for: markdown, or the document's JSON.</param>
public sealed record ProposalReportResponse(JsonObject Report, [property: System.Text.Json.Serialization.JsonIgnore] string Text);
