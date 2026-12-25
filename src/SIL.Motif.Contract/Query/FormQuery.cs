using System.Globalization;
using SIL.Motif.Contract.Parsimony.RuleAttempts;
using SIL.Motif.Contract.Query.Phon;

namespace SIL.Motif.Contract.Query;

/// <summary>A grouping request exceeded its bounded result size.</summary>
public sealed class QueryTooManyGroupsException(string columns) : ArgumentException($"Too many groups for columns: {columns}.");

/// <summary>Evaluates a query over a caller-owned immutable snapshot of one Trial's sources.</summary>
public static partial class FormQuery
{
    /// <summary>The maximum accepted regular expression length.</summary>
    public const int MaximumRegexLength = 4096;
    private static readonly HashSet<string> Columns = new(StringComparer.Ordinal)
    {
        "id", "form", "base", "kind", "entry", "morph-type", "variant-type", "environments", "category",
        "tokens", "change", "change.dropped", "change.gained", "change.at", "change.left", "change.right",
        "change.abstract", "letters.dropped", "letters.gained"
    };
    private static readonly HashSet<string> Sets = new(StringComparer.Ordinal)
        { "environments", "category", "variant-type", "letters.dropped", "letters.gained" };
    internal static IReadOnlyList<string> FormColumnNames { get; } = [.. Columns.Order(StringComparer.Ordinal)];

    internal static bool IsFormSet(string column) => Sets.Contains(column);

    private static readonly QuerySpec FormSpec = new(
        c => Columns.Contains(c) || QuerySources.IsTextColumn(c), Sets.Contains, c => QuerySources.IsNumeric(QuerySources.Forms, c), QuerySources.Forms);

    /// <summary>Evaluates a forms query over the rows: matching rows or grouped counts.</summary>
    /// <param name="query">The record to evaluate.</param>
    /// <param name="rows">The Trial's form rows.</param>
    /// <param name="graphemes">The project's grapheme table.</param>
    /// <param name="phon">Resolves the <c>phon</c> and <c>env</c> predicates through PanGloss; without it a query that has any cannot run.</param>
    /// <param name="classes">The project's phoneme-inventory classes for vowel/consonant classification; null falls back to default Latin rules.</param>
    public static QueryResult Run(QueryRecord query, IReadOnlyList<QueryForm> rows, IReadOnlyList<string> graphemes,
        PhonSession? phon = null, SegmentClasses? classes = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(graphemes);
        if (query.From != QuerySources.Forms) throw new ArgumentException("Invalid forms query.");
        RejectHypothesisFields(query, "the forms source");
        var fold = QueryFold.Compile(query.Fold);
        var segmentIndex = Index(query.RawLetters ? [] : graphemes);
        if (QueryAnalysis.Wants(query)) return AnalyseForms(query, rows, graphemes, segmentIndex, fold, classes);
        var outcome = QueryEngine.Execute(query, rows.Select(row => (IQueryRowView)new FormValues(row, segmentIndex, fold, classes)), FormSpec,
            phon: phon);
        QueryForm Project(IQueryRowView view)
        {
            var form = ((FormValues)view).Project();
            return phon is { Ran: true } ? form with { Matches = phon.MatchesFor(form.Form) } : form;
        }
        return new QueryResult([.. outcome.Selected.Select(Project)],
            [.. outcome.Groups.Select(g => new QueryGroup(g.Key, g.Count, g.Tokens, [.. g.Examples.Select(Project)]))], outcome.Ids)
        { Phon = phon is { Ran: true } ? phon.Report : null };
    }

    /// <summary>Evaluates a query over the stems, uses or objects source.</summary>
    /// <param name="query">The record; its <c>From</c> names the source.</param>
    /// <param name="rows">The stored rows of that source.</param>
    /// <param name="graphemes">The project's grapheme table, used by the text columns of stems.</param>
    /// <param name="classes">The project's phoneme-inventory classes for vowel/consonant classification; null falls back to default Latin rules.</param>
    public static QueryResult RunRows(QueryRecord query, IReadOnlyList<QueryRow> rows, IReadOnlyList<string> graphemes,
        SegmentClasses? classes = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(graphemes);
        var source = query.From;
        if (source is not (QuerySources.Stems or QuerySources.Uses or QuerySources.Objects or QuerySources.Wordforms)) throw new ArgumentException("Invalid query source.");
        RejectHypothesisFields(query, "this query");
        var fold = QueryFold.Compile(query.Fold);
        var segmentIndex = Index(query.RawLetters ? [] : graphemes);
        var stored = QuerySources.StoredColumns(source);
        var spec = new QuerySpec(c => QuerySources.IsColumn(source, c), c => QuerySources.IsStoredSet(source, c),
            c => QuerySources.IsNumeric(source, c), source);
        if (QueryAnalysis.Wants(query)) return AnalyseStems(query, rows, graphemes, segmentIndex, fold, stored, spec, classes);
        var outcome = QueryEngine.Execute(query, rows.Select(row => (IQueryRowView)new StoredValues(source, stored, row, segmentIndex, fold, classes)), spec);
        QueryItem Item(IQueryRowView view) => ((StoredValues)view).Project();
        return new QueryResult([], [.. outcome.Groups.Select(g => new QueryGroup(g.Key, g.Count, g.Tokens, [])
            { Samples = [.. g.Examples.Select(Item)] })], outcome.Ids) { Items = [.. outcome.Selected.Select(Item)] };
    }

