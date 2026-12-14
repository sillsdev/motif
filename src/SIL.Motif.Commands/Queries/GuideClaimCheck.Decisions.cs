using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

public static partial class GuideClaimCheck
{
    private const string DiscussionField = "CmPossibility.Discussion";

    /// <summary>
    /// The open Drafts (the pending changes included) that edit the Discussion of a Baseline section, as (Draft name, section number) pairs. It reads
    /// operations only, so a section a Draft adds is not listed: it has no row in the Baseline's Guide.
    /// </summary>
    internal static IReadOnlyList<(string Draft, string Gdr)> StagedDiscussions(MotifDatabase database, IReadOnlyList<(string Gdr, Guid Id, int Decisions)> baseline)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(baseline);
        var labels = baseline.ToDictionary(row => row.Id, row => row.Gdr);
        var found = new List<(string, string)>();
        foreach (var draft in new ProposalRepository(database).ListDrafts())
        {
            if (draft.DraftName is not { } name || ProposalCommands.OperationsOf(database, name) is not { Succeeded: true } operations) continue;
            foreach (var gdr in operations.Value!.Where(operation => operation.Kind == TextParagraphsOperationKinds.Set && operation.Target is { } target
                         && labels.ContainsKey(target.ToGuid()) && operation.After is { } after && TextParagraphsPayload.Parse(after).Field == DiscussionField)
                         .Select(operation => labels[operation.Target!.Value.ToGuid()]).Distinct(StringComparer.Ordinal))
                found.Add((name, gdr));
        }
        return found;
    }

    /// <summary>
    /// Per section number, the judgement calls the Baseline records and how many more an open Draft stages: each staged section is read as its Draft lays
    /// it over the Baseline, and the most any one Draft holds beyond the Baseline's count is reported. Only the sections a Draft edits are read.
    /// </summary>
    internal static IReadOnlyDictionary<string, (int Recorded, int Staged)> Decisions(string projectPath, IReadOnlyList<(string Gdr, Guid Id, int Decisions)> baseline,
        IReadOnlyList<(string Draft, string Gdr)> openDrafts)
    {
        ArgumentNullException.ThrowIfNull(projectPath);
        var result = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        foreach (var row in baseline) result[row.Gdr] = (row.Decisions, 0);
        foreach (var (draft, gdr) in openDrafts)
        {
            var shown = GdrQuery.ShowWithOperations(new GdrShowRequest(projectPath, gdr, AsOf: draft));
            if (!shown.Succeeded) continue;
            var count = GuideDecisions.Count(shown.Value!.Section.Discussion.Select(paragraph => (paragraph.Style, string.Concat(paragraph.Runs.Select(run => run.Text)))));
            var (recorded, staged) = result[gdr];
            result[gdr] = (recorded, Math.Max(staged, count - recorded));
        }
        return result;
    }
}
