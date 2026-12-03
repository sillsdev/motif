using SIL.Motif.Contract.Query;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Pulls the <c>vs.</c> predicates out of a where expression and puts the words the <c>--vs</c> side matched in their place, so the
/// rest of the engine reads one parse and needs no second one.
/// </summary>
internal static class VsTerms
{
    private const string Marker = "vs.term:";

    /// <summary>Replaces each <c>vs.</c> predicate with a numbered placeholder and lists the predicates in that order.</summary>
    public static QueryExpr? Extract(QueryExpr? expr, List<QueryVs> found) => expr is null ? null : Visit(expr, found);

    /// <summary>Replaces each placeholder with a test that the word is one of the words its predicate matched on the <c>--vs</c> side.</summary>
    public static QueryExpr? Substitute(QueryExpr? expr, IReadOnlyList<IReadOnlyList<string>> matched) => expr is null ? null : Put(expr, matched);

    private static QueryExpr Visit(QueryExpr node, List<QueryVs> found)
    {
        switch (node)
        {
            case QueryVs vs:
                found.Add(vs);
                return new QueryField(Marker + (found.Count - 1), QueryOps.Eq, "");
            case QueryAnd and: return new QueryAnd([.. and.Items.Select(item => Visit(item, found))]);
            case QueryOr or: return new QueryOr([.. or.Items.Select(item => Visit(item, found))]);
            case QueryNot not: return new QueryNot(Visit(not.Item, found));
            default: return node;
        }
    }

    private static QueryExpr Put(QueryExpr node, IReadOnlyList<IReadOnlyList<string>> matched) => node switch
    {
        QueryField field when field.Field.StartsWith(Marker, StringComparison.Ordinal) =>
            new QueryField("form", QueryOps.In, matched[int.Parse(field.Field[Marker.Length..], System.Globalization.CultureInfo.InvariantCulture)]),
        QueryAnd and => new QueryAnd([.. and.Items.Select(item => Put(item, matched))]),
        QueryOr or => new QueryOr([.. or.Items.Select(item => Put(item, matched))]),
        QueryNot not => new QueryNot(Put(not.Item, matched)),
        _ => node,
    };
}
