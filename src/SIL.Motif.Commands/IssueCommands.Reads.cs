using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Host.LcmUtils;
using System.Globalization;
using SIL.LCModel;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

public static partial class IssueCommands
{
    /// <summary>One issue with its state, links, roll-up and the Proposals that resolve it.</summary>
    public static CommandOutcome<IssueResponse> Show(ShowIssueRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (node, refusal, read) = ReadIssue(request.FwDataPath, request.ItemId);
        if (refusal is not null) return refusal.As<IssueResponse>();
        var view = WithProposals(request.FwDataPath, read!.Locator, [IssueViews.Build(read.Tree, node!)])[0];
        return CommandOutcome<IssueResponse>.Success(new IssueResponse(view));
    }

    // The one issue an id names, with the tree it was read from.
    private static (MotifIssueNode? Node, Refusal? Refusal, TreeRead? Read) ReadIssue(string fwDataPath, string itemId)
    {
        var read = ReadTree(fwDataPath);
        if (read.Refusal is { } refusal) return (null, refusal, null);
        var wanted = itemId.Trim();
        if (!ItemPattern.IsMatch(wanted)) return (null, NotFound<IssueResponse>(itemId).Refusal, null);
        var lookup = read.Value!.Tree.FindByNumber(int.Parse(wanted[3..], CultureInfo.InvariantCulture));
        if (lookup.RefusalCode is { } code)
            return (null, Refused<IssueResponse>(code, FailureReason.Refused,
                $"{wanted.ToUpperInvariant()} is held by {lookup.Candidates.Count} records, so it names no one issue until one is renumbered in FieldWorks.",
                itemId).Refusal, null);
        return lookup.Issue is { } node ? (node, null, read.Value) : (null, NotFound<IssueResponse>(itemId).Refusal, null);
    }

    private static readonly string Proposed = ProposalLifecycle.ToWire(ProposalStatus.Proposed);

