namespace SIL.Motif.Contract.Requests;

/// <summary>Reads a project's live status, locks, store health, active job, and latest saved change.</summary>
/// <param name="ProjectPath">The FieldWorks .fwdata project path.</param>
public sealed record StatusRequest(string ProjectPath);
