using System.Globalization;
using SIL.LCModel;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.LiveHost.Issues;

namespace SIL.Motif.Commands;

public static partial class IssueCommands
{
    /// <summary>The value of <c>filed-by</c> on an issue <c>finalize</c> filed.</summary>
    private const string FiledByFinalize = "finalize";

    /// <summary>Runs before finalize reads the Proposal's links from the store.</summary>
    internal static readonly TestHook<Action> BeforeLinkRead = new();

    /// <summary>Runs before an added issue takes over the store's links that name its number.</summary>
    internal static readonly TestHook<Action> BeforeLinkTakeover = new();

    internal sealed record FinalizedProposal(string ProposalId, string Label, string Description, int? Rung,
        IReadOnlyList<int> Tried, string? Cite, bool Mechanism, Func<IReadOnlyList<string>> LinkedIssues);

    private sealed record Tracked(string? ItemId, bool Filed, bool Changed, string? Problem);

    /// <summary>
    /// Records a finalized Proposal in the project: its rung on the open issues it resolves, or a new issue when it resolves
    /// none. The Proposal is already finalized, so every failure comes back as a problem to repair and never as a throw.
    /// </summary>
    internal static (string? ItemId, bool Filed, string? Problem) TrackFinalized(string fwDataPath, string productVersion,
        FinalizedProposal proposal, Actor actor)
    {
        var author = IssueAuthor.From(actor, null);
        string? known = null;
        IReadOnlyList<string> linked = [];
        string reason;
        try
        {
            linked = proposal.LinkedIssues();
            // A saved project that already says all of this is neither locked nor saved.
            var saved = ProjectStoreCommand.LocateProject(fwDataPath) is { Succeeded: true, Value: { } project } ? TryReadTree(project) : null;
            if (saved is not null)
            {
                var resolved = Resolved(saved, proposal, linked);
                if (resolved.Count > 0)
                {
                    known = resolved[0].DisplayId;
                    if (!resolved.Any(node => NeedsLadder(node, proposal) && IsMine(node, author)))
                        return (known, false, LeftToTheirOwner(resolved, proposal, author));
                }
                else if (linked.Count > 0) return (null, false, NotInProject(saved, proposal, linked, author));
            }
            var outcome = WriteProject(fwDataPath, productVersion, "Track Motif Proposal", editor => Track(editor, proposal, linked, author),
                tracked => tracked.Changed);
            if (outcome.Succeeded) return (outcome.Value!.ItemId, outcome.Value.Filed, outcome.Value.Problem);
            reason = outcome.Refusal!.Message;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            reason = exception.Message;
        }
        var interpretation = author.IsAgent ? " --interpretation <text>" : "";
        var edit = $"'motif issue edit {known ?? "<BI-n>"} --project <fwdata> --rung {proposal.Rung} --rung-tried <n,n>{interpretation}'";
        var repair = known is not null || linked.Count > 0
            ? $"Set it with {edit}."
            : $"Add one with 'motif issue add --project <fwdata> --title <title>{interpretation}' and link it with " +
              $"'motif proposal link {proposal.ProposalId} --project <fwdata> --resolves <BI-n>'.";
        var missing = known is not null ? $"its rung is not recorded on {known}" : "no issue in the project tracks it";
        return (known, false, $"The Proposal is finalized but {missing}: {reason} {repair}");
    }

    private static Tracked Track(MotifIssueEditor editor, FinalizedProposal proposal, IReadOnlyList<string> linked, IssueAuthor author)
    {
        var resolved = Resolved(editor.Tree, proposal, linked);
        if (resolved.Count > 0)
        {
            var stale = resolved.Where(node => NeedsLadder(node, proposal) && IsMine(node, author)).ToList();
            foreach (var node in stale)
                editor.ChangeData(node.Guid, values =>
                {
                    if (proposal.Rung is { } rung) values["rung"] = rung.ToString(CultureInfo.InvariantCulture);
                    else values.Remove("rung");
                    if (Rungs(proposal.Tried) is { } tried) values["rung-tried"] = tried;
                    else values.Remove("rung-tried");
                }, author.By);
            return new Tracked(resolved[0].DisplayId, false, stale.Count > 0, LeftToTheirOwner(resolved, proposal, author));
        }
        if (linked.Count > 0) return new Tracked(null, false, false, NotInProject(editor.Tree, proposal, linked, author));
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
        return new Tracked(created.DisplayId, true, true, null);
    }

    // The issues an agent's finalize may not change, said so the person can.
    private static string? LeftToTheirOwner(IReadOnlyList<MotifIssueNode> resolved, FinalizedProposal proposal, IssueAuthor author)
    {
        var theirs = resolved.Where(node => NeedsLadder(node, proposal) && !IsMine(node, author)).Select(node => node.DisplayId).ToList();
        return theirs.Count == 0 ? null :
            $"The Proposal is finalized but its rung is not recorded on {string.Join(", ", theirs)}: filed by someone else, and an " +
            $"agent changes only its own issues. Ask the person to run 'motif issue edit {theirs[0]} --project <fwdata> " +
            $"--rung {proposal.Rung} --rung-tried <n,n>'.";
    }

