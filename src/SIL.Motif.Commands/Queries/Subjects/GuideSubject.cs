using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>The <c>guide</c> subject and the <c>guide</c> column of the others: both directions of the Guide's links, from one scan of the project's Guide.</summary>
internal static class GuideSubject
{
    /// <summary>The name of the column that joins a row to the sections that cite it.</summary>
    internal const string Column = "guide";

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LcmCache, GuideLinkIndex> Indexes = new();

    /// <summary>The Guide index of <paramref name="cache"/>, scanned once per open project copy.</summary>
    internal static GuideLinkIndex IndexOf(LcmCache cache) => Indexes.GetValue(cache, GuideLinkIndex.Build);

    /// <summary>One section as a <c>guide</c> column cell: its id and number are what a filter matches.</summary>
    internal static JsonObject Cell(GuideSection section) => new()
    {
        ["id"] = section.CanonicalIdText, ["name"] = section.Number.Length > 0 ? section.Number : section.Title, ["title"] = section.Title,
    };

    /// <summary>The texts a filter reads in a guide cell: each section's canonical id and its number.</summary>
    private static IReadOnlyList<string> Flat(IEnumerable<GuideSection> sections) =>
        [.. sections.SelectMany(section => section.Number.Length > 0 ? new[] { section.CanonicalIdText, section.Number } : [section.CanonicalIdText])];

