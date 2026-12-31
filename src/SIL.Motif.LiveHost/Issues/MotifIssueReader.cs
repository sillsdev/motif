using System.Globalization;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.LiveHost.Issues;

/// <summary>The kinds of finding a read reports, one per way the merged records can be wrong; they are not refusals.</summary>
public static class MotifIssueFindingKinds
{
    public const string ParentLoop = "parent-loop";
    public const string ParentMissing = "parent-missing";
    public const string PositionTied = "position-tied";
    public const string PositionMissing = "position-missing";
    public const string DuplicateNumber = "duplicate-number";
    public const string NumberInvalid = "number-invalid";
    public const string DataMalformed = "data-malformed";
    public const string TextUnwritable = "text-unwritable";
}

/// <summary>One thing wrong with the stored issues; the read never repairs it.</summary>
/// <param name="Kind">A <see cref="MotifIssueFindingKinds"/> value.</param>
/// <param name="Issues">The guids of the records involved, in the order the reader met them.</param>
/// <param name="Message">A sentence naming the records and what was done to show them.</param>
public sealed record MotifIssueFinding(string Kind, IReadOnlyList<Guid> Issues, string Message);

/// <summary>One stored paragraph of an issue's text.</summary>
/// <param name="Plain">The text without formatting.</param>
/// <param name="Markdown">The whole paragraph as FieldWorks Markdown.</param>
/// <param name="Body">The Markdown after Motif's own heading (such as "Needs owner: "), or all of it when the paragraph has none.</param>
/// <param name="StartsEntry">Whether it begins with Motif's heading for its field, so it opens a new entry and not a continuation.</param>
public sealed record MotifIssueParagraph(string Plain, string Markdown, string Body, bool StartsEntry);

/// <summary>A write that is refused, with the refusal code a caller shows.</summary>
public sealed class MotifIssueWriteException(string code, string message, IReadOnlyDictionary<string, string>? facts = null)
    : Exception(message)
{
    public string Code { get; } = code;

    public IReadOnlyDictionary<string, string>? Facts { get; } = facts;
}

/// <summary>The parsed <c>MotifIssueData</c> block: one <c>key: value</c> per line, keys from <see cref="Keys"/>.</summary>
public sealed record MotifIssueData(IReadOnlyDictionary<string, string> Values)
{
    /// <summary>The keys a block may hold, in the order the writer emits them.</summary>
    public static readonly IReadOnlyList<string> KeyOrder =
    [
        "by", "filed-by", "session", "updated-by", "scope", "wordset", "words", "effect", "size", "size-from", "size-corpus", "rung", "rung-tried", "cites", "question",
        "labels", "links", "numbered", "closed-ref", "closed-guide", "closed-by", "closed-utc",
    ];

    /// <summary>The keys a block may hold; anything else is refused, so a typo is never silently kept.</summary>
    public static readonly IReadOnlySet<string> Keys = new HashSet<string>(KeyOrder, StringComparer.Ordinal);

