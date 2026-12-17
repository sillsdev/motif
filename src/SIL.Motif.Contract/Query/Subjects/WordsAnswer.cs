using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Query.Subjects;

/// <summary>
/// The answer of the <c>words</c> subject: the corpus forms engine's JSON reshaped into the subject's keys, then selected, sorted,
/// filtered by <c>--having</c> and cut to a page. The mapping from the engine's keys to the subject's names is written once, here.
/// </summary>
public static class WordsAnswer
{
    private const string NoValue = CorpusFormsQuery.NoValue;
    private static readonly Regex Twin = new(@"^twin(\d*)\.(.+)$", RegexOptions.CultureInvariant);

    /// <summary>The engine's spelling of a column named as the subject spells it.</summary>
    public static string EngineColumn(string column) => column.Replace("in-corpus", "inCorpus", StringComparison.Ordinal);

    /// <summary>The where text with each column name outside a string literal spelled as the engine does.</summary>
    public static string EngineWhere(string where) => OutsideLiterals(where, plain =>
        Regex.Replace(plain, @"(?<![\w-])in-corpus\b", "inCorpus", RegexOptions.CultureInvariant));

    /// <summary>The engine spellings of a column used outside a string literal, each with the words spelling that replaces it.</summary>
    public static IReadOnlyList<(string Old, string New)> EngineSpellings(string where)
    {
        var found = new List<(string, string)>();
        OutsideLiterals(where, plain =>
        {
            foreach (System.Text.RegularExpressions.Match match in Regex.Matches(plain, @"(?<![\w-])(?:(?:vs|twin\d*)\.)?inCorpus\b", RegexOptions.CultureInvariant))
                found.Add((match.Value, match.Value.Replace("inCorpus", "in-corpus", StringComparison.Ordinal)));
            return plain;
        });
        return found;
    }

    /// <summary>The retired <c>signatures</c> column, or its <c>vs.</c> form or engine spelling, as <paramref name="text"/> names it outside a string literal; null when it names none.</summary>
    public static string? RetiredSignatures(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string? found = null;
        OutsideLiterals(text, plain =>
        {
            if (Regex.Match(plain, @"(?<![\w.:-])(?:vs\.)?signatures?(?![\w:-])", RegexOptions.CultureInvariant) is { Success: true } match) found ??= match.Value;
            return plain;
        });
        return found;
    }

    private static string OutsideLiterals(string where, Func<string, string> map)
    {
        var text = new StringBuilder();
        var plain = new StringBuilder();
        void Flush()
        {
            text.Append(map(plain.ToString()));
            plain.Clear();
        }
        for (var i = 0; i < where.Length; i++)
        {
            if (where[i] != '"') { plain.Append(where[i]); continue; }
            Flush();
            text.Append('"');
            for (i++; i < where.Length; i++)
            {
                text.Append(where[i]);
                if (where[i] == '\\' && i + 1 < where.Length) text.Append(where[++i]);
                else if (where[i] == '"') break;
            }
        }
        Flush();
        return text.ToString();
    }

    /// <summary>
    /// The subject's answer for the engine's: <paramref name="header"/> first, then the blocks of counts as the engine wrote them, then
    /// every row or group, unpaged and in the engine's order.
    /// </summary>
    /// <param name="engine">The engine's response as JSON.</param>
    /// <param name="group">The group columns as the subject spells them; empty for a row read.</param>
    /// <param name="header">The keys the request supplies: <c>subject</c>, <c>in</c>, <c>at</c> and <c>vs</c>.</param>
    public static JsonObject Reshape(JsonObject engine, IReadOnlyList<string> group, JsonObject header)
    {
        var answer = header;
        Copy(engine, "corpus", answer);
        Copy(engine, "states", answer);
        answer["total"] = engine["matched"]?.DeepClone();
        Copy(engine, "totals", answer);
        Copy(engine, "readingsInfo", answer);
        if (engine["baselineInfo"] is { } vsInfo) answer["vsInfo"] = vsInfo.DeepClone();
        Copy(engine, "phon", answer);
        Copy(engine, "realizes", answer);
        Copy(engine, "sample", answer);
        IEnumerable<JsonObject> rows = (engine["rows"] as JsonArray ?? []).Select(row => Row(row!.AsObject()));
        if (engine["whatIf"] is JsonObject whatIf)
        {
            var estimate = Without(whatIf, "words");
            answer["whatIf"] = estimate;
            rows = EstimateRows(rows, whatIf["words"] as JsonArray ?? []);
        }
        if (engine["whatIfDraft"] is JsonObject draft)
        {
            answer["whatIfDraft"] = Without(draft, "words", "written");
            rows = (draft["words"] as JsonArray ?? []).Select(word => Words(word!.AsObject(), "word"));
        }
        if (engine["approved"] is JsonObject approved)
        {
            answer["approved"] = Without(approved, "words");
            rows = (approved["words"] as JsonArray ?? []).Select(word => Words(word!.AsObject(), "word"));
        }
        if (group.Count > 0)
        {
            var groups = new JsonArray();
            foreach (var item in engine["groups"]?["groups"] as JsonArray ?? [])
                groups.Add(Group(item!.AsObject(), group));
            answer["groupCount"] = groups.Count;
            answer["groups"] = groups;
        }
        else answer["rows"] = new JsonArray([.. rows]);
        return answer;
    }

