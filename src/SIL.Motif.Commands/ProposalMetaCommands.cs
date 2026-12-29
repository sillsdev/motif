using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using SIL.Motif.Contract.Projects;
using SIL.Motif.LiveHost.Issues;
using System.Text.RegularExpressions;

namespace SIL.Motif.Commands;

// Labels and links on Drafts and Proposals, kept in the store beside the project under the Proposal's id.
public static class ProposalMetaCommands
{
    /// <summary>Puts labels on a Draft or Proposal.</summary>
    public static CommandOutcome<ProposalMetaResponse> AddProposalLabels(AddProposalLabelRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            var repository = new BacklogRepository(database);
            if (OwnProposal(database, repository, request.ProposalId, actor, out var id) is { } refusal) return refusal.As<ProposalMetaResponse>();
            var labels = Names(request.Labels);
            if (labels.Count == 0) return Invalid<ProposalMetaResponse>("Name at least one label.");
            if (labels.FirstOrDefault(label => label.Any(char.IsWhiteSpace)) is { } badLabel) return Invalid<ProposalMetaResponse>($"A label is one word with no spaces or commas; '{badLabel}' is not.");
            foreach (var label in labels) repository.AddLabel(id, label);
            return ProposalShown(database, id, $"Labelled {id}.");
        });
    }

    /// <summary>Takes labels off a Draft or Proposal.</summary>
    public static CommandOutcome<ProposalMetaResponse> RemoveProposalLabels(RemoveProposalLabelRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            var repository = new BacklogRepository(database);
            if (OwnProposal(database, repository, request.ProposalId, actor, out var id) is { } refusal) return refusal.As<ProposalMetaResponse>();
            var labels = Names(request.Labels);
            if (labels.Count == 0) return Invalid<ProposalMetaResponse>("Name at least one label.");
            foreach (var label in labels) repository.RemoveLabel(id, label);
            return ProposalShown(database, id, $"Unlabelled {id}.");
        });
    }

    /// <summary>Links a Draft or Proposal to an item it resolves, a blocker, what it was found during, an item it follows up, a Guide section or a role that must decide.</summary>
    public static CommandOutcome<ProposalMetaResponse> LinkProposal(LinkProposalRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var given = ProposalGiven(request.Resolves, request.BlockedBy, request.FoundDuring, request.FollowUpOf, request.Guide, request.NeedsDecision);
            if (given.Count != 1)
                return Invalid<ProposalMetaResponse>("Give one link: resolves, blocked-by, found-during, follow-up-of, guide or needs-decision.");
            var repository = new BacklogRepository(database);
            if (OwnProposal(database, repository, request.ProposalId, actor, out var id) is { } refusal) return refusal.As<ProposalMetaResponse>();
            var (kind, value) = given[0];
            value = value.Trim();
            var by = actor.Identity;
            var tree = kind is BacklogLinkKinds.Resolves or BacklogLinkKinds.FollowUpOf || ItemPattern.IsMatch(value)
                ? IssueCommands.TryReadTree(project) : null;
            switch (kind)
            {
                case BacklogLinkKinds.Resolves:
                    if (Find(tree, value) is not { } item) return NotFound<ProposalMetaResponse>(value);
                    if (MotifIssueStatuses.IsClosed(item.Status))
                        return Refused<ProposalMetaResponse>(RefusalCodes.IssueAlreadyClosed, FailureReason.Refused,
                            $"{item.DisplayId} is already closed as {item.Status}. Add a new issue that is a follow-up of it instead.", item.DisplayId);
                    // The link says what the Proposal is for, so the caller must be allowed to change the issue too.
                    if (!IssueCommands.IsMine(item, IssueAuthor.From(actor, null)))
                        return Refused<ProposalMetaResponse>(RefusalCodes.IssueNotYours, FailureReason.Refused,
                            $"{item.DisplayId} was filed by someone else; an agent links only its own issues.", item.DisplayId);
                    value = item.Guid.ToString();
                    break;
                case BacklogLinkKinds.BlockedBy:
                    if (ItemPattern.IsMatch(value))
                    {
                        if (Find(tree, value) is not { } blocker) return NotFound<ProposalMetaResponse>(value);
                        value = blocker.Guid.ToString();
                    }
                    break;
                case BacklogLinkKinds.FoundDuring:
                    if (ItemPattern.IsMatch(value))
                    {
                        if (Find(tree, value) is not { } during) return NotFound<ProposalMetaResponse>(value);
                        value = during.Guid.ToString();
                    }
                    else if (repository.FindProposal(value) is { } other) value = other.ProposalId;
                    else if (!LooksExternal(value)) return NotFound<ProposalMetaResponse>(value);
                    break;
                case BacklogLinkKinds.FollowUpOf:
                    if (Find(tree, value) is not { } origin) return NotFound<ProposalMetaResponse>(value);
                    value = origin.Guid.ToString();
                    break;
                case BacklogLinkKinds.Guide:
                    if (!GuidePattern.IsMatch(value)) return Invalid<ProposalMetaResponse>("A Guide section id looks like GDR-48.");
                    value = value.ToUpperInvariant();
                    break;
                case BacklogLinkKinds.NeedsDecision:
                    if (string.IsNullOrWhiteSpace(request.Question))
                        return Invalid<ProposalMetaResponse>("A needs-decision link names a role and the question it decides.");
                    if (!OpenLink(repository, id, kind, value)) repository.AddLink(id, kind, value, request.Question.Trim(), by);
                    return ProposalShown(database, id, $"{id} needs a decision from {value}.");
            }
            if (!OpenLink(repository, id, kind, value)) repository.AddLink(id, kind, value, null, by);
            return ProposalShown(database, id, $"Linked {id}.");
        });
    }

    /// <summary>Removes a link from a Draft or Proposal; for a needs-decision link, records the decision.</summary>
    public static CommandOutcome<ProposalMetaResponse> UnlinkProposal(UnlinkProposalRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var given = ProposalGiven(request.Resolves, request.BlockedBy, request.FoundDuring, request.FollowUpOf, request.Guide, request.NeedsDecision);
            if (given.Count != 1)
                return Invalid<ProposalMetaResponse>("Give one link to remove: resolves, blocked-by, found-during, follow-up-of, guide or needs-decision.");
            var repository = new BacklogRepository(database);
            if (OwnProposal(database, repository, request.ProposalId, actor, out var id) is { } refusal) return refusal.As<ProposalMetaResponse>();
            var (kind, value) = given[0];
            value = value.Trim();
            if (ItemPattern.IsMatch(value) || GuidePattern.IsMatch(value)) value = value.ToUpperInvariant();
            bool removed;
            if (kind == BacklogLinkKinds.NeedsDecision)
            {
                removed = false;
                var open = repository.LinksOf(id)
                    .Where(link => link.Kind == kind && link.ClearedUtc is null && (IsAny(value) || string.Equals(link.Ref, value, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                foreach (var link in open) removed |= repository.ClearDecision(id, link.Ref, Clean(request.Answer));
            }
            else
            {
                removed = repository.RemoveLink(id, kind, value);
                // A BI-n names the record the link holds, as well as any old text link of that number.
                if (NamesAnIssue(kind) && Find(ItemPattern.IsMatch(value) ? IssueCommands.TryReadTree(project) : null, value) is { } named)
                    removed |= repository.RemoveLink(id, kind, named.Guid.ToString());
            }
            if (!removed) return NotFound<ProposalMetaResponse>($"{kind} {value}");
            return ProposalShown(database, id, $"Unlinked {id}.");
        });
    }

    /// <summary>The labels and links of every Draft and Proposal, read once: the answer for an id is empty when it has none.</summary>
    internal static Func<string, ProposalMetaView> ProposalMetaReader(MotifDatabase database)
    {
        var repository = new BacklogRepository(database);
        var links = repository.AllLinks().ToLookup(link => link.OwnerId, StringComparer.OrdinalIgnoreCase);
        var labels = repository.AllItemLabels();
        var proposals = new Lazy<Func<string, bool>>(() => reference => repository.FindProposal(reference) is not null);
        // Read only when a link names an issue.
        var tree = new Lazy<MotifIssueTree?>(() => IssueCommands.TryReadTree(database.Project));
        return id =>
        {
            var views = links[id].Select(link => LinkView(link, tree, proposals)).ToList();
            return new ProposalMetaView(id, labels[id].ToList(), views, views.Any(link => link.Kind == BacklogLinkKinds.BlockedBy && !link.Cleared));
        };
    }

    // An issue link holds the record GUID; BI-n text from an earlier build is never matched.
    private static IssueLinkItem LinkView(BacklogLinkRow link, Lazy<MotifIssueTree?> tree, Lazy<Func<string, bool>> isProposal)
    {
        var (reference, missing, closed) = (link.Ref, false, false);
        var issueLink = NamesAnIssue(link.Kind);
        var record = Guid.Empty;
        var held = issueLink && Guid.TryParse(link.Ref, out record);
        if (held && tree.Value?.All.FirstOrDefault(node => node.Guid == record) is { } issue)
            (reference, closed) = (issue.DisplayId, MotifIssueStatuses.IsClosed(issue.Status));
        else if (issueLink && ItemPattern.IsMatch(link.Ref)) missing = true;
        else if (held) missing = tree.Value is not null && !(link.Kind == BacklogLinkKinds.FoundDuring && isProposal.Value(link.Ref));
        var external = link.Kind is BacklogLinkKinds.BlockedBy or BacklogLinkKinds.FoundDuring or BacklogLinkKinds.FollowUpOf &&
            !held && !ItemPattern.IsMatch(link.Ref);
        return new IssueLinkItem(link.Kind, reference, external, link.Text,
            link.ClearedUtc is not null || (link.Kind == BacklogLinkKinds.BlockedBy && closed), link.Answer) { NotInProject = missing };
    }

    private static bool NamesAnIssue(string kind) =>
        kind is BacklogLinkKinds.Resolves or BacklogLinkKinds.BlockedBy or BacklogLinkKinds.FoundDuring or BacklogLinkKinds.FollowUpOf;

    // The Proposal a name or id means, or a refusal: not found, or not the caller's own over MCP.
    private static Refusal? OwnProposal(MotifDatabase database, BacklogRepository repository, string name, Actor actor, out string id)
    {
        id = "";
        if (string.IsNullOrWhiteSpace(name) || repository.FindProposal(name) is not { } found)
            return new Refusal(RefusalCodes.ProposalNotFound, FailureReason.NotFound,
                $"Proposal '{name}' was not found. Use a Draft name or an id that proposals returns.", Fact(("proposalId", name ?? "")));
        id = found.ProposalId;
        return ProposalCommands.RefusalIfNotYours(new ProposalRepository(database), CanonicalId.Parse(found.ProposalId), name, actor);
    }

    private static CommandOutcome<ProposalMetaResponse> ProposalShown(MotifDatabase database, string id, string note) =>
        CommandOutcome<ProposalMetaResponse>.Success(new ProposalMetaResponse(ProposalMetaReader(database)(id), note));

    private static readonly Regex ItemPattern = new(@"^BI-\d+$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex GuidePattern = new(@"^GDR-\d+$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static MotifIssueNode? Find(MotifIssueTree? tree, string id) =>
        tree is not null && ItemPattern.IsMatch(id.Trim()) && int.TryParse(id.Trim()[3..], out var number) ? tree.FindByNumber(number).Issue : null;

    private static IReadOnlyList<string> Names(IReadOnlyList<string>? values) =>
        (values ?? []).SelectMany(value => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.Ordinal).ToList();

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static bool IsAny(string role) => role.Trim() is "" or "true" or "any";

    private static bool LooksExternal(string value) => Regex.IsMatch(value, @"^[\w.\-/]+#\d+$", RegexOptions.CultureInvariant);

    private static bool OpenLink(BacklogRepository repository, string owner, string kind, string reference) =>
        repository.LinksOf(owner).Any(link => link.Kind == kind && link.ClearedUtc is null &&
            string.Equals(link.Ref, reference, StringComparison.OrdinalIgnoreCase));

    private static List<(string Kind, string Value)> Given(string? blockedBy, string? foundDuring, string? followUpOf, string? resolvedBy,
        string? guide, string? needsDecision)
    {
        var given = new List<(string, string)>();
        void Add(string kind, string? value)
        {
            if (value is not null) given.Add((kind, value));
        }
        Add(BacklogLinkKinds.BlockedBy, blockedBy);
        Add(BacklogLinkKinds.FoundDuring, foundDuring);
        Add(BacklogLinkKinds.FollowUpOf, followUpOf);
        Add(BacklogLinkKinds.Resolves, resolvedBy);
        Add(BacklogLinkKinds.Guide, guide);
        Add(BacklogLinkKinds.NeedsDecision, needsDecision);
        return given.Where(pair => !string.IsNullOrWhiteSpace(pair.Item2) || pair.Item1 == BacklogLinkKinds.NeedsDecision).ToList();
    }

    private static CommandOutcome<T> NotFound<T>(string id) where T : class =>
        Refused<T>(RefusalCodes.IssueNotFound, FailureReason.NotFound, $"'{id}' was not found. Use an id that issue list returns, such as BI-1.", id);

    private static CommandOutcome<T> Invalid<T>(string message) where T : class =>
        Refused<T>(RefusalCodes.IssueInvalid, FailureReason.InvalidArgument, message);

    private static CommandOutcome<T> Refused<T>(string code, FailureReason reason, string message, string? id = null) where T : class =>
        CommandOutcome<T>.Refused(new Refusal(code, reason, message, id is null ? null : new Dictionary<string, string> { ["itemId"] = id }));

    private static Dictionary<string, string> Fact(params (string Key, string Value)[] entries) =>
        entries.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);

    private static CommandOutcome<T> As<T>(this Refusal refusal) where T : class => CommandOutcome<T>.Refused(refusal);

    private static List<(string Kind, string Value)> ProposalGiven(string? resolves, string? blockedBy, string? foundDuring, string? followUpOf,
        string? guide, string? needsDecision) =>
        Given(blockedBy: blockedBy, foundDuring: foundDuring, followUpOf: followUpOf, resolvedBy: resolves, guide: guide,
            needsDecision: needsDecision);
}
