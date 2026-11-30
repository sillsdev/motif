namespace SIL.Motif.Contract.Responses;

/// <summary>What <c>proposal trial --out</c> reports after writing every retirement row of a saved Trial to one file.</summary>
/// <param name="Path">The JSON Lines file written, one row per line.</param>
/// <param name="Rows">How many rows it holds: the rows without a signature first, then every signature row.</param>
/// <param name="SignatureRows">How many of them carry a signature.</param>
/// <param name="Bytes">The file size.</param>
/// <param name="Sha256">The SHA-256 of the file, as lower-case hex.</param>
/// <param name="ReportId">The saved report the rows came from.</param>
/// <param name="ReportDigest">The digest of that report.</param>
/// <param name="Complete">The report's retirement attestation: true only when the signature rows cover the whole retirement multiset.</param>
/// <param name="WaivedWords">The waived words the attestation covers.</param>
/// <param name="Limitations">Why the attestation is incomplete; empty when it is complete.</param>
public sealed record TrialRetirementExportSummary(
    string Path, int Rows, int SignatureRows, long Bytes, string Sha256, string ReportId, string ReportDigest,
    bool Complete, IReadOnlyList<string> WaivedWords, IReadOnlyList<string> Limitations);
