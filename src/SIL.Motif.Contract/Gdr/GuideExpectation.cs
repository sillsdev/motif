using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;

namespace SIL.Motif.Contract.Gdr;

/// <summary>
/// One <c>expect</c> line of a <c>motif-query</c> block: a count bound and, after <c>where</c>, a query v2 predicate that narrows
/// the block's rows before they are counted (<c>none where form ~ "x"</c>). A block may carry several, each its own assertion.
/// </summary>
/// <param name="Bound">The count the rows must have.</param>
/// <param name="Where">The predicate text, or null when the whole answer is counted.</param>
/// <param name="Text">The line as written, trimmed.</param>
public sealed record GuideExpectation(GuideExpectedCount Bound, string? Where, string Text)
{
    private static readonly System.Text.RegularExpressions.Regex WhereWord = new(@"\swhere(?=\s|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <inheritdoc/>
    public override string ToString() => Text;

    /// <summary>Reads an <c>expect</c> value; <paramref name="problem"/> says what is wrong when it is not one.</summary>
    public static bool TryParse(string text, out GuideExpectation? expectation, out string? problem)
    {
        expectation = null;
        problem = null;
        text = text.Trim();
        var parts = WhereWord.Split(text, 2);
        if (!GuideExpectedCount.TryParse(parts[0], out var bound) || bound is null)
        {
            problem = "expect is none, a count (127, exactly 127), a range (100..150) or a bound (at least 1, at most 5, >=1, >1, <=5, <5), optionally followed by where and a query predicate.";
            return false;
        }
        string? where = null;
        if (parts.Length == 2)
        {
            where = parts[1].Trim();
            Refusal? refusal = null;
            if (where.Length == 0 || !QueryExprText.TryParse(where, out _, out refusal))
            {
                problem = "the predicate after where is not a query expression" + (refusal is null ? "." : ": " + refusal.Message);
                return false;
            }
        }
        expectation = new GuideExpectation(bound, where, text);
        return true;
    }

    /// <summary>
    /// The run line with <paramref name="predicate"/> added to its where, so the same evaluator that ran the block counts only the rows the
    /// predicate keeps; null when the line cannot take one (it is not a corpus line, or a token cannot be quoted).
    /// </summary>
    public static string? NarrowedRun(string run, string predicate)
    {
        if (!QueryRunLine.TryTokenize(run, out var tokens, out _)) return null;
        var list = tokens.ToList();
        var at = list.IndexOf("--where");
        if (at >= 0 && at + 1 < list.Count) list[at + 1] = "(" + list[at + 1] + ") and (" + predicate + ")";
        else
        {
            var forms = list.IndexOf("where");
            if (forms >= 1 && forms + 1 < list.Count && list[forms - 1] == "forms") list[forms + 1] = "(" + list[forms + 1] + ") and (" + predicate + ")";
            else list.AddRange(["where", predicate]);
        }
        var quoted = new List<string>();
        foreach (var token in list)
        {
            if (!token.Contains('\'')) quoted.Add("'" + token + "'");
            else if (token.All(c => c is not ('"' or '$' or '`' or '\\') && !char.IsControl(c))) quoted.Add("\"" + token + "\"");
            else return null;
        }
        return string.Join(' ', quoted);
    }
}
