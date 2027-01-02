using System.Globalization;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Commands;

/// <summary>
/// Issues and epics: Notebook records in the FieldWorks project (ADR 0047). Each write is one saved unit of work on the
/// project, refused while FieldWorks holds it; an agent's write carries a comment saying how it read the request.
/// </summary>
public static partial class IssueCommands
{
    private static readonly Regex ItemPattern = new(@"^BI-\d+$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex GuidePattern = new(@"^GDR-\d+$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly string[] Effects = ["gain", "change", "lose"];
    private static readonly string[] Outcomes = ["done", "answered", "dropped"];
    private const string CiteSeparator = " | ";
    private const int HighestGivenNumber = 999_999;

    // ---- Writes -------------------------------------------------------------------------------------------------

    /// <summary>Adds an issue, with its parent, labels and links, and returns it.</summary>
    public static CommandOutcome<IssueResponse> Add(AddIssueRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (IssueAuthor.Refuse(actor, request.Person) is { } badPerson) return badPerson.As<IssueResponse>();
        var author = IssueAuthor.From(actor, request.Person);
        if (string.IsNullOrWhiteSpace(request.Title)) return Invalid<IssueResponse>("An issue needs a title.");
        if (request.Effect is not null && !Effects.Contains(request.Effect.Trim().ToLowerInvariant()))
            return Invalid<IssueResponse>("The effect is gain, change or lose.");
        if (request.Rung is < 1 || request.RungTried?.Any(rung => rung < 1) == true) return Invalid<IssueResponse>("A rung counts from 1.");
        if (request.At is < 1) return Invalid<IssueResponse>("The position counts from 1.");
        if (request.Number is < 1 or > HighestGivenNumber)
            return Invalid<IssueResponse>($"An issue number is from 1 to {HighestGivenNumber}.");
        if (request.Guide is not null && !GuidePattern.IsMatch(request.Guide.Trim()))
            return Invalid<IssueResponse>("A Guide section id looks like GDR-48.");
        if (BadLabel(Names(request.Labels)) is { } badLabel) return badLabel.As<IssueResponse>();
        if (request.Cites?.FirstOrDefault(c => c.Contains(CiteSeparator, StringComparison.Ordinal)) is { } badCite)
            return Invalid<IssueResponse>($"A citation may not contain '{CiteSeparator}': {badCite}");
        if (request.Size is < 1) return Invalid<IssueResponse>("A size counts running words, from 1.");
        if (NeedsInterpretation(request.Interpretation, author) is { } needs) return needs.As<IssueResponse>();
        var words = Names(request.Words).Select(OutputText.Nfd).ToList();
        var added = false;
        LcmCache? open = null;
        var outcome = WriteProject(request.FwDataPath, request.ProductVersion, "Add Motif issue", editor =>
        {
            if (request.Number is { } asked && editor.Tree.All.Where(node => node.Number == asked).ToList() is { Count: > 0 } holders)
            {
                if (holders is [var held] && AwaitsItsOldLinks(held, request, author) && CountOldLinks(request.FwDataPath, asked) is not { Succeeded: true, Value: "0" })
                    return Shown(editor, held.Guid, $"{held.DisplayId} was already added.");
                throw MotifIssueEditor.NumberTaken(asked);
            }
            added = true;
            // Counted in the open project, which already holds its Sources; a second load would cost every add.
            var (counted, whyNotCounted) = request.Size is null && (Clean(request.WordSet) is not null || words.Count > 0)
                ? IssueSizes.Count(request.FwDataPath, Clean(request.WordSet), words, open)
                : (null, null);
            Guid? parent = null;
            if (request.Parent is not null) parent = editor.Find(request.Parent).Guid;
            var links = new List<string>();
            foreach (var reference in Names(request.BlockedBy)) links.Add("blocked-by=" + LinkTarget(editor, reference));
            if (request.Guide is not null) links.Add("guide=" + request.Guide.Trim().ToUpperInvariant());
            var data = new Dictionary<string, string>(StringComparer.Ordinal);
            Put(data, "scope", Clean(request.Scope));
            Put(data, "wordset", Clean(request.WordSet));
            Put(data, "words", Join(words, ", "));
            Put(data, "effect", request.Effect?.Trim().ToLowerInvariant());
            Put(data, "size", (request.Size ?? counted?.Words)?.ToString(CultureInfo.InvariantCulture));
            Put(data, "size-from", request.Size is not null ? IssueSizeSources.Hand : counted is not null ? IssueSizeSources.Counted : null);
            Put(data, "size-corpus", counted?.Corpus);
            Put(data, "rung", request.Rung?.ToString(CultureInfo.InvariantCulture));
            Put(data, "rung-tried", Rungs(request.RungTried));
            Put(data, "cites", Join(request.Cites?.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList(), CiteSeparator));
            Put(data, "question", request.Question ? "yes" : null);
            Put(data, "labels", Join(Names(request.Labels), ", "));
            Put(data, "links", Join(links, ", "));
            Put(data, "numbered", request.Number is null ? null : NumberGiven);
            var by = author.By;
            var placed = Places(editor);
            var created = editor.Add(new MotifIssueNew(request.Title, Clean(request.Intent), parent, request.At, by, author.Session, data,
                Number: request.Number));
            if (request.At is not null) LeftInPlace(editor, placed, created.Guid, author);
            foreach (var token in links.Where(t => Guid.TryParse(SplitToken(t).Target, out _)))
                editor.SeeAlso(created.Guid, Guid.Parse(SplitToken(token).Target), add: true);
            Record(editor, created.Guid, request.Interpretation, by);
            return Shown(editor, created.Guid, $"Added {created.DisplayId}." +
                (whyNotCounted is null ? "" : $" It has no size: {whyNotCounted}."));
        }, _ => added, cache => open = cache);
        return outcome.Succeeded && request.Number is { } number ? TakeOverOldLinks(request, author, number, outcome.Value!) : outcome;
    }

    private const string NumberGiven = "given";

    // Whether a repeat of the add that filed this issue may still finish taking over the store's links.
    private static bool AwaitsItsOldLinks(MotifIssueNode held, AddIssueRequest request, IssueAuthor author) =>
        held.Data?.Values.GetValueOrDefault("numbered") == NumberGiven && IsMine(held, author) &&
        string.Equals(held.Title.Trim(), request.Title.Trim(), StringComparison.Ordinal);

    private static CommandOutcome<string> CountOldLinks(string fwDataPath, int number) =>
        ProjectStoreCommand.ReadExisting(fwDataPath, CommandOutcome<string>.Success("0"), (database, _) =>
            CommandOutcome<string>.Success(new BacklogRepository(database).ProposalsNaming($"BI-{number}").ToString(CultureInfo.InvariantCulture)));

    // After the project is saved, so no link ever names a record the project does not hold.
    private static CommandOutcome<IssueResponse> TakeOverOldLinks(AddIssueRequest request, IssueAuthor author, int number,
        IssueResponse added)
    {
        string problem;
        try
        {
            BeforeLinkTakeover.Value?.Invoke();
            // Opened for writing only when there is a link to move.
            if (CountOldLinks(request.FwDataPath, number) is { Succeeded: true, Value: "0" })
                return CommandOutcome<IssueResponse>.Success(added);
            var taken = ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
                CommandOutcome<string>.Success(new BacklogRepository(database)
                    .RepointProposalLinks($"BI-{number}", added.Item.RecordId).ToString(CultureInfo.InvariantCulture)));
            if (taken.Succeeded)
            {
                var count = int.Parse(taken.Value!, CultureInfo.InvariantCulture);
                return CommandOutcome<IssueResponse>.Success(added with
                {
                    Note = $"{added.Note} {count} {(count == 1 ? "Proposal" : "Proposals")} that linked the old BI-{number} now " +
                        $"{(count == 1 ? "links" : "link")} to it.",
                });
            }
            problem = taken.Refusal!.Message;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            problem = exception.Message;
        }
        var interpretation = author.IsAgent ? " --interpretation <text>" : "";
        return CommandOutcome<IssueResponse>.Success(added with
        {
            Note = $"{added.Note} Proposals that link the old BI-{number} are not linked to it yet: {problem} Finish with " +
                $"'motif issue add --number {number} --title <the same title> --project <fwdata>{interpretation}', which adds nothing.",
        });
    }

