using System.Globalization;
using SIL.LCModel;

namespace SIL.Motif.LiveHost.Issues;

/// <summary>The codes a read of the issue records reports, one per way the merged records can be wrong.</summary>
public static class MotifIssueFindingCodes
{
    public const string ParentLoop = "issue.parent-loop";
    public const string ParentMissing = "issue.parent-missing";
    public const string PositionTied = "issue.position-tied";
    public const string PositionMissing = "issue.position-missing";
    public const string DuplicateNumber = "issue.duplicate-number";
    public const string NumberInvalid = "issue.number-invalid";
    public const string DataMalformed = "issue.data-malformed";

    /// <summary>What a lookup by number returns when two records hold that number.</summary>
    public const string Ambiguous = "issue.ambiguous";
}

/// <summary>One thing wrong with the stored issues; the read never repairs it.</summary>
/// <param name="Code">A <see cref="MotifIssueFindingCodes"/> value.</param>
/// <param name="Issues">The guids of the records involved, in the order the reader met them.</param>
/// <param name="Message">A sentence naming the records and what was done to show them.</param>
public sealed record MotifIssueFinding(string Code, IReadOnlyList<Guid> Issues, string Message);

/// <summary>The parsed <c>MotifIssueData</c> block: one <c>key: value</c> per line.</summary>
public sealed record MotifIssueData(IReadOnlyDictionary<string, string> Values)
{
    /// <summary>The empty block of a record that has no data yet.</summary>
    public static MotifIssueData Empty { get; } = new(new Dictionary<string, string>());

    /// <summary>Parses the block, or says why it cannot; the caller keeps the raw text.</summary>
    public static bool TryParse(string raw, out MotifIssueData data, out string problem)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        data = Empty;
        problem = "";
        var lineNumber = 0;
        foreach (var rawLine in raw.Split('\n'))
        {
            lineNumber++;
            var line = rawLine.TrimEnd('\r');
            if (line.Trim().Length == 0) continue;
            var colon = line.IndexOf(':');
            var key = colon > 0 ? line[..colon] : "";
            if (key.Length == 0 || key.Any(c => !(c is >= 'a' and <= 'z' or '-')))
            {
                problem = $"line {lineNumber} is not 'key: value' with a lower-case key.";
                return false;
            }
            if (!values.TryAdd(key, line[(colon + 1)..].Trim()))
            {
                problem = $"line {lineNumber} repeats the key '{key}'.";
                return false;
            }
        }
        data = new MotifIssueData(values);
        return true;
    }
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
public sealed record MotifIssueLookup(MotifIssueNode? Issue, string? RefusalCode, IReadOnlyList<Guid> Candidates);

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

    /// <summary>Finds the issue with this number; two holders give <see cref="MotifIssueFindingCodes.Ambiguous"/>.</summary>
    public MotifIssueLookup FindByNumber(int number)
    {
        var holders = All.Where(node => node.Number == number).ToArray();
        return holders.Length switch
        {
            0 => new MotifIssueLookup(null, null, []),
            1 => new MotifIssueLookup(holders[0], null, [holders[0].Guid]),
            _ => new MotifIssueLookup(null, MotifIssueFindingCodes.Ambiguous, holders.Select(n => n.Guid).ToArray()),
        };
    }
}

