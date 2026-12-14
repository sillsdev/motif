namespace SIL.Motif.Contract.Requests;

/// <summary>Puts a project back to the state it had before its last Apply, from the restore point Apply wrote.</summary>
/// <param name="ProjectPath">The FieldWorks project's data-file path.</param>
public sealed record StoreRestorePointRequest(string ProjectPath);