    /// <summary>A page of issues, filtered, each with the Proposals that resolve it.</summary>
    public static CommandOutcome<IssueListResponse> List(ListIssuesRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Open && request.Closed) return Invalid<IssueListResponse>("Give open or closed, not both.");
        var outcome = request.Outcome?.Trim().ToLowerInvariant();
        if (outcome is not null && !Outcomes.Contains(outcome)) return Invalid<IssueListResponse>("The outcome is done, answered or dropped.");
        var stage = request.Stage?.Trim().ToLowerInvariant();
        if (stage is not null && stage != "draft" && stage != Proposed) return Invalid<IssueListResponse>("The stage is draft or proposed.");
        var groupBy = request.GroupBy?.Trim();
        if (request.GroupBy is not null && string.IsNullOrEmpty(groupBy)) return Invalid<IssueListResponse>("Give a label prefix for --group-by, such as layer:.");
        if (!ResultPaging.TryOffset(request.Cursor, out var offset) || (request.Limit is { } asked && !ResultPaging.IsValid(offset, asked)))
            return Refused<IssueListResponse>(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                "The cursor must be the nextCursor a previous page returned and the limit from 1 to 200.");
        var read = ReadTree(request.FwDataPath);
        if (read.Refusal is { } refusal) return CommandOutcome<IssueListResponse>.Refused(refusal);
        var tree = read.Value!.Tree;
        MotifIssueNode? parent = null;
        if (request.Parent is not null)
        {
            if (!ItemPattern.IsMatch(request.Parent.Trim())) return NotFound<IssueListResponse>(request.Parent);
            var found = tree.FindByNumber(int.Parse(request.Parent.Trim()[3..], CultureInfo.InvariantCulture));
            if (found.Issue is not { } p) return NotFound<IssueListResponse>(request.Parent);
            parent = p;
        }
        var views = tree.All.Select(node => IssueViews.Build(tree, node)).ToList();
        if (request.WithoutFinalizeFiled) views = [.. views.Where(view => view.FiledBy is null)];
        if (stage is not null) views = [.. WithProposals(request.FwDataPath, read.Value.Locator, views)];
        var blockedBy = request.BlockedBy is { } b && ItemPattern.IsMatch(b) ? b.ToUpperInvariant() : request.BlockedBy?.Trim();
        var during = request.FoundDuring is { } d && ItemPattern.IsMatch(d) ? d.ToUpperInvariant() : request.FoundDuring?.Trim();
        var matches = views.Where(view =>
        {
            if (request.Open && view.Status != "open") return false;
            if (request.Closed && view.Status != "closed") return false;
            if (outcome is not null && view.Outcome != outcome) return false;
            if (request.Question && !view.Question) return false;
            if (request.NeedsDecision is not null && !view.Links.Any(link => link.Kind == IssueLinkKinds.NeedsDecision && !link.Cleared &&
                    (IsAny(request.NeedsDecision) || string.Equals(link.Ref, request.NeedsDecision.Trim(), StringComparison.OrdinalIgnoreCase)))) return false;
            if (stage is not null && view.Stage != stage) return false;
            if (request.Label is not null && !view.Labels.Contains(request.Label.Trim(), StringComparer.Ordinal)) return false;
            if (parent is not null && view.Parent != parent.DisplayId) return false;
            if (request.Blocked && !view.Blocked) return false;
            if (blockedBy is not null && !view.Links.Any(link => link.Kind == IssueLinkKinds.BlockedBy && !link.Cleared &&
                    string.Equals(link.Ref, blockedBy, StringComparison.OrdinalIgnoreCase))) return false;
            if (during is not null && !view.Links.Any(link => link.Kind == IssueLinkKinds.FoundDuring &&
                    string.Equals(link.Ref, during, StringComparison.OrdinalIgnoreCase))) return false;
            return true;
        }).ToList();
        // Offsets index this order, so it is made before the page is cut. Equal sizes keep their place in the tree.
        if (request.Open) matches = [.. matches.OrderBy(view => view.Size is null).ThenByDescending(view => view.Size)];
        var warnings = tree.Findings.Take(5).Select(finding => finding.Message).ToList();
        var openTotal = matches.Count(view => view.Status == "open");
        var blockedTotal = matches.Count(view => view.Status == "open" && view.Blocked);
        var groups = groupBy is null ? null : GroupItems(matches, groupBy);
        var window = WithProposals(request.FwDataPath, read.Value.Locator, [.. matches.Skip(offset).Take(request.Limit ?? ResultPaging.MaxLimit)]);
        IssueListResponse Cut(int rows)
        {
            var page = window.Take(rows).ToList();
            return new IssueListResponse(page, matches.Count, ResultPaging.NextCursor(offset, page.Count, matches.Count))
            {
                Warnings = warnings.Count == 0 ? null : warnings,
                OpenTotal = openTotal,
                BlockedTotal = blockedTotal,
                GroupBy = groupBy,
                Groups = groups,
            };
        }
        // Page items first; trim groups only if even one page (or an explicit limit) exceeds the read budget.
        var result = request.Limit is { } limit ? Cut(limit) : ReadBudget.Fit(ResultPaging.MaxLimit, Cut);
        return CommandOutcome<IssueListResponse>.Success(groups is null ? result : FitGroups(result));
    }

    /// <summary>The issues of a project as saved, for a caller that checks an id: null when the project cannot be read.</summary>
    internal static MotifIssueTree? TryReadTree(ProjectLocator project)
    {
        try
        {
            return ReadSavedTree(project);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException
            or ProjectSavingException or LcmFileLockedException)
        {
            return null;
        }
    }

    // A file the direct reader is not sure of is loaded, so LibLCM reads it or says why it cannot.
    private static MotifIssueTree ReadSavedTree(ProjectLocator project)
    {
        try
        {
            if (MotifIssueFileReader.TryRead(project.FullFwDataPath) is { } tree) return tree;
        }
        catch (SavedProjectChangedException)
        {
            throw new ProjectSavingException();
        }
        return ProjectReadCache.ReadSaved(project, (_, cache) => MotifIssueReader.Read(cache));
    }

    private sealed record TreeRead(MotifIssueTree Tree, ProjectLocator Locator);

    private static CommandOutcome<TreeRead> ReadTree(string fwDataPath)
    {
        var located = ProjectStoreCommand.LocateProject(fwDataPath ?? "");
        if (!located.Succeeded) return CommandOutcome<TreeRead>.Refused(located.Refusal!);
        try
        {
            var tree = ReadSavedTree(located.Value!);
            return CommandOutcome<TreeRead>.Success(new TreeRead(tree, located.Value!));
        }
        catch (ProjectStartupBusyException failure)
        {
            return CommandOutcome<TreeRead>.Refused(failure.ToRefusal());
        }
        catch (ProjectSavingException)
        {
            return CommandOutcome<TreeRead>.Refused(new Refusal(RefusalCodes.ChangeProjectSaving, FailureReason.Busy,
                "FieldWorks is saving the project. Try again in a moment.",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["fwDataPath"] = located.Value!.FullFwDataPath }));
        }
        catch (LcmFileLockedException)
        {
            return ProjectBusy(located.Value!.FullFwDataPath);
        }
        catch (IOException exception) when (ProjectFileHeldException.IsSharingViolation(exception))
        {
            return ProjectBusy(located.Value!.FullFwDataPath);
        }
    }

    private static CommandOutcome<TreeRead> ProjectBusy(string fwDataPath) =>
        CommandOutcome<TreeRead>.Refused(new Refusal(RefusalCodes.ProjectBusy, FailureReason.Busy,
            "The project is busy: an Apply or another process is using the project file. Try again when it finishes.",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["fwDataPath"] = fwDataPath }));

    private static IssueListResponse FitGroups(IssueListResponse response)
    {
        if (response.Groups is not { Count: > 0 } all || ReadBudget.EmittedBytes(response) <= ReadBudget.Bytes) return response;
        var kept = all.Count;
        while (kept > 0)
        {
            kept--;
            var candidate = response with { Groups = all.Take(kept).ToArray(), GroupsOmitted = all.Count - kept };
            if (ReadBudget.EmittedBytes(candidate) <= ReadBudget.Bytes) return candidate;
        }
        return response with { Groups = [], GroupsOmitted = all.Count };
    }

    private static readonly string[] LayerOrder = ["layer:phonology", "layer:lexicon", "layer:rules", "layer:fiddly"];

    private static IReadOnlyList<IssueGroupCount> GroupItems(IReadOnlyList<IssueView> items, string prefix)
    {
        var isLayer = string.Equals(prefix, "layer:", StringComparison.OrdinalIgnoreCase);
        var buckets = new Dictionary<string, (int Total, int Open, int Blocked, int Closed)>(
            isLayer ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        void Add(string key, IssueView item)
        {
            var current = buckets.GetValueOrDefault(key);
            var open = item.Status == "open";
            buckets[key] = (current.Total + 1, current.Open + (open ? 1 : 0),
                current.Blocked + (open && item.Blocked ? 1 : 0), current.Closed + (open ? 0 : 1));
        }
        if (isLayer)
            foreach (var layer in LayerOrder)
                buckets.TryAdd(layer, default);
        foreach (var item in items)
        {
            var matching = item.Labels
                .Where(label => label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Distinct(isLayer ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .ToArray();
            var key = matching.Length switch
            {
                0 => "none",
                1 => isLayer && LayerOrder.FirstOrDefault(l => string.Equals(l, matching[0], StringComparison.OrdinalIgnoreCase)) is { } canonical
                    ? canonical : matching[0],
                _ => "multiple",
            };
            Add(key, item);
        }
        var ordered = new List<IssueGroupCount>();
        if (isLayer)
        {
            foreach (var layer in LayerOrder)
            {
                var (t, o, b, c) = buckets.GetValueOrDefault(layer);
                ordered.Add(new IssueGroupCount(layer, t, o, b, c));
            }
        }
        foreach (var key in buckets.Keys
            .Where(k => k is not ("multiple" or "none") && (!isLayer || !LayerOrder.Contains(k, StringComparer.OrdinalIgnoreCase)))
            .Order(StringComparer.Ordinal))
        {
            var (t, o, b, c) = buckets[key];
            ordered.Add(new IssueGroupCount(key, t, o, b, c));
        }
        foreach (var special in new[] { "multiple", "none" })
        {
            var (t, o, b, c) = buckets.GetValueOrDefault(special);
            ordered.Add(new IssueGroupCount(special, t, o, b, c));
        }
        return ordered;
    }

    // Adds each resolving Proposal's state from the store; its own resolves link counts beside resolved-by.
    private static IReadOnlyList<IssueView> WithProposals(string fwDataPath, ProjectLocator project, IReadOnlyList<IssueView> views)
    {
        var items = new Dictionary<string, IssueProposalItem>(StringComparer.Ordinal);
        var linked = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        ProjectStoreCommand.ReadExisting(fwDataPath, CommandOutcome<string>.Success(""), (database, _) =>
        {
            foreach (var link in new BacklogRepository(database).AllLinks())
            {
                if (link.Kind != BacklogLinkKinds.Resolves || link.ClearedUtc is not null) continue;
                if (!linked.TryGetValue(link.Ref, out var owners)) linked[link.Ref] = owners = [];
                owners.Add(link.OwnerId);
            }
            var ids = views.SelectMany(view => view.Links.Where(link => link.Kind == IssueLinkKinds.Resolves).Select(link => link.Ref)
                .Concat(linked.GetValueOrDefault(view.RecordId) ?? [])).ToHashSet(StringComparer.Ordinal);
            if (ids.Count == 0) return CommandOutcome<string>.Success("");
            var repository = new ProposalRepository(database);
            var trials = Trials.LatestForAll(database, project, null, ids.Contains, null);
            var applied = ProposalAppliedRecord.ReadAppliedLog(database, ids.Contains);
            foreach (var id in ids)
            {
                ProposalRecord record;
                try { record = repository.Get(CanonicalId.Parse(id)); }
                catch (KeyNotFoundException) { continue; }
                var trial = trials.GetValueOrDefault(id);
                var log = applied.GetValueOrDefault(id);
                // Apply releases the Trial jobs; the Receipt keeps the result, or at least that there was one.
                var applying = ProposalLifecycle.Parse(record.Status) == ProposalStatus.Applied;
                var kept = applying ? log?.Trial : null;
                var released = trial is null && applying && log is { Tried: true };
                items[id] = new IssueProposalItem(id, record.DraftName, record.Label, StateOf(record.Status), record.Status,
                    kept is not null ? new TrialStanding(kept.Standing, kept.Reason) : released ? null : TrialStanding.Of(trial),
                    kept?.JobId ?? trial?.JobId, kept?.CompletedUtc ?? trial?.CompletedUtc, log?.By, log?.Utc, log?.Mode,
                    kept?.Gate) { TrialFromReceipt = kept is not null, Forced = log?.Forced };
            }
            return CommandOutcome<string>.Success("");
        });
        return views.Select(view =>
        {
            var named = view.Links.Where(link => link.Kind == IssueLinkKinds.Resolves).Select(link => link.Ref).ToList();
            var added = (linked.GetValueOrDefault(view.RecordId) ?? []).Where(id => !named.Contains(id, StringComparer.Ordinal)).ToList();
            var proposals = named.Concat(added).Select(id => items.GetValueOrDefault(id)).OfType<IssueProposalItem>().ToList();
            var stage = view.Status != "open" ? null
                : proposals.Any(p => p.State == "proposal") ? Proposed : proposals.Any(p => p.State == "draft") ? "draft" : null;
            var links = added.Count == 0 ? view.Links
                : [.. view.Links, .. added.Select(id => new IssueLinkItem(IssueLinkKinds.Resolves, id, false, null, false, null))];
            return view with { Links = links, Proposals = proposals, Stage = stage };
        }).ToList();
    }

    private static string StateOf(string status) => ProposalLifecycle.Parse(status) switch
    {
        null => "draft",
        ProposalStatus.Proposed or ProposalStatus.Deferred => "proposal",
        ProposalStatus.Applied => ProposalLifecycle.ToWire(ProposalStatus.Applied),
        _ => "discarded",
    };
}

/// <summary>Turns a stored issue into the view a caller reads.</summary>
internal static class IssueViews
{
    internal static IssueView Build(MotifIssueTree tree, MotifIssueNode node)
    {
        var byGuid = tree.All.ToDictionary(n => n.Guid);
        string Show(string target) => Guid.TryParse(target, out var guid) && byGuid.TryGetValue(guid, out var found) ? found.DisplayId : target;
        var closed = MotifIssueStatuses.IsClosed(node.Status);
        var outcome = closed ? node.Status : null;
        var links = new List<IssueLinkItem>();
        // A role's n-th link pairs with its n-th question, and its n-th decision with its n-th answer.
        var asked = new Dictionary<string, int>(StringComparer.Ordinal);
        var decided = new Dictionary<string, int>(StringComparer.Ordinal);
        int Nth(Dictionary<string, int> seen, string role) => seen[role] = seen.GetValueOrDefault(role, -1) + 1;
        foreach (var token in IssueCommands.LinkTokens(node))
        {
            var (kind, target) = IssueCommands.SplitToken(token);
            switch (kind)
            {
                case IssueLinkKinds.BlockedBy:
                    var blocker = Guid.TryParse(target, out var blockerGuid) ? byGuid.GetValueOrDefault(blockerGuid) : null;
                    links.Add(new IssueLinkItem(kind, Show(target), blocker is null, null, blocker is not null && MotifIssueStatuses.IsClosed(blocker.Status), null));
                    break;
                case IssueLinkKinds.FoundDuring:
                case IssueLinkKinds.FollowUpOf:
                    links.Add(new IssueLinkItem(kind, Show(target), !Guid.TryParse(target, out var g) || !byGuid.ContainsKey(g), null, false, null));
                    break;
                case IssueLinkKinds.ResolvedBy:
                    links.Add(new IssueLinkItem(IssueLinkKinds.Resolves, target, false, null, false, null));
                    break;
                case IssueLinkKinds.NeedsDecision:
                    links.Add(new IssueLinkItem(kind, target, false, Entry(node.Questions, $"Needs {target}: ", Nth(asked, target)), false, null));
                    break;
                case IssueLinkKinds.Decided:
                    links.Add(new IssueLinkItem(IssueLinkKinds.NeedsDecision, target, false,
                        Entry(node.Questions, $"Needs {target}: ", Nth(asked, target)), true,
                        Entry(node.Questions, $"Decided by {target}: ", Nth(decided, target))));
                    break;
                default:
                    links.Add(new IssueLinkItem(kind, target, false, null, false, null));
                    break;
            }
        }
        var named = IssueCommands.LinkTokens(node).Select(t => IssueCommands.SplitToken(t).Target).ToHashSet(StringComparer.Ordinal);
        foreach (var other in node.SeeAlso.Where(guid => byGuid.ContainsKey(guid) && !named.Contains(guid.ToString())))
            links.Add(new IssueLinkItem(IssueLinkKinds.SeeAlso, byGuid[other].DisplayId, false, null, false, null));
        var blocked = !closed && links.Any(link => link.Kind == IssueLinkKinds.BlockedBy && !link.Cleared);
        var children = node.Children;
        IssueRollup? rollup = null;
        if (children.Count > 0)
        {
            var done = children.Count(c => c.Status == MotifIssueStatuses.Done);
            var answered = children.Count(c => c.Status == MotifIssueStatuses.Answered);
            var dropped = children.Count(c => c.Status == MotifIssueStatuses.Dropped);
            var open = children.Count(c => !MotifIssueStatuses.IsClosed(c.Status));
            var blockedChildren = children.Count(c => !MotifIssueStatuses.IsClosed(c.Status) && IssueCommands.LinkTokens(c).Any(t =>
                IssueCommands.SplitToken(t) is (IssueLinkKinds.BlockedBy, var linked) &&
                !(Guid.TryParse(linked, out var lg) && byGuid.TryGetValue(lg, out var lb) && MotifIssueStatuses.IsClosed(lb.Status))));
            var text = $"{done} of {children.Count} done" + (answered > 0 ? $", {answered} answered" : "") +
                (dropped > 0 ? $", {dropped} dropped" : "") + (blockedChildren > 0 ? $", {blockedChildren} blocked" : "");
            rollup = new IssueRollup(children.Count, done, answered, dropped, open, blockedChildren, text);
        }
        var closureStart = node.ClosureStart;
        var closureText = closureStart < node.Description.Count
            ? Joined(node.Description.Skip(closureStart).Select((p, index) => index == 0 ? p.Body : p.Markdown)) : null;
        var intent = string.Join("\n\n", node.Description.Take(closureStart).Select(p => p.Markdown));
        var data = node.Data?.Values ?? new Dictionary<string, string>();
        var siblings = node.ParentGuid is { } up && byGuid.TryGetValue(up, out var parent) ? parent.Children : tree.Roots;
        var closedRef = data.GetValueOrDefault("closed-ref") is { } cr ? IssueCommands.SplitToken(cr) : default;
        var effect = data.GetValueOrDefault("effect");
        var created = data.GetValueOrDefault("by") ?? "unknown";
        var labels = IssueCommands.Split(node, "labels", ',');
        long? size = long.TryParse(data.GetValueOrDefault("size"), NumberStyles.None, CultureInfo.InvariantCulture, out var words) && words > 0
            ? words : null;
        string? sizeFrom = size is null ? null
            : data.GetValueOrDefault("size-from") == IssueSizeSources.Counted ? IssueSizeSources.Counted : IssueSizeSources.Hand;
        if (size is null && LabelSize(labels) is { } labelSize)
        {
            size = labelSize;
            sizeFrom = IssueSizeSources.Label;
        }
        return new IssueView(node.DisplayId, node.Title, intent.Length == 0 ? null : intent, data.GetValueOrDefault("scope"),
            data.GetValueOrDefault("wordset"),
            IssueCommands.Split(node, "words", ',').Select(word => new IssueWordItem(word, effect)).ToList(), effect,
            int.TryParse(data.GetValueOrDefault("rung"), out var rung) ? rung : null,
            IssueCommands.Split(node, "rung-tried", ',').Select(t => int.TryParse(t, out var n) ? n : 0).Where(n => n > 0).ToList(),
            data.GetValueOrDefault("cites") is { } cites ? cites.Split(" | ", StringSplitOptions.RemoveEmptyEntries) : [],
            data.ContainsKey("question") || links.Any(link => link.Kind == IssueLinkKinds.NeedsDecision),
            node.ParentGuid is { } pg && byGuid.TryGetValue(pg, out var pn) ? pn.DisplayId : null,
            Math.Max(1, siblings.ToList().FindIndex(s => s.Guid == node.Guid) + 1),
            labels, closed ? "closed" : "open", null, outcome, blocked,
            node.Status == MotifIssueStatuses.Answered ? closureText : null,
            node.Status == MotifIssueStatuses.Dropped ? closureText : null, data.GetValueOrDefault("closed-guide"),
            closedRef.Kind == "superseded-by" ? Show(closedRef.Target) : null, closedRef.Kind == "merged-into" ? Show(closedRef.Target) : null,
            links, children.Select(c => c.DisplayId).ToList(), rollup, created, data.GetValueOrDefault("session"),
            node.Created.ToString("O", CultureInfo.InvariantCulture), data.GetValueOrDefault("updated-by") ?? created,
            node.Modified.ToString("O", CultureInfo.InvariantCulture), node.Number, node.Guid.ToString(), closed ? closureText : null,
            data.GetValueOrDefault("filed-by"), Entries(node.Discussion),
            [.. tree.Findings.Where(finding => finding.Issues.Contains(node.Guid))
                .Select(finding => new IssueFindingItem(finding.Kind, [.. finding.Issues.Select(g => g.ToString())], finding.Message))])
        {
            Size = size,
            SizeFrom = sizeFrom,
            SizeCorpus = sizeFrom == IssueSizeSources.Counted && size is not null ? data.GetValueOrDefault("size-corpus") : null,
        };
    }

    // Reads a legacy size:<n> label when no explicit size field is stored; the largest valid label wins.
    private static long? LabelSize(IReadOnlyList<string> labels)
    {
        long? best = null;
        foreach (var label in labels)
        {
            if (!label.StartsWith("size:", StringComparison.OrdinalIgnoreCase)) continue;
            if (long.TryParse(label[5..], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 &&
                (best is null || parsed > best.Value))
                best = parsed;
        }
        return best;
    }

    private static string? Joined(IEnumerable<string> paragraphs) =>
        string.Join("\n\n", paragraphs.Where(p => p.Length > 0)) is { Length: > 0 } text ? text : null;

    // An entry is the paragraph that opens it and the paragraphs after it up to the next one that opens an entry.
    private static IReadOnlyList<string> Entries(IReadOnlyList<MotifIssueParagraph> paragraphs)
    {
        var entries = new List<List<string>>();
        foreach (var paragraph in paragraphs)
        {
            if (paragraph.StartsEntry || entries.Count == 0) entries.Add([]);
            entries[^1].Add(paragraph.Markdown);
        }
        return entries.Select(entry => string.Join("\n\n", entry)).ToList();
    }

    private static string? Entry(IReadOnlyList<MotifIssueParagraph> paragraphs, string head, int nth)
    {
        var start = -1;
        for (var i = 0; i < paragraphs.Count && nth >= 0; i++)
            if (paragraphs[i].Plain.StartsWith(head, StringComparison.Ordinal) && nth-- == 0) start = i;
        if (start < 0) return null;
        var rest = paragraphs.Skip(start + 1).TakeWhile(p => !p.StartsEntry).Select(p => p.Markdown);
        return Joined(rest.Prepend(paragraphs[start].Body)) ?? "";
    }

}