    /// <summary>Changes an issue's title, intent, scope, rung, parent or place.</summary>
    public static CommandOutcome<IssueResponse> Edit(EditIssueRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (IssueAuthor.Refuse(actor, request.Person) is { } badPerson) return badPerson.As<IssueResponse>();
        var author = IssueAuthor.From(actor, request.Person);
        if (request.Title is not null && string.IsNullOrWhiteSpace(request.Title)) return Invalid<IssueResponse>("The title cannot be empty.");
        if (request.Parent is not null && request.NoParent) return Invalid<IssueResponse>("Give a parent or no-parent, not both.");
        if (request.Rung is < 1 || request.RungTried?.Any(rung => rung < 1) == true) return Invalid<IssueResponse>("A rung counts from 1.");
        if (request.At is < 1) return Invalid<IssueResponse>("The position counts from 1.");
        if (request.Guide is not null && !GuidePattern.IsMatch(request.Guide.Trim()))
            return Invalid<IssueResponse>("A Guide section id looks like GDR-48.");
        if (request.Size is < 1) return Invalid<IssueResponse>("A size counts running words, from 1.");
        var sizeModes = (request.Size is not null ? 1 : 0) + (request.CountSize ? 1 : 0) + (request.ClearSize ? 1 : 0);
        if (sizeModes > 1) return Invalid<IssueResponse>("Give a size, count-size or clear-size, not more than one.");
        if (NeedsInterpretation(request.Interpretation, author) is { } needs) return needs.As<IssueResponse>();
        LcmCache? project = null;
        return Write(request.FwDataPath, request.ProductVersion, "Edit Motif issue", editor =>
        {
            var node = editor.Find(request.ItemId);
            Mine(node, author);
            if (request.Intent is not null && author.IsAgent && node.ClosureStart > 0)
                throw new MotifIssueWriteException(RefusalCodes.IssueNotYours,
                    $"{node.DisplayId} already has intent text, and --intent replaces all of it, which could drop what a person added in FieldWorks. " +
                    "Add a note with issue comment, or ask the person to change the intent.",
                    new Dictionary<string, string> { ["itemId"] = node.DisplayId });
            var by = author.By;
            var data = new Dictionary<string, string?>(StringComparer.Ordinal);
            CountedIssueSize? counted = null;
            if (request.CountSize)
            {
                var (count, why) = IssueSizes.Count(request.FwDataPath, node.Data?.Values.GetValueOrDefault("wordset"),
                    Split(node, "words", ','), project);
                counted = count ?? throw new MotifIssueWriteException(RefusalCodes.IssueInvalid,
                    $"The size cannot be counted: {why}. Give it by hand with --size <n>.");
            }
            if (request.Scope is not null) data["scope"] = Clean(request.Scope);
            if (request.Rung is not null) data["rung"] = request.Rung.Value.ToString(CultureInfo.InvariantCulture);
            if (request.RungTried is not null) data["rung-tried"] = Rungs(request.RungTried);
            if ((request.Size ?? counted?.Words) is { } size)
            {
                data["size"] = size.ToString(CultureInfo.InvariantCulture);
                data["size-from"] = counted is null ? IssueSizeSources.Hand : IssueSizeSources.Counted;
                data["size-corpus"] = counted?.Corpus;
            }
            if (request.ClearSize)
            {
                data["size"] = null;
                data["size-from"] = null;
                data["size-corpus"] = null;
            }
            if (request.ClearFiledBy) data["filed-by"] = null;
            if (request.Guide is not null)
            {
                var links = LinkTokens(node);
                var token = "guide=" + request.Guide.Trim().ToUpperInvariant();
                if (!links.Contains(token, StringComparer.Ordinal)) links.Add(token);
                data["links"] = Join(links, ", ");
            }
            editor.Edit(node.Guid, request.Title, request.Intent, data, by);
            if (request.Parent is not null || request.NoParent || request.At is not null)
            {
                var placed = Places(editor);
                editor.Move(node.Guid, request.Parent is null ? null : editor.Find(request.Parent).Guid,
                    request.Parent is not null || request.NoParent, request.At);
                if (request.At is not null) LeftInPlace(editor, placed, node.Guid, author);
            }
            Record(editor, node.Guid, request.Interpretation, by);
            return Shown(editor, node.Guid, $"Changed {node.DisplayId}.");
        }, cache => project = cache);
    }

