using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Query.Subjects;

/// <summary>What one subject read asks for, as the CLI flags and the MCP arguments spell it.</summary>
/// <param name="Subject">The subject's name.</param>
/// <param name="Where">A <c>--where</c> expression.</param>
/// <param name="Select">Columns and presets: <c>a,b</c> replaces the default, <c>+name</c> adds one.</param>
/// <param name="Group">Columns to count rows by; empty reads rows.</param>
/// <param name="Having">An expression over <c>count</c> and the group columns.</param>
/// <param name="Examples">How many rows each group lists.</param>
/// <param name="Sort">A column, with <c>:desc</c> for descending; for groups <c>count</c> or a group column.</param>
/// <param name="Limit">The exact number of rows or groups one page holds; null fills the size budget with up to the most a page may hold.</param>
/// <param name="Cursor">The <c>nextCursor</c> of the page before.</param>
/// <param name="FoldCase">Whether <c>is</c>, <c>not</c>, <c>in</c> and <c>has</c> ignore case.</param>
public sealed record SubjectQuery(string Subject, string? Where = null, string? Select = null, IReadOnlyList<string>? Group = null,
    string? Having = null, int Examples = 0, string? Sort = null, int? Limit = null, string? Cursor = null, bool FoldCase = false);

/// <summary>A subject read checked against its subject: what to compute, filter, group and show.</summary>
public sealed class SubjectPlan
{
    internal SubjectPlan(SubjectDescriptor subject, SubjectQuery query, QueryExpr? filter, QueryExpr? having,
        IReadOnlyList<SubjectColumn> select, IReadOnlyList<string> group, string sortColumn, bool descending, int offset,
        IReadOnlySet<string> needed)
    {
        Subject = subject;
        Query = query;
        Filter = filter;
        Having = having;
        Select = select;
        Group = group;
        SortColumn = sortColumn;
        Descending = descending;
        Offset = offset;
        Needed = needed;
    }

    /// <summary>The subject.</summary>
    public SubjectDescriptor Subject { get; }

    /// <summary>The request.</summary>
    public SubjectQuery Query { get; }

    internal QueryExpr? Filter { get; }

    internal QueryExpr? Having { get; }

    /// <summary>The columns a row carries, default first and presets after.</summary>
    public IReadOnlyList<SubjectColumn> Select { get; }

    /// <summary>The columns rows are counted by; empty for a row read.</summary>
    public IReadOnlyList<string> Group { get; }

    /// <summary>The column the rows, or the groups when it is <c>count</c> or a group column, are ordered by.</summary>
    public string SortColumn { get; }

    /// <summary>Whether the order is descending.</summary>
    public bool Descending { get; }

    /// <summary>The rows or groups the cursor skips.</summary>
    public int Offset { get; }

    /// <summary>The columns the reader must compute: those shown, filtered, grouped and sorted.</summary>
    public IReadOnlySet<string> Needed { get; }
}

/// <summary>The rows or groups a read matched, in order, before a page is cut.</summary>
public sealed class SubjectResult
{
    internal SubjectResult(IReadOnlyList<SubjectRow> rows, IReadOnlyList<SubjectGroup> groups, int total)
    {
        Rows = rows;
        Groups = groups;
        Total = total;
    }

    /// <summary>The rows matched, in order; for a group read, the rows of every group that passed <c>--having</c>.</summary>
    public IReadOnlyList<SubjectRow> Rows { get; }

    /// <summary>The groups, for a group read.</summary>
    public IReadOnlyList<SubjectGroup> Groups { get; }

    /// <summary>The rows matched, whatever the page.</summary>
    public int Total { get; }
}

/// <summary>One group of a group read.</summary>
/// <param name="Key">The value of each group column.</param>
/// <param name="Count">The rows in the group.</param>
/// <param name="Examples">A few of its rows.</param>
public sealed record SubjectGroup(IReadOnlyList<string> Key, int Count, IReadOnlyList<SubjectRow> Examples);

/// <summary>The one engine every subject runs through: where, group, having, sort, select, page and size budget.</summary>
public static class SubjectEngine
{
    private const string CountColumn = "count";

