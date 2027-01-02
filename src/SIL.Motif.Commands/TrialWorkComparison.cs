using SIL.Motif.Contract.Responses;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker.Runtime.Review;

namespace SIL.Motif.Commands;

/// <summary>Compares completed per-word parser work on the Trial's word list.</summary>
public static class TrialWorkComparison
{
    /// <summary>Compares Assessments only when their parser and deterministic limits match.</summary>
    public static TrialWork Compare(AssessmentRecord? baseline, AssessmentRecord trial) =>
        Compare(baseline, trial, baseline?.BaselineToken == trial.BaselineToken);

    internal static TrialWork Compare(AssessmentRecord? baseline, AssessmentRecord trial, bool sameBaseline)
    {
        return Compare(AreCompatible(baseline, trial, sameBaseline) ? baseline!.Words ?? [] : [], trial.Words ?? [],
            trial.RunElapsedMs) with
        {
            PerWordParserWorkLimit = trial.Invocation?.PerWordParserWorkLimit,
        };
    }

    /// <summary>Whether two recorded Assessments identify the same parser and comparison settings.</summary>
    public static bool AreCompatible(AssessmentRecord? baseline, AssessmentRecord trial) =>
        AreCompatible(baseline, trial, baseline?.BaselineToken == trial.BaselineToken);

    internal static bool AreCompatible(AssessmentRecord? baseline, AssessmentRecord trial, bool sameBaseline) =>
        AreHeadersCompatible(baseline, trial, sameBaseline) &&
        TimeLimitsAgree(baseline!.Invocation!.PerWordTimeoutMs, trial.Invocation!.PerWordTimeoutMs, baseline.Words ?? []);

    internal static bool AreHeadersCompatible(AssessmentRecord? baseline, AssessmentRecord trial, bool sameBaseline)
    {
        var before = baseline?.Invocation;
        var after = trial.Invocation;
        return baseline is not null && baseline.Assessor == trial.Assessor &&
            sameBaseline && before is not null && after is not null &&
            !string.IsNullOrWhiteSpace(before.ExecutableBytesSha256) &&
            before.ExecutableBytesSha256 == after.ExecutableBytesSha256 &&
            before.PerWordParserWorkLimit == after.PerWordParserWorkLimit &&
            baseline.TokeniserName == trial.TokeniserName && baseline.TokeniserVersion == trial.TokeniserVersion &&
            trial.Selection.Words.ToHashSet(StringComparer.Ordinal)
                .SetEquals((trial.Words ?? []).Select(word => word.Word));
    }

    private static bool TimeLimitsAgree(int? before, int? after, IReadOnlyList<AssessedWord> beforeWords) =>
        ParserTimeLimitRule.Shortens(before, after)
            ? beforeWords.All(word => !ParseEnding.Of(word.Outcome, word.Morphology).Stopped &&
                ParserTimeLimitRule.WordFits(before, after, word.ElapsedMs))
            : ParserTimeLimitRule.StoredServes(before, after, beforeWords);

    /// <summary>Returns unknown totals if any requested word lacks complete, comparable evidence.</summary>
    /// <remarks><paramref name="trialRunMs"/> is the Trial run's stored total, for a Trial that did not keep every word's time.</remarks>
    public static TrialWork Compare(IReadOnlyList<AssessedWord> baseline, IReadOnlyList<AssessedWord> trial,
        long? trialRunMs = null)
    {
        var before = baseline.ToDictionary(word => word.Word, StringComparer.Ordinal);
        var stops = trial.Select(word => (word.Word, Limit: ParseEnding.Of(word.Outcome, word.Morphology).StoppedBy)).ToArray();
        var workWords = stops.Where(stop => stop.Limit is ParseEnding.Work or ParseEnding.Memory or ParseEnding.Both
            or ParseEnding.Depth).Select(stop => stop.Word).ToArray();
        var timeWords = stops.Where(stop => stop.Limit is ParseEnding.Time).Select(stop => stop.Word).ToArray();
        var workStops = workWords.Length;
        var timeStops = timeWords.Length;
        var pairs = trial.Select(word => (After: word, Before: before.GetValueOrDefault(word.Word))).ToArray();
        // Time is secondary and only comparable over the same words; it never decides the work comparison.
        var beforeTime = pairs.Select(pair => pair.Before is null ? null : TimingAggregation.WordTimeMs(pair.Before)).ToArray();
        var afterTotal = TimingAggregation.TotalTimeMs(trial, trialRunMs);
        var timed = pairs.Length > 0 && beforeTime.All(time => time is not null) && afterTotal is not null &&
            trial.All(word => word.ElapsedMs is not null || word.TimeNotKept);
        TrialWork WithStops(TrialWork result) => result with
        {
            WorkLimitWords = workWords,
            TimeSafetyNetWords = timeWords,
            BaselineTimeMs = timed ? beforeTime.Sum(time => time!.Value) : null,
            TrialTimeMs = timed ? afterTotal : null,
        };
        if (pairs.Length == 0 || pairs.Any(pair => pair.Before is null ||
                pair.Before.IsIncomplete || pair.After.IsIncomplete ||
                ParseEnding.Of(pair.Before.Outcome, pair.Before.Morphology).Stopped ||
                ParseEnding.Of(pair.After.Outcome, pair.After.Morphology).Stopped ||
                pair.Before.Outcome is "skipped" || pair.After.Outcome is "skipped" ||
                pair.Before.ParserWork is null or < 0 || pair.After.ParserWork is null or < 0))
            return WithStops(new TrialWork(trial.Count, null, null, null, [], workStops, timeStops));

        decimal oldTotal = pairs.Sum(pair => (decimal)pair.Before!.ParserWork!.Value);
        decimal newTotal = pairs.Sum(pair => (decimal)pair.After.ParserWork!.Value);
        if (oldTotal > long.MaxValue || newTotal > long.MaxValue)
            return WithStops(new TrialWork(trial.Count, null, null, null, [], workStops, timeStops));
        var increased = pairs.Where(pair => pair.Before!.ParserWork > 0 &&
                (decimal)pair.After.ParserWork!.Value > (decimal)pair.Before.ParserWork.Value * 1.05m)
            .Select(pair => new TrialWorkIncrease(pair.After.Word, pair.Before!.ParserWork!.Value,
                pair.After.ParserWork!.Value, (double)(100m * (pair.After.ParserWork.Value - (decimal)pair.Before.ParserWork.Value) /
                    pair.Before.ParserWork.Value)))
            .OrderByDescending(word => word.PercentMore).ThenBy(word => word.Word, StringComparer.Ordinal).Take(5).ToArray();
        return WithStops(new TrialWork(trial.Count, (long)oldTotal, (long)newTotal,
            PercentChange(oldTotal, newTotal), increased, workStops, timeStops));
    }

    /// <summary>The percent change from <paramref name="before"/> to <paramref name="after"/>, or null when it has none.</summary>
    internal static double? PercentChange(decimal before, decimal after) =>
        before > 0 ? (double)(100m * (after - before) / before) : null;
}