    /// <summary>Writes the block: the keys that have a value, one line each, never repairing or splitting a value.</summary>
    /// <exception cref="MotifIssueWriteException">A value holds a line break, or a key is not one of <see cref="Keys"/>.</exception>
    public static string Serialize(IReadOnlyDictionary<string, string> values)
    {
        foreach (var key in values.Keys)
            if (!Keys.Contains(key))
                throw new MotifIssueWriteException(RefusalCodes.IssueInvalid, $"'{key}' is not a key an issue's data may hold.");
        var lines = new List<string>();
        foreach (var key in KeyOrder)
        {
            if (!values.TryGetValue(key, out var value)) continue;
            var trimmed = value.Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed.IndexOfAny(Breaks) >= 0)
                throw new MotifIssueWriteException(RefusalCodes.IssueValueHasLineBreak,
                    $"The value of '{key}' holds a line break; an issue's data keeps each value on one line. Put multi-line text in the intent or a comment.");
            lines.Add($"{key}: {trimmed}");
        }
        return string.Join("\n", lines);
    }

    private static readonly char[] Breaks = ['\n', '\r', '\u2028', '\u2029'];

    /// <summary>Parses the block, or says why it cannot; the caller keeps the raw text.</summary>
    public static bool TryParse(string raw, out MotifIssueData data, out string problem)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        data = new MotifIssueData(values);
        problem = "";
        if (raw.Trim().Length == 0)
        {
            problem = "the block is empty.";
            return false;
        }

        var lineNumber = 0;
        foreach (var rawLine in LineBreaks.Split(raw))
        {
            lineNumber++;
            var colon = rawLine.IndexOf(':');
            var key = colon > 0 ? rawLine[..colon].Trim() : "";
            if (key.Length == 0 || !IsKey(key))
            {
                problem = $"line {lineNumber} is not 'key: value' with a key of lower-case letters, digits and '-'.";
                return false;
            }
            if (!Keys.Contains(key))
            {
                problem = $"line {lineNumber} uses the unknown key '{key}'.";
                return false;
            }
            if (!values.TryAdd(key, rawLine[(colon + 1)..].Trim()))
            {
                problem = $"line {lineNumber} repeats the key '{key}'.";
                return false;
            }
        }
        return true;
    }

    private static readonly System.Text.RegularExpressions.Regex LineBreaks =
        new("\r\n|[\n\r\u2028\u2029]", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool IsKey(string key) =>
        key[0] is >= 'a' and <= 'z' && key.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
}

/// <summary>One issue or epic as stored, with what the read decided about where it shows.</summary>
public sealed record MotifIssueNode
{
    public required Guid Guid { get; init; }

    /// <summary>The digits of <c>MotifIssueNumber</c>, null when the stored text is not digits.</summary>
    public int? Number { get; init; }

    public required string RawNumber { get; init; }

    public required string Title { get; init; }

    public required string Status { get; init; }

    /// <summary>The stored parent text, exactly as written.</summary>
    public required string RawParent { get; init; }

    public required string Position { get; init; }

    public required DateTime Created { get; init; }

    /// <summary>When the record was last changed, as FieldWorks stamps it.</summary>
    public DateTime Modified { get; init; }

    /// <summary>The Description's paragraphs: the intent, then from the first closure paragraph on, the closure when closed.</summary>
    public IReadOnlyList<MotifIssueParagraph> Description { get; init; } = [];

    /// <summary>The Discussion's paragraphs: dated comments and interpretations, each starting at a paragraph that begins with a date.</summary>
    public IReadOnlyList<MotifIssueParagraph> Discussion { get; init; } = [];

    /// <summary>The issues the record names in its See Also field, which FieldWorks shows as links.</summary>
    public IReadOnlyList<Guid> SeeAlso { get; init; } = [];

    /// <summary>The Further questions' paragraphs: each open or answered decision starts at a "Needs" or "Decided by" paragraph.</summary>
    public IReadOnlyList<MotifIssueParagraph> Questions { get; init; } = [];

    /// <summary>Where the closure starts in <see cref="Description"/>: the first closure paragraph, or the paragraph count when none.</summary>
    public int ClosureStart
    {
        get
        {
            var at = Description.ToList().FindIndex(p => p.Plain.StartsWith(MotifIssueWriter.ClosurePrefix, StringComparison.Ordinal));
            return at < 0 ? Description.Count : at;
        }
    }

    /// <summary>The parsed data block, null when it is malformed.</summary>
    public MotifIssueData? Data { get; init; }

    /// <summary>The stored data text, kept whether or not it parsed.</summary>
    public required string RawData { get; init; }

    /// <summary>Why the data block was refused, null when it parsed.</summary>
    public string? DataProblem { get; init; }

    /// <summary>The number a duplicate held before the heal gives it a new one ("was BI-n"), else null.</summary>
    public int? NeedsRenumberFrom { get; init; }

    /// <summary>The parent shown for it: null at the top level, which includes a missing parent and a cut loop.</summary>
    public Guid? ParentGuid { get; init; }

    /// <summary>The children in display order.</summary>
    public IReadOnlyList<MotifIssueNode> Children { get; init; } = [];

    public bool IsEpic => Children.Count > 0;