    /// <summary>Checks a request against its subject and says what the reader must compute.</summary>
    public static CommandOutcome<SubjectPlan> Plan(SubjectDescriptor subject, SubjectQuery query)
    {
        if (query.Limit is < 1 or > ResultPaging.MaxLimit)
            return Refuse(subject, $"--limit is a whole number from 1 to {ResultPaging.MaxLimit}; to read every row, write them with --out rows.tsv.", "limit", [], $"{subject.Example} --out rows.tsv");
        if (!ResultPaging.TryOffset(query.Cursor, out var offset))
            return Refuse(subject, "--cursor must be the nextCursor a previous page returned.", "cursor", [], subject.Example);
        if (query.Examples is < 0 or > 1000)
            return Refuse(subject, "--examples is a whole number from 0 to 1000.", "examples", [], subject.Example);

        var selectable = subject.Selectable.Select(column => column.Name).ToArray();
        var filterable = subject.Filterable.Select(column => column.Name).ToArray();
        var groupable = subject.Groupable.Select(column => column.Name).ToArray();
        var select = new List<SubjectColumn>();
        var presets = new List<SubjectColumn>();
        var plain = new List<string>();
        foreach (var token in SplitList(query.Select))
        {
            if (token.StartsWith('+'))
            {
                var preset = subject.Find(token[1..]);
                if (preset is null)
                    return Refuse(subject, $"+{token[1..]} is not a column or preset of {subject.Name}.", "select",
                        [.. subject.Columns.Select(column => "+" + column.Name)], $"{subject.Example} --select +{subject.Presets.FirstOrDefault()?.Name ?? subject.DefaultSelect[0]}");
                presets.Add(preset);
            }
            else plain.Add(token);
        }
        foreach (var name in plain)
        {
            var column = subject.FindConcrete(name);
            if (column is null || !column.CanSelect)
                return Refuse(subject, column is null
                    ? $"{name} is not a column of {subject.Name}."
                    : column.Preset ? $"{name} is a preset of {subject.Name}: write +{name}."
                    : $"{name} is not a column {subject.Name} rows can show.", "select", selectable, subject.Example);
            select.Add(column);
        }
        if (plain.Count == 0) select.AddRange(subject.DefaultSelect.Select(name => subject.Find(name)!));
        foreach (var preset in presets) if (!select.Contains(preset)) select.Add(preset);

        QueryExpr? filter = null;
        if (!string.IsNullOrWhiteSpace(query.Where))
        {
            if (!QueryExprText.TryParse(query.Where, out filter, out var parseRefusal)) return CommandOutcome<SubjectPlan>.Refused(parseRefusal);
            var leaves = QueryExprTools.Leaves(filter).Select(leaf => leaf.Field).ToList();
            if (!AllReadable(filter)) return Refuse(subject, $"{subject.Name} has no phon, env, morph, seq, realizes or only-via predicates; its --where reads the columns.", "where", filterable, subject.Example);
            var unknown = leaves.Where(name => !IsFilterable(subject, name)).Distinct().ToArray();
            if (unknown.Length > 0)
                return Refuse(subject, $"{string.Join(", ", unknown)} {(unknown.Length == 1 ? "is not a column" : "are not columns")} of {subject.Name}; " +
                    $"--where reads: {string.Join(", ", filterable)}.{WsHint(subject)}", "where", filterable, $"{subject.Example} --where '{filterable[0]} exists'");
            if (CheckValues(subject, filter, query.FoldCase) is { } invalidValue)
                return CommandOutcome<SubjectPlan>.Refused(invalidValue);
        }

        var group = query.Group ?? [];
        if (group.Count > 8) return Refuse(subject, "A group names at most 8 columns.", "group", groupable, subject.Example);
        var badGroup = group.Where(name => !IsGroupable(subject, name)).ToArray();
        if (badGroup.Length > 0)
            return Refuse(subject, $"{string.Join(", ", badGroup)} {(badGroup.Length == 1 ? "is not a column" : "are not columns")} of {subject.Name}, so a group cannot use {(badGroup.Length == 1 ? "it" : "them")}. " +
                $"Group on one of: {string.Join(", ", groupable)}.{WsHint(subject)}", "group", groupable, $"{subject.Example} --group {groupable[0]}");
        if (group.Distinct(StringComparer.Ordinal).Count() != group.Count)
            return Refuse(subject, "A group column is named once.", "group", groupable, subject.Example);

        QueryExpr? having = null;
        if (!string.IsNullOrWhiteSpace(query.Having))
        {
            if (group.Count == 0) return Refuse(subject, "--having filters groups; give --group.", "having", [], $"{subject.Example} --group {groupable[0]} --having 'count > 1'");
            if (!QueryExprText.TryParse(query.Having, out having, out var havingRefusal)) return CommandOutcome<SubjectPlan>.Refused(havingRefusal);
            var havingColumns = new[] { CountColumn }.Concat(group).ToArray();
            var unknown = QueryExprTools.Leaves(having).Select(leaf => leaf.Field).Where(name => !havingColumns.Contains(name)).Distinct().ToArray();
            if (!AllReadable(having) || unknown.Length > 0)
                return Refuse(subject, $"--having reads: {string.Join(", ", havingColumns)}.", "having", havingColumns, $"{subject.Example} --group {group[0]} --having 'count > 1'");
        }

        var sortText = !string.IsNullOrWhiteSpace(query.Sort) ? query.Sort : group.Count > 0 ? CountColumn + ":desc" : subject.DefaultSort;
        var descending = false;
        var sortColumn = sortText;
        if (sortText.EndsWith(":desc", StringComparison.Ordinal)) { descending = true; sortColumn = sortText[..^5]; }
        else if (sortText.EndsWith(":asc", StringComparison.Ordinal)) sortColumn = sortText[..^4];
        var sortable = group.Count == 0 ? [.. subject.Sortable.Select(column => column.Name)] : (string[])[CountColumn, .. group];
        if (group.Count == 0 ? subject.FindConcrete(sortColumn) is not { CanSort: true } : !sortable.Contains(sortColumn))
            return Refuse(subject, $"--sort reads: {string.Join(", ", sortable)}; add :desc to reverse.{(group.Count == 0 ? WsHint(subject) : "")}", "sort", sortable, $"{subject.Example} --sort {sortable[0]}:desc");

        var needed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in select) needed.Add(column.Name);
        foreach (var name in QueryExprTools.Leaves(filter).Select(leaf => leaf.Field)) needed.Add(name);
        foreach (var name in group) needed.Add(name);
        if (sortColumn != CountColumn) needed.Add(sortColumn);
        filter = SubjectFilterRules.Apply(filter);
        return CommandOutcome<SubjectPlan>.Success(new SubjectPlan(subject, query, filter, having, select, group, sortColumn, descending,
            offset, needed));
    }

    // What a "not a column" refusal adds on entries: the writing-system columns the list of names cannot show.
    private static string WsHint(SubjectDescriptor subject) => subject.Name == "entries"
        ? " entries also reads form@<ws> (such as form@ta); forms@<ws> is a preset, so write --select +forms@<ws>."
        : "";

    private static bool IsFilterable(SubjectDescriptor subject, string name) =>
        subject.FindConcrete(name) is { CanFilter: true };

    private static bool IsGroupable(SubjectDescriptor subject, string name) =>
        subject.FindConcrete(name) is { CanGroup: true };

    // Only field predicates read a subject's columns; the corpus predicates need a word.
    private static bool AllReadable(QueryExpr? expr) => expr switch
    {
        null => true,
        QueryField => true,
        QueryAnd and => and.Items.All(AllReadable),
        QueryOr or => or.Items.All(AllReadable),
        QueryNot not => AllReadable(not.Item),
        _ => false,
    };

    /// <summary>Filters, groups and orders <paramref name="rows"/>.</summary>
    public static CommandOutcome<SubjectResult> Run(SubjectPlan plan, IEnumerable<SubjectRow> rows)
    {
        var subject = plan.Subject;
        var spec = new QuerySpec(name => subject.FindConcrete(name) is { CanFilter: true }, name => subject.FindConcrete(name)?.Kind == SubjectColumnKind.Multi,
            name => subject.FindConcrete(name)?.Kind == SubjectColumnKind.Number, Normalize: SubjectFilterRules.Normalizer(plan.Query.FoldCase),
            IsDate: name => subject.FindConcrete(name)?.Kind == SubjectColumnKind.Date);
        try
        {
            var record = new QueryRecord("forms", [], plan.Group, 1, plan.Query.Examples, Filter: plan.Filter);
            var outcome = QueryEngine.Execute(record, rows.Select(row => (IQueryRowView)new View(row)), spec);
            if (plan.Group.Count == 0)
            {
                var ordered = Order(plan, outcome.Selected.Cast<View>().Select(view => view.Row));
                return CommandOutcome<SubjectResult>.Success(new SubjectResult(ordered, [], ordered.Count));
            }
            var groups = outcome.Groups.Select(group => new SubjectGroup(group.Key, group.Count,
                [.. group.Examples.Cast<View>().Select(view => view.Row)])).ToList();
            if (plan.Having is not null)
            {
                var havingSpec = new QuerySpec(name => name == CountColumn || plan.Group.Contains(name), _ => false, name => name == CountColumn);
                var test = QueryExprCompiler.Compile(plan.Having, havingSpec);
                groups = [.. groups.Where(group => test(new GroupView(plan.Group, group)))];
            }
            var sorted = SortGroups(plan, groups);
            return CommandOutcome<SubjectResult>.Success(new SubjectResult([], sorted, sorted.Sum(group => group.Count)));
        }
        catch (QueryRefusalException refused) { return CommandOutcome<SubjectResult>.Refused(refused.Refusal); }
        catch (QueryTooManyGroupsException error)
        {
            return CommandOutcome<SubjectResult>.Refused(new Refusal(RefusalCodes.QueryTooManyGroups, FailureReason.InvalidArgument, error.Message));
        }
        catch (ArgumentException error)
        {
            return CommandOutcome<SubjectResult>.Refused(new Refusal(RefusalCodes.QueryInvalid, FailureReason.InvalidArgument, error.Message,
                Facts(("subject", subject.Name))));
        }
    }

    private static List<SubjectRow> Order(SubjectPlan plan, IEnumerable<SubjectRow> rows)
    {
        var numeric = plan.Subject.Find(plan.SortColumn)?.Kind == SubjectColumnKind.Number;
        var keyed = rows.Select(row => (Row: row, Key: row.Flat(plan.SortColumn).FirstOrDefault() ?? ""));
        IOrderedEnumerable<(SubjectRow Row, string Key)> ordered;
        if (numeric)
        {
            long Number((SubjectRow Row, string Key) item) => long.TryParse(item.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : long.MinValue;
            ordered = plan.Descending ? keyed.OrderByDescending(Number) : keyed.OrderBy(Number);
        }
        else ordered = plan.Descending ? keyed.OrderByDescending(item => item.Key, StringComparer.Ordinal) : keyed.OrderBy(item => item.Key, StringComparer.Ordinal);
        return [.. ordered.ThenBy(item => item.Row.Id, StringComparer.Ordinal).Select(item => item.Row)];
    }

    private static List<SubjectGroup> SortGroups(SubjectPlan plan, List<SubjectGroup> groups)
    {
        if (plan.SortColumn == CountColumn)
            return [.. (plan.Descending ? groups.OrderByDescending(group => group.Count) : groups.OrderBy(group => group.Count))
                .ThenBy(group => string.Join('\0', group.Key), StringComparer.Ordinal)];
        var at = plan.Group.ToList().IndexOf(plan.SortColumn);
        var numeric = plan.Subject.Find(plan.SortColumn)?.Kind == SubjectColumnKind.Number;
        long Number(SubjectGroup group) => long.TryParse(group.Key[at], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : long.MinValue;
        IOrderedEnumerable<SubjectGroup> ordered = numeric
            ? (plan.Descending ? groups.OrderByDescending(Number) : groups.OrderBy(Number))
            : plan.Descending ? groups.OrderByDescending(group => group.Key[at], StringComparer.Ordinal) : groups.OrderBy(group => group.Key[at], StringComparer.Ordinal);
        return [.. ordered.ThenByDescending(group => group.Count)];
    }

    /// <summary>
    /// The answer for one page: <paramref name="header"/>, then <c>total</c> and the page's rows or groups, cut at the size budget
    /// with the rest reached with <c>nextCursor</c>. A limit gives exactly that many rows; none fills the size budget.
    /// </summary>
    public static JsonObject Page(SubjectPlan plan, SubjectResult result, JsonObject header)
    {
        var answer = header;
        answer["subject"] = plan.Subject.Name;
        answer["total"] = result.Total;
        var grouped = plan.Group.Count > 0;
        var all = grouped ? result.Groups.Count : result.Rows.Count;
        if (grouped) answer["groupCount"] = all;
        var window = Enumerable.Range(plan.Offset, Math.Max(0, Math.Min(plan.Query.Limit ?? ResultPaging.MaxLimit, all - plan.Offset))).ToArray();
        var items = window.Select(index => grouped ? GroupJson(plan, result.Groups[index]) : RowJson(plan, result.Rows[index])).ToList();
        var fitted = plan.Query.Limit is null ? ReadBudget.FitEmitted(answer, grouped ? "groups" : "rows", items, plan.Offset, all) : items.Count;
        var array = new JsonArray();
        foreach (var item in items.Take(fitted)) array.Add(item);
        answer[grouped ? "groups" : "rows"] = array;
        var next = plan.Offset + fitted;
        if (next < all) answer["nextCursor"] = ResultPaging.Cursor(next);
        return answer;
    }

    /// <summary>One row as JSON: the selected columns under their camelCase keys.</summary>
    public static JsonObject RowJson(SubjectPlan plan, SubjectRow row)
    {
        var json = new JsonObject();
        var values = row.Values;
        foreach (var column in plan.Select)
        {
            var held = values.TryGetValue(column.Name, out var value);
            if (!held && column.OmittedWhenEmpty) continue;
            json[column.Key] = held ? (row.ValuesAreFresh ? value : value?.DeepClone()) : null;
        }
        return json;
    }

    private static JsonObject GroupJson(SubjectPlan plan, SubjectGroup group)
    {
        var json = new JsonObject();
        for (var i = 0; i < plan.Group.Count; i++) json[SubjectNaming.CamelCase(plan.Group[i])] = group.Key[i];
        json[CountColumn] = group.Count;
        if (group.Examples.Count > 0)
            json["examples"] = new JsonArray([.. group.Examples.Select(row => (JsonNode)RowJson(plan, row))]);
        return json;
    }

    /// <summary>Splits a comma list, dropping blanks.</summary>
    public static IReadOnlyList<string> SplitList(string? text) =>
        string.IsNullOrWhiteSpace(text) ? [] : text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A refusal that names the allowed values and a worked call.</summary>
    public static CommandOutcome<T> Refuse<T>(SubjectDescriptor subject, string message, string argument, IReadOnlyList<string> allowed,
        string next) where T : class => CommandOutcome<T>.Refused(RefusalFor(subject, message, argument, allowed, next));

    private static CommandOutcome<SubjectPlan> Refuse(SubjectDescriptor subject, string message, string argument,
        IReadOnlyList<string> allowed, string next) => Refuse<SubjectPlan>(subject, message, argument, allowed, next);

    /// <summary>Returns a refusal when a literal <c>--where</c> value is outside a fixed-set column of <paramref name="subject"/>.</summary>
    public static Refusal? CheckValues(SubjectDescriptor subject, QueryExpr? expr, bool foldCase = false)
    {
        var comparer = foldCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var leaf in QueryExprTools.Leaves(expr))
        {
            if (subject.FindConcrete(leaf.Field)?.Values is not { Count: > 0 } allowed) continue;
            var known = allowed.ToHashSet(comparer);
            var given = leaf.Op switch
            {
                QueryOps.Eq or QueryOps.Ne when leaf.Value is string single => [single],
                QueryOps.In or QueryOps.Nin or QueryOps.Has when leaf.Value is IReadOnlyList<string> list => list,
                _ => (IReadOnlyList<string>)[],
            };
            var bad = given.Where(value => !known.Contains(value)).Distinct(StringComparer.Ordinal).ToArray();
            if (bad.Length == 0) continue;
            return RefusalFor(subject,
                $"{leaf.Field} cannot be {string.Join(", ", bad.Select(value => $"'{value}'"))}: its values are {string.Join(", ", allowed)}.",
                "where", allowed, $"{subject.Example} --where '{leaf.Field} is {allowed[0]}'");
        }
        return null;
    }

    /// <summary>The refusal behind <see cref="Refuse"/>.</summary>
    public static Refusal RefusalFor(SubjectDescriptor subject, string message, string argument, IReadOnlyList<string> allowed, string next)
    {
        var facts = Facts(("subject", subject.Name), ("argument", argument), ("next", next));
        if (allowed.Count > 0) facts["allowed"] = RefusalText.JsonArray(allowed);
        return new Refusal(RefusalCodes.QueryInvalid, FailureReason.InvalidArgument, message, facts);
    }

    private static Dictionary<string, string> Facts(params (string Key, string Value)[] facts) =>
        facts.ToDictionary(fact => fact.Key, fact => fact.Value, StringComparer.Ordinal);

    private sealed class View(SubjectRow row) : IQueryRowView
    {
        public SubjectRow Row { get; } = row;
        public string Id => Row.Id;
        public string SortKey => Row.Id;
        public long? Tokens => null;
        public IReadOnlyList<string> Get(string column) => Row.Flat(column);
    }

    private sealed class GroupView(IReadOnlyList<string> columns, SubjectGroup group) : IQueryRowView
    {
        public string Id => string.Join('\0', group.Key);
        public string SortKey => Id;
        public long? Tokens => null;
        public IReadOnlyList<string> Get(string column) => column == CountColumn
            ? [group.Count.ToString(CultureInfo.InvariantCulture)]
            : [group.Key[columns.ToList().IndexOf(column)]];
    }
}
