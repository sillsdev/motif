namespace SIL.Motif.Commands.Requests;

public sealed record ShowConfigRequest(string FwDataPath, string ProductVersion);

public sealed record ListReportKindsRequest();

/// <summary>Selects a registered report over a retained Assessment.</summary>
/// <param name="FwDataPath">The recorded project path.</param>
/// <param name="ProductVersion">The Motif product version writing the store.</param>
/// <param name="AssessmentId">The retained Assessment to read; null selects the command's default Assessment.</param>
/// <param name="Kind">The declared report kind or diagnostic code to select.</param>
/// <param name="Word">The exact word form to read.</param>
/// <param name="Text">The report's text selector, when supplied.</param>
/// <param name="Out">A file to write the whole report to; the reply is then its header and receipt. A report over the read budget is refused without one.</param>
/// <param name="Force">Whether out may replace an existing file.</param>
public sealed record ProduceReportRequest(
    string FwDataPath, string ProductVersion, string? AssessmentId, string Kind, string? Word, string? Text, string? Out = null, bool Force = false);

/// <summary>Selects two retained Assessments to compare.</summary>
/// <param name="FwDataPath">The recorded project path.</param>
/// <param name="ProductVersion">The Motif product version writing the store.</param>
/// <param name="FromAssessmentId">The earlier retained Assessment in the comparison.</param>
/// <param name="ToAssessmentId">The later retained Assessment in the comparison.</param>
public sealed record ProduceComparisonRequest(
    string FwDataPath, string ProductVersion, string FromAssessmentId, string ToAssessmentId);

/// <summary>Converts ids between the canonical form a Proposal names and the guid form a project file stores.</summary>
/// <param name="Ids">Each id, in either form.</param>
public sealed record IdConvertRequest(IReadOnlyList<string> Ids);
