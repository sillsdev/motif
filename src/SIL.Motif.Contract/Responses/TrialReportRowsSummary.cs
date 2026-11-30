namespace SIL.Motif.Contract.Responses;

/// <summary>What <c>proposal trial --out</c> reports after writing every row a Trial gate reads to one file.</summary>
/// <param name="Path">The JSON Lines file written, one row per line: <c>{"kind":"retirement","row":...}</c> or <c>{"kind":"loss","flag":...,"row":...}</c>.</param>
/// <param name="Rows">How many lines it holds.</param>
/// <param name="RetirementRows">How many are retirement rows (rows without a signature first, then signature rows).</param>
/// <param name="SignatureRows">How many retirement rows carry a signature.</param>
/// <param name="Bytes">The file size.</param>
/// <param name="Sha256">The SHA-256 of the file, as lower-case hex.</param>
/// <param name="ReportId">The saved report the rows came from.</param>
/// <param name="ReportDigest">The digest of that report.</param>
/// <param name="Complete">The retirement attestation's verdict only; false when the report has none. A successful export always holds every loss row, so it has no separate loss-completeness flag.</param>
/// <param name="HasAttestation">Whether the report carries a retirement attestation at all.</param>
/// <param name="WaivedWords">The waived words the attestation covers.</param>
/// <param name="Limitations">Why the attestation is incomplete; empty when it is complete.</param>
/// <param name="LossLists">One entry per loss flag: how many rows matched, and whether the list is complete.</param>
public sealed record TrialReportRowsSummary(
    string Path, int Rows, int RetirementRows, int SignatureRows, long Bytes, string Sha256, string ReportId,
    string ReportDigest, bool HasAttestation, bool Complete, IReadOnlyList<string> WaivedWords,
    IReadOnlyList<string> Limitations, IReadOnlyList<TrialLossList> LossLists);

/// <summary>The rows one loss flag lists in a saved Trial report.</summary>
/// <param name="Flag">The review flag id, such as <c>new-word-failures</c>.</param>
/// <param name="TotalMatching">The report's count of rows with the flag.</param>
/// <param name="Written">How many rows were written to the file.</param>
/// <param name="ListAvailability">The report page's availability; always complete in a written file.</param>
public sealed record TrialLossList(string Flag, long? TotalMatching, int Written, string ListAvailability);