    private static QueryResult AnalyseForms(QueryRecord query, IReadOnlyList<QueryForm> rows, IReadOnlyList<string> graphemes,
        IReadOnlyDictionary<char, string[]> segmentIndex, Func<string, string> fold, SegmentClasses? classes)
    {
        var views = rows.Select(row => (IQueryRowView)new FormValues(row, segmentIndex, fold, classes)).ToList();
        var spec = FormSpec;
        var matched = new List<IQueryRowView>();
        QueryAnalysis.Select(query, views, spec, matched);
        var setup = new AnalysisSetup(QuerySources.Forms, QueryAnalysis.FormColumns, QueryAnalysis.ExpressibleFor(graphemes, query.RawLetters),
            c => QueryEngine.Compile(c, spec), null, null, null, null, "forms carry no held-out evidence.",
            v => v.Tokens, v => ((FormValues)v).Row.Form, null, "forms carry no word evidence, so no row is undecided.",
            QueryAnalysis.FormShape, null);
        if (query.Evidence)
            return new QueryResult([], [], []) { Evidence = QueryAnalysis.Evidence(query, views, matched, setup) };
        var scores = QueryAnalysis.Scores(query, matched, setup);
        return new QueryResult([.. matched.OrderBy(v => v.SortKey, StringComparer.Ordinal).ThenBy(v => v.Id, StringComparer.Ordinal)
            .Take(query.Examples).Select(v => ((FormValues)v).Project())], [], []) { Scores = scores };
    }

    private static QueryResult AnalyseStems(QueryRecord query, IReadOnlyList<QueryRow> rows, IReadOnlyList<string> graphemes,
        IReadOnlyDictionary<char, string[]> segmentIndex, Func<string, string> fold, IReadOnlyList<string> stored, QuerySpec spec,
        SegmentClasses? classes)
    {
        if (query.From != QuerySources.Stems)
            throw new ArgumentException("Split, size and evidence read the stems or forms source.");
        var views = rows.Select(row => (IQueryRowView)new StoredValues(QuerySources.Stems, stored, row, segmentIndex, fold, classes)).ToList();
        var matched = new List<IQueryRowView>();
        QueryAnalysis.Select(query, views, spec, matched);
        var setup = new AnalysisSetup(QuerySources.Stems, QueryAnalysis.StemColumns, QueryAnalysis.ExpressibleFor(graphemes, query.RawLetters),
            c => QueryEngine.Compile(c, spec), null, null, null, null, "no hypothesised change, so no held-out evidence.",
            null, v => v.SortKey, null, "needs --change and --wordset on the stems source.", null, null)
        { Unit = query.Unit ?? "stem", UnitKey = v => query.Unit == "msa" ? v.Id : fold(v.Get("form")[0]) };
        if (query.Evidence)
            return new QueryResult([], [], []) { Evidence = QueryAnalysis.Evidence(query, views, matched, setup) };
        var scores = QueryAnalysis.Scores(query, matched, setup);
        return new QueryResult([], [], []) { Items = [.. matched.OrderBy(v => v.SortKey, StringComparer.Ordinal)
            .ThenBy(v => v.Id, StringComparer.Ordinal).Take(query.Examples).Select(v => ((StoredValues)v).Project())], Scores = scores };
    }

    internal static IReadOnlyDictionary<char, string[]> Index(IReadOnlyList<string> graphemes) => graphemes
        .Where(g => !string.IsNullOrEmpty(g)).Distinct(StringComparer.Ordinal)
        .OrderByDescending(g => g.Length).ThenBy(g => g, StringComparer.Ordinal)
        .GroupBy(g => g[0]).ToDictionary(g => g.Key, g => g.ToArray());

