namespace SIL.Motif.Contract.Requests;

/// <summary>Puts a project back to the state it had before its last Apply, from the restore point Apply wrote.</summary>
/// <param name="ProjectPath">The FieldWorks project's data-file path.</param>
/// <param name="DropIssueChanges">Restore although issue changes were made since that Apply, losing them from the project.</param>
public sealed record StoreRestorePointRequest(string ProjectPath, bool DropIssueChanges = false);
