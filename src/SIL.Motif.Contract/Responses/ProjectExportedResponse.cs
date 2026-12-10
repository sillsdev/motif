namespace SIL.Motif.Contract.Responses;

/// <summary>A <c>.fwbackup</c> written for a project.</summary>
/// <param name="SourcePath">The full path of the project that was exported.</param>
/// <param name="BackupPath">The full path of the <c>.fwbackup</c>.</param>
/// <param name="Bytes">The size of the <c>.fwbackup</c>.</param>
/// <param name="Included">The optional parts of the backup, by the name of their flag.</param>
/// <param name="SkippedFiles">Files FieldWorks's backup writer could not read and left out.</param>
public sealed record ProjectExportedResponse(
    string SourcePath, string BackupPath, long Bytes, IReadOnlyList<string> Included, IReadOnlyList<string> SkippedFiles);