    /// <summary>The displayed id, BI-n, or the guid when the number is not digits.</summary>
    public string DisplayId => Number is { } n ? $"BI-{n}" : Guid.ToString();
}

/// <summary>What a lookup by number found.</summary>
public sealed record MotifIssueLookup(
    MotifIssueNode? Issue, string? RefusalCode, FailureReason? RefusalReason, IReadOnlyList<Guid> Candidates);

/// <summary>Every issue in a project as a tree, with what was wrong in the stored records.</summary>
public sealed class MotifIssueTree
{
    internal MotifIssueTree(
        IReadOnlyList<MotifIssueNode> roots, IReadOnlyList<MotifIssueNode> all, IReadOnlyList<MotifIssueFinding> findings)
    {
        Roots = roots;
        All = all;
        Findings = findings;
    }

    /// <summary>The top-level issues in display order.</summary>
    public IReadOnlyList<MotifIssueNode> Roots { get; }

    /// <summary>Every issue, each once, sorted by number then guid.</summary>
    public IReadOnlyList<MotifIssueNode> All { get; }

    public IReadOnlyList<MotifIssueFinding> Findings { get; }

    /// <summary>Finds the issue with this number; two holders give <see cref="RefusalCodes.IssueAmbiguous"/>.</summary>
    public MotifIssueLookup FindByNumber(int number)
    {
        var holders = All.Where(node => node.Number == number).ToArray();
        return holders.Length switch
        {
            0 => new MotifIssueLookup(null, null, null, []),
            1 => new MotifIssueLookup(holders[0], null, null, [holders[0].Guid]),
            _ => new MotifIssueLookup(null, RefusalCodes.IssueAmbiguous, FailureReason.Refused, holders.Select(n => n.Guid).ToArray()),
        };
    }
}

/// <summary>One issue record as a project holds it, whichever way it was read.</summary>
internal sealed record StoredIssue(
    Guid Guid, string Number, string Title, string Status, string Parent, string Position, string Data,
    DateTime Created, DateTime Modified, IReadOnlyList<Guid> SeeAlso,
    IReadOnlyList<StoredParagraph> Description, IReadOnlyList<StoredParagraph> Discussion, IReadOnlyList<StoredParagraph> Questions);

/// <summary>One stored paragraph; <paramref name="Write"/> replaces the Markdown writer when a test drives the fallback.</summary>
internal sealed record StoredParagraph(ITsString? Contents, ITsTextProps? StyleRules, Func<string>? Write = null);

/// <summary>Reads every issue record of a project into a tree, whatever Send/Receive left behind.</summary>
public static class MotifIssueReader
{
    public static MotifIssueTree Read(LcmCache cache) => Read(cache, null);