    /// <summary>The rows with a <c>guide</c> value: every object's own sections, and those of the owners that hold it.</summary>
    internal static IEnumerable<SubjectRow> WithColumn(LcmCache cache, IEnumerable<SubjectRow> rows, GuideLinkIndex index)
    {
        foreach (var row in rows)
        {
            var sections = CanonicalId.TryParse(row.Id.Split('>')[0], out var id) ? index.SectionsFor(cache, id.ToGuid()) : [];
            var values = new Dictionary<string, JsonNode?>(row.Values, StringComparer.Ordinal)
                { [Column] = new JsonArray([.. sections.Select(section => (JsonNode)Cell(section))]) };
            var flats = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [Column] = Flat(sections) };
            foreach (var (name, _) in row.Values) flats[name] = row.Flat(name);
            yield return new SubjectRow(row.Id, values, flats);
        }
    }

    /// <summary>One row per Guide section; <paramref name="queried"/> are the ids a <c>cites</c> filter names, matched through their owners.</summary>
    internal static IEnumerable<SubjectRow> Rows(LcmCache cache, GuideLinkIndex index, IReadOnlySet<string> needed, IReadOnlyList<string> queried)
    {
        var repository = cache.ServiceLocator.ObjectRepository;
        var chains = new List<(string Id, HashSet<Guid> Chain)>();
        foreach (var text in queried)
        {
            if (!CanonicalId.TryParse(text, out var parsed)) continue;
            var chain = new HashSet<Guid> { parsed.ToGuid() };
            if (repository.TryGetObject(parsed.ToGuid(), out var item))
                for (var at = item.Owner; at is not null; at = at.Owner)
                {
                    chain.Add(at.Guid);
                    if (at is ICmPossibilityList or ILangProject) break;
                }
            chains.Add((CanonicalId.FromGuid(parsed.ToGuid()).Value, chain));
        }
        foreach (var section in index.Sections)
        {
            var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["id"] = section.CanonicalIdText };
            var flats = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            if (needed.Contains("number")) values["number"] = section.Number;
            if (needed.Contains("title")) values["title"] = section.Title;
            if (needed.Contains("parent")) values["parent"] = section.Parent is { } parent ? CanonicalId.FromGuid(parent).Value : null;
            if (needed.Contains("links")) values["links"] = section.Links.Count;
            if (needed.Contains("words")) values["words"] = section.Words.Count;
            if (needed.Contains("cites"))
            {
                var direct = section.Links.Select(link => CanonicalId.FromGuid(link).Value).ToList();
                values["cites"] = new JsonArray([.. direct.Select(item => (JsonNode)item)]);
                flats["cites"] = [.. direct.Concat(chains.Where(chain => section.Links.Any(chain.Chain.Contains)).Select(chain => chain.Id)).Distinct(StringComparer.Ordinal)];
            }
            if (needed.Contains("word"))
                values["word"] = new JsonArray([.. section.Words.Select(word => (JsonNode)word.Form)]);
            if (needed.Contains("cited"))
                values["cited"] = new JsonArray([.. section.Links.Select(link => (JsonNode)Cited(repository, link))]);
            if (needed.Contains("evidence"))
                values["evidence"] = new JsonArray([.. section.Words.Select(word => (JsonNode)new JsonObject
                {
                    ["form"] = word.Form, ["wordId"] = word.WordId is { } wordId ? CanonicalId.FromGuid(wordId).Value : null,
                    ["readings"] = new JsonArray([.. word.Readings.Select(reading => (JsonNode)reading)]),
                })]);
            yield return new SubjectRow(section.CanonicalIdText, values, flats);
        }
    }

    private static JsonObject Cited(ICmObjectRepository repository, Guid link)
    {
        var id = CanonicalId.FromGuid(link).Value;
        if (!repository.TryGetObject(link, out var item)) return new JsonObject { ["id"] = id, ["class"] = "missing", ["label"] = null };
        string? label;
        try { label = item.ShortName; }
        catch (Exception exception) when (exception is InvalidOperationException or NullReferenceException) { label = null; }
        return new JsonObject { ["id"] = id, ["class"] = item.ClassName, ["label"] = label };
    }

    /// <summary>
    /// The ids a filter names in <paramref name="column"/> with <c>=</c>, <c>in</c> or <c>has</c>, in the order written; empty when there is
    /// no <c>--where</c> or it does not parse (the plan has already refused that).
    /// </summary>
    internal static IReadOnlyList<string> Named(string? where, string column)
    {
        if (string.IsNullOrWhiteSpace(where) || !QueryExprText.TryParse(where, out var expr, out _)) return [];
        var names = new List<string>();
        foreach (var leaf in QueryExprTools.Leaves(expr).Where(leaf => leaf.Field == column &&
                     leaf.Op is QueryOps.Eq or QueryOps.In or QueryOps.Has))
            switch (leaf.Value)
            {
                case string text: names.Add(text); break;
                case string[] many: names.AddRange(many); break;
            }
        return names;
    }

    /// <summary>The not-found refusal for a section id a filter names that the Guide does not hold, or null when every one is there.</summary>
    internal static Refusal? Unknown(GuideLinkIndex index, string? where, string column)
    {
        foreach (var name in Named(where, column))
            if (index.Find(name).Count == 0)
                return new Refusal(RefusalCodes.GdrNotFound, FailureReason.NotFound,
                    $"No Grammar Guide section is named '{name}'. List the sections with: motif query guide --project <fwdata>.");
        return null;
    }

    /// <summary>The refusal for the guide column of <paramref name="subject"/> read at a state that is not the current Baseline.</summary>
    internal static Refusal AtBaselineOnly(SubjectDescriptor subject, string state, string next) =>
        new(RefusalCodes.GuideAtBaselineOnly, FailureReason.InvalidArgument,
            $"The guide column of {subject.Name} is read from the current Baseline's Guide, so it cannot answer for {state}, " +
            "which may hold Guide edits the Baseline lacks. Read --at baseline, or drop guide.",
            new Dictionary<string, string> { ["subject"] = subject.Name, ["argument"] = "at", ["next"] = next });

    /// <summary>The refusal when the first row of a guide page is alone over the read budget, which the page would otherwise send whole.</summary>
    internal static Refusal? OverBudget(SubjectDescriptor subject, JsonObject page)
    {
        if (subject.Name != ReadSubjects.Guide.Name || page["rows"] is not JsonArray { Count: > 0 } rows || rows[0] is not JsonObject first) return null;
        var bytes = System.Text.Encoding.UTF8.GetByteCount(first.ToJsonString());
        if (bytes <= ReadBudget.Bytes) return null;
        var id = first["id"]?.GetValue<string>() ?? "";
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        return new Refusal(RefusalCodes.GuideRowOverBudget, FailureReason.Refused,
            $"The row of section {id} is {bytes:N0} bytes, over the {ReadBudget.Bytes:N0}-byte read budget. Drop +evidence, +cited or word from --select, " +
            "or write every row to a file with --out <file> (MCP: out).",
            new Dictionary<string, string>
            {
                ["section"] = id, ["bytes"] = bytes.ToString(invariant), ["budgetBytes"] = ReadBudget.Bytes.ToString(invariant),
                ["next"] = $"motif query guide --project <fwdata> --where 'id is {id}' --select id,number,links,words",
            });
    }
}
