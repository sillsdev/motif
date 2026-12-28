using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Query.Subjects;

/// <summary>
/// The answer of the <c>words</c> subject: the corpus forms engine's JSON reshaped into the subject's keys, then selected, sorted,
/// filtered by <c>--having</c> and cut to a page. The mapping from the engine's keys to the subject's names is written once, here.
/// </summary>
public static class WordsAnswer
{
    private const string NoValue = CorpusFormsQuery.NoValue;
    private static readonly Regex ColumnToken = new(@"(?<![\w.:-])[A-Za-z][A-Za-z0-9-]*(?:\.[A-Za-z][A-Za-z0-9-]*)*(?![\w:-])", RegexOptions.CultureInvariant);

    /// <summary>The engine's spelling of a column named as the subject spells it.</summary>
    public static string EngineColumn(string column) => ReadSubjects.Words.EngineColumn(column);

    /// <summary>The where text with each column name outside a string literal spelled as the engine does.</summary>
    public static string EngineWhere(string where) => OutsideLiterals(where, plain =>
        ColumnToken.Replace(plain, match => EngineColumn(match.Value)));

    /// <summary>The engine spellings of a column used outside a string literal, each with the words spelling that replaces it.</summary>
    public static IReadOnlyList<(string Old, string New)> EngineSpellings(string where)
    {
        var found = new List<(string, string)>();
        OutsideLiterals(where, plain =>
        {
            foreach (System.Text.RegularExpressions.Match match in ColumnToken.Matches(plain))
            {
                var subjectName = ReadSubjects.Words.SubjectNameForEngine(match.Value);
                if (!string.Equals(subjectName, match.Value, StringComparison.Ordinal))
                    found.Add((match.Value, subjectName));
            }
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

    /// <summary>The first line of an answer whose words were not all parsed: what was parsed, what is left out and how to get it all.</summary>
    public static string PartialNote(int parsed, int total, string leftOut) =>
        string.Create(CultureInfo.InvariantCulture, $"{parsed:N0} of {total:N0} words parsed; no {leftOut}. For all: --max-words all");

    /// <summary>
    /// The subject's answer for the engine's: <paramref name="header"/> first, then the blocks of counts as the engine wrote them, then
    /// every row or group, unpaged and in the engine's order. An answer that <c>maxWords</c> cut starts with <c>partial</c> and holds no
    /// <c>total</c>, <c>totals</c> or other count of types and tokens over the whole list; <c>partial</c> says group counts may cover parsed words only.
    /// </summary>
    /// <param name="engine">The engine's response as JSON.</param>
    /// <param name="group">The group columns as the subject spells them; empty for a row read.</param>
    /// <param name="header">The keys the request supplies: <c>subject</c>, <c>in</c>, <c>at</c> and <c>vs</c>.</param>
    public static JsonObject Reshape(JsonObject engine, IReadOnlyList<string> group, JsonObject header)
    {
        var answer = header;
        var cut = (engine["maxWords"] ?? header["maxWords"]) is JsonObject budget && budget["limited"]?.GetValue<bool>() == true ? budget : null;
        if (cut is not null)
        {
            answer = new JsonObject { ["partial"] = PartialNote(cut["parsed"]!.GetValue<int>(), cut["total"]!.GetValue<int>(),
                group.Count > 0 ? "totals; group counts may cover parsed words only" : "totals") };
            foreach (var (key, value) in header) answer[key] = value?.DeepClone();
        }
        Copy(engine, "corpus", answer);
        Copy(engine, "states", answer);
        if (cut is null)
        {
            answer["total"] = engine["matched"]?.DeepClone();
            Copy(engine, "totals", answer);
        }
        Copy(engine, "readingsInfo", answer);
        if (engine["baselineInfo"] is { } vsInfo) answer["vsInfo"] = vsInfo.DeepClone();
        Copy(engine, "maxWords", answer);
        Copy(engine, "phon", answer);
        Copy(engine, "realizes", answer);
        Copy(engine, "sample", answer);
        IEnumerable<JsonObject> rows = (engine["rows"] as JsonArray ?? []).Select(row => ReshapeRow(row!.AsObject()));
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
        if (cut is not null)
        {
            DropCounts(answer["whatIf"]);
            DropCounts(answer["whatIfDraft"]);
            (answer["whatIfDraft"] as JsonObject)?.Remove("wordTypes");
            (answer["approved"] as JsonObject)?.Remove("totals");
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

    // Removes every {types, tokens} count below the node.
    private static void DropCounts(JsonNode? node)
    {
        if (node is JsonArray array)
            foreach (var item in array) DropCounts(item);
        if (node is not JsonObject block) return;
        foreach (var (key, value) in block.ToList())
            if (value is JsonObject { Count: 2 } count && count.ContainsKey("types") && count.ContainsKey("tokens")) block.Remove(key);
            else DropCounts(value);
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

    /// <summary>Reshapes one engine row object into the words subject's row shape.</summary>
    public static JsonObject ReshapeRow(JsonObject row)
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
            var vsState = vs["parseState"]?.GetValue<string>();
            mapped["vs"] = new JsonObject
            {
                ["parseState"] = vs["parseState"]?.DeepClone(),
                ["readings"] = vsState == SIL.Motif.Contract.Query.Readings.ReadingStates.NotParsed ? null : vs["readings"]?.DeepClone(),
            };
        }
        return mapped;
    }

    private static readonly string?[] OutcomeRank =
        ["lost", "reduced", ReadingStates.Capped, ReadingStates.MemoryCapped, ReadingStates.CappedAndTimedOut, ReadingStates.Failed, null];

    /// <summary>Sort rank of a <c>retire:</c> outcome value, matching <see cref="Reshape"/>.</summary>
    public static int OutcomeOrder(string? outcome) => Array.IndexOf(OutcomeRank, outcome);

    /// <summary>The <c>retire:</c> outcome fallback for a word with no estimate row.</summary>
    public static string? FallbackOutcome(string? parseState) =>
        parseState is ReadingStates.Failed or ReadingStates.Capped or ReadingStates.MemoryCapped or ReadingStates.CappedAndTimedOut
            ? parseState : null;

    // The matched words with the estimate keys; an unaffected word has none.
    private static IEnumerable<JsonObject> EstimateRows(IEnumerable<JsonObject> rows, JsonArray words)
    {
        var estimates = words.ToDictionary(word => word!["word"]!.GetValue<string>(), word => word!.AsObject(), StringComparer.Ordinal);
        var estimated = rows.Select(row =>
        {
            estimates.TryGetValue(row["form"]!.GetValue<string>(), out var estimate);
            var outcome = estimate is null
                ? FallbackOutcome(row["parseState"]?.GetValue<string>())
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
    public static IEnumerable<SubjectColumn> Shown => ReadSubjects.Words.Selectable;

    /// <summary>Adds <c>shape</c> and <c>syllables</c> to each row of <paramref name="answer"/> from its form, segmented with <paramref name="graphemes"/>, the project's grapheme codes, or as single code points when there are none.</summary>
    public static void AddShape(JsonObject answer, IReadOnlyList<string> graphemes, SegmentClasses? classes = null)
    {
        var index = FormShape.Index(graphemes);
        foreach (var row in (answer["rows"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (row["form"]?.GetValue<string>() is not { } form) continue;
            row["shape"] = FormShape.Get(form, index, "shape", classes);
            row["syllables"] = long.Parse(FormShape.Get(form, index, "syllables", classes), CultureInfo.InvariantCulture);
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

    /// <summary>A validated sort column and direction for <see cref="WordsAnswer"/>.</summary>
    public sealed record SortOrder(string Property, bool Descending);

    /// <summary>Validates <paramref name="sort"/> for <paramref name="group"/> and returns its JSON key and direction, or a refusal.</summary>
    public static CommandOutcome<SortOrder> ResolveSort(IReadOnlyList<string> group, string? sort)
    {
        if (string.IsNullOrWhiteSpace(sort)) return CommandOutcome<SortOrder>.Success(null!);
        var subject = ReadSubjects.Words;
        var grouped = group.Count > 0;
        var descending = sort.EndsWith(":desc", StringComparison.Ordinal);
        var column = sort.Replace(":desc", "", StringComparison.Ordinal).Replace(":asc", "", StringComparison.Ordinal);
        var groupKeys = grouped ? new[] { "count", "types", "tokens" }.Concat(group.Select(SubjectNaming.CamelCase)).ToArray() : null;
        var sortableCols = grouped ? null : subject.Sortable.ToArray();
        var names = grouped ? groupKeys! : sortableCols!.Select(col => col.Name).ToArray();
        var properties = grouped ? groupKeys! : sortableCols!.Select(col => col.Key).ToArray();
        var at = Array.IndexOf(names, column);
        if (at < 0)
            return CommandOutcome<SortOrder>.Refused(SubjectEngine.RefusalFor(subject,
                $"--sort reads: {string.Join(", ", names)}; add :desc to reverse.", "sort", names,
                subject.Example + (SIL.Motif.Contract.Query.Corpus.BaselineSet.IsRemovedChangeColumn(column) ? " --sort change.kind" : " --sort tokens:desc")));
        return CommandOutcome<SortOrder>.Success(new SortOrder(properties[at], descending));
    }

    /// <summary>Validates plain <paramref name="select"/> columns and returns them in order, or a refusal.</summary>
    public static CommandOutcome<string[]?> ResolveSelect(bool grouped, string? select)
    {
        if (grouped || string.IsNullOrWhiteSpace(select)) return CommandOutcome<string[]?>.Success(null);
        var subject = ReadSubjects.Words;
        var shown = Shown.Select(column => column.Name).ToArray();
        var chosen = select.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var unknown = chosen.Where(name => subject.FindConcrete(name) is not { CanSelect: true }).ToArray();
        if (unknown.Length == 0) return CommandOutcome<string[]?>.Success(chosen);
        var presetNames = subject.Presets.Select(preset => "+" + preset.Name).ToArray();
        var presetText = presetNames.Length switch
        {
            0 => "",
            1 => $", and the preset {presetNames[0]}",
            _ => $", and the presets {string.Join(", ", presetNames[..^1])} and {presetNames[^1]}",
        };
        return CommandOutcome<string[]?>.Refused(SubjectEngine.RefusalFor(subject,
            $"{string.Join(", ", unknown)} {(unknown.Length == 1 ? "is not a column" : "are not columns")} words rows can show; --select reads: {string.Join(", ", shown)}{presetText}.",
            "select", shown, subject.Example + " --select " + string.Join(',', subject.DefaultSelect)));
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
        var sortOutcome = ResolveSort(group, sort);
        if (!sortOutcome.Succeeded) return CommandOutcome<JsonObject>.Refused(sortOutcome.Refusal!);
        if (sortOutcome.Value is { } resolvedSort)
        {
            var (property, descending) = resolvedSort;
            items = [.. (descending ? items.OrderByDescending(item => Sortable(item[property])) : items.OrderBy(item => Sortable(item[property])))
                .ThenBy(item => Sortable(item["form"] ?? item["count"]), Comparer<(int, double, string)>.Default)];
        }
        var selectOutcome = ResolveSelect(grouped, select);
        if (!selectOutcome.Succeeded) return CommandOutcome<JsonObject>.Refused(selectOutcome.Refusal!);
        if (selectOutcome.Value is { } chosen)
            items = [.. items.Select(item => Pick(item, keepParses ? [.. chosen, ParsePreset] : chosen))];
        answer[key] = new JsonArray([.. items.Select(item => item?.DeepClone())]);
        return CommandOutcome<JsonObject>.Success(answer);
    }

    /// <summary>Sort key for a string column value, matching <see cref="Sortable(JsonNode?)"/>.</summary>
    public static (int, double, string) SortKey(string? text) => text is null ? (0, 0, "") : (2, 0, text);

    /// <summary>Sort key for a whole-number column value, matching <see cref="Sortable(JsonNode?)"/>.</summary>
    public static (int, double, string) SortKey(long? number) => number is null ? (0, 0, "") : (1, number.Value, "");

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
            var (container, name) = SubjectNaming.Path(column);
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

    /// <summary>
    /// A page of <paramref name="answer"/>: the rows or groups from <paramref name="offset"/>, at most <paramref name="limit"/> of them and no more than
    /// the size budget holds when no limit is given, with <c>nextCursor</c> naming the rest.
    /// </summary>
    public static JsonObject Page(JsonObject answer, bool grouped, int offset, int? limit)
    {
        var key = grouped ? "groups" : "rows";
        var all = ((JsonArray)answer[key]!).Select(item => item?.DeepClone()).ToList();
        var window = all.Skip(offset).Take(limit ?? ResultPaging.MaxLimit).ToList();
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
