using SIL.Motif.Host;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Reads what Motif has recorded about a project from its own store: the current Baseline capture and
/// every Baseline Assessment run (design decision 4's <c>assess</c>), newest first.
/// </summary>
/// <remarks>
/// The store keeps one current-Baseline row per project (<see cref="BaselineRepository"/>'s
/// <c>ON CONFLICT(ProjectKey) DO UPDATE</c>), not a capture history, so at most one Baseline entry is ever
/// produced here.
/// </remarks>
public static class ProjectHistoryQuery
{
    public static CommandOutcome<ProjectHistoryResponse> Query(ProjectHistoryRequest request) =>
        ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<ProjectHistoryResponse>.Success(new([])),
            (database, project) =>
        {
            var workspaceKey = ProjectWorkspaceKey.Compute(project);
            var entries = new List<ProjectHistoryEntry>();

            var baseline = new BaselineRepository(database).GetCurrent(workspaceKey);
            if (baseline is not null)
                entries.Add(new ProjectHistoryEntry(baseline.PublishedUtc, ProjectHistoryKind.Baseline, "Baseline captured."));

            var assessments = new AssessmentRepository(database);
            foreach (var run in assessments.ListBaselineOutcomeSummaries(AssessmentKind.Coverage.ToStoredKind()))
                entries.Add(BuildAssessmentEntry(run));

            return CommandOutcome<ProjectHistoryResponse>.Success(
                new ProjectHistoryResponse(entries.OrderByDescending(entry => entry.At).ToList()));
        });

    // One assess run always records exactly one Coverage row, so this never double-counts its other kinds.
    private static ProjectHistoryEntry BuildAssessmentEntry(AssessmentRepository.BaselineOutcomeSummary run)
    {
        var at = DateTimeOffset.ParseExact(run.SavedUtc, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        return new ProjectHistoryEntry(
            at, ProjectHistoryKind.Assessment, AssessmentWordRows.CompletionSummary(run.Complete, run.Incomplete, run.Skipped));
    }

    private static string ResolveProductVersion() => MotifProductVersion.CurrentText;
}
