namespace SIL.Motif.Contract.Requests;

/// <summary>Builds a local redacted diagnostic bundle without sending anything externally.</summary>
/// <param name="ProjectPath">Optional FieldWorks .fwdata project path to inspect.</param>
/// <param name="Preview">When true, emits only the local redacted bundle; nothing is ever sent automatically.</param>
public sealed record ReportProblemRequest(string? ProjectPath = null, bool Preview = true);