    private sealed class StoredValues(string source, IReadOnlyList<string> columns, QueryRow row,
        IReadOnlyDictionary<char, string[]> graphemes, Func<string, string> fold, SegmentClasses? classes = null) : IQueryRowView
    {
        private TextColumns? _text;
        public string Id => row.Id;
        public string SortKey => Get(QuerySources.SortColumn(source)) is { Count: > 0 } sort ? sort[0] : "";
        public long? Tokens => null;
        public IReadOnlyList<string> Get(string column)
        {
            if (column == "id") return [row.Id];
            var at = IndexOf(column);
            if (at >= 0) return row.Values[at];
            _text ??= new TextColumns(Get("form")[0], graphemes, fold, classes);
            return _text.Get(column);
        }
        private int IndexOf(string column)
        {
            for (var i = 0; i < columns.Count; i++) if (columns[i] == column) return i;
            return -1;
        }
        public QueryItem Project()
        {
            var values = new Dictionary<string, string[]>(StringComparer.Ordinal);
            for (var i = 0; i < columns.Count; i++) values[columns[i]] = row.Values[i];
            return new QueryItem(row.Id, values);
        }
    }

    private sealed class FormValues : IQueryRowView
    {
        private string[] _dropped = [], _gained = [];
        private string _at = "", _left = "", _right = "";
        private readonly IReadOnlyDictionary<char, string[]> _graphemes;
        private readonly TextColumns _text;
        private bool _changed;
        private string? _abstract;
        private string Abstract => _abstract ??= StringCorrespondence.AbstractChange(string.Concat(_dropped),
            string.Concat(_gained), _at, Row.Form.EndsWith('-') && !Row.Base.EndsWith('-'));
        public QueryForm Row { get; }
        public string Id => Row.Id;
        public string SortKey => Row.Form;
        public long? Tokens => Row.Tokens;
        public FormValues(QueryForm row, IReadOnlyDictionary<char, string[]> graphemes, Func<string, string> fold,
            SegmentClasses? classes = null)
        {
            Row = row;
            _graphemes = graphemes;
            _text = new TextColumns(row.Form, graphemes, fold, classes);
        }
        private void EnsureChange()
        {
            if (_changed) return;
            _changed = true;
            var a = TextColumns.Tokenize(Row.Base, _graphemes);
            var b = _text.Segments;
            var prefix = 0;
            while (prefix < a.Count && prefix < b.Count && a[prefix] == b[prefix]) prefix++;
            var suffix = 0;
            while (suffix < a.Count - prefix && suffix < b.Count - prefix && a[^(suffix + 1)] == b[^(suffix + 1)]) suffix++;
            _dropped = a.Skip(prefix).Take(a.Count - prefix - suffix).ToArray();
            _gained = b.Skip(prefix).Take(b.Count - prefix - suffix).ToArray();
            _at = suffix == 0 ? "final" : prefix == 0 ? "initial" : "medial";
            _left = prefix == 0 ? "" : a[prefix - 1];
            _right = suffix == 0 ? "" : a[a.Count - suffix];
        }
        public QueryForm Project()
        {
            EnsureChange();
            return Row with
            {
                Change = new QueryChange(string.Concat(_dropped), string.Concat(_gained), _at, _left, _right, Abstract),
                LettersDropped = _dropped,
                LettersGained = _gained
            };
        }
        public IReadOnlyList<string> Get(string name)
        {
            if (name.StartsWith("change", StringComparison.Ordinal) || name.StartsWith("letters.", StringComparison.Ordinal))
                EnsureChange();
            return name switch
            {
                "id" => [Row.Id], "form" => [Row.Form], "base" => [Row.Base], "kind" => [Row.Kind],
                "entry" => [Row.Entry], "morph-type" => [Row.MorphType],
                "variant-type" => Row.VariantType.Length == 0 ? [""] : Row.VariantType.Split("; "),
                "environments" => Row.Environments, "category" => Row.Category,
                "tokens" => Row.Tokens is { } tokens ? [tokens.ToString(CultureInfo.InvariantCulture)] : [],
                "change" => [string.Concat(_dropped) + ">" + string.Concat(_gained)],
                "change.dropped" => [string.Concat(_dropped)], "change.gained" => [string.Concat(_gained)],
                "change.at" => [_at], "change.left" => [_left], "change.right" => [_right],
                "change.abstract" => [Abstract], "letters.dropped" => _dropped, "letters.gained" => _gained,
                _ when QuerySources.IsTextColumn(name) => _text.Get(name),
                _ => throw new ArgumentException("Unknown query column.")
            };
        }
    }
}
