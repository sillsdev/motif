namespace SIL.Motif.Contract.Responses;

/// <summary>Progress snapshot of an active background job reported by <c>motif status</c>.</summary>
/// <param name="Id">The active job identifier.</param>
/// <param name="Step">The one-based current step number.</param>
/// <param name="TotalSteps">The total number of steps expected for this job.</param>
/// <param name="EtaSeconds">Estimated seconds remaining, or <see langword="null"/> when unknown.</param>
/// <param name="SafeToClose">Whether closing the assistant or terminal leaves the project file safe.</param>
public sealed record StatusActiveJob(string Id, int Step, int TotalSteps, int? EtaSeconds, bool SafeToClose);

/// <summary>Summary of the most recent recorded change reported by <c>motif status</c>.</summary>
/// <param name="Name">The human-readable label or Proposal id.</param>
/// <param name="Timestamp">The UTC ISO-8601 timestamp when the change was saved.</param>
/// <param name="Applied">True only when an atomic Receipt confirms the change was written to the project.</param>
public sealed record StatusSavedChange(string Name, string Timestamp, bool Applied);

/// <summary>Live project status snapshot for people, assistants, and host hooks.</summary>
/// <param name="ProjectPath">The resolved path to the FieldWorks <c>.fwdata</c> file.</param>
/// <param name="FlexOpen">Whether FieldWorks currently holds the project's <c>.lock</c> file.</param>
/// <param name="ExternalChangeDetected">Whether the project file changed outside Motif since the last recorded capture or apply.</param>
/// <param name="CacheState">Health of Motif's paired SQLite store: <c>healthy</c>, <c>stale</c>, <c>needs-resync</c>, or <c>missing-baseline</c>; <c>rebuilt</c> only after <c>--repair</c> actually upgraded and verified the store.</param>
/// <param name="ActiveJob">The currently active job, or <see langword="null"/> when idle.</param>
/// <param name="LastSavedChange">The latest recorded saved change, or <see langword="null"/> when none exists.</param>
/// <param name="PendingUndoCount">Number of sequential <c>.fwdata</c> restore points available on disk.</param>
/// <param name="ReconciliationNeeded">Whether an interrupted Apply marker requires a person to inspect the project.</param>
/// <param name="StaleLocksCleared">Number of stale Trial lock files removed (always 0 during read-only status; non-zero only when <c>--repair</c> ran).</param>
/// <param name="NextCommand">The exact next command to run when the project is not healthy, or <see langword="null"/> when no action is needed.</param>
/// <param name="Repaired">True only when <c>--repair</c> actually performed and verified recovery.</param>
/// <param name="RepairSummary">Plain-English summary of what <c>--repair</c> checked or recovered, or <see langword="null"/> for read-only status.</param>
/// <param name="StoreProblem">Why the store cannot be read when it needs an upgrade or an upgrade of it stopped; otherwise <see langword="null"/>.</param>
public sealed record StatusResponse(
    string ProjectPath,
    bool FlexOpen,
    bool ExternalChangeDetected,
    string CacheState,
    StatusActiveJob? ActiveJob,
    StatusSavedChange? LastSavedChange,
    int PendingUndoCount,
    bool ReconciliationNeeded = false,
    int StaleLocksCleared = 0,
    string? NextCommand = null,
    bool Repaired = false,
    string? RepairSummary = null,
    string? StoreProblem = null);
