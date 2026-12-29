using System.Globalization;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;

namespace SIL.Motif.LiveHost.Issues;

/// <summary>What a new issue holds; the data values are written as given, so the caller has already checked them.</summary>
/// <param name="Title">The one-line title.</param>
/// <param name="Intent">What the issue is for; each line is a paragraph of the record's Description.</param>
/// <param name="Parent">The parent issue's guid, or null at the top level.</param>
/// <param name="At">The place among the siblings, from 1; the end when null.</param>
/// <param name="By">Who files it, recorded as a claim and not proof.</param>
/// <param name="Session">The session it was filed in, or null.</param>
/// <param name="Data">Further data keys (scope, words, labels, links, ...).</param>
/// <param name="Number">The number to file it under, which no issue may hold; the next one when null.</param>
/// <param name="PlainIntent">The intent is Motif's own wording, stored as it stands and not read as FieldWorks Markdown.</param>
public sealed record MotifIssueNew(
    string Title, string? Intent, Guid? Parent, int? At, string By, string? Session, IReadOnlyDictionary<string, string> Data,
    bool PlainIntent = false, int? Number = null);

/// <summary>How a close ends an issue.</summary>
public static class MotifIssueStatuses
{
    public const string Open = "open";
    public const string Done = "done";
    public const string Answered = "answered";
    public const string Dropped = "dropped";

    public static bool IsClosed(string status) => status is Done or Answered or Dropped;
}

/// <summary>Writes Motif issue records; one <see cref="Run{T}"/> is one unit of work.</summary>
public static class MotifIssueWriter
{
    /// <summary>What a lookup says when it finds no issue; a number also says how one from the old backlog comes back.</summary>
    public static string NotFoundMessage(string id)
    {
        var number = Regex.Match(id.Trim(), @"^BI-(\d{1,6})$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        var message = $"'{id}' was not found. Use an id that issue list returns, such as BI-1.";
        return number.Success && int.Parse(number.Groups[1].Value, CultureInfo.InvariantCulture) is > 0 and var held
            ? $"{message} If it is from the old backlog, add it again with motif issue add --number {held}."
            : message;
    }

    /// <summary>The prefix of the Description paragraph a close adds.</summary>
    public const string ClosurePrefix = "Closure (";

    /// <summary>Runs every edit the work makes as one unit; a refusal rolls them all back.</summary>
    /// <exception cref="MotifIssueWriteException">The work refused, or the project lacks the issue fields.</exception>
    public static T Run<T>(LcmCache cache, string undoText, Func<MotifIssueEditor, T> work)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(work);
        if (MotifIssueSchema.TryResolveFields(cache) is not { } fields || MotifIssueSchema.Inspect(cache) != MotifIssueSchemaState.Compatible)
            throw new MotifIssueWriteException(RefusalCodes.IssueSchemaMissing,
                "The project has no Motif issue fields. Run project initialize first, with FieldWorks closed.");
        T result = default!;
        UndoableUnitOfWorkHelper.Do(undoText, "Redo " + undoText, cache.ActionHandlerAccessor,
            () => result = work(new MotifIssueEditor(cache, fields)));
        return result;
    }
}

