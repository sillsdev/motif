using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Phon;

namespace SIL.Motif.Contract.Query;

/// <summary>
/// The text form of a query expression: <c>field op value</c> predicates joined by <c>and</c>, <c>or</c>, <c>not</c> and
/// parentheses. <c>not</c> binds tighter than <c>and</c>, which binds tighter than <c>or</c>. A value is a bare word with no
/// spaces, parentheses or quotes, or a double-quoted string, which holds any character; the list ops take comma-separated values.
/// </summary>
public static class QueryExprText
{
    // The text of each op and the AST op it means; the printer writes the first entry that has the op.
    private static readonly (string Text, string Op)[] OpTexts =
    [
        ("is", QueryOps.Eq), ("not in", QueryOps.Nin), ("not", QueryOps.Ne), ("in", QueryOps.In), ("has", QueryOps.Has),
        ("matches", QueryOps.Regex), ("~", QueryOps.Contains), ("<", QueryOps.Lt), (">", QueryOps.Gt), ("exists", QueryOps.Exists),
        ("missing", QueryOps.Exists), ("=", QueryOps.Eq), ("contains", QueryOps.Contains),
        ("before", QueryOps.Lt), ("after", QueryOps.Gt),
    ];

    /// <summary>Whether a text starts a boolean expression rather than a single v1 selector.</summary>
    public static bool LooksBoolean(string text)
    {
        var trimmed = text.TrimStart();
        if (trimmed.StartsWith('(') || trimmed.StartsWith("not ", StringComparison.Ordinal)) return true;
        return Words(text).Any(word => word is "or" or "and");
    }

