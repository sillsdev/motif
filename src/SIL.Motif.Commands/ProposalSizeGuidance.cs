using System.Text.Json;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Store;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// Builds the guidance-only size line shown at Trial and Finalize: running words this Proposal changes,
/// the largest open sized issue not already resolved by it, and finished open Drafts that could join it.
/// Guidance only: never blocks, holds, or changes an exit code.
/// </summary>
internal static class ProposalSizeGuidance
{
    /// <summary>Reads guidance for <paramref name="proposalId"/>; returns null when nothing is available.</summary>
    internal static SizeGuidance? Read(
        MotifDatabase database,
        ProjectLocator project,
        string proposalId,
        ReportView? report = null,
        string? intentDigest = null)
    {
        if (string.IsNullOrWhiteSpace(proposalId)) return null;

        var (runningWords, runningFrom) = report is not null
            ? ReadFromTrial(report)
            : ReadFromLatestStoredReport(database, project, proposalId, intentDigest);
        var (largestOpen, issueWords) = ReadIssueGuidance(database, project, proposalId);
        if (runningWords is null && issueWords is not null)
        {
            runningWords = issueWords;
            runningFrom = "issue";
        }
        var finishedDrafts = ReadFinishedDrafts(database, proposalId);

        var guidance = new SizeGuidance
        {
            RunningWordsChanged = runningWords,
            RunningWordsFrom = runningWords is null ? null : runningFrom,
            LargestOpenIssue = largestOpen,
            FinishedDrafts = finishedDrafts.Count == 0 ? null : finishedDrafts,
        };
        return guidance.HasAny ? guidance : null;
    }

    private static (long? Words, string? From) ReadFromTrial(ReportView? report)
    {
        if (report?.ChangeFacts is not { } facts) return (null, null);
        if (facts.Incomplete || facts.Kinds.Any(kind => kind.Kind == TrialChangeKind.NotCompared))
            return (null, null);
        if (facts.Kinds.Count == 0)
            return (0L, "trial");
        if (facts.Kinds.Any(kind => kind.Group.Uses is null))
            return (null, null);
        return (facts.Kinds.Sum(kind => kind.Group.Uses!.Value), "trial");
    }

    private static (long? Words, string? From) ReadFromLatestStoredReport(
        MotifDatabase database,
        ProjectLocator project,
        string proposalId,
        string? intentDigest)
    {
        if (string.IsNullOrWhiteSpace(intentDigest)) return (null, null);
        try
        {
            var projectKey = SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(project);
            string? reportId;
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = $"""
                    SELECT ReportId FROM ReviewReports
                    WHERE ProjectKey=$project AND ProposalId=$proposal
                    ORDER BY {ReviewReportRepository.JudgedAtSql()} DESC, ReportId DESC LIMIT 1;
                    """;
                command.Parameters.AddWithValue("$project", projectKey);
                command.Parameters.AddWithValue("$proposal", proposalId);
                reportId = command.ExecuteScalar() as string;
            }
            if (reportId is null) return (null, null);
            var stored = new ReviewReportRepository(database).ReadManifest(new ReviewReportId(reportId));
            if (stored is null || !string.Equals(stored.Summary.Pins.IntentDigest, intentDigest, StringComparison.Ordinal))
                return (null, null);
            return ReadFromTrial(stored.Summary);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
        {
            return (null, null);
        }
    }

    private static (LargestOpenIssue? Largest, long? ResolvedWords) ReadIssueGuidance(
        MotifDatabase database,
        ProjectLocator project,
        string proposalId)
    {
        try
        {
            var tree = IssueCommands.TryReadTree(project);
            if (tree is null || tree.All.Count == 0) return (null, null);

            var resolvedRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var link in new BacklogRepository(database).AllLinks())
            {
                if (link.Kind != BacklogLinkKinds.Resolves || link.ClearedUtc is not null) continue;
                if (string.Equals(link.OwnerId, proposalId, StringComparison.OrdinalIgnoreCase))
                    resolvedRefs.Add(link.Ref);
            }

            var views = tree.All.Select(node => (Node: node, View: IssueViews.Build(tree, node))).ToArray();
            var resolvedGuids = new HashSet<Guid>();
            foreach (var (node, view) in views)
            {
                var matched =
                    resolvedRefs.Contains(view.RecordId) ||
                    resolvedRefs.Contains(view.Id) ||
                    view.Links.Any(link => link.Kind == IssueLinkKinds.Resolves &&
                        string.Equals(link.Ref, proposalId, StringComparison.OrdinalIgnoreCase));
                if (matched) resolvedGuids.Add(node.Guid);
            }

            var largestView = views
                .Where(item => item.View.Status == "open" &&
                    item.View.Size is not null &&
                    !resolvedGuids.Contains(item.Node.Guid))
                .OrderByDescending(item => item.View.Size!.Value)
                .Select(item => item.View)
                .FirstOrDefault();
            var largest = largestView is null
                ? null
                : new LargestOpenIssue(largestView.Id, largestView.Size!.Value, largestView.Title);

            var resolvedSized = views
                .Where(item => resolvedGuids.Contains(item.Node.Guid) && item.View.Size is not null)
                .ToArray();
            long? resolvedWords = null;
            if (resolvedSized.Length > 0)
            {
                var resolvedSizedGuids = resolvedSized.Select(item => item.Node.Guid).ToHashSet();
                var leafSized = resolvedSized.Where(item => !HasDescendantIn(item.Node, resolvedSizedGuids));
                var total = leafSized.Sum(item => item.View.Size!.Value);
                if (total > 0) resolvedWords = total;
            }

            return (largest, resolvedWords);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
        {
            return (null, null);
        }
    }

    private static bool HasDescendantIn(MotifIssueNode node, HashSet<Guid> targets)
    {
        foreach (var child in node.Children)
        {
            if (targets.Contains(child.Guid) || HasDescendantIn(child, targets))
                return true;
        }
        return false;
    }

    private static IReadOnlyList<FinishedDraftSummary> ReadFinishedDrafts(MotifDatabase database, string proposalId)
    {
        try
        {
            var finished = new List<FinishedDraftSummary>();
            foreach (var record in new ProposalRepository(database).ListDrafts())
            {
                if (record.IsPendingChanges) continue;
                if (string.IsNullOrWhiteSpace(record.DraftName)) continue;
                if (string.Equals(record.ProposalId.Value, proposalId, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrWhiteSpace(record.Rationale)) continue;
                if (string.IsNullOrWhiteSpace(record.ProposalJson)) continue;

                DraftDocument draft;
                try { draft = ProposalCommands.DeserializeDraft(record.ProposalJson); }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException) { continue; }
                if (draft.Operations.Count == 0) continue;
                if (string.IsNullOrWhiteSpace(draft.Label)) continue;

                finished.Add(new FinishedDraftSummary(
                    record.DraftName,
                    string.IsNullOrWhiteSpace(draft.ProposalId) ? record.ProposalId.Value : draft.ProposalId,
                    draft.Label.Trim(),
                    draft.Operations.Count));
            }
            return finished;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
        {
            return [];
        }
    }
}
