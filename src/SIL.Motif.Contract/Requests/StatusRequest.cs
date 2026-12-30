namespace SIL.Motif.Contract.Requests;

/// <summary>Reads a project's live status, locks, store health, active job, and latest saved change.</summary>
/// <param name="ProjectPath">The FieldWorks .fwdata project path.</param>
/// <param name="Repair">When true, explicitly clears stale Trial locks and recovers or verifies the Motif store.</param>
public sealed record StatusRequest(string ProjectPath, bool Repair = false);
