using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Query.Corpus;

/// <summary>
/// The group-by column <c>suffix:&lt;pattern&gt;</c>: the text at the end of a form that the pattern matches, so one call counts the
/// words of an inventory by which suffix they end in. The pattern is a non-backtracking regular expression, usually an alternation
/// such as <c>suffix:ing|ed|s</c>; it is anchored at the end of the form and must start on a segment boundary, never on a combining mark; the earliest such start wins,
/// which is the longest suffix the pattern allows. A form no alternative ends that way, or only the empty match, is in the <c>(none)</c> group. Commas split the <c>--group-by</c> list, so a
/// pattern cannot contain one.
/// </summary>
public static class SuffixColumn
{
    /// <summary>The column-name prefix.</summary>
    public const string Prefix = "suffix:";

    private static readonly ConcurrentDictionary<string, Regex> Compiled = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="column"/> names a suffix grouping; the pattern is what follows the prefix.</summary>
    public static bool IsColumn(string column) => column.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>Checks the pattern of a suffix column; null when it is usable, else the refusal to report (without its <c>next</c>).</summary>
    public static Refusal? Problem(string column)
    {
        var pattern = column[Prefix.Length..];
        if (pattern.Length == 0)
            return new Refusal(RefusalCodes.QueryCorpusInvalid, FailureReason.InvalidArgument, "suffix: needs a pattern, such as suffix:ing|ed|s.");
        try { _ = For(pattern); }
        catch (QueryRefusalException e) { return e.Refusal; }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            return new Refusal(RefusalCodes.QueryCorpusInvalid, FailureReason.InvalidArgument,
                $"suffix:{pattern} is not a usable non-backtracking regular expression: {e.Message}");
        }
        return null;
    }

    /// <summary>
    /// The suffix of a form the column's pattern matches, starting on a segment boundary and never on a combining mark, or no value.
    /// <paramref name="segments"/> are the form's segments (graphemes of the segment file, else code points), so a mark is never keyed apart from its letter.
    /// </summary>
    public static IReadOnlyList<string> Values(string column, string form, IReadOnlyList<string> segments)
    {
        var whole = For(column[Prefix.Length..]);
        var text = PatternNormalization.Value(form);
        var start = 0;
        foreach (var segment in segments)
        {
            if (start >= text.Length) break;
            if (!StartsWithMark(segment) && whole.IsMatch(text.AsSpan(start))) return [text[start..]];
            start += segment.Length;
        }
        return [];
    }

    private static bool StartsWithMark(string segment) => segment.Length > 0 &&
        Rune.GetUnicodeCategory(Rune.GetRuneAt(segment, 0)) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    private static Regex For(string pattern)
    {
        if (pattern.Length > FormQuery.MaximumRegexLength) throw new ArgumentException($"The pattern is longer than {FormQuery.MaximumRegexLength} characters.");
        return Compiled.GetOrAdd(pattern, text =>
        {
            var normal = PatternNormalization.Pattern(text);
            _ = new Regex(normal, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
            return new Regex(@"\A(?:" + normal + @")\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
        });
    }
}