/// <summary>Reads every issue record of an open project into a tree, whatever Send/Receive left behind.</summary>
public static class MotifIssueReader
{
    public static MotifIssueTree Read(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var findings = new List<MotifIssueFinding>();
        var records = ReadRecords(cache, findings);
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
            findings.Add(new MotifIssueFinding(MotifIssueFindingCodes.ParentMissing, [record.Guid],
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
        public required DateTime Created;
        public required string RawData;
        public MotifIssueData? Data;
        public string? DataProblem;
        public int? RenumberFrom;
        public string Label => Number is { } n ? $"BI-{n} ({Guid})" : $"issue {Guid}";
    }

    private static readonly IComparer<(int, string)> Comparer = Comparer<(int, string)>.Create(
        (a, b) => a.Item1 != b.Item1 ? a.Item1.CompareTo(b.Item1) : string.CompareOrdinal(a.Item2, b.Item2));

    private static (int, string) Order(Raw record) => (record.Number ?? int.MaxValue, record.Guid.ToString());

    private static List<Raw> ReadRecords(LcmCache cache, List<MotifIssueFinding> findings)
    {
        var records = new List<Raw>();
        var notebook = cache.LangProject.ResearchNotebookOA;
        if (notebook is null || MotifIssueSchema.TryResolveFields(cache) is not { } fields) return records;
        foreach (var record in notebook.RecordsOC.OfType<IRnGenericRec>())
        {
            var number = Text(cache, record, fields.Number);
            if (number.Length == 0) continue;
            var data = Text(cache, record, fields.Data);
            var raw = new Raw
            {
                Guid = record.Guid,
                RawNumber = number,
                Number = int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null,
                Title = record.Title?.Text ?? "",
                Status = Text(cache, record, fields.Status),
                RawParent = Text(cache, record, fields.Parent).Trim(),
                Position = Text(cache, record, fields.Position).Trim(),
                Created = record.DateCreated,
                RawData = data,
            };
            if (!MotifIssueData.TryParse(data, out var parsed, out var problem))
            {
                raw.DataProblem = problem;
                findings.Add(new MotifIssueFinding(MotifIssueFindingCodes.DataMalformed, [raw.Guid],
                    $"{raw.Label} has malformed data ({problem}); the text is kept as written and not used."));
            }
            else
            {
                raw.Data = parsed;
            }
            if (raw.Number is null)
                findings.Add(new MotifIssueFinding(MotifIssueFindingCodes.NumberInvalid, [raw.Guid],
                    $"{raw.Label} has the number '{number}', which is not digits."));
            records.Add(raw);
        }
        return records;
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
            findings.Add(new MotifIssueFinding(MotifIssueFindingCodes.DuplicateNumber, ordered.Select(r => r.Guid).ToArray(),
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
                    findings.Add(new MotifIssueFinding(MotifIssueFindingCodes.ParentLoop,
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
        var built = new Dictionary<Guid, MotifIssueNode>();

        List<MotifIssueNode> Build(Guid parent)
        {
            if (!childrenOf.TryGetValue(parent, out var siblings)) return [];
            var ordered = SortSiblings(siblings, findings, parent);
            return ordered.Select(record =>
            {
                var node = new MotifIssueNode
                {
                    Guid = record.Guid,
                    Number = record.Number,
                    RawNumber = record.RawNumber,
                    Title = record.Title,
                    Status = record.Status,
                    RawParent = record.RawParent,
                    Position = record.Position,
                    Created = record.Created,
                    RawData = record.RawData,
                    Data = record.Data,
                    DataProblem = record.DataProblem,
                    NeedsRenumberFrom = record.RenumberFrom,
                    ParentGuid = parent == Guid.Empty ? null : parent,
                    Children = Build(record.Guid),
                };
                built[record.Guid] = node;
                return node;
            }).ToList();
        }

        var roots = Build(Guid.Empty);
        var all = built.Values.OrderBy(n => n.Number ?? int.MaxValue).ThenBy(n => n.Guid.ToString(), StringComparer.Ordinal)
            .ToArray();
        return new MotifIssueTree(roots, all, findings);
    }

    private static List<Raw> SortSiblings(List<Raw> siblings, List<MotifIssueFinding> findings, Guid parent)
    {
        var where = parent == Guid.Empty ? "at the top level" : $"under {parent}";
        var missing = siblings.Where(s => s.Position.Length == 0).ToArray();
        if (missing.Length > 0 && siblings.Count > 1)
            findings.Add(new MotifIssueFinding(MotifIssueFindingCodes.PositionMissing,
                missing.OrderBy(Order, Comparer).Select(s => s.Guid).ToArray(),
                $"{missing.Length} issues {where} have no position; they follow the positioned ones."));
        foreach (var tied in siblings.Where(s => s.Position.Length > 0).GroupBy(s => s.Position, StringComparer.Ordinal)
                     .Where(g => g.Count() > 1).OrderBy(g => g.Key, StringComparer.Ordinal))
            findings.Add(new MotifIssueFinding(MotifIssueFindingCodes.PositionTied,
                tied.OrderBy(Order, Comparer).Select(s => s.Guid).ToArray(),
                $"{tied.Count()} issues {where} share position '{tied.Key}'; they are ordered by number then id."));
        return siblings
            .OrderBy(s => s.Position.Length == 0)
            .ThenBy(s => s.Position, StringComparer.Ordinal)
            .ThenBy(s => s.Number ?? int.MaxValue)
            .ThenBy(s => s.Guid.ToString(), StringComparer.Ordinal)
            .ToList();
    }
}
