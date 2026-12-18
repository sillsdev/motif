using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

// Labels and links on Drafts and Proposals, kept in the item tables under the Proposal's id.
public static partial class BacklogCommands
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
            if (UnknownLabel(repository, labels) is { } unknown) return unknown.As<ProposalMetaResponse>();
            foreach (var label in labels) repository.AddLabel(id, label);
            return ProposalShown(repository, id, $"Labelled {id}.");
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
            return ProposalShown(repository, id, $"Unlabelled {id}.");
        });
    }

    /// <summary>Links a Draft or Proposal to an item it resolves, a blocker, what it was found during, an item it follows up, a Guide section or a role that must decide.</summary>
    public static CommandOutcome<ProposalMetaResponse> LinkProposal(LinkProposalRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            var given = ProposalGiven(request.Resolves, request.BlockedBy, request.FoundDuring, request.FollowUpOf, request.Guide, request.NeedsDecision);
            if (given.Count != 1)
                return Invalid<ProposalMetaResponse>("Give one link: resolves, blocked-by, found-during, follow-up-of, guide or needs-decision.");
            var repository = new BacklogRepository(database);
            if (OwnProposal(database, repository, request.ProposalId, actor, out var id) is { } refusal) return refusal.As<ProposalMetaResponse>();
            var (kind, value) = given[0];
            value = value.Trim();
            var by = actor.Identity;
            var world = World.Read(repository);
            switch (kind)
            {
                case BacklogLinkKinds.Resolves:
                    if (Find(repository, value) is not { } item) return NotFound<ProposalMetaResponse>(value);
                    if (world.View(item).Status == "closed")
                        return Refused<ProposalMetaResponse>(RefusalCodes.BacklogAlreadyClosed, FailureReason.Refused,
                            $"{item.ItemId} is already closed as {world.View(item).Outcome}. Add a new item that is a follow-up of it instead.", item.ItemId);
                    // The link decides when the item reads Done, so the caller must be allowed to change the item too.
                    if (NotYours(item, actor) is { } notYours) return notYours.As<ProposalMetaResponse>();
                    value = item.ItemId;
                    break;
                case BacklogLinkKinds.BlockedBy:
                    if (ItemPattern.IsMatch(value))
                    {
                        if (Find(repository, value) is not { } blocker) return NotFound<ProposalMetaResponse>(value);
                        value = blocker.ItemId;
                    }
                    break;
                case BacklogLinkKinds.FoundDuring:
                    if (ItemPattern.IsMatch(value))
                    {
                        if (Find(repository, value) is not { } during) return NotFound<ProposalMetaResponse>(value);
                        value = during.ItemId;
                    }
                    else if (repository.FindProposal(value) is { } other) value = other.ProposalId;
                    else if (!LooksExternal(value)) return NotFound<ProposalMetaResponse>(value);
                    break;
                case BacklogLinkKinds.FollowUpOf:
                    if (Find(repository, value) is not { } origin) return NotFound<ProposalMetaResponse>(value);
                    value = origin.ItemId;
                    break;
                case BacklogLinkKinds.Guide:
                    if (!GuidePattern.IsMatch(value)) return Invalid<ProposalMetaResponse>("A Guide section id looks like GDR-48.");
                    value = value.ToUpperInvariant();
                    break;
                case BacklogLinkKinds.NeedsDecision:
                    if (string.IsNullOrWhiteSpace(request.Question))
                        return Invalid<ProposalMetaResponse>("A needs-decision link names a role and the question it decides.");
                    if (!OpenLink(repository, id, kind, value)) repository.AddLink(id, kind, value, request.Question.Trim(), by);
                    return ProposalShown(repository, id, $"{id} needs a decision from {value}.");
            }
            if (!OpenLink(repository, id, kind, value)) repository.AddLink(id, kind, value, null, by);
            return ProposalShown(repository, id, $"Linked {id}.");
        });
    }

    /// <summary>Removes a link from a Draft or Proposal; for a needs-decision link, records the decision.</summary>
    public static CommandOutcome<ProposalMetaResponse> UnlinkProposal(UnlinkProposalRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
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
            else removed = repository.RemoveLink(id, kind, value);
            if (!removed) return NotFound<ProposalMetaResponse>($"{kind} {value}");
            return ProposalShown(repository, id, $"Unlinked {id}.");
        });
    }

    /// <summary>The labels and links of every Draft and Proposal, read once: the answer for an id is empty when it has none.</summary>
    internal static Func<string, ProposalMetaView> ProposalMetaReader(MotifDatabase database)
    {
        var world = World.Read(new BacklogRepository(database));
        return id => world.ProposalMeta(id);
    }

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

    private static CommandOutcome<ProposalMetaResponse> ProposalShown(BacklogRepository repository, string id, string note) =>
        CommandOutcome<ProposalMetaResponse>.Success(new ProposalMetaResponse(World.Read(repository).ProposalMeta(id), note));

    private static List<(string Kind, string Value)> ProposalGiven(string? resolves, string? blockedBy, string? foundDuring, string? followUpOf,
        string? guide, string? needsDecision) =>
        Given(blockedBy: blockedBy, foundDuring: foundDuring, followUpOf: followUpOf, resolvedBy: resolves, guide: guide,
            needsDecision: needsDecision);
}