    /// <summary>Closes an issue as Done, Answered or Dropped.</summary>
    public static CommandOutcome<IssueResponse> Close(CloseIssueRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (IssueAuthor.Refuse(actor, request.Person) is { } badPerson) return badPerson.As<IssueResponse>();
        var author = IssueAuthor.From(actor, request.Person);
        var chosen = new[] { request.Done, !string.IsNullOrWhiteSpace(request.Answer), !string.IsNullOrWhiteSpace(request.Drop) }.Count(on => on);
        if (chosen == 0)
            return Refused<IssueResponse>(RefusalCodes.IssueCloseOutcomeRequired, FailureReason.InvalidArgument,
                "Closing needs an outcome: --done, --answer TEXT [--guide <section-id>] or --drop REASON [--superseded-by | --merged-into BI-n].");
        if (chosen > 1) return Invalid<IssueResponse>("Give one outcome: done, an answer or a drop reason.");
        var dropping = !string.IsNullOrWhiteSpace(request.Drop);
        if (!dropping && (request.SupersededBy is not null || request.MergedInto is not null || request.Cascade))
            return Invalid<IssueResponse>("Superseded-by, merged-into and cascade go with a drop.");
        if (request.Guide is not null && string.IsNullOrWhiteSpace(request.Answer))
            return Invalid<IssueResponse>("A Guide section goes with an answer.");
        if (request.Guide is not null && !GuidePattern.IsMatch(request.Guide.Trim()))
            return Invalid<IssueResponse>("A Guide section id looks like GDR-48.");
        if (request.SupersededBy is not null && request.MergedInto is not null)
            return Invalid<IssueResponse>("Give superseded-by or merged-into, not both.");
        if (NeedsInterpretation(request.Interpretation, author) is { } needs) return needs.As<IssueResponse>();
        return Write(request.FwDataPath, request.ProductVersion, "Close Motif issue", editor =>
        {
            var node = editor.Find(request.ItemId);
            Mine(node, author);
            string? refKind = null;
            Guid? refIssue = null;
            if ((request.SupersededBy ?? request.MergedInto) is { } other)
            {
                var target = editor.Find(other);
                if (target.Guid == node.Guid) throw new MotifIssueWriteException(RefusalCodes.IssueInvalid, "An issue cannot replace itself.");
                (refKind, refIssue) = (request.SupersededBy is not null ? "superseded-by" : "merged-into", target.Guid);
            }
            var openChildren = node.Children.Where(child => !MotifIssueStatuses.IsClosed(child.Status)).ToList();
            if (openChildren.Count > 0 && !(dropping && request.Cascade))
                throw new MotifIssueWriteException(RefusalCodes.IssueParentOpenChild,
                    $"{node.DisplayId} has {openChildren.Count} open {(openChildren.Count == 1 ? "child" : "children")} " +
                    $"({string.Join(", ", openChildren.Take(5).Select(child => child.DisplayId))}). Close or move them first" +
                    (dropping ? ", or drop them with it using cascade." : "."),
                    new Dictionary<string, string> { ["itemId"] = node.DisplayId });
            var by = author.By;
            // Every issue the cascade would close is checked before the first write.
            var cascaded = dropping && request.Cascade ? Descendants(node).Where(d => !MotifIssueStatuses.IsClosed(d.Status)).ToList() : [];
            foreach (var child in cascaded) Mine(child, author);
            if (dropping && request.Cascade)
                foreach (var child in cascaded)
                    editor.Close(child.Guid, MotifIssueStatuses.Dropped, request.Drop!.Trim(), null, null, null, by, $"Dropped with {node.DisplayId}.");
            if (request.Done) editor.Close(node.Guid, MotifIssueStatuses.Done, null, null, null, null, by);
            else if (dropping) editor.Close(node.Guid, MotifIssueStatuses.Dropped, request.Drop!.Trim(), null, refKind, refIssue, by);
            else editor.Close(node.Guid, MotifIssueStatuses.Answered, request.Answer!.Trim(), request.Guide?.Trim().ToUpperInvariant(), null, null, by);
            Record(editor, node.Guid, request.Interpretation, by);
            return Shown(editor, node.Guid, $"Closed {node.DisplayId}.");
        });
    }

