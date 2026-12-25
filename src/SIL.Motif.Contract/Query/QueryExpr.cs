using System.Collections.Frozen;
using System.Globalization;

namespace SIL.Motif.Contract.Query;

/// <summary>Parses and formats ISO 8601 dates and timestamps used by date columns in query filters.</summary>
public static class QueryTimestamp
{
    private static readonly string[] Formats =
    [
        "yyyy-MM-dd",
        "yyyy-MM-dd'T'HH:mm",
        "yyyy-MM-dd'T'HH:mm'Z'",
        "yyyy-MM-dd'T'HH:mmK",
        "yyyy-MM-dd'T'HH:mm:ss",
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm:ssK",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
    ];

    /// <summary>Parses an ISO 8601 date or timestamp into UTC.</summary>
    public static bool TryParse(string text, out DateTimeOffset utc) =>
        DateTimeOffset.TryParseExact(text, Formats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out utc);

    /// <summary>Formats a stored <see cref="DateTime"/> as UTC ISO 8601 ending in <c>Z</c>; null for zero ticks.</summary>
    public static string? Format(DateTime value) =>
        value.Ticks == 0
            ? null
            : (value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc))
                .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}

/// <summary>The ops of a field predicate and the kinds of a v2 query expression.</summary>
public static class QueryOps
{
    /// <summary>The row has the value among its items.</summary>
    public const string Eq = "eq";
    /// <summary>The row lacks the value among its items.</summary>
    public const string Ne = "ne";
    /// <summary>Some item is one of the listed values.</summary>
    public const string In = "in";
    /// <summary>No item is one of the listed values.</summary>
    public const string Nin = "nin";
    /// <summary>The numeric column is below the value.</summary>
    public const string Lt = "lt";
    /// <summary>The numeric column is above the value.</summary>
    public const string Gt = "gt";
    /// <summary>The set column holds one of the listed values.</summary>
    public const string Has = "has";
    /// <summary>Some item matches the regular expression from its first to its last character.</summary>
    public const string Regex = "regex";
    /// <summary>Some item contains a match of the regular expression anywhere.</summary>
    public const string Contains = "contains";
    /// <summary>The column holds a value (true) or none (false).</summary>
    public const string Exists = "exists";

    /// <summary>Every op, in the order the schema lists them.</summary>
    public static IReadOnlyList<string> All { get; } = [Eq, Ne, In, Nin, Lt, Gt, Has, Regex, Contains, Exists];

    /// <summary>The ops whose value is a list of strings.</summary>
    public static bool TakesList(string op) => op is In or Nin or Has;

    /// <summary>The kinds reserved for later phases: the schema names them so it stays stable, and a query that uses one is refused.</summary>
    public static IReadOnlyList<string> ReservedKinds { get; } = [];

    /// <summary>The pattern kinds, which PanGloss's <c>match</c> op runs over surface forms.</summary>
    public static IReadOnlyList<string> PatternKinds { get; } = ["phon", "env"];

    internal static readonly FrozenSet<string> Reserved = ReservedKinds.ToFrozenSet(StringComparer.Ordinal);
}

/// <summary>One node of a <c>motif.query.v2</c> boolean expression.</summary>
public abstract record QueryExpr;

/// <summary>Every inner expression holds; a canonical node has at least two.</summary>
public sealed record QueryAnd(IReadOnlyList<QueryExpr> Items) : QueryExpr;

/// <summary>Some inner expression holds; a canonical node has at least two.</summary>
public sealed record QueryOr(IReadOnlyList<QueryExpr> Items) : QueryExpr;

/// <summary>The inner expression does not hold.</summary>
public sealed record QueryNot(QueryExpr Item) : QueryExpr;

/// <summary>A morph, seq, realizes or only-via predicate asked of the <c>--vs</c> side's parse in place of the <c>--at</c> side's (<c>vs.morph(...)</c>).</summary>
/// <param name="Item">The predicate.</param>
public sealed record QueryVs(QueryExpr Item) : QueryExpr;

/// <summary>A predicate on one column.</summary>
/// <param name="Field">The column name.</param>
/// <param name="Op">One of <see cref="QueryOps.All"/>.</param>
/// <param name="Value">A string, a long (<c>lt</c>, <c>gt</c>), a bool (<c>exists</c>) or a <c>string[]</c> (<c>in</c>, <c>nin</c>, <c>has</c>).</param>
public sealed record QueryField(string Field, string Op, object Value) : QueryExpr;

/// <summary>A reserved kind: it parses, and running it is refused. No kind is reserved today; the node stays so a later kind can be named before it is built.</summary>
/// <param name="Kind">The reserved kind.</param>
/// <param name="Body">The kind's JSON body, kept so the document survives a round trip through the AST.</param>
public sealed record QueryReserved(string Kind, string Body) : QueryExpr;

/// <summary>A phonological pattern over the surface form: <c>{phon: "C V C V"}</c>, run by PanGloss's <c>match</c> op.</summary>
/// <param name="Pattern">The pattern text, as the person or agent wrote it.</param>
public sealed record QueryPhon(string Pattern) : QueryExpr;

/// <summary>An environment <c>target / left _ right</c> over the surface form: <c>{env: "[+voice] / # _ V"}</c>, run by PanGloss's <c>match</c> op.</summary>
/// <param name="Environment">The environment text, as the person or agent wrote it.</param>
public sealed record QueryEnv(string Environment) : QueryExpr;

/// <summary>
/// <c>morph(item)</c>: some reading of the word has a morph that matches the item. Running it reads the cached corpus parse, so it needs --at.
/// An item is <c>entry:ID</c>, <c>msa:ID</c>, <c>form:ID</c>, a bare id, <c>root:FORM</c>, <c>pfx:FORM</c>, <c>sfx:FORM</c>, <c>text:SURFACE</c>, <c>root.class:CATEGORY</c> or a class token.
/// </summary>
/// <param name="Item">The item, as written.</param>
public sealed record QueryMorphIs(string Item) : QueryExpr;

/// <summary>
/// <c>seq(a, b, c)</c>: some reading of the word has morphs matching the items in that order, each morph used once. Gaps are allowed
/// unless <paramref name="Adjacent"/>, which needs the morphs to be next to each other.
/// </summary>
/// <param name="Items">At least two items, in the order the morphs must come.</param>
/// <param name="Adjacent">True when no other morph may lie between two matched morphs.</param>
public sealed record QueryMorphSeq(IReadOnlyList<string> Items, bool Adjacent) : QueryExpr;