    private static void Copy(JsonObject from, string key, JsonObject to)
    {
        if (from[key] is { } value) to[key] = value.DeepClone();
    }

    private static JsonObject Without(JsonObject source, params string[] keys)
    {
        var copy = new JsonObject();
        foreach (var (key, value) in source) if (!keys.Contains(key)) copy[key] = value?.DeepClone();
        return copy;
    }

    // A word of an estimate or an approved comparison is a row whose word key is form.
    private static JsonObject Words(JsonObject word, string wordKey)
    {
        var row = new JsonObject();
        foreach (var (key, value) in word) row[key == wordKey ? "form" : key] = value?.DeepClone();
        return row;
    }

    private static JsonObject Row(JsonObject row)
    {
        var mapped = new JsonObject();
        foreach (var (key, value) in row)
        {
            switch (key)
            {
                case "signature": break;
                case "twins":
                    foreach (var twin in value as JsonArray ?? [])
                    {
                        var cell = new JsonObject();
                        foreach (var (part, partValue) in twin!.AsObject()) if (part != "label") cell[part] = partValue?.DeepClone();
                        mapped[twin["label"]!.GetValue<string>()] = cell;
                    }
                    break;
                case "vs": break;
                default: mapped[key] = value?.DeepClone(); break;
            }
        }
        if (row["vs"] is JsonObject vs)
        {
            mapped["changeKind"] = vs["changeKind"]?.DeepClone();
            mapped["vs"] = new JsonObject { ["parseState"] = vs["parseState"]?.DeepClone(), ["readings"] = vs["readings"]?.DeepClone() };
        }
        return mapped;
    }

    private static readonly string?[] OutcomeRank = ["lost", "reduced", "capped", "failed", null];

    // The matched words with the estimate keys; an unaffected word has none.
    private static IEnumerable<JsonObject> EstimateRows(IEnumerable<JsonObject> rows, JsonArray words)
    {
        var estimates = words.ToDictionary(word => word!["word"]!.GetValue<string>(), word => word!.AsObject(), StringComparer.Ordinal);
        var estimated = rows.Select(row =>
        {
            estimates.TryGetValue(row["form"]!.GetValue<string>(), out var estimate);
            var outcome = estimate is null
                ? row["parseState"]?.GetValue<string>() is ("failed" or "capped") and var state ? state : null
                : estimate["lost"]!.GetValue<bool>() ? "lost" : estimate["reduced"]!.GetValue<bool>() ? "reduced" : estimate["mayHaveMore"]!.GetValue<bool>() ? "capped" : null;
            if (estimate is not null)
            {
                row["readingsVia"] = estimate["readingsVia"]?.DeepClone();
                row["readingsOther"] = estimate["readingsOther"]?.DeepClone();
                if (estimate["alternative"] is { } alternative) row["alternative"] = alternative.DeepClone();
            }
            row["outcome"] = outcome;
            return row;
        }).ToList();
        return estimated.OrderBy(row => Array.IndexOf(OutcomeRank, row["outcome"]?.GetValue<string>()))
            .ThenByDescending(row => row["tokens"]!.GetValue<long>()).ThenBy(row => row["form"]!.GetValue<string>(), StringComparer.Ordinal);
    }

    private static JsonObject Group(JsonObject item, IReadOnlyList<string> columns)
    {
        var group = new JsonObject();
        var values = item["values"]!.AsArray();
        for (var i = 0; i < columns.Count; i++)
        {
            var value = values[i]!.GetValue<string>();
            group[SubjectNaming.CamelCase(columns[i])] = value == NoValue ? null
                : IsNumber(columns[i]) && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : value;
        }
        var types = item["types"]!.GetValue<int>();
        group["count"] = types;
        group["types"] = types;
        group["tokens"] = item["tokens"]!.GetValue<long>();
        return group;
    }

    private static bool IsNumber(string column) => ReadSubjects.Words.Find(column)?.Kind == SubjectColumnKind.Number;

