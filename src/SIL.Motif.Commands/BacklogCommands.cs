using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// The Backlog: planned changes and open questions kept in one project's Motif store (ADR 0043). An item is never
/// applied and carries no operations; whether it is Done is read from the Proposals that resolve it, so Apply writes
/// nothing here and no edit to the Backlog can move a grammar digest. Nothing here writes the FieldWorks project.
/// </summary>
public static class BacklogCommands
{
    private static readonly Regex ItemPattern = new(@"^BI-\d+$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex GuidePattern = new(@"^GDR-\d+$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly string[] Effects = ["gain", "change", "lose"];
    private static readonly string Applied = ProposalLifecycle.ToWire(ProposalStatus.Applied);
    private static readonly string Proposed = ProposalLifecycle.ToWire(ProposalStatus.Proposed);
    private static readonly string[] Outcomes = ["done", "answered", "dropped"];

    private static readonly JsonSerializerOptions Lines = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    // ---- Writes -------------------------------------------------------------------------------------------------

    /// <summary>Adds an item, with its parent, labels and links, and returns it.</summary>
    public static CommandOutcome<BacklogItemResponse> Add(AddBacklogItemRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            if (string.IsNullOrWhiteSpace(request.Title)) return Invalid<BacklogItemResponse>("An item needs a title.");
            if (request.Effect is not null && !Effects.Contains(request.Effect.Trim().ToLowerInvariant()))
                return Invalid<BacklogItemResponse>("The effect is gain, change or lose.");
            if (request.Rung is < 1) return Invalid<BacklogItemResponse>("The rung counts from 1.");
            if (request.At is < 1) return Invalid<BacklogItemResponse>("The position counts from 1.");
            if (request.Guide is not null && !GuidePattern.IsMatch(request.Guide.Trim()))
                return Invalid<BacklogItemResponse>("A Guide section is named GDR-n, such as GDR-48.");
            var repository = new BacklogRepository(database);
            string? parent = null;
            if (request.Parent is not null)
            {
                if (Find(repository, request.Parent) is not { } found) return NotFound<BacklogItemResponse>(request.Parent);
                parent = found.ItemId;
            }
            var labels = Names(request.Labels);
            if (UnknownLabel(repository, labels) is { } unknown) return unknown.As<BacklogItemResponse>();
            var blockers = new List<string>();
            foreach (var reference in Names(request.BlockedBy))
            {
                if (ItemPattern.IsMatch(reference) && Find(repository, reference) is null) return NotFound<BacklogItemResponse>(reference);
                blockers.Add(ItemPattern.IsMatch(reference) ? reference.ToUpperInvariant() : reference);
            }
            var caller = CallerIdentity.Creator;
            var created = repository.Add(new BacklogRepository.NewItem(request.Title.Trim(), Clean(request.Intent), Clean(request.Scope),
                Clean(request.WordSet), Words(request.Words, request.Effect), request.Effect?.Trim().ToLowerInvariant(), request.Rung,
                request.Question, parent, request.At, caller, Session(), request.Cites?.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList()));
            foreach (var label in labels) repository.AddLabel(created.ItemId, label);
            foreach (var blocker in blockers) repository.AddLink(created.ItemId, BacklogLinkKinds.BlockedBy, blocker, null, caller);
            if (request.Guide is not null)
                repository.AddLink(created.ItemId, BacklogLinkKinds.Guide, request.Guide.Trim().ToUpperInvariant(), null, caller);
            return Shown(repository, created.ItemId, $"Added {created.ItemId}.");
        });
    }

    /// <summary>Changes an item's title, intent, scope, rung, parent or place.</summary>
    public static CommandOutcome<BacklogItemResponse> Edit(EditBacklogItemRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            var repository = new BacklogRepository(database);
            if (Find(repository, request.ItemId) is not { } item) return NotFound<BacklogItemResponse>(request.ItemId);
            if (NotYours(item) is { } notYours) return notYours.As<BacklogItemResponse>();
            if (request.Title is not null && string.IsNullOrWhiteSpace(request.Title)) return Invalid<BacklogItemResponse>("The title cannot be empty.");
            if (request.Parent is not null && request.NoParent) return Invalid<BacklogItemResponse>("Give a parent or no-parent, not both.");
            if (request.Rung is < 1 || request.At is < 1) return Invalid<BacklogItemResponse>("The rung and the position count from 1.");
            if (request.Guide is not null && !GuidePattern.IsMatch(request.Guide.Trim()))
                return Invalid<BacklogItemResponse>("A Guide section is named GDR-n, such as GDR-48.");
            string? parent = null;
            if (request.Parent is not null)
            {
                if (Find(repository, request.Parent) is not { } found) return NotFound<BacklogItemResponse>(request.Parent);
                if (IsSelfOrDescendant(repository, found.ItemId, item.ItemId))
                    return Refused<BacklogItemResponse>(RefusalCodes.BacklogCycle, FailureReason.Refused,
                        $"{found.ItemId} is {item.ItemId} or sits below it, so it cannot be its parent.", item.ItemId);
                parent = found.ItemId;
            }
            repository.Edit(item.ItemId, new BacklogRepository.ItemEdit(Clean(request.Title), Clean(request.Intent), Clean(request.Scope),
                request.Rung, parent, request.NoParent, request.At), CallerIdentity.Creator);
            if (request.Guide is not null && !OpenLink(repository, item.ItemId, BacklogLinkKinds.Guide, request.Guide.Trim().ToUpperInvariant()))
                repository.AddLink(item.ItemId, BacklogLinkKinds.Guide, request.Guide.Trim().ToUpperInvariant(), null, CallerIdentity.Creator);
            return Shown(repository, item.ItemId, $"Changed {item.ItemId}.");
        });
    }

    /// <summary>Closes an item as Done, Answered or Dropped.</summary>
    public static CommandOutcome<BacklogItemResponse> Close(CloseBacklogItemRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            var chosen = new[] { request.Done, !string.IsNullOrWhiteSpace(request.Answer), !string.IsNullOrWhiteSpace(request.Drop) }.Count(on => on);
            if (chosen == 0)
                return Refused<BacklogItemResponse>(RefusalCodes.BacklogCloseOutcomeRequired, FailureReason.InvalidArgument,
                    "Closing needs an outcome: --done, --answer TEXT [--guide GDR-n] or --drop REASON [--superseded-by | --merged-into BI-n].");
            if (chosen > 1) return Invalid<BacklogItemResponse>("Give one outcome: done, an answer or a drop reason.");
            var dropping = !string.IsNullOrWhiteSpace(request.Drop);
            if (!dropping && (request.SupersededBy is not null || request.MergedInto is not null || request.Cascade))
                return Invalid<BacklogItemResponse>("Superseded-by, merged-into and cascade go with a drop.");
            if (request.Guide is not null && string.IsNullOrWhiteSpace(request.Answer))
                return Invalid<BacklogItemResponse>("A Guide section goes with an answer.");
            if (request.Guide is not null && !GuidePattern.IsMatch(request.Guide.Trim()))
                return Invalid<BacklogItemResponse>("A Guide section is named GDR-n, such as GDR-48.");
            if (request.SupersededBy is not null && request.MergedInto is not null)
                return Invalid<BacklogItemResponse>("Give superseded-by or merged-into, not both.");
            var repository = new BacklogRepository(database);
            if (Find(repository, request.ItemId) is not { } item) return NotFound<BacklogItemResponse>(request.ItemId);
            if (NotYours(item) is { } notYours) return notYours.As<BacklogItemResponse>();
            var world = World.Read(repository);
            if (world.View(item).Status == "closed")
                return Refused<BacklogItemResponse>(RefusalCodes.BacklogAlreadyClosed, FailureReason.Refused,
                    $"{item.ItemId} is already closed as {world.View(item).Outcome}. Add a new item that is a follow-up of it instead.", item.ItemId);
            string? refKind = null, reference = null;
            if ((request.SupersededBy ?? request.MergedInto) is { } other)
            {
                if (Find(repository, other) is not { } target) return NotFound<BacklogItemResponse>(other);
                if (target.ItemId == item.ItemId) return Invalid<BacklogItemResponse>("An item cannot replace itself.");
                (refKind, reference) = (request.SupersededBy is not null ? "superseded-by" : "merged-into", target.ItemId);
            }
            var openChildren = world.Children(item.ItemId).Where(child => world.View(child).Status == "open").ToList();
            if (openChildren.Count > 0 && !(dropping && request.Cascade))
                return Refused<BacklogItemResponse>(RefusalCodes.BacklogParentOpenChild, FailureReason.Refused,
                    $"{item.ItemId} has {openChildren.Count} open {(openChildren.Count == 1 ? "child" : "children")} " +
                    $"({string.Join(", ", openChildren.Take(5).Select(child => child.ItemId))}). Close or move them first" +
                    (dropping ? ", or drop them with it using cascade." : "."), item.ItemId);
            var by = CallerIdentity.Creator;
            if (dropping && request.Cascade)
                foreach (var child in Descendants(world, item.ItemId).Where(child => world.View(child).Status == "open"))
                    repository.Close(child.ItemId, BacklogClosures.Dropped, request.Drop!.Trim() + $" (dropped with {item.ItemId})", null, null, null, by);
            if (request.Done) repository.Close(item.ItemId, BacklogClosures.Done, "", null, null, null, by);
            else if (dropping) repository.Close(item.ItemId, BacklogClosures.Dropped, request.Drop!.Trim(), null, refKind, reference, by);
            else repository.Close(item.ItemId, BacklogClosures.Answered, request.Answer!.Trim(), request.Guide?.Trim().ToUpperInvariant(), null, null, by);
            return Shown(repository, item.ItemId, $"Closed {item.ItemId}.");
        });
    }

    /// <summary>Puts labels on an item.</summary>
    public static CommandOutcome<BacklogItemResponse> AddLabels(AddBacklogLabelRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            var repository = new BacklogRepository(database);
            if (Find(repository, request.ItemId) is not { } item) return NotFound<BacklogItemResponse>(request.ItemId);
            if (NotYours(item) is { } notYours) return notYours.As<BacklogItemResponse>();
            var labels = Names(request.Labels);
            if (labels.Count == 0) return Invalid<BacklogItemResponse>("Name at least one label.");
            if (UnknownLabel(repository, labels) is { } unknown) return unknown.As<BacklogItemResponse>();
            foreach (var label in labels) repository.AddLabel(item.ItemId, label);
            return Shown(repository, item.ItemId, $"Labelled {item.ItemId}.");
        });
    }

    /// <summary>Takes labels off an item.</summary>
    public static CommandOutcome<BacklogItemResponse> RemoveLabels(RemoveBacklogLabelRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            var repository = new BacklogRepository(database);
            if (Find(repository, request.ItemId) is not { } item) return NotFound<BacklogItemResponse>(request.ItemId);
            if (NotYours(item) is { } notYours) return notYours.As<BacklogItemResponse>();
            var labels = Names(request.Labels);
            if (labels.Count == 0) return Invalid<BacklogItemResponse>("Name at least one label.");
            foreach (var label in labels) repository.RemoveLabel(item.ItemId, label);
            return Shown(repository, item.ItemId, $"Unlabelled {item.ItemId}.");
        });
    }

    /// <summary>Defines a label, or changes its description.</summary>
    public static CommandOutcome<BacklogLabelsResponse> DefineLabel(DefineBacklogLabelRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            var label = request.Label?.Trim() ?? "";
            if (label.Length == 0 || label.Any(char.IsWhiteSpace) || label.Contains(','))
                return Invalid<BacklogLabelsResponse>("A label is one word with no spaces or commas, such as area:verb.");
            var repository = new BacklogRepository(database);
            repository.DefineLabel(label, request.Description?.Trim() ?? "");
            return CommandOutcome<BacklogLabelsResponse>.Success(Labels(repository));
        });
    }

    /// <summary>Links an item to a blocker, an item or Proposal it was found during, an item it follows up, a resolving Proposal, a Guide section or a role that must decide.</summary>
    public static CommandOutcome<BacklogItemResponse> Link(LinkBacklogItemRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            var given = Given(request.BlockedBy, request.FoundDuring, request.FollowUpOf, request.ResolvedBy, request.Guide, request.NeedsDecision);
            if (given.Count != 1)
                return Invalid<BacklogItemResponse>("Give one link: blocked-by, found-during, follow-up-of, resolved-by, guide or needs-decision.");
            var repository = new BacklogRepository(database);
            if (Find(repository, request.ItemId) is not { } item) return NotFound<BacklogItemResponse>(request.ItemId);
            if (NotYours(item) is { } notYours) return notYours.As<BacklogItemResponse>();
            var (kind, value) = given[0];
            value = value.Trim();
            var by = CallerIdentity.Creator;
            var world = World.Read(repository);
            switch (kind)
            {
                case BacklogLinkKinds.BlockedBy:
                    if (ItemPattern.IsMatch(value))
                    {
                        if (Find(repository, value) is not { } blocker) return NotFound<BacklogItemResponse>(value);
                        if (blocker.ItemId == item.ItemId || BlockerChainReaches(world, blocker.ItemId, item.ItemId))
                            return Refused<BacklogItemResponse>(RefusalCodes.BacklogCycle, FailureReason.Refused,
                                $"{blocker.ItemId} is blocked by {item.ItemId}, directly or through other items, so it cannot block it.", item.ItemId);
                        value = blocker.ItemId;
                    }
                    break;
                case BacklogLinkKinds.FoundDuring:
                    if (ItemPattern.IsMatch(value))
                    {
                        if (Find(repository, value) is not { } during) return NotFound<BacklogItemResponse>(value);
                        value = during.ItemId;
                    }
                    else if (repository.FindProposal(value) is { } proposal) value = proposal.ProposalId;
                    else if (!LooksExternal(value)) return NotFound<BacklogItemResponse>(value);
                    break;
                case BacklogLinkKinds.FollowUpOf:
                    if (Find(repository, value) is not { } origin) return NotFound<BacklogItemResponse>(value);
                    value = origin.ItemId;
                    break;
                case BacklogLinkKinds.Guide:
                    if (!GuidePattern.IsMatch(value)) return Invalid<BacklogItemResponse>("A Guide section is named GDR-n, such as GDR-48.");
                    value = value.ToUpperInvariant();
                    break;
                case BacklogLinkKinds.Resolves:
                    if (repository.FindProposal(value) is not { } resolver) return NotFound<BacklogItemResponse>(value);
                    if (world.View(item).Status == "closed")
                        return Refused<BacklogItemResponse>(RefusalCodes.BacklogAlreadyClosed, FailureReason.Refused,
                            $"{item.ItemId} is already closed as {world.View(item).Outcome}. Add a new item that is a follow-up of it instead.", item.ItemId);
                    if (!OpenLink(repository, resolver.ProposalId, kind, item.ItemId))
                        repository.AddLink(resolver.ProposalId, kind, item.ItemId, null, by);
                    return Shown(repository, item.ItemId, $"{resolver.ProposalId} now resolves {item.ItemId}.");
                case BacklogLinkKinds.NeedsDecision:
                    if (string.IsNullOrWhiteSpace(request.Question))
                        return Invalid<BacklogItemResponse>("A needs-decision link names a role and the question it decides.");
                    if (!OpenLink(repository, item.ItemId, kind, value))
                        repository.AddLink(item.ItemId, kind, value, request.Question.Trim(), by);
                    return Shown(repository, item.ItemId, $"{item.ItemId} needs a decision from {value}.");
            }
            if (!OpenLink(repository, item.ItemId, kind, value)) repository.AddLink(item.ItemId, kind, value, null, by);
            return Shown(repository, item.ItemId, $"Linked {item.ItemId}.");
        });
    }

    /// <summary>Removes a link; for a needs-decision link, records the decision.</summary>
    public static CommandOutcome<BacklogItemResponse> Unlink(UnlinkBacklogItemRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            var given = Given(request.BlockedBy, request.FoundDuring, request.FollowUpOf, request.ResolvedBy, request.Guide, request.NeedsDecision);
            if (given.Count != 1)
                return Invalid<BacklogItemResponse>("Give one link to remove: blocked-by, found-during, follow-up-of, resolved-by, guide or needs-decision.");
            var repository = new BacklogRepository(database);
            if (Find(repository, request.ItemId) is not { } item) return NotFound<BacklogItemResponse>(request.ItemId);
            if (NotYours(item) is { } notYours) return notYours.As<BacklogItemResponse>();
            var (kind, value) = given[0];
            value = value.Trim();
            if (ItemPattern.IsMatch(value) || GuidePattern.IsMatch(value)) value = value.ToUpperInvariant();
            bool removed;
            if (kind == BacklogLinkKinds.NeedsDecision)
            {
                var open = repository.LinksOf(item.ItemId)
                    .Where(link => link.Kind == kind && link.ClearedUtc is null && (IsAny(value) || string.Equals(link.Ref, value, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                removed = false;
                foreach (var link in open) removed |= repository.ClearDecision(item.ItemId, link.Ref, Clean(request.Answer));
            }
            else if (kind == BacklogLinkKinds.Resolves)
            {
                var proposal = repository.FindProposal(value);
                removed = proposal is { } found && repository.RemoveLink(found.ProposalId, kind, item.ItemId);
            }
            else removed = repository.RemoveLink(item.ItemId, kind, value);
            if (!removed) return NotFound<BacklogItemResponse>($"{kind} {value}");
            return Shown(repository, item.ItemId, $"Unlinked {item.ItemId}.");
        });
    }

    // ---- Reads --------------------------------------------------------------------------------------------------

    /// <summary>One item with its state, links and roll-up.</summary>
    public static CommandOutcome<BacklogItemResponse> Show(ShowBacklogItemRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.ReadExisting(request.FwDataPath, NotFound<BacklogItemResponse>(request.ItemId), (database, _) =>
        {
            var repository = new BacklogRepository(database);
            return Find(repository, request.ItemId) is { } item
                ? CommandOutcome<BacklogItemResponse>.Success(new BacklogItemResponse(World.Read(repository).View(item)))
                : NotFound<BacklogItemResponse>(request.ItemId);
        });
    }

    /// <summary>A page of items, filtered.</summary>
    public static CommandOutcome<BacklogListResponse> List(ListBacklogRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Open && request.Closed) return Invalid<BacklogListResponse>("Give open or closed, not both.");
        var outcome = request.Outcome?.Trim().ToLowerInvariant();
        if (outcome is not null && !Outcomes.Contains(outcome)) return Invalid<BacklogListResponse>("The outcome is done, answered or dropped.");
        var stage = request.Stage?.Trim().ToLowerInvariant();
        if (stage is not null && stage != "draft" && stage != Proposed) return Invalid<BacklogListResponse>("The stage is draft or proposed.");
        if (!ResultPaging.TryOffset(request.Cursor, out var offset) || !ResultPaging.IsValid(offset, request.Limit))
            return Refused<BacklogListResponse>(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                "The cursor must be the nextCursor a previous page returned and the limit from 1 to 200.");
        return ProjectStoreCommand.ReadExisting(request.FwDataPath, CommandOutcome<BacklogListResponse>.Success(new([], 0, null)), (database, _) =>
        {
            var repository = new BacklogRepository(database);
            var world = World.Read(repository);
            string? parent = null;
            if (request.Parent is not null)
            {
                if (Find(repository, request.Parent) is not { } found) return NotFound<BacklogListResponse>(request.Parent);
                parent = found.ItemId;
            }
            var blockedBy = request.BlockedBy is { } b && ItemPattern.IsMatch(b) ? b.ToUpperInvariant() : request.BlockedBy?.Trim();
            var during = request.FoundDuring is { } d && ItemPattern.IsMatch(d) ? d.ToUpperInvariant() : request.FoundDuring?.Trim();
            var matches = world.Items.Where(item =>
            {
                var view = world.View(item);
                if (request.Open && view.Status != "open") return false;
                if (request.Closed && view.Status != "closed") return false;
                if (outcome is not null && view.Outcome != outcome) return false;
                if (request.Question && !view.Question) return false;
                if (request.NeedsDecision is not null && !view.Links.Any(link => link.Kind == BacklogLinkKinds.NeedsDecision && !link.Cleared &&
                        (IsAny(request.NeedsDecision) || string.Equals(link.Ref, request.NeedsDecision.Trim(), StringComparison.OrdinalIgnoreCase)))) return false;
                if (stage is not null && view.Stage != stage) return false;
                if (request.Label is not null && !view.Labels.Contains(request.Label.Trim(), StringComparer.Ordinal)) return false;
                if (parent is not null && view.Parent != parent) return false;
                if (request.Blocked && !view.Blocked) return false;
                if (blockedBy is not null && !view.Links.Any(link => link.Kind == BacklogLinkKinds.BlockedBy && !link.Cleared &&
                        string.Equals(link.Ref, blockedBy, StringComparison.OrdinalIgnoreCase))) return false;
                if (during is not null && !view.Links.Any(link => link.Kind == BacklogLinkKinds.FoundDuring &&
                        string.Equals(link.Ref, during, StringComparison.OrdinalIgnoreCase))) return false;
                return true;
            }).ToList();
            var page = matches.Skip(offset).Take(request.Limit).Select(world.View).ToList();
            return CommandOutcome<BacklogListResponse>.Success(
                new BacklogListResponse(page, matches.Count, ResultPaging.NextCursor(offset, page.Count, matches.Count)));
        });
    }

    /// <summary>The defined labels with their item counts.</summary>
    public static CommandOutcome<BacklogLabelsResponse> ListLabels(ListBacklogLabelsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.ReadExisting(request.FwDataPath, CommandOutcome<BacklogLabelsResponse>.Success(new([])),
            (database, _) => CommandOutcome<BacklogLabelsResponse>.Success(Labels(new BacklogRepository(database))));
    }

    // ---- Export and import --------------------------------------------------------------------------------------

    /// <summary>Writes the labels and items as JSONL: a header, labels, then items parent first, in order.</summary>
    public static CommandOutcome<BacklogExportResponse> Export(ExportBacklogRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Out is not null && File.Exists(request.Out) && !request.Force)
            return Invalid<BacklogExportResponse>($"The file '{request.Out}' exists; repeat with force to replace it.");
        return ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<BacklogExportResponse>.Success(new(request.Out, 0, 0, null)), (database, project) =>
        {
            var repository = new BacklogRepository(database);
            var world = World.Read(repository);
            var text = new StringBuilder();
            text.Append(JsonSerializer.Serialize(new { kind = "header", schema = 1, project = project.FieldWorksProjectIdentity }, Lines)).Append('\n');
            var labels = repository.Labels();
            foreach (var (name, description) in labels)
                text.Append(JsonSerializer.Serialize(new { kind = "label", name, description }, Lines)).Append('\n');
            var ordered = Ordered(world);
            foreach (var item in ordered) text.Append(JsonSerializer.Serialize(ExportLine(world, item), Lines)).Append('\n');
            if (request.Out is null)
                return CommandOutcome<BacklogExportResponse>.Success(new(null, labels.Count, ordered.Count, text.ToString()));
            try
            {
                File.WriteAllText(request.Out, text.ToString(), new UTF8Encoding(false));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Invalid<BacklogExportResponse>($"The file '{request.Out}' cannot be written: {exception.Message}");
            }
            return CommandOutcome<BacklogExportResponse>.Success(new(request.Out, labels.Count, ordered.Count, null));
        });
    }

    /// <summary>Reads an export back; an id already held with the same content is skipped, with different content it is refused.</summary>
    public static CommandOutcome<BacklogImportResponse> Import(ImportBacklogRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!File.Exists(request.File)) return Invalid<BacklogImportResponse>($"The file '{request.File}' does not exist.");
        var labels = new List<(string Name, string Description)>();
        var items = new List<JsonObject>();
        try
        {
            var lineNumber = 0;
            foreach (var line in File.ReadLines(request.File))
            {
                lineNumber++;
                if (string.IsNullOrWhiteSpace(line)) continue;
                var node = JsonNode.Parse(line) as JsonObject ?? throw new JsonException("not an object");
                var kind = (string?)node["kind"];
                if (lineNumber == 1 && (kind != "header" || (int?)node["schema"] != 1)) throw new JsonException("no header");
                if (kind == "label") labels.Add(((string)node["name"]!, (string?)node["description"] ?? ""));
                else if (kind == "item") items.Add(node);
                else if (kind != "header") throw new JsonException($"unknown line kind '{kind}'");
            }
            if (lineNumber == 0) throw new JsonException("empty file");
            foreach (var node in items) _ = ImportedRow(node);
        }
        catch (Exception exception) when (exception is JsonException or InvalidCastException or NullReferenceException or FormatException or IOException)
        {
            return Refused<BacklogImportResponse>(RefusalCodes.BacklogFileInvalid, FailureReason.InvalidArgument,
                $"The file '{request.File}' is not a Backlog export: {exception.Message}.");
        }
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            var repository = new BacklogRepository(database);
            var world = World.Read(repository);
            var pending = new List<(JsonObject Node, BacklogItemRow Row)>();
            foreach (var node in items)
            {
                var row = ImportedRow(node);
                if (repository.Get(row.ItemId) is { } held)
                {
                    var same = JsonNode.DeepEquals(Comparable(JsonSerializer.SerializeToNode(ExportLine(world, held), Lines)!.AsObject()), Comparable(node));
                    if (!same)
                        return Refused<BacklogImportResponse>(RefusalCodes.BacklogIdConflict, FailureReason.Refused,
                            $"{row.ItemId} is already held with different content. Ids are never reused.", row.ItemId);
                    continue;
                }
                pending.Add((node, row));
            }
            foreach (var (name, description) in labels) repository.DefineLabel(name, description);
            foreach (var (node, row) in pending) repository.Import(row);
            foreach (var (node, row) in pending)
            {
                foreach (var label in node["labels"]?.AsArray().Select(l => (string)l!) ?? [])
                {
                    if (repository.Labels().All(defined => defined.Name != label)) repository.DefineLabel(label, "");
                    repository.AddLabel(row.ItemId, label);
                }
                foreach (var link in node["links"]?.AsArray().OfType<JsonObject>() ?? [])
                {
                    var kind = (string)link["kind"]!;
                    var reference = (string)link["ref"]!;
                    var cleared = (string?)link["clearedUtc"];
                    if (kind == BacklogLinkKinds.Resolves)
                    {
                        if (!OpenLink(repository, reference, kind, row.ItemId)) repository.AddLink(reference, kind, row.ItemId, null, row.CreatedBy);
                    }
                    else repository.AddLink(row.ItemId, kind, reference, (string?)link["text"], (string?)link["by"] ?? row.CreatedBy,
                        (string?)link["createdUtc"], cleared, (string?)link["answer"]);
                }
            }
            return CommandOutcome<BacklogImportResponse>.Success(new(labels.Count, pending.Count, items.Count - pending.Count));
        });
    }

        // The stored content of an exported line, without derived state or who last touched it.
    private static JsonNode Comparable(JsonObject line)
    {
        var copy = (JsonObject)line.DeepClone();
        copy.Remove("state");
        copy.Remove("updated");
        return copy;
    }

    private static BacklogItemRow ImportedRow(JsonObject node)
    {
        var id = ((string)node["id"]!).Trim().ToUpperInvariant();
        if (!ItemPattern.IsMatch(id)) throw new FormatException($"'{id}' is not an item id");
        var closed = node["closed"] as JsonObject;
        var created = node["created"] as JsonObject;
        var updated = node["updated"] as JsonObject;
        var rung = node["rung"] as JsonObject;
        return new BacklogItemRow(id, int.Parse(id[3..], CultureInfo.InvariantCulture), (string)node["title"]!, (string?)node["intent"],
            (string?)node["scope"], (string?)node["wordSet"],
            node["words"]?.AsArray().OfType<JsonObject>().Select(w => new BacklogWord((string)w["form"]!, (string?)w["effect"])).ToList() ?? [],
            (string?)node["effect"], (int?)rung?["planned"], rung?["tried"]?.AsArray().Select(t => (int)t!).ToList() ?? [],
            node["cites"]?.AsArray().Select(c => (string)c!).ToList() ?? [], (bool?)node["question"] ?? false, (string?)node["parent"],
            (int?)node["position"] ?? 1, (string?)created?["by"] ?? "import", (string?)created?["session"],
            (string?)created?["at"] ?? DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            (string?)updated?["by"] ?? (string?)created?["by"] ?? "import",
            (string?)updated?["at"] ?? (string?)created?["at"] ?? DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            (string?)closed?["outcome"], (string?)closed?["text"], (string?)closed?["guide"],
            (string?)closed?["supersededBy"] is not null ? "superseded-by" : (string?)closed?["mergedInto"] is not null ? "merged-into" : null,
            (string?)closed?["supersededBy"] ?? (string?)closed?["mergedInto"], (string?)closed?["by"], (string?)closed?["at"]);
    }

    // The exported line of one item; derived state is written for readers and ignored on import.
    private static object ExportLine(World world, BacklogItemRow item)
    {
        var view = world.View(item);
        var links = world.LinksOf(item.ItemId).Where(link => link.Kind != BacklogLinkKinds.Resolves).Select(link => (object)new
        {
            kind = link.Kind, @ref = link.Ref, ext = link.Kind is BacklogLinkKinds.BlockedBy or BacklogLinkKinds.FoundDuring or BacklogLinkKinds.FollowUpOf
                && !ItemPattern.IsMatch(link.Ref) ? true : (bool?)null,
            text = link.Text, by = link.CreatedBy, createdUtc = link.CreatedUtc, clearedUtc = link.ClearedUtc, answer = link.Answer,
        }).Concat(world.ResolvedBy(item.ItemId).Select(proposal => (object)new { kind = BacklogLinkKinds.Resolves, @ref = proposal })).ToList();
        var closed = item.ClosedKind is null ? null : new
        {
            outcome = item.ClosedKind, text = item.ClosedText is { Length: > 0 } t ? t : null, guide = item.ClosedGuide,
            supersededBy = item.ClosedRefKind == "superseded-by" ? item.ClosedRef : null,
            mergedInto = item.ClosedRefKind == "merged-into" ? item.ClosedRef : null, by = item.ClosedBy, at = item.ClosedUtc,
        };
        return new
        {
            kind = "item", id = item.ItemId, title = item.Title, intent = item.Intent, parent = item.ParentId, position = item.Position,
            scope = item.Scope, wordSet = item.WordSet, effect = item.Effect, words = item.Words, cites = item.Cites,
            question = item.IsQuestion ? true : (bool?)null, rung = new { planned = item.Rung, tried = item.RungTried },
            labels = view.Labels, links, closed,
            created = new { at = item.CreatedUtc, by = item.CreatedBy, session = item.CreatedSession },
            updated = new { at = item.UpdatedUtc, by = item.UpdatedBy },
            state = view.Status == "open" ? view.Stage ?? "open" : view.Outcome,
        };
    }

    private static List<BacklogItemRow> Ordered(World world)
    {
        var ordered = new List<BacklogItemRow>();
        void Walk(string? parent)
        {
            foreach (var item in world.Items.Where(i => i.ParentId == parent).OrderBy(i => i.Position).ThenBy(i => i.Seq))
            {
                ordered.Add(item);
                Walk(item.ItemId);
            }
        }
        Walk(null);
        // An item whose parent is missing from the store would otherwise vanish from the export.
        ordered.AddRange(world.Items.Where(i => !ordered.Contains(i)));
        return ordered;
    }

    // ---- State --------------------------------------------------------------------------------------------------

    /// <summary>Everything a read needs, loaded once: items, links, labels and the Proposals' statuses.</summary>
    private sealed class World
    {
        private readonly BacklogRepository _repository;
        private readonly Dictionary<string, BacklogItemRow> _byId;
        private readonly ILookup<string, BacklogLinkRow> _links;
        private readonly ILookup<string, string> _labels;
        private readonly IReadOnlyDictionary<string, string> _statuses;
        private readonly Dictionary<string, BacklogItemView> _views = new(StringComparer.Ordinal);

        private World(BacklogRepository repository, IReadOnlyList<BacklogItemRow> items, IReadOnlyList<BacklogLinkRow> links)
        {
            _repository = repository;
            Items = items;
            _byId = items.ToDictionary(item => item.ItemId, StringComparer.Ordinal);
            _links = links.ToLookup(link => link.OwnerId, StringComparer.OrdinalIgnoreCase);
            _labels = repository.AllItemLabels();
            _statuses = repository.ProposalStatuses();
            AllLinks = links;
        }

        public IReadOnlyList<BacklogItemRow> Items { get; }

        public IReadOnlyList<BacklogLinkRow> AllLinks { get; }

        public static World Read(BacklogRepository repository) => new(repository, repository.AllItems(), repository.AllLinks());

        public IEnumerable<BacklogItemRow> Children(string id) => Items.Where(item => item.ParentId == id).OrderBy(item => item.Position);

        public IEnumerable<BacklogLinkRow> LinksOf(string owner) => _links[owner];

        // The Proposals that resolve an item: links owned by a Proposal, whose reference is the item.
        public IEnumerable<string> ResolvedBy(string itemId) => AllLinks
            .Where(link => link.Kind == BacklogLinkKinds.Resolves && link.ClearedUtc is null && string.Equals(link.Ref, itemId, StringComparison.OrdinalIgnoreCase))
            .Select(link => link.OwnerId);

        public BacklogItemView View(BacklogItemRow item)
        {
            if (_views.TryGetValue(item.ItemId, out var held)) return held;
            var resolvers = ResolvedBy(item.ItemId).Select(id => _statuses.GetValueOrDefault(id)).ToList();
            string status, outcome = null!, stage = null!;
            if (item.ClosedKind is not null) (status, outcome) = ("closed", item.ClosedKind);
            else if (resolvers.Contains(Applied)) (status, outcome) = ("closed", "done");
            else
            {
                status = "open";
                stage = resolvers.Contains(Proposed) ? Proposed : resolvers.Any(IsDraft) ? "draft" : null!;
            }
            var links = LinksOf(item.ItemId).Select(link => new BacklogLinkItem(link.Kind, link.Ref,
                link.Kind is BacklogLinkKinds.BlockedBy or BacklogLinkKinds.FoundDuring or BacklogLinkKinds.FollowUpOf && !ItemPattern.IsMatch(link.Ref),
                link.Text, link.ClearedUtc is not null || (link.Kind == BacklogLinkKinds.BlockedBy && BlockerClosed(link.Ref)), link.Answer)).ToList();
            links.AddRange(ResolvedBy(item.ItemId).Select(id => new BacklogLinkItem(BacklogLinkKinds.Resolves, id, false, null, false, null)));
            var blocked = status == "open" && links.Any(link => link.Kind == BacklogLinkKinds.BlockedBy && !link.Cleared);
            var children = Children(item.ItemId).ToList();
            BacklogRollup? rollup = null;
            if (children.Count > 0)
            {
                var childViews = children.Select(View).ToList();
                var done = childViews.Count(v => v.Outcome == "done");
                var answered = childViews.Count(v => v.Outcome == "answered");
                var dropped = childViews.Count(v => v.Outcome == "dropped");
                var open = childViews.Count(v => v.Status == "open");
                var blockedChildren = childViews.Count(v => v.Blocked);
                var text = $"{done} of {children.Count} done" + (answered > 0 ? $", {answered} answered" : "") +
                    (dropped > 0 ? $", {dropped} dropped" : "") + (blockedChildren > 0 ? $", {blockedChildren} blocked" : "");
                rollup = new BacklogRollup(children.Count, done, answered, dropped, open, blockedChildren, text);
            }
            var view = new BacklogItemView(item.ItemId, item.Title, item.Intent, item.Scope, item.WordSet,
                item.Words.Select(w => new BacklogWordItem(w.Form, w.Effect)).ToList(), item.Effect, item.Rung, item.RungTried, item.Cites,
                item.IsQuestion || links.Any(link => link.Kind == BacklogLinkKinds.NeedsDecision), item.ParentId, item.Position,
                _labels[item.ItemId].ToList(), status, stage, outcome, blocked,
                item.ClosedKind == BacklogClosures.Answered ? item.ClosedText : null,
                item.ClosedKind == BacklogClosures.Dropped ? item.ClosedText : null, item.ClosedGuide,
                item.ClosedRefKind == "superseded-by" ? item.ClosedRef : null, item.ClosedRefKind == "merged-into" ? item.ClosedRef : null,
                links, children.Select(child => child.ItemId).ToList(), rollup, item.CreatedBy, item.CreatedSession, item.CreatedUtc,
                item.UpdatedBy, item.UpdatedUtc);
            _views[item.ItemId] = view;
            return view;
        }

        // A Draft's stored status is not one of the Proposal statuses.
        private static bool IsDraft(string? status) => status is not null && ProposalLifecycle.Parse(status) is null;

        // A blocker clears itself when the item it names closes; an external reference stays until unlinked.
        private bool BlockerClosed(string reference) =>
            _byId.TryGetValue(reference.ToUpperInvariant(), out var blocker) && View(blocker).Status == "closed";
    }

    private static bool BlockerChainReaches(World world, string from, string target)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>([from]);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!seen.Add(current)) continue;
            foreach (var link in world.LinksOf(current).Where(l => l.Kind == BacklogLinkKinds.BlockedBy && l.ClearedUtc is null && ItemPattern.IsMatch(l.Ref)))
            {
                if (string.Equals(link.Ref, target, StringComparison.OrdinalIgnoreCase)) return true;
                stack.Push(link.Ref.ToUpperInvariant());
            }
        }
        return false;
    }

    // Whether candidate is the item or lies anywhere below it, so making it the item's parent would loop.
    private static bool IsSelfOrDescendant(BacklogRepository repository, string candidate, string item)
    {
        var current = repository.Get(candidate);
        for (var steps = 0; current is not null && steps < 10000; steps++)
        {
            if (current.ItemId == item) return true;
            current = current.ParentId is null ? null : repository.Get(current.ParentId);
        }
        return false;
    }

    private static IEnumerable<BacklogItemRow> Descendants(World world, string id) =>
        world.Children(id).SelectMany(child => new[] { child }.Concat(Descendants(world, child.ItemId)));

    // ---- Helpers ------------------------------------------------------------------------------------------------

    private static BacklogItemRow? Find(BacklogRepository repository, string id) =>
        ItemPattern.IsMatch(id.Trim()) ? repository.Get(id) : null;

    private static CommandOutcome<BacklogItemResponse> Shown(BacklogRepository repository, string id, string note) =>
        CommandOutcome<BacklogItemResponse>.Success(new BacklogItemResponse(World.Read(repository).View(repository.Get(id)!), note));

    private static BacklogLabelsResponse Labels(BacklogRepository repository)
    {
        var counts = repository.AllItemLabels();
        return new BacklogLabelsResponse(repository.Labels().Select(label => new BacklogLabelItem(label.Name, label.Description,
            counts.Count(group => group.Contains(label.Name)))).ToList());
    }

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

    private static bool IsAny(string role) => role.Trim() is "" or "true" or "any";

    private static bool LooksExternal(string value) => Regex.IsMatch(value, @"^[\w.\-/]+#\d+$", RegexOptions.CultureInvariant);

    private static IReadOnlyList<string> Names(IReadOnlyList<string>? values) =>
        (values ?? []).SelectMany(value => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.Ordinal).ToList();

    private static IReadOnlyList<BacklogWord> Words(IReadOnlyList<string>? forms, string? effect) =>
        Names(forms).Select(form => new BacklogWord(SIL.Motif.Contract.Responses.OutputText.Nfd(form), effect?.Trim().ToLowerInvariant())).ToList();

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    // The session the call is logged under: an MCP identity's last part, or MOTIF_SESSION at the CLI.
    private static string? Session() => CallerIdentity.McpCaller is { } mcp ? mcp[(mcp.LastIndexOf('/') + 1)..]
        : Environment.GetEnvironmentVariable(CallLog.SessionVariable) is { Length: > 0 } session ? session : null;

    private static Refusal? UnknownLabel(BacklogRepository repository, IReadOnlyList<string> labels)
    {
        var defined = repository.Labels().Select(label => label.Name).ToHashSet(StringComparer.Ordinal);
        var missing = labels.FirstOrDefault(label => !defined.Contains(label));
        return missing is null ? null : new Refusal(RefusalCodes.BacklogLabelUnknown, FailureReason.InvalidArgument,
            $"The label '{missing}' is not defined. Define it with backlog label define, then use it.", Fact(("label", missing)));
    }

    // An MCP caller changes only items it created; a person at the CLI may change any (as for a Proposal).
    private static Refusal? NotYours(BacklogItemRow item)
    {
        if (CallerIdentity.MayChange(item.CreatedBy)) return null;
        return new Refusal(RefusalCodes.BacklogNotYours, FailureReason.Refused,
            $"{item.ItemId} was created by {item.CreatedBy}, not by this caller. Only its creator may change it over MCP; ask the person to run it from the CLI.",
            Fact(("itemId", item.ItemId), ("creator", item.CreatedBy)));
    }

    private static CommandOutcome<T> NotFound<T>(string id) where T : class =>
        Refused<T>(RefusalCodes.BacklogNotFound, FailureReason.NotFound,
            $"'{id}' was not found. Use an id that backlog list returns, such as BI-1.", id);

    private static CommandOutcome<T> Invalid<T>(string message) where T : class =>
        Refused<T>(RefusalCodes.BacklogInvalid, FailureReason.InvalidArgument, message);

    private static CommandOutcome<T> Refused<T>(string code, FailureReason reason, string message, string? id = null) where T : class =>
        CommandOutcome<T>.Refused(new Refusal(code, reason, message, id is null ? null : Fact(("itemId", id))));

    private static Dictionary<string, string> Fact(params (string Key, string Value)[] entries) =>
        entries.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);

    private static CommandOutcome<T> As<T>(this Refusal refusal) where T : class => CommandOutcome<T>.Refused(refusal);
}
