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
        return Compare(AreCompatible(baseline, trial, sameBaseline) ? baseline!.Words ?? [] : [], trial.Words ?? []) with
        {
            PerWordParserWorkLimit = trial.Invocation?.PerWordParserWorkLimit,
        };
    }

    /// <summary>Whether two recorded Assessments identify the same parser and comparison settings.</summary>
    public static bool AreCompatible(AssessmentRecord? baseline, AssessmentRecord trial) =>
        AreCompatible(baseline, trial, baseline?.BaselineToken == trial.BaselineToken);

    internal static bool AreCompatible(AssessmentRecord? baseline, AssessmentRecord trial, bool sameBaseline)
    {
        var before = baseline?.Invocation;
        var after = trial.Invocation;
        return baseline is not null && baseline.Assessor == trial.Assessor &&
            sameBaseline && before is not null && after is not null &&
            !string.IsNullOrWhiteSpace(before.ExecutableBytesSha256) &&
            before.ExecutableBytesSha256 == after.ExecutableBytesSha256 &&
            before.PerWordParserWorkLimit == after.PerWordParserWorkLimit &&
            ParserTimeLimitRule.StoredServes(before.PerWordTimeoutMs, after.PerWordTimeoutMs,
                (baseline.Words ?? []).All(word => !word.IsIncomplete)) &&
            baseline.TokeniserName == trial.TokeniserName && baseline.TokeniserVersion == trial.TokeniserVersion &&
            trial.Selection.Words.ToHashSet(StringComparer.Ordinal)
                .SetEquals((trial.Words ?? []).Select(word => word.Word));
    }

    /// <summary>Returns unknown totals if any requested word lacks complete, comparable evidence.</summary>
    public static TrialWork Compare(IReadOnlyList<AssessedWord> baseline, IReadOnlyList<AssessedWord> trial)
    {
        var before = baseline.ToDictionary(word => word.Word, StringComparer.Ordinal);
        var stops = trial.Select(word => (word.Word, Limit: StopLimit.From(word.Outcome, word.Morphology))).ToArray();
        var workWords = stops.Where(stop => stop.Limit is StopLimit.Work or StopLimit.Memory or StopLimit.Both).Select(stop => stop.Word).ToArray();
        var timeWords = stops.Where(stop => stop.Limit is StopLimit.Time).Select(stop => stop.Word).ToArray();
        var workStops = workWords.Length;
        var timeStops = timeWords.Length;
        var pairs = trial.Select(word => (After: word, Before: before.GetValueOrDefault(word.Word))).ToArray();
        // Time is secondary and only comparable over the same words; it never decides the work comparison.
        var beforeTime = pairs.Select(pair => pair.Before is null ? null : TimingAggregation.WordTimeMs(pair.Before)).ToArray();
        var afterTime = pairs.Select(pair => TimingAggregation.WordTimeMs(pair.After)).ToArray();
        var timed = pairs.Length > 0 && beforeTime.All(time => time is not null) && afterTime.All(time => time is not null);
        TrialWork WithStops(TrialWork result) => result with
        {
            WorkLimitWords = workWords,
            TimeSafetyNetWords = timeWords,
            BaselineTimeMs = timed ? beforeTime.Sum(time => time!.Value) : null,
            TrialTimeMs = timed ? afterTime.Sum(time => time!.Value) : null,
        };
        if (pairs.Length == 0 || pairs.Any(pair => pair.Before is null ||
                pair.Before.IsIncomplete || pair.After.IsIncomplete ||
                StopLimit.From(pair.Before.Outcome, pair.Before.Morphology) is not null ||
                StopLimit.From(pair.After.Outcome, pair.After.Morphology) is not null ||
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
            ReviewWorkComparison.PercentChange(oldTotal, newTotal), increased, workStops, timeStops));
    }
}