    /// <summary>Puts labels on an issue.</summary>
    public static CommandOutcome<IssueResponse> AddLabels(AddIssueLabelRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (IssueAuthor.Refuse(actor, request.Person) is { } badPerson) return badPerson.As<IssueResponse>();
        var author = IssueAuthor.From(actor, request.Person);
        var labels = Names(request.Labels);
        if (labels.Count == 0) return Invalid<IssueResponse>("Name at least one label.");
        if (BadLabel(labels) is { } bad) return bad.As<IssueResponse>();
        if (NeedsInterpretation(request.Interpretation, author) is { } needs) return needs.As<IssueResponse>();
        return Write(request.FwDataPath, request.ProductVersion, "Label Motif issue", editor =>
        {
            var node = editor.Find(request.ItemId);
            Mine(node, author);
            var by = author.By;
            var held = Split(node, "labels", ',');
            editor.ChangeData(node.Guid, values => values["labels"] = Join(held.Concat(labels).Distinct(StringComparer.Ordinal).ToList(), ", ") ?? "", by);
            Record(editor, node.Guid, request.Interpretation, by);
            return Shown(editor, node.Guid, $"Labelled {node.DisplayId}.");
        });
    }

    /// <summary>Takes labels off an issue.</summary>
    public static CommandOutcome<IssueResponse> RemoveLabels(RemoveIssueLabelRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (IssueAuthor.Refuse(actor, request.Person) is { } badPerson) return badPerson.As<IssueResponse>();
        var author = IssueAuthor.From(actor, request.Person);
        var labels = Names(request.Labels);
        if (labels.Count == 0) return Invalid<IssueResponse>("Name at least one label.");
        if (NeedsInterpretation(request.Interpretation, author) is { } needs) return needs.As<IssueResponse>();
        return Write(request.FwDataPath, request.ProductVersion, "Unlabel Motif issue", editor =>
        {
            var node = editor.Find(request.ItemId);
            Mine(node, author);
            var by = author.By;
            var kept = Split(node, "labels", ',').Where(label => !labels.Contains(label, StringComparer.Ordinal)).ToList();
            editor.ChangeData(node.Guid, values =>
            {
                if (kept.Count == 0) values.Remove("labels");
                else values["labels"] = Join(kept, ", ")!;
            }, by);
            Record(editor, node.Guid, request.Interpretation, by);
            return Shown(editor, node.Guid, $"Unlabelled {node.DisplayId}.");
        });
    }

