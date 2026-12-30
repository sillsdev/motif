namespace SIL.Motif.Contract.Requests;

/// <summary>Undoes the most recent Apply using its existing pre-Apply restore point.</summary>
/// <param name="ProjectPath">The FieldWorks .fwdata project path.</param>
public sealed record UndoRequest(string ProjectPath);