/// <summary>The edits of one unit of work. Each call re-reads the issues, so a batch sees what it has already written.</summary>
public sealed class MotifIssueEditor
{
    private static readonly Regex IdPattern = new(@"^BI-(\d+)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private readonly LcmCache _cache;
    private readonly MotifIssueFieldIds _fields;
    private readonly MotifIssueText _text;

    internal MotifIssueEditor(LcmCache cache, MotifIssueFieldIds fields)
    {
        _cache = cache;
        _fields = fields;
        _text = new MotifIssueText(cache);
    }

    /// <summary>The issues as they stand now.</summary>
    public MotifIssueTree Tree => MotifIssueReader.Read(_cache);

    /// <summary>Finds an issue by its displayed id; two holders of the number refuse as ambiguous.</summary>
    public MotifIssueNode Find(string id)
    {
        var match = IdPattern.Match(id?.Trim() ?? "");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            throw NotFound(id ?? "");
        var found = Tree.FindByNumber(number);
        if (found.RefusalCode is { } code)
            throw new MotifIssueWriteException(code,
                $"BI-{number} is held by {found.Candidates.Count} records ({string.Join(", ", found.Candidates)}), so it names no one issue. " +
                "Renumber one of them in FieldWorks, then repeat.",
                new Dictionary<string, string> { ["itemId"] = $"BI-{number}" });
        return found.Issue ?? throw NotFound($"BI-{number}");
    }

    /// <summary>The next number: one more than the highest held, counting closed issues and leaving gaps alone.</summary>
    public int NextNumber() => (Tree.All.Where(node => node.Number is not null).Select(node => node.Number!.Value).DefaultIfEmpty(0).Max()) + 1;

    /// <summary>The refusal for a number an issue already holds.</summary>
    public static MotifIssueWriteException NumberTaken(int number) => new(RefusalCodes.IssueNumberTaken,
        $"BI-{number} is already held by an issue, open or closed. See it with 'motif issue show BI-{number}', or leave --number out.",
        new Dictionary<string, string> { ["itemId"] = $"BI-{number}" });

    /// <summary>Creates an issue and returns it as stored.</summary>
    public MotifIssueNode Add(MotifIssueNew spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        OneLine("title", spec.Title);
        var tree = Tree;
        var siblings = SiblingsOf(tree, spec.Parent);
        var number = spec.Number ?? NextNumber();
        if (tree.All.Any(node => node.Number == number)) throw NumberTaken(number);
        var guid = Guid.NewGuid();
        var data = new Dictionary<string, string>(spec.Data, StringComparer.Ordinal) { ["by"] = spec.By };
        if (spec.Session is { Length: > 0 }) data["session"] = spec.Session;
        var serialized = MotifIssueData.Serialize(data);
        var positions = Place(siblings, null, spec.At);

        var record = _cache.ServiceLocator.GetInstance<IRnGenericRecFactory>().Create(guid);
        _cache.LangProject.ResearchNotebookOA.RecordsOC.Add(record);
        record.Title = Make(spec.Title.Trim());
        record.TypeRA = _cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().GetObject(MotifIssueSchema.RecordTypeGuid);
        Set(record, _fields.Number, number.ToString(CultureInfo.InvariantCulture));
        Set(record, _fields.Status, MotifIssueStatuses.Open);
        Set(record, _fields.Parent, spec.Parent?.ToString() ?? "");
        Set(record, _fields.Position, positions.NewPosition.ToString(CultureInfo.InvariantCulture));
        Set(record, _fields.Data, serialized);
        if (!string.IsNullOrWhiteSpace(spec.Intent))
        {
            if (spec.PlainIntent) AppendRich(record, r => r.DescriptionOA, (r, t) => r.DescriptionOA = t, [_text.Plain(spec.Intent, _cache.DefaultAnalWs)]);
            else AppendParagraphs(record, r => r.DescriptionOA, (r, t) => r.DescriptionOA = t, spec.Intent);
        }
        ApplyPositions(positions.Changes);
        return Find($"BI-{number}");
    }

    /// <summary>Changes the title or intent, or any data key (a null value removes the key).</summary>
    public MotifIssueNode Edit(Guid issue, string? title, string? intent, IReadOnlyDictionary<string, string?> data, string by)
    {
        var record = Record(issue);
        if (title is not null)
        {
            OneLine("title", title);
            record.Title = Make(title.Trim());
        }
        if (intent is not null)
        {
            var fresh = _text.Parse(intent);
            var description = record.DescriptionOA ?? CreateText(t => record.DescriptionOA = t);
            // The closure runs from its first paragraph to the end, so only what comes before it is the intent.
            var existing = description.ParagraphsOS.OfType<IStTxtPara>().ToList();
            var closureAt = existing.FindIndex(p => (p.Contents?.Text ?? "").StartsWith(MotifIssueWriter.ClosurePrefix, StringComparison.Ordinal));
            foreach (var old in (closureAt < 0 ? existing : existing.Take(closureAt)).ToList())
                description.ParagraphsOS.Remove(old);
            for (var index = 0; index < fresh.Count; index++) InsertParagraph(description, index, fresh[index]);
        }
        UpdateData(record, values =>
        {
            foreach (var (key, value) in data)
            {
                if (value is null) values.Remove(key);
                else values[key] = value;
            }
            values["updated-by"] = by;
        });
        return NodeOf(issue);
    }

    /// <summary>Moves an issue under another parent (null for the top level) and/or to a place among its siblings.</summary>
    public MotifIssueNode Move(Guid issue, Guid? newParent, bool changeParent, int? at)
    {
        var record = Record(issue);
        var tree = Tree;
        var node = tree.All.Single(n => n.Guid == issue);
        var parent = changeParent ? newParent : node.ParentGuid;
        if (changeParent && parent is { } target && (target == issue || IsBelow(tree, target, issue)))
            throw new MotifIssueWriteException(RefusalCodes.IssueCycle,
                $"{DisplayId(tree, target)} is {node.DisplayId} or sits below it, so it cannot be its parent.",
                new Dictionary<string, string> { ["itemId"] = node.DisplayId });
        var siblings = SiblingsOf(tree, parent).Where(s => s.Guid != issue).ToList();
        var positions = Place(siblings, issue, at);
        if (changeParent) Set(record, _fields.Parent, parent?.ToString() ?? "");
        Set(record, _fields.Position, positions.NewPosition.ToString(CultureInfo.InvariantCulture));
        ApplyPositions(positions.Changes);
        return NodeOf(issue);
    }

    /// <summary>Closes an issue with an outcome, a note in its Description and who closed it.</summary>
    public MotifIssueNode Close(Guid issue, string outcome, string? text, string? guide, string? refKind, Guid? refIssue, string by, string? plainNote = null)
    {
        var record = Record(issue);
        var tree = Tree;
        var node = tree.All.Single(n => n.Guid == issue);
        if (MotifIssueStatuses.IsClosed(node.Status))
            throw new MotifIssueWriteException(RefusalCodes.IssueAlreadyClosed,
                $"{node.DisplayId} is already closed as {node.Status}. Add a new issue that is a follow-up of it instead.",
                new Dictionary<string, string> { ["itemId"] = node.DisplayId });
        Set(record, _fields.Status, outcome);
        var head = string.IsNullOrWhiteSpace(text) ? $"{MotifIssueWriter.ClosurePrefix}{outcome})" : $"{MotifIssueWriter.ClosurePrefix}{outcome}): ";
        var paragraphs = _text.Prefixed(head, text, _cache.DefaultAnalWs).ToList();
        if (plainNote is { Length: > 0 }) paragraphs.Add(_text.Plain(plainNote, _cache.DefaultAnalWs));
        AppendRich(record, r => r.DescriptionOA, (r, t) => r.DescriptionOA = t, paragraphs);
        UpdateData(record, values =>
        {
            values["closed-by"] = by;
            values["closed-utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            if (guide is not null) values["closed-guide"] = guide;
            if (refKind is not null && refIssue is { } target) values["closed-ref"] = $"{refKind}={target}";
        });
        return NodeOf(issue);
    }

    /// <summary>Adds a dated entry to the record's Discussion: how a caller read a request, or a remark. The text is FieldWorks Markdown.</summary>
    public void Comment(Guid issue, string kind, string by, string text) =>
        Discuss(issue, _text.Prefixed(EntryHead(kind, by), text, _cache.DefaultAnalWs));

    /// <summary>Adds a dated entry Motif words itself from names, ids and other data: plain text, stored as it stands.</summary>
    public void PlainComment(Guid issue, string kind, string by, string plainText) =>
        Discuss(issue, [_text.Plain(EntryHead(kind, by) + plainText, _cache.DefaultAnalWs)]);

    /// <summary>Adds an entry to the record's Further questions: a question for a role, or its decision. The text is FieldWorks Markdown.</summary>
    public void Question(Guid issue, string head, string? text)
    {
        var record = Record(issue);
        AppendRich(record, r => r.FurtherQuestionsOA, (r, t) => r.FurtherQuestionsOA = t, _text.Prefixed(head, text, _cache.DefaultAnalWs));
    }

    /// <summary>Changes the data block through <paramref name="edit"/>.</summary>
    public MotifIssueNode ChangeData(Guid issue, Action<Dictionary<string, string>> edit, string by)
    {
        UpdateData(Record(issue), values =>
        {
            edit(values);
            values["updated-by"] = by;
        });
        return NodeOf(issue);
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------

    private static string EntryHead(string kind, string by) =>
        $"{DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} {kind} by {by}: ";

    private void Discuss(Guid issue, IReadOnlyList<SIL.TextEditing.LCModel.TextParagraph> paragraphs) =>
        AppendRich(Record(issue), r => r.DiscussionOA, (r, t) => r.DiscussionOA = t, paragraphs);

    private static MotifIssueWriteException NotFound(string id) => new(RefusalCodes.IssueNotFound,
        MotifIssueWriter.NotFoundMessage(id), new Dictionary<string, string> { ["itemId"] = id });

    private static string DisplayId(MotifIssueTree tree, Guid guid) => tree.All.FirstOrDefault(n => n.Guid == guid)?.DisplayId ?? guid.ToString();

    private MotifIssueNode NodeOf(Guid issue) => Tree.All.Single(n => n.Guid == issue);

    private IRnGenericRec Record(Guid guid) => _cache.ServiceLocator.GetInstance<IRnGenericRecRepository>().GetObject(guid);

    private ITsString Make(string text) => TsStringUtils.MakeString(text, _cache.DefaultAnalWs);

    private string Get(IRnGenericRec record, int flid) => _cache.DomainDataByFlid.get_StringProp(record.Hvo, flid)?.Text ?? "";

    private void Set(IRnGenericRec record, int flid, string value) => _cache.DomainDataByFlid.SetString(record.Hvo, flid, Make(value));

    private static void OneLine(string what, string value)
    {
        if (value.IndexOfAny(['\n', '\r', '\u2028', '\u2029']) >= 0)
            throw new MotifIssueWriteException(RefusalCodes.IssueValueHasLineBreak, $"The {what} holds a line break; it is one line.");
    }

    private void UpdateData(IRnGenericRec record, Action<Dictionary<string, string>> edit)
    {
        var raw = Get(record, _fields.Data);
        IReadOnlyDictionary<string, string> held = new Dictionary<string, string>();
        if (raw.Length > 0)
        {
            if (!MotifIssueData.TryParse(raw, out var parsed, out var problem))
                throw new MotifIssueWriteException(RefusalCodes.IssueDataMalformed,
                $"The data of {Get(record, _fields.Number)} is malformed ({problem}); it is kept as written and nothing was changed.");
            held = parsed.Values;
        }
        var values = new Dictionary<string, string>(held, StringComparer.Ordinal);
        edit(values);
        Set(record, _fields.Data, MotifIssueData.Serialize(values));
    }

    private static List<string> Paragraphs(IStText? text) =>
        text?.ParagraphsOS.OfType<IStTxtPara>().Select(p => p.Contents?.Text ?? "").ToList() ?? [];

    private void AppendParagraphs(IRnGenericRec record, Func<IRnGenericRec, IStText?> get, Action<IRnGenericRec, IStText> set, string markdown) =>
        AppendRich(record, get, set, _text.Parse(markdown));

    private void AppendRich(IRnGenericRec record, Func<IRnGenericRec, IStText?> get, Action<IRnGenericRec, IStText> set,
        IReadOnlyList<SIL.TextEditing.LCModel.TextParagraph> paragraphs)
    {
        var target = get(record) ?? CreateText(created => set(record, created));
        foreach (var paragraph in paragraphs) InsertParagraph(target, target.ParagraphsOS.Count, paragraph);
    }

    private IStText CreateText(Action<IStText> set)
    {
        var created = _cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
        set(created);
        return created;
    }

    private void InsertParagraph(IStText text, int index, SIL.TextEditing.LCModel.TextParagraph source)
    {
        var paragraph = _cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
        text.ParagraphsOS.Insert(index, paragraph);
        paragraph.Contents = source.Contents;
        if (source.StyleRules is not null) paragraph.StyleRules = source.StyleRules;
    }

    /// <summary>Names or stops naming an issue in the record's See Also field, which FieldWorks shows as a link.</summary>
    public void SeeAlso(Guid issue, Guid other, bool add)
    {
        var record = Record(issue);
        var records = _cache.ServiceLocator.GetInstance<IRnGenericRecRepository>();
        if (!records.TryGetObject(other, out var target))
        {
            // A target deleted in FieldWorks is already gone from See Also, so removing it has nothing to do.
            if (add) throw NotFound(other.ToString());
            return;
        }
        if (add && !record.SeeAlsoRC.Contains(target)) record.SeeAlsoRC.Add(target);
        else if (!add && record.SeeAlsoRC.Contains(target)) record.SeeAlsoRC.Remove(target);
    }

    private static IReadOnlyList<MotifIssueNode> SiblingsOf(MotifIssueTree tree, Guid? parent) =>
        parent is null ? tree.Roots : tree.All.Single(n => n.Guid == parent).Children;

    private static bool IsBelow(MotifIssueTree tree, Guid candidate, Guid ancestor)
    {
        var byGuid = tree.All.ToDictionary(n => n.Guid);
        var current = byGuid.GetValueOrDefault(candidate);
        for (var steps = 0; current is not null && steps <= byGuid.Count; steps++)
        {
            if (current.Guid == ancestor) return true;
            current = current.ParentGuid is { } up ? byGuid.GetValueOrDefault(up) : null;
        }
        return false;
    }

    // Appends after the highest position, or inserts at a place and renumbers the others.
    private static (int NewPosition, List<(Guid Guid, int Position)> Changes) Place(
        IReadOnlyList<MotifIssueNode> siblings, Guid? moving, int? at)
    {
        var changes = new List<(Guid, int)>();
        if (at is null)
        {
            var highest = siblings.Select(s => int.TryParse(s.Position, NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : 0)
                .DefaultIfEmpty(0).Max();
            return (Math.Max(highest, siblings.Count) + 1, changes);
        }
        var index = Math.Clamp(at.Value - 1, 0, siblings.Count);
        var order = siblings.Select(s => s.Guid).ToList();
        order.Insert(index, moving ?? Guid.Empty);
        var newPosition = index + 1;
        for (var i = 0; i < order.Count; i++)
        {
            if (order[i] == (moving ?? Guid.Empty) && i == index) continue;
            var node = siblings.First(s => s.Guid == order[i]);
            if (node.Position != (i + 1).ToString(CultureInfo.InvariantCulture)) changes.Add((node.Guid, i + 1));
        }
        return (newPosition, changes);
    }

    private void ApplyPositions(IEnumerable<(Guid Guid, int Position)> changes)
    {
        foreach (var (guid, position) in changes)
            Set(Record(guid), _fields.Position, position.ToString(CultureInfo.InvariantCulture));
    }
}