    /// <summary>Links an issue to a blocker, an issue or Proposal it was found during, one it follows up, a resolving Proposal, a Guide section or a role that must decide.</summary>
    public static CommandOutcome<IssueResponse> Link(LinkIssueRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (IssueAuthor.Refuse(actor, request.Person) is { } badPerson) return badPerson.As<IssueResponse>();
        var author = IssueAuthor.From(actor, request.Person);
        var given = Given(request.BlockedBy, request.FoundDuring, request.FollowUpOf, request.ResolvedBy, request.Guide, request.NeedsDecision);
        if (given.Count != 1)
            return Invalid<IssueResponse>("Give one link: blocked-by, found-during, follow-up-of, resolved-by, guide or needs-decision.");
        var (kind, value) = (given[0].Kind, given[0].Value.Trim());
        if (kind == IssueLinkKinds.NeedsDecision && string.IsNullOrWhiteSpace(request.Question))
            return Invalid<IssueResponse>("A needs-decision link names a role and the question it decides.");
        if (kind == IssueLinkKinds.Guide && !GuidePattern.IsMatch(value)) return Invalid<IssueResponse>("A Guide section id looks like GDR-48.");
        if (value.Contains(',') || value.Any(char.IsWhiteSpace) && kind != IssueLinkKinds.NeedsDecision)
            return Invalid<IssueResponse>("A link target is one word with no commas.");
        if (NeedsInterpretation(request.Interpretation, author) is { } needs) return needs.As<IssueResponse>();
        string? proposalId = null;
        if (kind == IssueLinkKinds.ResolvedBy || kind == IssueLinkKinds.FoundDuring && !ItemPattern.IsMatch(value))
        {
            proposalId = FindProposal(request.FwDataPath, value);
            if (proposalId is null && (kind == IssueLinkKinds.ResolvedBy || !LooksExternal(value))) return NotFound<IssueResponse>(value);
        }
        return Write(request.FwDataPath, request.ProductVersion, "Link Motif issue", editor =>
        {
            var node = editor.Find(request.ItemId);
            Mine(node, author);
            var by = author.By;
            string token;
            switch (kind)
            {
                case IssueLinkKinds.BlockedBy:
                    var blocker = ItemPattern.IsMatch(value) ? editor.Find(value) : null;
                    if (blocker is not null && (blocker.Guid == node.Guid || BlockerChainReaches(editor.Tree, blocker.Guid, node.Guid)))
                        throw new MotifIssueWriteException(RefusalCodes.IssueCycle,
                            $"{blocker.DisplayId} is blocked by {node.DisplayId}, directly or through other issues, so it cannot block it.",
                            new Dictionary<string, string> { ["itemId"] = node.DisplayId });
                    token = "blocked-by=" + (blocker is null ? value : blocker.Guid.ToString());
                    break;
                case IssueLinkKinds.FoundDuring:
                    token = "found-during=" + (ItemPattern.IsMatch(value) ? editor.Find(value).Guid.ToString() : proposalId ?? value);
                    break;
                case IssueLinkKinds.FollowUpOf:
                    token = "follow-up-of=" + editor.Find(value).Guid;
                    break;
                case IssueLinkKinds.ResolvedBy:
                    if (MotifIssueStatuses.IsClosed(node.Status))
                        throw new MotifIssueWriteException(RefusalCodes.IssueAlreadyClosed,
                            $"{node.DisplayId} is already closed as {node.Status}. Add a new issue that is a follow-up of it instead.",
                            new Dictionary<string, string> { ["itemId"] = node.DisplayId });
                    token = "resolved-by=" + proposalId;
                    break;
                case IssueLinkKinds.Guide:
                    token = "guide=" + value.ToUpperInvariant();
                    break;
                default:
                    token = "needs-decision=" + value;
                    break;
            }
            var tokens = LinkTokens(node);
            if (!tokens.Contains(token, StringComparer.Ordinal))
            {
                tokens.Add(token);
                editor.ChangeData(node.Guid, values => values["links"] = Join(tokens, ", ")!, by);
                if (Guid.TryParse(SplitToken(token).Target, out var linkedIssue) && kind != IssueLinkKinds.Guide)
                    editor.SeeAlso(node.Guid, linkedIssue, add: true);
                if (proposalId is not null)
                    editor.PlainComment(node.Guid, "Link", by, $"{kind} Proposal {value} ({proposalId})");
                if (kind == IssueLinkKinds.NeedsDecision) editor.Question(node.Guid, $"Needs {value}: ", request.Question!.Trim());
            }
            Record(editor, node.Guid, request.Interpretation, by);
            return Shown(editor, node.Guid, kind == IssueLinkKinds.NeedsDecision ? $"{node.DisplayId} needs a decision from {value}." : $"Linked {node.DisplayId}.");
        });
    }

    /// <summary>Removes a link; for a needs-decision link, records the decision.</summary>
    public static CommandOutcome<IssueResponse> Unlink(UnlinkIssueRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (IssueAuthor.Refuse(actor, request.Person) is { } badPerson) return badPerson.As<IssueResponse>();
        var author = IssueAuthor.From(actor, request.Person);
        var given = Given(request.BlockedBy, request.FoundDuring, request.FollowUpOf, request.ResolvedBy, request.Guide, request.NeedsDecision);
        if (given.Count != 1)
            return Invalid<IssueResponse>("Give one link to remove: blocked-by, found-during, follow-up-of, resolved-by, guide or needs-decision.");
        var (kind, value) = (given[0].Kind, given[0].Value.Trim());
        if (NeedsInterpretation(request.Interpretation, author) is { } needs) return needs.As<IssueResponse>();
        return Write(request.FwDataPath, request.ProductVersion, "Unlink Motif issue", editor =>
        {
            var node = editor.Find(request.ItemId);
            Mine(node, author);
            var by = author.By;
            var tokens = LinkTokens(node);
            var tree = editor.Tree;
            bool Matches(string token)
            {
                var (tokenKind, target) = SplitToken(token);
                if (tokenKind != kind) return false;
                if (kind == IssueLinkKinds.NeedsDecision) return IsAny(value) || string.Equals(target, value, StringComparison.OrdinalIgnoreCase);
                var shown = Guid.TryParse(target, out var guid) && tree.All.FirstOrDefault(n => n.Guid == guid) is { } linked ? linked.DisplayId : target;
                return string.Equals(shown, value, StringComparison.OrdinalIgnoreCase) || string.Equals(target, value, StringComparison.OrdinalIgnoreCase);
            }
            var hits = tokens.Where(Matches).ToList();
            if (hits.Count == 0) throw new MotifIssueWriteException(RefusalCodes.IssueNotFound, $"'{kind} {value}' was not found.");
            foreach (var hit in hits)
            {
                var index = tokens.IndexOf(hit);
                if (kind == IssueLinkKinds.NeedsDecision)
                {
                    var role = SplitToken(hit).Target;
                    tokens[index] = "decided=" + role;
                    editor.Question(node.Guid, $"Decided by {role}: ", Clean(request.Answer) ?? "decided");
                }
                else tokens.RemoveAt(index);
                if (Guid.TryParse(SplitToken(hit).Target, out var unlinked) && !tokens.Any(t => SplitToken(t).Target == unlinked.ToString()))
                    editor.SeeAlso(node.Guid, unlinked, add: false);
            }
            editor.ChangeData(node.Guid, values =>
            {
                if (tokens.Count == 0) values.Remove("links");
                else values["links"] = Join(tokens, ", ")!;
            }, by);
            Record(editor, node.Guid, request.Interpretation, by);
            return Shown(editor, node.Guid, $"Unlinked {node.DisplayId}.");
        });
    }

