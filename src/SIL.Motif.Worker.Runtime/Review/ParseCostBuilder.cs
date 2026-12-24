using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>Builds the per-word parser work a Trial report lists beside its sum.</summary>
internal static class ParseCostBuilder
{
    /// <summary>
    /// Lists the words that took more work, reached the limit or passed half of it. The totals are
    /// <paramref name="change"/>'s.
    /// </summary>
    internal static ParseCostSummary Build(ParserWorkChange change,
        IReadOnlyDictionary<(string? WritingSystemId, string Word), (ParserWorkSum.Side? Before, ParserWorkSum.Side? After)> words,
        long? beforeCap, long? cap)
    {
        // Each side's percentages are against the limit its own run ran under, so a looser Trial limit keeps the guard.
        double? Percent(long? side, long? limit) => limit is { } l && side is { } used ? 100.0 * used / l : null;
        bool Limited(ParserWorkSum.Side? side, long? sideCap) =>
            side is { AtLimit: true } || sideCap is { } limit && side?.Work >= limit;
        var rows = new List<ParseCostRow>();
        var notRecorded = 0;
        // A word's heaviest writing system stands for it, so no word at the limit is left out of the count.
        foreach (var word in words.GroupBy(pair => pair.Key.Word, StringComparer.Ordinal))
        {
            var (old, now) = word.Select(pair => pair.Value).OrderByDescending(one => Limited(one.After, cap))
                .ThenByDescending(one => one.After?.Work).First();
            var beforeWork = old?.Work;
            var afterWork = now?.Work;
            if (afterWork is not null && beforeWork is null) notRecorded++;
            var isLimit = Limited(now, cap);
            var isOver = cap is { } half && afterWork is { } used && (decimal)used * 2 > half;
            // A stopped search's work is not the word's cost, so it gives no increase.
            var increase = old is { Stopped: false } && now is { Stopped: false } ? afterWork - beforeWork : null;
            if (increase is > 0 || isOver || isLimit)
                rows.Add(new ParseCostRow(word.Key, beforeWork, afterWork, increase, Percent(beforeWork, beforeCap),
                    Percent(afterWork, cap), isLimit, Limited(old, beforeCap), isOver));
        }
        var limited = rows.Where(row => row.AtLimit).OrderByDescending(row => row.AfterWork).ThenBy(row => row.Word, StringComparer.Ordinal).ToArray();
        var halfOnly = rows.Where(row => row.OverHalfCap && !row.AtLimit)
            .OrderByDescending(row => row.AfterWork).ThenBy(row => row.Word, StringComparer.Ordinal).ToArray();
        var rest = rows.Where(row => !row.OverHalfCap && !row.AtLimit)
            .OrderByDescending(row => row.Increase).ThenBy(row => row.Word, StringComparer.Ordinal).ToArray();
        var kept = limited.Take(ParseCostSummary.StoredHeavyRows).Concat(halfOnly.Take(ParseCostSummary.StoredHeavyRows))
            .Concat(rest.Take(ParseCostSummary.StoredIncreaseRows))
            .OrderByDescending(row => row.Increase ?? long.MinValue).ThenByDescending(row => row.AfterWork ?? 0)
            .ThenBy(row => row.Word, StringComparer.Ordinal).ToArray();
        return new ParseCostSummary(beforeCap, cap, kept, change.WorkBefore, change.WorkAfter, change.WordsCompared,
            change.WordsWithIncrease, rows.Count(row => row.OverHalfCap), limited.Length, notRecorded)
        {
            TruncatedAtLimit = Math.Max(0, limited.Length - ParseCostSummary.StoredHeavyRows),
            TruncatedOverHalf = Math.Max(0, halfOnly.Length - ParseCostSummary.StoredHeavyRows),
            TruncatedIncreases = Math.Max(0, rest.Length - ParseCostSummary.StoredIncreaseRows),
        };
    }
}
