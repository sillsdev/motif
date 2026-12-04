using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace SIL.Motif.Contract.Query.Corpus;

/// <summary>
/// The group-by column <c>suffix:&lt;pattern&gt;</c>: the text at the end of a form that the pattern matches, so one call counts the
/// words of an inventory by which suffix they end in. The pattern is a non-backtracking regular expression, usually an alternation
/// such as <c>suffix:ing|ed|s</c>; it is anchored at the end of the form and the leftmost match wins, which is the longest suffix
/// the pattern allows. A form no alternative ends is in the <c>(none)</c> group. Commas split the <c>--group-by</c> list, so a
/// pattern cannot contain one.
/// </summary>
public static class SuffixColumn
{
    /// <summary>The column-name prefix.</summary>
    public const string Prefix = "suffix:";

    private static readonly ConcurrentDictionary<string, Regex> Compiled = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="column"/> names a suffix grouping; the pattern is what follows the prefix.</summary>
    public static bool IsColumn(string column) => column.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>Checks the pattern of a suffix column; null when it is usable, else what is wrong with it.</summary>
    public static string? Problem(string column)
    {
        var pattern = column[Prefix.Length..];
        if (pattern.Length == 0) return "suffix: needs a pattern, such as suffix:ing|ed|s.";
        try { _ = For(pattern); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { return $"suffix:{pattern} is not a usable non-backtracking regular expression: {e.Message}"; }
        return null;
    }

    /// <summary>The suffix of <paramref name="form"/> the column's pattern matches, or no value.</summary>
    public static IReadOnlyList<string> Values(string column, string form)
    {
        var match = For(column[Prefix.Length..]).Match(PatternNormalization.Value(form));
        return match.Success && match.Length > 0 ? [match.Value] : [];
    }

    private static Regex For(string pattern)
    {
        if (pattern.Length > FormQuery.MaximumRegexLength) throw new ArgumentException($"The pattern is longer than {FormQuery.MaximumRegexLength} characters.");
        return Compiled.GetOrAdd(pattern, text =>
        {
            var normal = PatternNormalization.Pattern(text);
            _ = new Regex(normal, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
            return new Regex("(?:" + normal + @")\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
        });
    }
}