    // Filing a new issue here would take a number the named one may still be added under.
    private static string NotInProject(MotifIssueTree tree, FinalizedProposal proposal, IReadOnlyList<string> linked,
        IssueAuthor author)
    {
        var interpretation = author.IsAgent ? " --interpretation <text>" : "";
        var old = linked.FirstOrDefault(reference => ItemPattern.IsMatch(reference));
        var link = $"'motif issue link <BI-n> --project <fwdata> --resolved-by {proposal.ProposalId}{interpretation}'";
        var next = $"Link one with {link}.";
        if (old is not null)
            next = tree.All.Any(node => string.Equals(node.DisplayId, old, StringComparison.OrdinalIgnoreCase))
                ? $"Another issue here holds {old}, so link the one meant, or a new one, with {link}."
                : $"Add it under its number with 'motif issue add --project <fwdata> --number {old[3..]} --title <title>" +
                  $"{interpretation}', which takes over the link, or link another with {link}.";
        return $"The Proposal is finalized but no issue in the project tracks it: it resolves {string.Join(", ", linked)}, " +
            $"which is not in this project. {next}";
    }

    // The issues the Proposal already resolves, by its own link or by the issue's.
    private static IReadOnlyList<MotifIssueNode> Resolved(MotifIssueTree tree, FinalizedProposal proposal, IReadOnlyList<string> linked) =>
        tree.All.Where(node => linked.Contains(node.Guid.ToString(), StringComparer.OrdinalIgnoreCase) ||
            LinkTokens(node).Contains(IssueLinkKinds.ResolvedBy + "=" + proposal.ProposalId, StringComparer.Ordinal)).ToList();

    private static bool NeedsLadder(MotifIssueNode node, FinalizedProposal proposal) =>
        proposal.Mechanism && !MotifIssueStatuses.IsClosed(node.Status) && node.Data is { } data &&
        (data.Values.GetValueOrDefault("rung") != proposal.Rung?.ToString(CultureInfo.InvariantCulture) ||
         data.Values.GetValueOrDefault("rung-tried") != Rungs(proposal.Tried));

    /// <summary>
    /// True when <paramref name="node"/> is an open issue auto-filed by <c>finalize</c> solely for <paramref name="proposalId"/>,
    /// with no open children. Clearing <c>filed-by</c> or linking a second resolving Proposal turns it into a kept issue.
    /// </summary>
    internal static bool IsSoleAutoFiledTracker(MotifIssueNode node, string proposalId)
    {
        if (MotifIssueStatuses.IsClosed(node.Status)) return false;
        if (node.Data is not { } data ||
            !string.Equals(data.Values.GetValueOrDefault("filed-by"), FiledByFinalize, StringComparison.Ordinal))
            return false;
        if (node.Children.Any(child => !MotifIssueStatuses.IsClosed(child.Status))) return false;
        var resolvedBy = LinkTokens(node)
            .Where(token => token.StartsWith(IssueLinkKinds.ResolvedBy + "=", StringComparison.Ordinal))
            .Select(token => token[(IssueLinkKinds.ResolvedBy.Length + 1)..])
            .ToList();
        return resolvedBy.Count == 1 && string.Equals(resolvedBy[0], proposalId, StringComparison.Ordinal);
    }

    /// <summary>
    /// Closes every open auto-filed tracker issue created solely for <paramref name="proposalId"/> in the already-open
    /// <paramref name="cache"/>, returning the display ids closed. Leaves the cache untouched when no schema or match exists.
    /// </summary>
    internal static IReadOnlyList<string> CloseTrackedInCache(LcmCache cache, string proposalId, string outcome,
        string plainNote, Actor actor)
    {
        if (MotifIssueSchema.TryResolveFields(cache) is null ||
            MotifIssueSchema.Inspect(cache) != MotifIssueSchemaState.Compatible)
            return [];
        var targets = MotifIssueReader.Read(cache).All.Where(node => IsSoleAutoFiledTracker(node, proposalId)).ToList();
        if (targets.Count == 0) return [];
        var by = IssueAuthor.From(actor, null).By;
        return MotifIssueWriter.Run(cache, "Close Motif tracker issue", editor =>
            CloseMatching(editor, proposalId, outcome, plainNote, by));
    }

    /// <summary>
    /// Closes every open auto-filed tracker issue created solely for <paramref name="proposalId"/> in the saved project.
    /// Fast-paths via the direct file reader so no lock or load runs when nothing matches. Never throws, so an
    /// already-committed Apply, Discard or Close still reports success.
    /// </summary>
    internal static void CloseTracked(string fwDataPath, string productVersion, string proposalId, string outcome,
        string plainNote, Actor actor)
    {
        try
        {
            var saved = ProjectStoreCommand.LocateProject(fwDataPath) is { Succeeded: true, Value: { } project }
                ? TryReadTree(project) : null;
            if (saved is not null && !saved.All.Any(node => IsSoleAutoFiledTracker(node, proposalId))) return;
            var by = IssueAuthor.From(actor, null).By;
            var closed = WriteProject(fwDataPath, productVersion, "Close Motif tracker issue",
                editor => CloseMatching(editor, proposalId, outcome, plainNote, by),
                ids => ids.Count > 0);
            if (!closed.Succeeded)
                ProjectDiagnosticLog.AppendLine(fwDataPath,
                    $"Could not close auto-filed tracker issue for Proposal {proposalId}: {closed.Refusal!.Message}");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ProjectDiagnosticLog.Append(fwDataPath,
                $"Could not close auto-filed tracker issue for Proposal {proposalId}.", exception);
        }
    }

    private static List<string> CloseMatching(MotifIssueEditor editor, string proposalId, string outcome,
        string plainNote, string by)
    {
        var targets = editor.Tree.All.Where(node => IsSoleAutoFiledTracker(node, proposalId)).ToList();
        var closed = new List<string>(targets.Count);
        foreach (var node in targets)
        {
            editor.Close(node.Guid, outcome, null, null, null, null, by, plainNote);
            closed.Add(node.DisplayId);
        }
        return closed;
    }
}
