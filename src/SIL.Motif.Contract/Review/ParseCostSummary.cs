using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Review;

/// <summary>One word whose parser work rose, passed half its work limit, or hit it, with both sides' work.</summary>
/// <param name="Word">The word.</param>
/// <param name="BeforeWork">The work the Baseline spent on the word, or null when its before side did not record one.</param>
/// <param name="AfterWork">The work the Trial spent on the word, or null when the after side did not record one.</param>
/// <param name="Increase">After minus before, or null when either side is not recorded.</param>
/// <param name="BeforePercentOfCap">The before work as a percentage of the work limit; null with no limit or no work.</param>
/// <param name="AfterPercentOfCap">The after work as a percentage of the work limit; null with no limit or no work.</param>
/// <param name="AtLimit">Whether the Trial's search for the word stopped at the work limit.</param>
/// <param name="BeforeAtLimit">Whether the Baseline's search for the word stopped at the work limit.</param>
/// <param name="OverHalfCap">Whether the Trial's work is past 50% of the work limit.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ParseCostRow(
    [property: JsonRequired] string Word,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? BeforeWork,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? AfterWork,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Increase,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? BeforePercentOfCap,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? AfterPercentOfCap,
    [property: JsonRequired] bool AtLimit,
    [property: JsonRequired] bool BeforeAtLimit,
    [property: JsonRequired] bool OverHalfCap);

/// <summary>
/// The per-word parser work change over a Trial's measured words: the words whose work rose most, every word past
/// half the work limit, and totals. The rows are a bounded list; the totals cover every measured word.
/// </summary>
/// <param name="BeforeWorkCap">The per-word work limit the Baseline ran under, or null for none or a mixed limit.</param>
/// <param name="AfterWorkCap">The per-word work limit the Trial ran under, or null for none or a mixed limit.</param>
/// <param name="Rows">The listed words, the largest increases first; every word past 50% of the limit is listed.</param>
/// <param name="SumBefore">The before work over the words that recorded work on both sides.</param>
/// <param name="SumAfter">The after work over the same words.</param>
/// <param name="PairedWords">How many words recorded work on both sides.</param>
/// <param name="WordsWithIncrease">How many paired words took more work.</param>
/// <param name="WordsOver50Percent">How many measured words are past 50% of the limit on the after side.</param>
/// <param name="WordsAtLimit">How many measured words stopped at the work limit on the after side.</param>
/// <param name="WordsBeforeCostNotRecorded">How many measured words have an after cost but no before cost.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ParseCostSummary(
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? BeforeWorkCap,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? AfterWorkCap,
    [property: JsonRequired] IReadOnlyList<ParseCostRow> Rows,
    [property: JsonRequired] long SumBefore,
    [property: JsonRequired] long SumAfter,
    [property: JsonRequired] int PairedWords,
    [property: JsonRequired] int WordsWithIncrease,
    [property: JsonRequired] int WordsOver50Percent,
    [property: JsonRequired] int WordsAtLimit,
    [property: JsonRequired] int WordsBeforeCostNotRecorded)
{
    /// <summary>Words at the limit that the saved report left out for size; they are still counted in <see cref="WordsAtLimit"/>.</summary>
    [JsonRequired] public int TruncatedAtLimit { get; init; }

    /// <summary>Words past half the limit, not at it, left out for size; still counted in <see cref="WordsOver50Percent"/>.</summary>
    [JsonRequired] public int TruncatedOverHalf { get; init; }

    /// <summary>Increase rows left out for size; still counted in <see cref="WordsWithIncrease"/>.</summary>
    [JsonRequired] public int TruncatedIncreases { get; init; }

    /// <summary>How many rows a report keeps of the words at the limit, and of those past half it, each.</summary>
    public const int StoredHeavyRows = 500;

    /// <summary>How many increase rows a report keeps, whatever <c>--cost-top</c> later asks for.</summary>
    public const int StoredIncreaseRows = 200;

    /// <summary>The default number of increase rows shown.</summary>
    public const int DefaultTop = 20;

    /// <summary>
    /// The summary with only the <paramref name="top"/> largest increases, plus every word past half the limit or at it.
    /// </summary>
    public ParseCostSummary WithTop(int top)
    {
        var increases = 0;
        var kept = new List<ParseCostRow>();
        foreach (var row in Rows)
        {
            if (row.OverHalfCap || row.AtLimit || row.Increase is > 0 && ++increases <= top) kept.Add(row);
        }
        return this with { Rows = kept };
    }
}
