namespace SIL.Motif.Contract.Requests;

/// <summary>A request to make a working scratch copy of a FieldWorks project.</summary>
/// <param name="ProjectPath">The saved <c>.fwdata</c> of the project to copy.</param>
/// <param name="To">The <c>.fwdata</c> path of the copy; its folder is created when missing.</param>
public sealed record ProjectCopyRequest(string ProjectPath, string To);
