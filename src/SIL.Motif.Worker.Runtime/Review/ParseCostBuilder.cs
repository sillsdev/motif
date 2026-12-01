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
        var cap = work.AfterScope.WorkCap is > 0 && work.AfterScope.WorkCap == work.BeforeScope.WorkCap
            ? work.AfterScope.WorkCap : null;
        var cases = inputs.Cases.ToDictionary(item => item.CaseKey, StringComparer.Ordinal);
        var old = work.Before.ToDictionary(item => item.CaseKey, StringComparer.Ordinal);
        var current = work.After.ToDictionary(item => item.CaseKey, StringComparer.Ordinal);
        double? Percent(long? value) => cap is { } limit && value is { } work ? 100.0 * work / limit : null;
        bool Limited(IReadOnlyDictionary<string, TrialReviewObservation> side, string key, long? value) =>
            side.TryGetValue(key, out var observation) && observation.StopReasons.Contains(WorkLimitReason) ||
            cap is { } limit && value >= limit;
        var rows = new List<ParseCostRow>();
        decimal sumBefore = 0, sumAfter = 0;
        int paired = 0, increased = 0, over = 0, atLimit = 0, notRecorded = 0;
        foreach (var key in work.RequiredCases)
        {
            if (!cases.TryGetValue(key, out var item)) continue;
            var beforeWork = old.GetValueOrDefault(key)?.Work is >= 0 and var b ? b : (long?)null;
            var afterWork = current.GetValueOrDefault(key)?.Work is >= 0 and var a ? a : (long?)null;
            var isLimit = Limited(after, key, afterWork);
            var isOver = cap is { } half && afterWork is { } used && (decimal)used * 2 > half;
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
                rows.Add(new ParseCostRow(item.Word, beforeWork, afterWork, increase, Percent(beforeWork), Percent(afterWork),
                    isLimit, Limited(before, key, beforeWork), isOver));
        }
        var kept = rows.Where(row => row.OverHalfCap || row.AtLimit)
            .Concat(rows.Where(row => !row.OverHalfCap && !row.AtLimit)
                .OrderByDescending(row => row.Increase).Take(ParseCostSummary.StoredIncreaseRows))
            .OrderByDescending(row => row.Increase ?? long.MinValue).ThenByDescending(row => row.AfterWork ?? 0)
            .ThenBy(row => row.Word, StringComparer.Ordinal).ToArray();
        return new ParseCostSummary(cap, kept, (long)Math.Min(sumBefore, long.MaxValue), (long)Math.Min(sumAfter, long.MaxValue),
            paired, increased, over, atLimit, notRecorded);
    }
}
