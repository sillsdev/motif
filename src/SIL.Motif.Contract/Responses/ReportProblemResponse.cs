using System.Collections.Generic;

namespace SIL.Motif.Contract.Responses;

/// <summary>A local redacted diagnostic bundle that is never sent or filed automatically.</summary>
/// <param name="Preview">Always true; this verb only builds a local redacted bundle.</param>
/// <param name="Sent">Always false; Motif never sends diagnostic bundles automatically.</param>
/// <param name="MotifVersion">The running Motif product version.</param>
/// <param name="Runtime">The .NET runtime description.</param>
/// <param name="OperatingSystem">The operating system platform description.</param>
/// <param name="ProjectLabel">Redacted placeholder for the inspected project (<c>&lt;project&gt;</c> or <c>&lt;none&gt;</c>).</param>
/// <param name="FlexOpen">Whether FieldWorks currently holds the project lock, or <see langword="null"/> without a project.</param>
/// <param name="ExternalChangeDetected">Whether external edits were detected, or <see langword="null"/> without a project.</param>
/// <param name="CacheState">Health of Motif's disposable SQLite cache, or <see langword="null"/> without a project.</param>
/// <param name="PendingUndoCount">Count of sequential restore points, or <see langword="null"/> without a project.</param>
/// <param name="ReconciliationNeeded">Whether an interrupted Apply marker exists, or <see langword="null"/> without a project.</param>
/// <param name="RedactedLogLines">Recent diagnostic log entries with paths, usernames, and text content removed.</param>
/// <param name="StrippedCategories">Data categories excluded or redacted from this bundle.</param>
/// <param name="Summary">Short plain-English summary confirming nothing was sent.</param>
public sealed record ReportProblemResponse(
    bool Preview,
    bool Sent,
    string MotifVersion,
    string Runtime,
    string OperatingSystem,
    string ProjectLabel,
    bool? FlexOpen,
    bool? ExternalChangeDetected,
    string? CacheState,
    int? PendingUndoCount,
    bool? ReconciliationNeeded,
    IReadOnlyList<string> RedactedLogLines,
    IReadOnlyList<string> StrippedCategories,
    string Summary);
