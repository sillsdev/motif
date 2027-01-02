namespace SIL.Motif.Commands.Requests;

public sealed record ShowConfigRequest(string FwDataPath, string ProductVersion);

/// <summary>Turns a plain word list into a validated, registered, and optionally activated review word set.</summary>
/// <param name="FwDataPath">The recorded project path.</param>
/// <param name="ProductVersion">The Motif product version writing the store.</param>
/// <param name="Id">Lowercase ASCII identifier for the review word set.</param>
/// <param name="Name">Human-readable name for the review word set.</param>
/// <param name="Role">Review role: negative, regression, or reference.</param>
/// <param name="WordsPath">Path to a UTF-8 word list file with one word per line.</param>
/// <param name="Reason">Why these words belong in this review word set.</param>
/// <param name="ConfirmedBy">Who confirmed these words; required so unread lists are not activated blindly.</param>
/// <param name="WritingSystemId">Optional vernacular writing system tag; defaults to the project's default vernacular writing system.</param>
/// <param name="OutPath">Optional destination manifest path; defaults to SharedSettings/&lt;id&gt;.jsonl.</param>
/// <param name="Activate">When true, adds the set id to [gate] word-sets; false registers it without activating.</param>
public sealed record AddReviewWordSetRequest(
    string FwDataPath,
    string ProductVersion,
    string Id,
    string Name,
    string Role,
    string WordsPath,
    string Reason,
    string ConfirmedBy,
    string? WritingSystemId = null,
    string? OutPath = null,
    bool Activate = true);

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

/// <summary>Converts ids between the canonical form a Proposal names and the guid form a project file stores.</summary>
/// <param name="Ids">Each id, in either form.</param>
public sealed record IdConvertRequest(IReadOnlyList<string> Ids);