    private static IEnumerable<string> Words(string text)
    {
        var word = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var c in text)
        {
            if (c == '"') quoted = !quoted;
            if (!quoted && c is ' ' or '\t')
            {
                if (word.Length > 0) yield return word.ToString();
                word.Clear();
            }
            else if (!quoted && c != '"') word.Append(c);
        }
        if (word.Length > 0) yield return word.ToString();
    }

    /// <summary>Parses one expression; a malformed one is a <see cref="RefusalCodes.QueryDocumentInvalid"/> refusal that names the position.</summary>
    public static bool TryParse(string text, [NotNullWhen(true)] out QueryExpr? expr, [NotNullWhen(false)] out Refusal? refusal)
    {
        try
        {
            var parser = new Parser(text);
            expr = parser.ParseAll();
            refusal = null;
            return true;
        }
        catch (QueryRefusalException error)
        {
            expr = null;
            refusal = error.Refusal;
            return false;
        }
    }

    /// <summary>Parses one expression, throwing the refusal when it is malformed.</summary>
    public static QueryExpr Parse(string text) =>
        TryParse(text, out var expr, out var refusal) ? expr : throw new QueryRefusalException(refusal);

    /// <summary>Writes the canonical text of an expression; parsing it again gives the same expression.</summary>
    public static string Print(QueryExpr expr) => Print(expr, 0);

    // parent: 0 none, 2 under or, 3 under and or not; a nested and or or is parenthesised.
    private static string Print(QueryExpr expr, int parent)
    {
        switch (expr)
        {
            case QueryOr or:
                return Wrap(string.Join(" or ", or.Items.Select(item => Print(item, 2))), parent > 1);
            case QueryAnd and:
                return Wrap(string.Join(" and ", and.Items.Select(item => Print(item, 3))), parent > 2);
            case QueryNot not:
                return "not " + Print(not.Item, 3);
            case QueryField field:
                return PrintField(field);
            case QueryReserved reserved:
                throw QueryRefusalException.NotYetAvailable(reserved.Kind);
            case QueryRealizes realizes:
                return "realizes(" + Quote(realizes.Morpheme, forList: true) + ", " + realizes.Tier + ")";
            case QueryOnlyVia via:
                return "only-via(" + via.Kind + ":" + via.Id + ")";
            case QueryVs vs:
                return "vs." + Print(vs.Item, 3);
            case QueryMorphIs morph:
                return "morph(" + Quote(morph.Item, forList: true) + ")";
            case QueryMorphSeq seq:
                return "seq(" + string.Join(", ", seq.Items.Select(item => Quote(item, forList: true))) + (seq.Adjacent ? ", adjacent=true" : "") + ")";
            case QueryPhon phon:
                return "phon(" + phon.Pattern + ")";
            case QueryEnv env:
                return "env(" + env.Environment + ")";
            default:
                throw new ArgumentException("Unknown query expression.");
        }
    }

    private static string Wrap(string text, bool parenthesise) => parenthesise ? "(" + text + ")" : text;

    private static string PrintField(QueryField field)
    {
        var name = field.Field;
        switch (field.Op)
        {
            case QueryOps.Exists:
                return name + (field.Value is false ? " missing" : " exists");
            case QueryOps.Nin:
                return name + " not in " + List(field);
            case QueryOps.In or QueryOps.Has:
                return name + " " + field.Op + " " + List(field);
        }
        var op = OpTexts.First(entry => entry.Op == field.Op && entry.Text != "missing").Text;
        var value = field.Value switch
        {
            long number => number.ToString(CultureInfo.InvariantCulture),
            string text => Quote(text, forList: false),
            _ => throw new ArgumentException($"The {field.Op} op takes one value."),
        };
        return name + " " + op + " " + value;
    }

    private static string List(QueryField field) => field.Value is IReadOnlyList<string> list
        ? string.Join(",", list.Select(item => Quote(item, forList: true)))
        : throw new ArgumentException($"The {field.Op} op takes a list of values.");

    private static string Quote(string value, bool forList)
    {
        var bare = value.Length > 0 && value.All(c => !char.IsWhiteSpace(c) && c is not ('(' or ')' or '"') && !(forList && c == ','));
        if (bare) return value;
        return "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    private sealed class Parser(string text)
    {
        private int _at;

        public QueryExpr ParseAll()
        {
            var expr = ParseOr();
            SkipSpace();
            if (_at < text.Length) throw Error("Expected end of the expression, 'and' or 'or'.");
            return expr;
        }

        private QueryExpr ParseOr()
        {
            var items = new List<QueryExpr> { ParseAnd() };
            while (TryWord("or")) items.Add(ParseAnd());
            return items.Count == 1 ? items[0] : new QueryOr(items);
        }

        private QueryExpr ParseAnd()
        {
            var items = new List<QueryExpr> { ParseUnary() };
            while (TryWord("and")) items.Add(ParseUnary());
            return items.Count == 1 ? items[0] : new QueryAnd(items);
        }

        private QueryExpr ParseUnary()
        {
            SkipSpace();
            if (TryWord("not")) return new QueryNot(ParseUnary());
            if (_at < text.Length && text[_at] == '(')
            {
                _at++;
                var inner = ParseOr();
                SkipSpace();
                if (_at >= text.Length || text[_at] != ')') throw Error("Expected ')'.");
                _at++;
                return inner;
            }
            return ParsePredicate();
        }

        private QueryExpr ParsePredicate()
        {
            SkipSpace();
            var start = _at;
            while (_at < text.Length && (char.IsLetterOrDigit(text[_at]) || text[_at] is '.' or '-' or '_' or ':' or '@')) _at++;
            var field = text[start.._at];
            if (field.Length == 0) throw Error("Expected a column name.");
            if (field is "and" or "or" or "not") throw Error($"'{field}' is a keyword, not a column name.");
            if (field.StartsWith("vs.", StringComparison.Ordinal) && _at < text.Length && text[_at] == '(' && field[3..] is "morph" or "seq" or "realizes" or "only-via")
            {
                var inner = field[3..];
                return new QueryVs(inner switch
                {
                    "realizes" => ParseRealizes(),
                    "only-via" => ParseOnlyVia(),
                    "morph" => ParseMorph(),
                    _ => ParseSeq(),
                });
            }
            if (_at < text.Length && text[_at] == '(' && field is "phon" or "env") return ParsePattern(field);
            if (_at < text.Length && text[_at] == '(' && field == "realizes") return ParseRealizes();
            if (_at < text.Length && text[_at] == '(' && field == "only-via") return ParseOnlyVia();
            if (_at < text.Length && text[_at] == '(' && field is "morph" or "seq") return field == "morph" ? ParseMorph() : ParseSeq();
            if (_at < text.Length && text[_at] == '(' && QueryOps.Reserved.Contains(field))
                throw QueryRefusalException.NotYetAvailable(field);
            SkipSpace();
            if (_at + 1 < text.Length && text[_at] is '<' or '>' && text[_at + 1] == '=')
                return ReadInclusiveBound(field);
            var op = ReadOp();
            if (op.Op == QueryOps.Exists) return new QueryField(field, QueryOps.Exists, op.Text != "missing");
            return new QueryField(field, op.Op, ReadValue(op.Op));
        }

        // morph(<item>)
        private QueryExpr ParseMorph()
        {
            _at++;
            SkipSpace();
            var item = ReadOne(forList: true);
            SkipSpace();
            if (_at >= text.Length || text[_at] != ')') throw Error("Expected ')' to close morph(...); it takes one item. Use seq(a, b) for an order.");
            _at++;
            return new QueryMorphIs(item.Trim());
        }

        // seq(<item>, <item>, ...[, adjacent=true])
        private QueryExpr ParseSeq()
        {
            _at++;
            var items = new List<string>();
            var adjacent = false;
            while (true)
            {
                SkipSpace();
                var item = ReadOne(forList: true);
                if (item is "adjacent=true" or "adjacent=false") adjacent = item == "adjacent=true";
                else if (adjacent) throw Error("adjacent=... must be the last argument of seq(...).");
                else items.Add(item.Trim());
                SkipSpace();
                if (_at < text.Length && text[_at] == ',') { _at++; continue; }
                break;
            }
            if (_at >= text.Length || text[_at] != ')') throw Error("Expected ')' to close seq(...).");
            _at++;
            if (items.Count < 2) throw Error("seq(...) needs at least two items; use morph(...) for one.");
            return new QueryMorphSeq(items, adjacent);
        }

        // only-via(entry:<guid>), or msa: or form: in place of entry:.
        private QueryExpr ParseOnlyVia()
        {
            _at++;
            SkipSpace();
            var start = _at;
            while (_at < text.Length && text[_at] != ')') _at++;
            if (_at >= text.Length) throw Error("Expected ')' to close only-via(...).");
            var body = text[start.._at].Trim();
            _at++;
            if (!Readings.ReadingTarget.TryParse(body, out var target))
                throw Error("Expected only-via(entry:<guid>); the kind is entry, msa or form, and the id a guid.");
            return new QueryOnlyVia(target.Kind, target.Id);
        }

        // realizes(<morpheme>, <tier>): a word or a quoted string, then attested, possible or generated.
        private QueryExpr ParseRealizes()
        {
            _at++;
            SkipSpace();
            var morpheme = ReadOne(forList: true);
            SkipSpace();
            if (_at >= text.Length || text[_at] != ',') throw Error("Expected ',' and a tier after the morpheme of realizes(...).");
            _at++;
            SkipSpace();
            var start = _at;
            while (_at < text.Length && char.IsLetter(text[_at])) _at++;
            var tier = text[start.._at];
            if (!RealizesTiers.All.Contains(tier)) throw Error($"Expected a tier: {string.Join(", ", RealizesTiers.All)}.");
            SkipSpace();
            if (_at >= text.Length || text[_at] != ')') throw Error("Expected ')' to close realizes(...).");
            _at++;
            return new QueryRealizes(morpheme, tier);
        }

        // phon(<pattern>) and env(<target> / <left> _ <right>).
        private QueryExpr ParsePattern(string kind)
        {
            var open = _at + 1;
            var close = PhonPattern.FindClose(text, open);
            if (close < 0) throw Error($"Expected ')' to close {kind}(...).");
            var inner = text[open..close];
            _at = close + 1;
            if (kind == "env")
            {
                PhonPattern.CompileEnv(inner);
                return new QueryEnv(inner.Trim());
            }
            PhonPattern.CompilePhon(inner);
            return new QueryPhon(inner.Trim());
        }

        // <= and >= lower to strict < / > bounds (n+/-1 or +/-1 tick), the only comparisons the AST has.
        private QueryExpr ReadInclusiveBound(string field)
        {
            var below = text[_at] == '<';
            var symbol = below ? "<=" : ">=";
            _at += 2;
            SkipSpace();
            var value = ReadOne(forList: false);
            if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            {
                if (below ? number == long.MaxValue : number == long.MinValue)
                    throw Error($"{symbol} {value} is outside the whole numbers a comparison can use.");
                return new QueryField(field, below ? QueryOps.Lt : QueryOps.Gt, below ? number + 1 : number - 1);
            }
            if (QueryTimestamp.TryParse(value, out var date))
            {
                if (below ? date == DateTimeOffset.MaxValue : date == DateTimeOffset.MinValue)
                    throw Error($"{symbol} {value} is outside the dates a comparison can use.");
                var shifted = (below ? date.AddTicks(1) : date.AddTicks(-1))
                    .ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
                return new QueryField(field, below ? QueryOps.Lt : QueryOps.Gt, shifted);
            }
            throw Error("Expected a whole number or an ISO 8601 date.");
        }

        private (string Text, string Op) ReadOp()
        {
            foreach (var entry in OpTexts)
            {
                if (!text.AsSpan(_at, Math.Min(entry.Text.Length, text.Length - _at)).Equals(entry.Text, StringComparison.Ordinal))
                    continue;
                var end = _at + entry.Text.Length;
                var isWord = char.IsLetter(entry.Text[0]);
                if (isWord && end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] is not ('(' or ')')) continue;
                _at = end;
                return entry;
            }
            throw Error("Expected an operator: is, not, in, not in, has, matches, ~, <, >, before, after, exists or missing; for a whole number or date also <= and >=.");
        }

        private object ReadValue(string op)
        {
            SkipSpace();
            if (QueryOps.TakesList(op))
            {
                if (_at < text.Length && text[_at] is '(' or '[')
                    throw Error("A list is comma-separated values with no brackets or parentheses: write id in a,b,c.");
                var items = new List<string> { ReadOne(forList: true) };
                while (true)
                {
                    var save = _at;
                    SkipSpace();
                    if (_at < text.Length && text[_at] == ',') { _at++; SkipSpace(); items.Add(ReadOne(forList: true)); }
                    else { _at = save; break; }
                }
                return items.ToArray();
            }
            var value = ReadOne(forList: false);
            if (op is QueryOps.Lt or QueryOps.Gt)
            {
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) return number;
                if (QueryTimestamp.TryParse(value, out _)) return value;
                throw Error("Expected a whole number or an ISO 8601 date.");
            }
            return value;
        }

        private string ReadOne(bool forList)
        {
            if (_at >= text.Length) throw Error("Expected a value.");
            var sb = new StringBuilder();
            if (text[_at] == '"')
            {
                _at++;
                while (true)
                {
                    if (_at >= text.Length) throw Error("A quote is never closed: a value with a space, slash or other punctuation is written between double quotes.");
                    var c = text[_at++];
                    if (c == '"') return sb.ToString();
                    if (c == '\\' && _at < text.Length && (text[_at] is '"' or '\\')) c = text[_at++];
                    sb.Append(c);
                }
            }
            RefuseSingleQuotes();
            while (_at < text.Length && !char.IsWhiteSpace(text[_at]) && text[_at] is not ('(' or ')' or '"') &&
                   !(forList && text[_at] == ','))
                sb.Append(text[_at++]);
            return sb.Length == 0 ? throw Error("Expected a value.") : sb.ToString();
        }

        // A value between apostrophes is refused; an apostrophe inside a value or at one end is a letter.
        private void RefuseSingleQuotes()
        {
            if (text[_at] != '\'') return;
            var close = text.IndexOf('\'', _at + 1);
            if (close > _at + 1 && (close + 1 == text.Length || char.IsWhiteSpace(text[close + 1]) || text[close + 1] is ')' or ','))
                {
                var inner = text[(_at + 1)..close];
                throw Error($"Quote values with double quotes: \"{inner}\"; for a form that starts and ends with an apostrophe, write \"'{inner}'\".");
            }
        }

        private bool TryWord(string word)
        {
            SkipSpace();
            var end = _at + word.Length;
            if (end > text.Length || !text.AsSpan(_at, word.Length).Equals(word, StringComparison.Ordinal)) return false;
            if (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] is not '(') return false;
            _at = end;
            return true;
        }

        private void SkipSpace()
        {
            while (_at < text.Length && char.IsWhiteSpace(text[_at])) _at++;
        }

        private QueryRefusalException Error(string message) => QueryRefusalException.DocumentInvalid(
            $"{message} (at character {_at + 1} of the expression)", "where");
    }
}
