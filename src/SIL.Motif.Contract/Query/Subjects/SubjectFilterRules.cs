using System.Globalization;
using System.Text;

namespace SIL.Motif.Contract.Query.Subjects;

/// <summary>How a subject's <c>--where</c> reads values: ids in either spelling, bare headwords against marked ones, and a folded search column.</summary>
public static class SubjectFilterRules
{
    private static readonly string[] Markers = ["", "-", "=", "~"];
    private static readonly HashSet<string> IdColumns = new(["id", "entry", "msa", "target", "user", "owner", "component"], StringComparer.Ordinal);

    /// <summary>The comparison <c>is</c>, <c>not</c>, <c>in</c> and <c>has</c> make: NFD, and lower case with <paramref name="foldCase"/>.</summary>
    internal static Func<string, string> Normalizer(bool foldCase) =>
        text => foldCase ? text.Normalize(NormalizationForm.FormD).ToLowerInvariant() : text.Normalize(NormalizationForm.FormD);

    /// <summary>The text <c>search</c> holds and <c>matches</c> is asked: lower case without diacritics.</summary>
    public static string Fold(string text)
    {
        var decomposed = text.Trim().Normalize(NormalizationForm.FormD);
        var folded = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) folded.Append(c);
        return folded.ToString().ToLowerInvariant();
    }

    internal static QueryExpr? Apply(QueryExpr? expr) => expr switch
    {
        null => null,
        QueryAnd and => new QueryAnd([.. and.Items.Select(item => Apply(item)!)]),
        QueryOr or => new QueryOr([.. or.Items.Select(item => Apply(item)!)]),
        QueryNot not => new QueryNot(Apply(not.Item)!),
        QueryField field => Field(field),
        _ => expr,
    };

    private static QueryExpr Field(QueryField field)
    {
        if (field.Field == "search" && field.Op is QueryOps.Regex or QueryOps.Contains && field.Value is string pattern)
            return field with { Value = Fold(pattern) };
        if (IdColumns.Contains(field.Field))
            return field with { Value = field.Value switch { string text => Id(text), IReadOnlyList<string> list => list.Select(Id).ToArray(), var other => other } };
        if (field.Field == "headword" && field.Op is QueryOps.Eq or QueryOps.Ne && field.Value is string headword && Bare(headword))
        {
            return field with { Op = field.Op == QueryOps.Eq ? QueryOps.In : QueryOps.Nin, Value = HeadwordVariants(headword) };
        }
        return field;
    }

    /// <summary>The headwords a bare form <paramref name="headword"/> names: itself and each marked affix spelling; a form that carries a marker names only itself.</summary>
    public static string[] HeadwordVariants(string headword) => Bare(headword)
        ? [.. Markers.SelectMany(left => Markers.Select(right => left + headword.Trim() + right))]
        : [headword];

    /// <summary>The marker characters an affix headword carries, as a sign that a form names an affix.</summary>
    public static string StripMarkers(string text) => text.Trim().Trim('-', '=', '~');

    // A bare form also names its marked affix headword; a form that carries a marker names only itself.
    private static bool Bare(string text) => text.Trim() is { Length: > 0 } trimmed && !Markers.Skip(1).Any(m => trimmed.StartsWith(m, StringComparison.Ordinal) || trimmed.EndsWith(m, StringComparison.Ordinal));

    private static string Id(string text) => Guid.TryParse(text.Trim(), out var guid) ? Ids.CanonicalId.FromGuid(guid).Value : text;
}