    /// <summary>The columns a row can show; the others only filter and group.</summary>
    public static IEnumerable<SubjectColumn> Shown => ReadSubjects.Words.Columns.Where(column =>
        !column.Preset && column.Name is not ("fold" or "initial:n" or "final:n"));

    /// <summary>Adds <c>shape</c> and <c>syllables</c> to each row of <paramref name="answer"/> from its form, segmented with <paramref name="graphemes"/>, the project's grapheme codes, or as single code points when there are none.</summary>
    public static void AddShape(JsonObject answer, IReadOnlyList<string> graphemes)
    {
        var index = FormShape.Index(graphemes);
        foreach (var row in (answer["rows"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (row["form"]?.GetValue<string>() is not { } form) continue;
            row["shape"] = FormShape.Get(form, index, "shape");
            row["syllables"] = long.Parse(FormShape.Get(form, index, "syllables"), CultureInfo.InvariantCulture);
        }
    }

    /// <summary>The name of the preset that adds the stored analyses of each word of the page.</summary>
    public const string AnalysesPreset = "analyses";

    /// <summary>The name of the preset that adds each word's <c>parse</c> object at <c>--at</c>: the state, and every reading with its morphs, their spans, ids and lexicon. <c>+parse@&lt;ws&gt;</c> names an analysis writing system for the glosses.</summary>
    public const string ParsePreset = "parse";

    /// <summary>The name of the preset that adds where Texts use each stored analysis of each word of the page.</summary>
    public const string PositionsPreset = "positions";

    /// <summary>Whether <paramref name="text"/>, outside its string literals, names <paramref name="column"/> as a whole column name.</summary>
    public static bool Names(string? text, string column)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var found = false;
        OutsideLiterals(text, plain =>
        {
            found |= Regex.IsMatch(plain, @"(?<![\w.:-])" + Regex.Escape(column) + @"(?![\w:-])", RegexOptions.CultureInvariant);
            return plain;
        });
        return found;
    }

    /// <summary>
    /// The rows or groups of <paramref name="answer"/> narrowed by <paramref name="having"/>, ordered by <paramref name="sort"/>, with the rows
    /// holding only <paramref name="select"/>.
    /// </summary>
    public static CommandOutcome<JsonObject> Arrange(JsonObject answer, IReadOnlyList<string> group, string? select, string? sort, string? having, bool keepParses = false)
    {
        var subject = ReadSubjects.Words;
        var grouped = group.Count > 0;
        var key = grouped ? "groups" : "rows";
        var items = ((JsonArray)answer[key]!).Select(item => item!.AsObject()).ToList();
        if (!string.IsNullOrWhiteSpace(having))
        {
            if (!grouped) return Refuse("--having filters groups; give --group.", "having", [], subject.Example + " --group parse.state --having 'count > 1'");
            var names = new[] { "count", "types", "tokens" }.Concat(group.Select(SubjectNaming.CamelCase)).ToArray();
            if (!QueryExprText.TryParse(having, out var expr, out var parseRefusal)) return CommandOutcome<JsonObject>.Refused(parseRefusal);
            var leaves = QueryExprTools.Leaves(expr).Select(leaf => leaf.Field).ToArray();
            if (leaves.Any(name => !names.Contains(name)) || !Readable(expr))
                return Refuse($"--having reads: {string.Join(", ", names)}.", "having", names, subject.Example + $" --group {group[0]} --having 'count > 1'");
            var test = QueryExprCompiler.Compile(expr!, new QuerySpec(names.Contains, _ => false, name => name is "count" or "types" or "tokens"));
            items = [.. items.Where(item => test(new GroupView(item, names)))];
            answer["groupCount"] = items.Count;
        }
        if (!string.IsNullOrWhiteSpace(sort))
        {
            var descending = sort.EndsWith(":desc", StringComparison.Ordinal);
            var column = sort.Replace(":desc", "", StringComparison.Ordinal).Replace(":asc", "", StringComparison.Ordinal);
            var sortable = grouped ? new[] { "count", "types", "tokens" }.Concat(group.Select(SubjectNaming.CamelCase)).ToArray()
                : new[] { "form", "tokens", "parseState", "readings", "changeKind", "outcome" };
            var names = grouped ? sortable : sortable.Select(name => name switch { "parseState" => "parse.state", "changeKind" => "change.kind", _ => name }).ToArray();
            var at = Array.IndexOf(names, column);
            if (at < 0) return Refuse($"--sort reads: {string.Join(", ", names)}; add :desc to reverse.", "sort", names,
                    subject.Example + (SIL.Motif.Contract.Query.Corpus.BaselineSet.IsRemovedChangeColumn(column) ? " --sort change.kind" : " --sort tokens:desc"));
            var property = sortable[at];
            items = [.. (descending ? items.OrderByDescending(item => Sortable(item[property])) : items.OrderBy(item => Sortable(item[property])))
                .ThenBy(item => Sortable(item["form"] ?? item["count"]), Comparer<(int, double, string)>.Default)];
        }
        if (!grouped && !string.IsNullOrWhiteSpace(select))
        {
            var shown = Shown.Select(column => column.Name).ToArray();
            var chosen = select.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var unknown = chosen.Where(name => !shown.Contains(name)).ToArray();
            if (unknown.Length > 0)
                return Refuse($"{string.Join(", ", unknown)} {(unknown.Length == 1 ? "is not a column" : "are not columns")} words rows can show; --select reads: {string.Join(", ", shown)}, and the presets +{AnalysesPreset}, +{PositionsPreset} and +{ParsePreset}.",
                    "select", shown, subject.Example + " --select form,tokens");
            items = [.. items.Select(item => Pick(item, keepParses ? [.. chosen, ParsePreset] : chosen))];
        }
        answer[key] = new JsonArray([.. items.Select(item => item?.DeepClone())]);
        return CommandOutcome<JsonObject>.Success(answer);
    }

    private static (int, double, string) Sortable(JsonNode? node) => node switch
    {
        null => (0, 0, ""),
        JsonValue value when value.TryGetValue<long>(out var number) => (1, number, ""),
        JsonValue value when value.TryGetValue<string>(out var text) => (2, 0, text),
        _ => (3, 0, node.ToJsonString()),
    };

    private static bool Readable(QueryExpr? expr) => expr switch
    {
        null => true,
        QueryField => true,
        QueryAnd and => and.Items.All(Readable),
        QueryOr or => or.Items.All(Readable),
        QueryNot not => Readable(not.Item),
        _ => false,
    };

    // A row holding the selected columns in order; a column the word lacks is null.
    private static JsonObject Pick(JsonObject row, IReadOnlyList<string> columns)
    {
        var picked = new JsonObject();
        foreach (var column in columns)
        {
            var (container, name) = Path(column);
            var source = container is null ? row : row[container] as JsonObject;
            var value = source?[name]?.DeepClone();
            if (container is null) picked[name] = value;
            else
            {
                if (picked[container] is not JsonObject nested) picked[container] = nested = new JsonObject();
                nested[name] = value;
            }
        }
        return picked;
    }

    // vs.x and twinN.x nest under vs and twinN; every other column is a top-level key.
    private static (string? Container, string Name) Path(string column)
    {
        if (column.StartsWith("vs.", StringComparison.Ordinal)) return ("vs", SubjectNaming.CamelCase(column[3..]));
        return Twin.Match(column) is { Success: true } twin
            ? ("twin" + twin.Groups[1].Value, SubjectNaming.CamelCase(twin.Groups[2].Value))
            : (null, SubjectNaming.CamelCase(column));
    }

    /// <summary>
    /// A page of <paramref name="answer"/> (<paramref name="cap"/> bounds a page of no limit): the rows or groups from <paramref name="offset"/>, at most <paramref name="limit"/> of them and no more than
    /// the size budget holds when no limit is given, with <c>nextCursor</c> naming the rest.
    /// </summary>
    public static JsonObject Page(JsonObject answer, bool grouped, int offset, int? limit, int? cap = null)
    {
        var key = grouped ? "groups" : "rows";
        var all = ((JsonArray)answer[key]!).Select(item => item?.DeepClone()).ToList();
        var window = all.Skip(offset).Take(limit ?? cap ?? ResultPaging.MaxLimit).ToList();
        answer.Remove(key);
        var fitted = limit is null ? ReadBudget.FitEmitted(answer, key, window, offset, all.Count) : window.Count;
        answer[key] = new JsonArray([.. window.Take(fitted)]);
        var next = offset + fitted;
        if (next < all.Count) answer["nextCursor"] = ResultPaging.Cursor(next);
        return answer;
    }

    private static CommandOutcome<JsonObject> Refuse(string message, string argument, IReadOnlyList<string> allowed, string next) =>
        SubjectEngine.Refuse<JsonObject>(ReadSubjects.Words, message, argument, allowed, next);

    private sealed class GroupView(JsonObject item, IReadOnlyList<string> columns) : IQueryRowView
    {
        public string Id => item.ToJsonString();
        public string SortKey => Id;
        public long? Tokens => null;
        public IReadOnlyList<string> Get(string column) => columns.Contains(column) && item[column] is { } value
            ? [value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : value.ToJsonString()] : [];
    }
}
