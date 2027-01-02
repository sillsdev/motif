namespace SIL.Motif.Contract.Responses;

/// <summary>What <c>proposal trial --out</c> reports after writing every row a Trial gate reads to one file.</summary>
/// <param name="Path">The JSON Lines file written, one row per line: <c>{"kind":"retirement","row":...}</c> <c>{"kind":"loss","flag":...,"row":...}</c>, <c>{"kind":"stopped","row":...}</c>, <c>{"kind":"gained","row":...}</c>, <c>{"kind":"lost","row":...}</c> or <c>{"kind":"witness","row":...}</c> (one export case, including <c>explicitInput</c>).</param>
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
/// <param name="TrialJobId">The Trial job whose retained export supplied the witness rows.</param>
/// <param name="WitnessRows">How many <c>witness</c> lines the file holds: every case of the export, in its frozen order; always its submitted count.</param>
/// <param name="StoppedRows">How many <c>stopped</c> lines the file holds: every stopped case of the Trial, though the report line names only the first few.</param>
/// <param name="ComparisonComplete">Whether the Trial measured every expanded form on both sides without interruption.</param>
/// <param name="LossLists">One entry per loss flag: how many rows matched, and whether the list is complete.</param>
/// <param name="GainedRows">How many <c>gained</c> lines (newly parsed wordforms) the file holds; null when <c>gained</c> was not selected.</param>
/// <param name="LostRows">How many <c>lost</c> lines (newly unparsed wordforms) the file holds; null when <c>lost</c> was not selected.</param>
public sealed record TrialReportRowsSummary(
    string Path, int Rows, int RetirementRows, int SignatureRows, long Bytes, string Sha256, string ReportId,
    string ReportDigest, bool HasAttestation, bool Complete, IReadOnlyList<string> WaivedWords,
    IReadOnlyList<string> Limitations, string TrialJobId, int WitnessRows, bool ComparisonComplete, IReadOnlyList<TrialLossList> LossLists, int StoppedRows = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? GainedRows = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? LostRows = null);

/// <summary>The rows one loss flag lists in a saved Trial report.</summary>
/// <param name="Flag">The review flag id, such as <c>new-word-failures</c>.</param>
/// <param name="TotalMatching">The report's count of rows with the flag.</param>
/// <param name="Written">How many rows were written to the file.</param>
/// <param name="ListAvailability">The report page's availability; always complete in a written file.</param>
public sealed record TrialLossList(string Flag, long? TotalMatching, int Written, string ListAvailability);
