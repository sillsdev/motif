using System.Globalization;
using SIL.Motif.Contract.Requests;
using SIL.Motif.LiveHost.Issues;

namespace SIL.Motif.Commands;

public static partial class IssueCommands
{
    /// <summary>The value of <c>filed-by</c> on an issue <c>proposal finalize</c> filed.</summary>
    private const string FiledByFinalize = "finalize";

    internal sealed record FinalizedProposal(string ProposalId, string Label, string Description, int? Rung,
        IReadOnlyList<int> Tried, string? Cite, bool Mechanism, IReadOnlyList<string> LinkedIssues);

    private sealed record Tracked(string ItemId, bool Filed, bool Changed);

    /// <summary>
    /// Records a finalized Proposal in the project: its rung on the open issues it resolves, or a new issue when it resolves
    /// none. The Proposal is already finalized, so every failure comes back as a problem to repair and never as a throw.
    /// </summary>
    internal static (string? ItemId, bool Filed, string? Problem) TrackFinalized(string fwDataPath, FinalizedProposal proposal, Actor actor)
    {
        var author = IssueAuthor.From(actor, null);
        string? known = proposal.LinkedIssues.Count > 0 ? proposal.LinkedIssues[0] : null;
        string reason;
        try
        {
            // A saved project that already says all of this is neither locked nor saved.
            var saved = ProjectStoreCommand.LocateProject(fwDataPath) is { Succeeded: true, Value: { } project } ? TryReadTree(project) : null;
            if (saved is not null && Resolved(saved, proposal) is { Count: > 0 } resolved && !resolved.Any(node => NeedsLadder(node, proposal)))
                return (resolved[0].DisplayId, false, null);
            var outcome = WriteProject(fwDataPath, "Track Motif Proposal", editor => Track(editor, proposal, author), tracked => tracked.Changed);
            if (outcome.Succeeded) return (outcome.Value!.ItemId, outcome.Value.Filed, null);
            reason = outcome.Refusal!.Message;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            reason = exception.Message;
        }
        var interpretation = author.IsAgent ? " --interpretation <text>" : "";
        var repair = known is not null
            ? $"Set it with 'motif issue edit {known} --project <fwdata> --rung {proposal.Rung} --rung-tried <n,n>{interpretation}'."
            : $"Add one with 'motif issue add --project <fwdata> --title <title>{interpretation}' and link it with " +
              $"'motif proposal link {proposal.ProposalId} --project <fwdata> --resolves <BI-n>'.";
        var missing = known is not null ? $"its rung is not recorded on {known}" : "no issue in the project tracks it";
        return (known, false, $"The Proposal is finalized but {missing}: {reason} {repair}");
    }

    private static Tracked Track(MotifIssueEditor editor, FinalizedProposal proposal, IssueAuthor author)
    {
        var resolved = Resolved(editor.Tree, proposal);
        if (resolved.Count > 0)
        {
            var stale = resolved.Where(node => NeedsLadder(node, proposal)).ToList();
            foreach (var node in stale)
                editor.ChangeData(node.Guid, values =>
                {
                    if (proposal.Rung is { } rung) values["rung"] = rung.ToString(CultureInfo.InvariantCulture);
                    else values.Remove("rung");
                    if (Rungs(proposal.Tried) is { } tried) values["rung-tried"] = tried;
                    else values.Remove("rung-tried");
                }, author.By);
            return new Tracked(resolved[0].DisplayId, false, stale.Count > 0);
        }
        var data = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["filed-by"] = FiledByFinalize,
            ["links"] = IssueLinkKinds.ResolvedBy + "=" + proposal.ProposalId,
        };
        Put(data, "rung", proposal.Rung?.ToString(CultureInfo.InvariantCulture));
        Put(data, "rung-tried", Rungs(proposal.Tried));
        Put(data, "cites", proposal.Cite);
        var title = proposal.Label.ReplaceLineEndings(" ");
        var created = editor.Add(new MotifIssueNew(title, proposal.Description, null, null, author.By, author.Session, data, PlainIntent: true));
        return new Tracked(created.DisplayId, true, true);
    }

    // The issues the Proposal already resolves, by its own link or by the issue's.
    private static IReadOnlyList<MotifIssueNode> Resolved(MotifIssueTree tree, FinalizedProposal proposal) =>
        tree.All.Where(node => proposal.LinkedIssues.Contains(node.DisplayId, StringComparer.OrdinalIgnoreCase) ||
            LinkTokens(node).Contains(IssueLinkKinds.ResolvedBy + "=" + proposal.ProposalId, StringComparer.Ordinal)).ToList();

    private static bool NeedsLadder(MotifIssueNode node, FinalizedProposal proposal) =>
        proposal.Mechanism && !MotifIssueStatuses.IsClosed(node.Status) && node.Data is { } data &&
        (data.Values.GetValueOrDefault("rung") != proposal.Rung?.ToString(CultureInfo.InvariantCulture) ||
         data.Values.GetValueOrDefault("rung-tried") != Rungs(proposal.Tried));
}