    /// <summary>Adds a dated comment to any issue; the comment is its own record of what the caller meant.</summary>
    public static CommandOutcome<IssueResponse> Comment(CommentIssueRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (IssueAuthor.Refuse(actor, request.Person) is { } badPerson) return badPerson.As<IssueResponse>();
        var author = IssueAuthor.From(actor, request.Person);
        if (string.IsNullOrWhiteSpace(request.Text)) return Invalid<IssueResponse>("A comment needs text.");
        return Write(request.FwDataPath, request.ProductVersion, "Comment on Motif issue", editor =>
        {
            var node = editor.Find(request.ItemId);
            editor.Comment(node.Guid, author.IsAgent ? "Interpretation" : "Comment", author.By, request.Text);
            return Shown(editor, node.Guid, $"Commented on {node.DisplayId}.");
        });
    }

    // ---- Shared helpers -----------------------------------------------------------------------------------------

    private static string? Rungs(IReadOnlyList<int>? rungs) =>
        Join(rungs?.Select(rung => rung.ToString(CultureInfo.InvariantCulture)).ToList(), ",");

    private static Refusal? NeedsInterpretation(string? interpretation, IssueAuthor author) =>
        author.IsAgent && string.IsNullOrWhiteSpace(interpretation)
            ? new Refusal(RefusalCodes.IssueInterpretationRequired, FailureReason.InvalidArgument,
                "An agent's write to an issue needs an interpretation: how you read the request and what you did, in one or two sentences.")
            : null;

    // An agent changes only issues it filed; a person may change any.
    private static Dictionary<Guid, string?> Places(MotifIssueEditor editor) =>
        editor.Tree.All.ToDictionary(node => node.Guid, node => (string?)node.Position);

    // Thrown inside the write's unit of work, so a refused renumbering leaves nothing behind.
    private static void LeftInPlace(MotifIssueEditor editor, Dictionary<Guid, string?> before, Guid written, IssueAuthor author)
    {
        if (!author.IsAgent) return;
        foreach (var node in editor.Tree.All.Where(node => node.Guid != written))
            if (before.TryGetValue(node.Guid, out var position) && position != node.Position) Mine(node, author);
    }

    private static void Mine(MotifIssueNode node, IssueAuthor author)
    {
        if (IsMine(node, author)) return;
        var creator = node.Data?.Values.GetValueOrDefault("by");
        throw new MotifIssueWriteException(RefusalCodes.IssueNotYours,
            $"{node.DisplayId} was filed by {creator ?? "someone not recorded"}, not by this caller. An agent changes only its own issues; add a comment with issue comment, or ask the person.",
            new Dictionary<string, string> { ["itemId"] = node.DisplayId, ["creator"] = creator ?? "" });
    }

    /// <summary>
    /// Whether the caller may change the issue: a person may change any, an agent only one it filed. A named MCP agent is
    /// the same agent in a later session; any other identity has to match whole.
    /// </summary>
    internal static bool IsMine(MotifIssueNode node, IssueAuthor author)
    {
        if (!author.IsAgent) return true;
        var creator = node.Data?.Values.GetValueOrDefault("by");
        if (string.Equals(creator, author.By, StringComparison.Ordinal)) return true;
        return NamedMcpAgent(author.By) is { } agent && string.Equals(NamedMcpAgent(creator), agent, StringComparison.Ordinal);
    }

    // The lane and agent of "mcp:lane/agent/session", or null when no agent was named.
    private static string? NamedMcpAgent(string? identity)
    {
        if (identity is null || !identity.StartsWith(Actor.McpPrefix, StringComparison.Ordinal)) return null;
        return identity.Split('/') is [var lane, var agent, _] && agent != "unknown" ? lane + "/" + agent : null;
    }

    private static void Record(MotifIssueEditor editor, Guid issue, string? interpretation, string by)
    {
        if (!string.IsNullOrWhiteSpace(interpretation)) editor.Comment(issue, "Interpretation", by, interpretation);
    }

