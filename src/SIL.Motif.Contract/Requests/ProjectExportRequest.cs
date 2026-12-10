namespace SIL.Motif.Contract.Requests;

/// <summary>A request to export a FieldWorks project as a <c>.fwbackup</c> that FieldWorks's Restore accepts.</summary>
/// <param name="ProjectPath">The saved <c>.fwdata</c> of the project to export.</param>
/// <param name="Out">The <c>.fwbackup</c> file to write, or an existing folder to put a file in with FieldWorks's own name.</param>
/// <param name="Comment">The backup's comment, which FieldWorks puts in the file name.</param>
/// <param name="IncludeConfigurationSettings">Field visibilities, columns, dictionary layouts and interlinear settings.</param>
/// <param name="IncludeLinkedFiles">Pictures, media and other linked files.</param>
/// <param name="IncludeSupportingFiles">The files in the project's SupportingFiles folder.</param>
/// <param name="IncludeSpellCheckAdditions">Spell-checking additions.</param>
/// <param name="IncludeSendReceiveData">The Send/Receive repository data.</param>
/// <param name="Force">Replaces <paramref name="Out"/> when it exists.</param>
public sealed record ProjectExportRequest(
    string ProjectPath, string Out, string? Comment = null, bool IncludeConfigurationSettings = false,
    bool IncludeLinkedFiles = false, bool IncludeSupportingFiles = false, bool IncludeSpellCheckAdditions = false,
    bool IncludeSendReceiveData = false, bool Force = false);