    // The Markdown writer is injectable so the plain-text fallback can be driven through the real read path.
    internal static MotifIssueTree Read(LcmCache cache, Func<IStTxtPara, string>? writeMarkdown)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var stored = Stored(cache, writeMarkdown);
        return Build(stored, stored.Count == 0 ? null : new MotifIssueText(cache));
    }

    /// <summary>The tree of <paramref name="stored"/>, in the order given; <paramref name="text"/> is needed when there is a record.</summary>
    internal static MotifIssueTree Build(IReadOnlyList<StoredIssue> stored, MotifIssueText? text)
    {
        var findings = new List<MotifIssueFinding>();
        var records = stored.Select(record => ToRaw(record, text!, findings)).ToList();
        MarkDuplicates(records, findings);
        var byGuid = records.ToDictionary(record => record.Guid);

        var parents = new Dictionary<Guid, Guid?>();
        foreach (var record in records.OrderBy(Order, Comparer))
        {
            if (record.RawParent.Length == 0) { parents[record.Guid] = null; continue; }
            if (Guid.TryParse(record.RawParent, out var parent) && byGuid.ContainsKey(parent))
            {
                parents[record.Guid] = parent;
                continue;
            }
            parents[record.Guid] = null;
            findings.Add(new MotifIssueFinding(MotifIssueFindingKinds.ParentMissing, [record.Guid],
                $"{record.Label} names parent '{record.RawParent}', which is not an issue; it shows at the top level."));
        }

        BreakLoops(records, parents, findings);
        return Assemble(records, parents, findings);
    }

    private sealed class Raw
    {
        public required Guid Guid;
        public int? Number;
        public required string RawNumber;
        public required string Title;
        public required string Status;
        public required string RawParent;
        public required string Position;
        public long? Pos;
        public required DateTime Created;
        public DateTime Modified;
        public IReadOnlyList<MotifIssueParagraph> Description = [];
        public IReadOnlyList<MotifIssueParagraph> Discussion = [];
        public IReadOnlyList<Guid> SeeAlso = [];
        public IReadOnlyList<MotifIssueParagraph> Questions = [];
        public required string RawData;
        public MotifIssueData? Data;
        public string? DataProblem;
        public int? RenumberFrom;
        public string Label => Number is { } n ? $"BI-{n} ({Guid})" : $"issue {Guid}";
    }

    private static readonly IComparer<(int, string)> Comparer = Comparer<(int, string)>.Create(
        (a, b) => a.Item1 != b.Item1 ? a.Item1.CompareTo(b.Item1) : string.CompareOrdinal(a.Item2, b.Item2));

    private static (int, string) Order(Raw record) => (record.Number ?? int.MaxValue, record.Guid.ToString());

    private static List<StoredIssue> Stored(LcmCache cache, Func<IStTxtPara, string>? writeMarkdown)
    {
        var records = new List<StoredIssue>();
        var notebook = cache.LangProject.ResearchNotebookOA;
        if (notebook is null || MotifIssueSchema.TryResolveFields(cache) is not { } fields) return records;
        IReadOnlyList<StoredParagraph> Paragraphs(IStText? stText) => stText is null ? [] : stText.ParagraphsOS.OfType<IStTxtPara>()
            .Select(paragraph => new StoredParagraph(paragraph.Contents, paragraph.StyleRules,
                writeMarkdown is null ? null : () => writeMarkdown(paragraph))).ToArray();
        foreach (var record in notebook.RecordsOC.OfType<IRnGenericRec>())
        {
            var number = Text(cache, record, fields.Number);
            if (number.Length == 0) continue;
            records.Add(new StoredIssue(record.Guid, number, record.Title?.Text ?? "",
                Text(cache, record, fields.Status), Text(cache, record, fields.Parent), Text(cache, record, fields.Position),
                Text(cache, record, fields.Data), record.DateCreated, record.DateModified,
                record.SeeAlsoRC.Select(other => other.Guid).ToArray(),
                Paragraphs(record.DescriptionOA), Paragraphs(record.DiscussionOA), Paragraphs(record.FurtherQuestionsOA)));
        }
        return records;
    }

    private static Raw ToRaw(StoredIssue record, MotifIssueText text, List<MotifIssueFinding> findings)
    {
        var number = record.Number;
        var data = record.Data;
        var raw = new Raw
        {
            Guid = record.Guid,
            RawNumber = number,
            Number = int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null,
            Title = record.Title.Trim(),
            Status = record.Status,
            RawParent = record.Parent.Trim(),
            Position = record.Position.Trim(),
            Pos = long.TryParse(record.Position.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pos) ? pos : null,
            Created = record.Created,
            Modified = record.Modified,
            Description = ReadParagraphs(text, record.Description, ClosureHead, true, record.Guid, number, findings),
            Discussion = ReadParagraphs(text, record.Discussion, CommentHead, false, record.Guid, number, findings),
            SeeAlso = record.SeeAlso,
            Questions = ReadParagraphs(text, record.Questions, QuestionHead, true, record.Guid, number, findings),
            RawData = data,
        };
        // A published copy keeps an issue without its data, which is no damage.
        if (data.Length == 0)
            raw.Data = new MotifIssueData(new Dictionary<string, string>());
        else if (!MotifIssueData.TryParse(data, out var parsed, out var problem))
        {
            raw.DataProblem = problem;
            findings.Add(new MotifIssueFinding(MotifIssueFindingKinds.DataMalformed, [raw.Guid],
                $"{raw.Label} has malformed data ({problem}); the text is kept as written and not used."));
        }
        else
        {
            raw.Data = parsed;
        }
        if (raw.Number is null)
            findings.Add(new MotifIssueFinding(MotifIssueFindingKinds.NumberInvalid, [raw.Guid],
                $"{raw.Label} has the number '{number}', which is not digits."));
        return raw;
    }

    private static readonly Regex ClosureHead = new(@"^Closure \((?:done|answered|dropped)\)(?:: )?", RegexOptions.CultureInvariant);
    private static readonly Regex CommentHead = new(@"^\d{4}-\d{2}-\d{2} \S+ by ", RegexOptions.CultureInvariant);
    private static readonly Regex QuestionHead = new(@"^(?:Needs|Decided by) .+?: ", RegexOptions.CultureInvariant);

    // One odd FieldWorks edit must not hide the issue, so the paragraph shows as plain text with a finding.
    private static IReadOnlyList<MotifIssueParagraph> ReadParagraphs(MotifIssueText text, IReadOnlyList<StoredParagraph> stored, Regex head,
        bool stripHead, Guid issue, string number, List<MotifIssueFinding> findings)
    {
        return stored.Select(paragraph =>
        {
            var plain = paragraph.Contents?.Text ?? "";
            var shown = text.ToMarkdownOrPlain(paragraph.Contents, paragraph.StyleRules, out var problem, paragraph.Write);
            if (problem is not null)
                findings.Add(new MotifIssueFinding(MotifIssueFindingKinds.TextUnwritable, [issue],
                    $"BI-{number} ({issue}) has a paragraph FieldWorks Markdown cannot write ({problem}); it is shown as plain text."));
            var match = head.Match(plain);
            var body = shown;
            if (match.Success && stripHead)
            {
                if (problem is not null) body = plain[match.Length..];
                else
                {
                    var rest = paragraph.Contents!.GetBldr();
                    rest.Replace(0, match.Length, "", null);
                    body = text.ToMarkdownOrPlain(rest.GetString(), paragraph.StyleRules);
                }
            }
            return new MotifIssueParagraph(plain, shown, body, match.Success);
        }).ToArray();
    }

    private static string Text(LcmCache cache, IRnGenericRec record, int flid) =>
        cache.DomainDataByFlid.get_StringProp(record.Hvo, flid)?.Text ?? "";

    private static void MarkDuplicates(List<Raw> records, List<MotifIssueFinding> findings)
    {
        foreach (var group in records.Where(r => r.Number is not null).GroupBy(r => r.Number!.Value).OrderBy(g => g.Key))
        {
            if (group.Count() < 2) continue;
            var ordered = group.OrderBy(r => r.Created).ThenBy(r => r.Guid.ToString(), StringComparer.Ordinal).ToArray();
            foreach (var later in ordered.Skip(1)) later.RenumberFrom = group.Key;
            findings.Add(new MotifIssueFinding(MotifIssueFindingKinds.DuplicateNumber, ordered.Select(r => r.Guid).ToArray(),
                $"BI-{group.Key} is held by {ordered.Length} records; {ordered[0].Guid} keeps it and " +
                string.Join(", ", ordered.Skip(1).Select(r => r.Guid)) + " need a renumber (was BI-" + group.Key + ")."));
        }
    }

    private static void BreakLoops(List<Raw> records, Dictionary<Guid, Guid?> parents, List<MotifIssueFinding> findings)
    {
        var byGuid = records.ToDictionary(r => r.Guid);
        var done = new HashSet<Guid>();
        foreach (var start in records.OrderBy(Order, Comparer))
        {
            var path = new List<Guid>();
            var onPath = new HashSet<Guid>();
            Guid? current = start.Guid;
            while (current is { } id && !done.Contains(id))
            {
                if (!onPath.Add(id))
                {
                    var members = path.Skip(path.IndexOf(id)).Select(g => byGuid[g]).ToList();
                    var cut = members.OrderBy(Order, Comparer).First();
                    parents[cut.Guid] = null;
                    findings.Add(new MotifIssueFinding(MotifIssueFindingKinds.ParentLoop,
                        members.Select(m => m.Guid).ToArray(),
                        "Parents form a loop: " + string.Join(" -> ", members.Select(m => m.Label)) +
                        $"; {cut.Label} shows at the top level to break it."));
                    break;
                }
                path.Add(id);
                current = parents[id];
            }
            foreach (var id in path) done.Add(id);
        }
    }

    private static MotifIssueTree Assemble(
        List<Raw> records, Dictionary<Guid, Guid?> parents, List<MotifIssueFinding> findings)
    {
        var childrenOf = records.GroupBy(r => parents[r.Guid] ?? Guid.Empty).ToDictionary(g => g.Key, g => g.ToList());
        var byGuid = records.ToDictionary(r => r.Guid);

        // Breadth first from the top, so each sibling list is sorted once and no level costs a stack frame.
        var sorted = new Dictionary<Guid, List<Raw>>();
        var visit = new List<Guid> { Guid.Empty };
        for (var index = 0; index < visit.Count; index++)
        {
            if (!childrenOf.TryGetValue(visit[index], out var siblings)) continue;
            var ordered = SortSiblings(siblings, findings, visit[index]);
            sorted[visit[index]] = ordered;
            visit.AddRange(ordered.Select(r => r.Guid));
        }

        var built = new Dictionary<Guid, MotifIssueNode>();
        for (var index = visit.Count - 1; index > 0; index--)
        {
            var record = byGuid[visit[index]];
            built[record.Guid] = new MotifIssueNode
            {
                Guid = record.Guid,
                Number = record.Number,
                RawNumber = record.RawNumber,
                Title = record.Title,
                Status = record.Status,
                RawParent = record.RawParent,
                Position = record.Position,
                Created = record.Created,
                Modified = record.Modified,
                Description = record.Description,
                SeeAlso = record.SeeAlso,
                Discussion = record.Discussion,
                Questions = record.Questions,
                RawData = record.RawData,
                Data = record.Data,
                DataProblem = record.DataProblem,
                NeedsRenumberFrom = record.RenumberFrom,
                ParentGuid = parents[record.Guid],
                Children = sorted.TryGetValue(record.Guid, out var kids) ? kids.Select(k => built[k.Guid]).ToList() : [],
            };
        }

        var roots = sorted.TryGetValue(Guid.Empty, out var top) ? top.Select(r => built[r.Guid]).ToList() : [];
        var all = built.Values.OrderBy(n => n.Number ?? int.MaxValue).ThenBy(n => n.Guid.ToString(), StringComparer.Ordinal)
            .ToArray();
        return new MotifIssueTree(roots, all, findings);
    }

    private static List<Raw> SortSiblings(List<Raw> siblings, List<MotifIssueFinding> findings, Guid parent)
    {
        var where = parent == Guid.Empty ? "at the top level" : $"under {parent}";
        // A published copy keeps neither position nor data.
        var missing = siblings.Where(s => s.Pos is null && (s.Position.Length > 0 || s.RawData.Length > 0)).ToArray();
        if (missing.Length > 0)
            findings.Add(new MotifIssueFinding(MotifIssueFindingKinds.PositionMissing,
                missing.OrderBy(Order, Comparer).Select(s => s.Guid).ToArray(),
                $"{missing.Length} issues {where} have no integer position (" +
                string.Join(", ", missing.OrderBy(Order, Comparer).Select(s => $"'{s.Position}'")) +
                "); they follow the positioned ones."));
        foreach (var tied in siblings.Where(s => s.Pos is not null).GroupBy(s => s.Pos!.Value)
                     .Where(g => g.Count() > 1).OrderBy(g => g.Key))
            findings.Add(new MotifIssueFinding(MotifIssueFindingKinds.PositionTied,
                tied.OrderBy(Order, Comparer).Select(s => s.Guid).ToArray(),
                $"{tied.Count()} issues {where} share position {tied.Key}; they are ordered by number then id."));
        return siblings
            .OrderBy(s => s.Pos is null)
            .ThenBy(s => s.Pos ?? 0)
            .ThenBy(s => s.Number ?? int.MaxValue)
            .ThenBy(s => s.Guid.ToString(), StringComparer.Ordinal)
            .ToList();
    }
}