    private static string LinkTarget(MotifIssueEditor editor, string reference) =>
        ItemPattern.IsMatch(reference) ? editor.Find(reference).Guid.ToString() : reference;

    private static IEnumerable<MotifIssueNode> Descendants(MotifIssueNode node) =>
        node.Children.SelectMany(child => new[] { child }.Concat(Descendants(child)));

    private static bool BlockerChainReaches(MotifIssueTree tree, Guid from, Guid target)
    {
        var byGuid = tree.All.ToDictionary(n => n.Guid);
        var seen = new HashSet<Guid>();
        var stack = new Stack<Guid>([from]);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!seen.Add(current) || !byGuid.TryGetValue(current, out var node)) continue;
            foreach (var token in LinkTokens(node))
            {
                var (kind, linked) = SplitToken(token);
                if (kind != IssueLinkKinds.BlockedBy || !Guid.TryParse(linked, out var next)) continue;
                if (next == target) return true;
                stack.Push(next);
            }
        }
        return false;
    }

    internal static List<string> LinkTokens(MotifIssueNode node) => Split(node, "links", ',');

    internal static (string Kind, string Target) SplitToken(string token)
    {
        var equals = token.IndexOf('=');
        return equals < 0 ? (token, "") : (token[..equals], token[(equals + 1)..]);
    }

    internal static List<string> Split(MotifIssueNode node, string key, char separator) =>
        node.Data is { } data && data.Values.TryGetValue(key, out var value)
            ? value.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            : [];

    private static void Put(Dictionary<string, string> data, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) data[key] = value;
    }

    private static string? Join(IReadOnlyList<string>? values, string separator) =>
        values is { Count: > 0 } ? string.Join(separator, values) : null;

    private static List<(string Kind, string Value)> Given(string? blockedBy, string? foundDuring, string? followUpOf, string? resolvedBy,
        string? guide, string? needsDecision)
    {
        var given = new List<(string, string)>();
        void Add(string kind, string? value)
        {
            if (value is not null) given.Add((kind, value));
        }
        Add(IssueLinkKinds.BlockedBy, blockedBy);
        Add(IssueLinkKinds.FoundDuring, foundDuring);
        Add(IssueLinkKinds.FollowUpOf, followUpOf);
        Add(IssueLinkKinds.ResolvedBy, resolvedBy);
        Add(IssueLinkKinds.Guide, guide);
        Add(IssueLinkKinds.NeedsDecision, needsDecision);
        return given.Where(pair => !string.IsNullOrWhiteSpace(pair.Item2) || pair.Item1 == IssueLinkKinds.NeedsDecision).ToList();
    }

    private static bool IsAny(string role) => role.Trim() is "" or "true" or "any";

    private static bool LooksExternal(string value) => Regex.IsMatch(value, @"^[\w.\-/]+#\d+$", RegexOptions.CultureInvariant);

    private static IReadOnlyList<string> Names(IReadOnlyList<string>? values) =>
        (values ?? []).SelectMany(value => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.Ordinal).ToList();

    private static Refusal? BadLabel(IReadOnlyList<string> labels)
    {
        var bad = labels.FirstOrDefault(label => label.Any(char.IsWhiteSpace));
        return bad is null ? null : new Refusal(RefusalCodes.IssueInvalid, FailureReason.InvalidArgument,
            $"A label is one word with no spaces or commas, such as area:verb; '{bad}' is not.");
    }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string? FindProposal(string fwDataPath, string name)
    {
        var outcome = ProjectStoreCommand.ReadExisting(fwDataPath, CommandOutcome<string>.Success(""),
            (database, _) => CommandOutcome<string>.Success(new BacklogRepository(database).FindProposal(name)?.ProposalId ?? ""));
        return outcome.Succeeded && outcome.Value is { Length: > 0 } id ? id : null;
    }

    private static CommandOutcome<IssueResponse> Write(string fwDataPath, string productVersion, string undoText, Func<MotifIssueEditor, IssueResponse> work,
        Action<LcmCache>? loaded = null) =>
        WriteProject(fwDataPath, productVersion, undoText, work, _ => true, loaded);

    // One unit of work on the open project, saved only when the result changed something.
    private static CommandOutcome<T> WriteProject<T>(string fwDataPath, string productVersion, string undoText,
        Func<MotifIssueEditor, T> work, Func<T, bool> changed, Action<LcmCache>? loaded = null)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(fwDataPath)) return Invalid<T>("A project path is required.");
        var path = MachineScope.FullPath(fwDataPath);
        if (!File.Exists(path))
            return Refused<T>("project.not-found", FailureReason.NotFound, $"Project file not found: '{Path.GetFileName(path)}'.");
        // Held from before the load to after the save, so no other writer's numbers or save slip between them.
        using var lease = ProjectApplyLease.TryAcquire(path, PendingChanges.UndoLeaseWait);
        if (lease is null)
            return CommandOutcome<T>.Refused(new Refusal("project.in-use", FailureReason.Busy,
                ProjectStoreCommand.ProjectInUseMessage(path, "write the issue"), new Dictionary<string, string> { ["fwDataPath"] = path }));
        // Restoring the copy kept from a failed save would lose anything written after it.
        if (ProjectReconciliationMarker.Exists(path) && !ProjectReconciliationMarker.ClearableByCommand(path, out _))
            return CommandOutcome<T>.Refused(ProjectReconciliationMarker.Unconfirmed());
        // The shared operation runner names the load and save failures the store commands already name.
        return ProjectStoreCommand.RunOperation(path, () =>
        {
            var loader = new FwDataProjectLoader { KeepWritingSystemsInProject = true };
            using var cache = loader.LoadCacheForWrite(path, lease);
            loaded?.Invoke(cache);
            // Read while the open project keeps FieldWorks out, and before anything is saved.
            var before = ProgressSourceIdentity.Metadata(path);
            var restorePoint = ApplyRestorePoint.PointStillMatching(path);
            T response;
            try
            {
                response = MotifIssueWriter.Run(cache, undoText, work);
            }
            catch (MotifIssueWriteException refusal)
            {
                return CommandOutcome<T>.Refused(new Refusal(refusal.Code, ReasonOf(refusal.Code), refusal.Message, refusal.Facts?.ToDictionary(p => p.Key, p => p.Value)));
            }
            if (changed(response))
            {
                loader.Save(cache, path);
                // Stamped at once: a program that takes no lock may write the file while it is hashed or recorded.
                var saved = ProgressSourceIdentity.Metadata(path);
                if (restorePoint is not null) ApplyRestorePoint.RecordIssueWrite(restorePoint, path, saved);
                MoveBaselineSave(path, productVersion, before, saved);
            }
            return CommandOutcome<T>.Success(response);
        });
    }

    /// <summary>Runs after an issue write has saved the project and before the store records that save.</summary>
    internal static readonly TestHook<Action> BeforeBaselineMove = new();

    // Issue records are outside the Baseline digest, so what matched the file before the write still does.
    private static void MoveBaselineSave(string path, string productVersion, ProgressFileStamp[] before,
        ProgressFileStamp[] saved)
    {
        try
        {
            BeforeBaselineMove.Value?.Invoke();
            if (ProjectStoreCommand.LocateProject(path) is not { Succeeded: true, Value: { } project } ||
                !MotifDatabase.Exists(ProjectDatabaseCatalog.DatabasePathFor(project), project)) return;
            // Files that are no longer what was just saved hold someone else's write, so nothing moves.
            if (ProgressSourceIdentity.Capture(path) is not { } after || !after.Files.SequenceEqual(saved)) return;
            var moved = ProjectStoreCommand.Run(path, productVersion, (database, _) =>
            {
                new BaselineRepository(database).MoveSave(ProjectWorkspaceKey.Compute(project), before, after);
                return CommandOutcome<string>.Success("");
            });
            if (!moved.Succeeded)
                ProjectDiagnosticLog.AppendLine(path, "An issue write left the Baseline stale: " + moved.Refusal!.Message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The issue is saved; a Baseline left behind is stale and a capture repairs it.
            ProjectDiagnosticLog.Append(path, "An issue write left the Baseline stale.", exception);
        }
    }

    private static FailureReason ReasonOf(string code) => code switch
    {
        RefusalCodes.IssueNotFound => FailureReason.NotFound,
        RefusalCodes.IssueInvalid or RefusalCodes.IssueValueHasLineBreak or RefusalCodes.IssueInterpretationRequired
            or RefusalCodes.IssueCloseOutcomeRequired => FailureReason.InvalidArgument,
        _ => FailureReason.Refused,
    };

    private static IssueResponse Shown(MotifIssueEditor editor, Guid issue, string note)
    {
        var tree = editor.Tree;
        return new IssueResponse(IssueViews.Build(tree, tree.All.Single(n => n.Guid == issue)), note);
    }

    private static CommandOutcome<T> NotFound<T>(string id) where T : class =>
        Refused<T>(RefusalCodes.IssueNotFound, FailureReason.NotFound, MotifIssueWriter.NotFoundMessage(id), id);

    private static CommandOutcome<T> Invalid<T>(string message) where T : class =>
        Refused<T>(RefusalCodes.IssueInvalid, FailureReason.InvalidArgument, message);

    private static CommandOutcome<T> Refused<T>(string code, FailureReason reason, string message, string? id = null) where T : class =>
        CommandOutcome<T>.Refused(new Refusal(code, reason, message, id is null ? null : new Dictionary<string, string> { ["itemId"] = id }));

    private static CommandOutcome<T> As<T>(this Refusal refusal) where T : class => CommandOutcome<T>.Refused(refusal);
}

/// <summary>Where an issue's size came from, as it is written in its data and shown.</summary>
public static class IssueSizeSources
{
    public const string Hand = "hand";
    public const string Counted = "counted";
    public const string Label = "label";
}

/// <summary>The link kinds an issue holds, as they are written in its data and shown.</summary>
public static class IssueLinkKinds
{
    public const string BlockedBy = "blocked-by";
    public const string FoundDuring = "found-during";
    public const string FollowUpOf = "follow-up-of";
    public const string ResolvedBy = "resolved-by";
    public const string Guide = "guide";
    public const string NeedsDecision = "needs-decision";
    public const string Resolves = "resolves";
    public const string Decided = "decided";
    public const string SeeAlso = "see-also";
}
