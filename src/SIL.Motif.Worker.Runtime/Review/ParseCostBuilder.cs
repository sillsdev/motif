using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>Builds the per-word parser work change a Trial report carries beside its percentage.</summary>
internal static class ParseCostBuilder
{
    private const string WorkLimitReason = "work-limit";

    /// <summary>Reads each required word's before and after work, the words past half the limit and the totals.</summary>
    internal static ParseCostSummary Build(FrozenReviewInputs inputs,
        IReadOnlyDictionary<string, TrialReviewObservation> before, IReadOnlyDictionary<string, TrialReviewObservation> after,
        ReviewWorkInputs work)
    {
        // Each side's percentages are against the limit its own run ran under, so a looser Trial limit keeps the guard.
        var beforeCap = work.BeforeScope.WorkCap is > 0 ? work.BeforeScope.WorkCap : null;
        var cap = work.AfterScope.WorkCap is > 0 ? work.AfterScope.WorkCap : null;
        var cases = inputs.Cases.ToDictionary(item => item.CaseKey, StringComparer.Ordinal);
        var old = work.Before.ToDictionary(item => item.CaseKey, StringComparer.Ordinal);
        var current = work.After.ToDictionary(item => item.CaseKey, StringComparer.Ordinal);
        double? Percent(long? side, long? limit) => limit is { } l && side is { } used ? 100.0 * used / l : null;
        bool Limited(IReadOnlyDictionary<string, TrialReviewObservation> side, string key, long? value, long? sideCap) =>
            side.TryGetValue(key, out var observation) && observation.StopReasons.Contains(WorkLimitReason) ||
            sideCap is { } limit && value >= limit;
        var identity = new ReviewWordIdentity(inputs.Cases.Select(item => (item.Word, item.WritingSystemId)));
        var measured = new List<(ReviewPlannedCase Item, long? Before, long? After, bool Limit, bool Over)>();
        foreach (var key in work.RequiredCases)
        {
            if (!cases.TryGetValue(key, out var item)) continue;
            var beforeWork = old.GetValueOrDefault(key)?.Work is >= 0 and var b ? b : (long?)null;
            var afterWork = current.GetValueOrDefault(key)?.Work is >= 0 and var a ? a : (long?)null;
            measured.Add((item, beforeWork, afterWork, Limited(after, key, afterWork, cap),
                cap is { } half && afterWork is { } used && (decimal)used * 2 > half));
        }
        var rows = new List<ParseCostRow>();
        decimal sumBefore = 0, sumAfter = 0;
        int paired = 0, increased = 0, over = 0, atLimit = 0, notRecorded = 0;
        // A word's heaviest case stands for it, so no case at the limit is left out of the count.
        foreach (var word in measured.GroupBy(one => identity.Of(one.Item.Word, one.Item.WritingSystemId), StringComparer.Ordinal))
        {
            var (item, beforeWork, afterWork, isLimit, isOver) = word.OrderByDescending(one => one.Limit)
                .ThenByDescending(one => one.Over).ThenByDescending(one => one.Before is not null && one.After is not null)
                .ThenByDescending(one => one.After).First();
            if (afterWork is not null && beforeWork is null) notRecorded++;
            if (beforeWork is { } x && afterWork is { } y)
            {
                paired++;
                sumBefore += x;
                sumAfter += y;
                if (y > x) increased++;
            }
            if (isOver) over++;
            if (isLimit) atLimit++;
            var increase = beforeWork is { } was && afterWork is { } now ? now - was : (long?)null;
            if (increase is > 0 || isOver || isLimit)
                rows.Add(new ParseCostRow(item.Word, beforeWork, afterWork, increase, Percent(beforeWork, beforeCap), Percent(afterWork, cap),
                    isLimit, Limited(before, item.CaseKey, beforeWork, beforeCap), isOver));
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
        return new ParseCostSummary(beforeCap, cap, kept, (long)Math.Min(sumBefore, long.MaxValue), (long)Math.Min(sumAfter, long.MaxValue),
            paired, increased, over, atLimit, notRecorded)
        {
            TruncatedAtLimit = Math.Max(0, limited.Length - ParseCostSummary.StoredHeavyRows),
            TruncatedOverHalf = Math.Max(0, halfOnly.Length - ParseCostSummary.StoredHeavyRows),
            TruncatedIncreases = Math.Max(0, rest.Length - ParseCostSummary.StoredIncreaseRows),
        };
    }
}
