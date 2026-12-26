using System.Globalization;
using SIL.Motif.Host.Output;

namespace SIL.Motif.Host.Assess;

/// <summary>
/// Compares live parse progress with the run's configured time limit and raises at most one early warning
/// when the projected remaining time clearly exceeds the remaining budget.
/// </summary>
internal sealed class ParseBudgetPaceWarning
{
    internal const int DefaultMinimumWords = 20;
    internal static readonly TimeSpan DefaultMinimumElapsed = TimeSpan.FromSeconds(10);
    internal const double DefaultMargin = 1.15;
    internal const double SuggestionSafetyFactor = 1.25;
    private const int LongestSuggestedSeconds = 24 * 60 * 60;

    private readonly TimeSpan _limit;
    private readonly TimeProvider _clock;
    private readonly long _createdAt;
    private readonly TimeSpan _elapsedBeforeStart;
    private readonly Func<TimeSpan>? _excludedWait;
    private readonly TimeSpan _waitAtStart;
    private readonly string _retryCommand;
    private readonly int _minimumWords;
    private readonly TimeSpan _minimumElapsed;
    private readonly double _margin;
    private readonly object _gate = new();

    private long? _parseStarted;
    private TimeSpan _waitAtParseStart;
    private int _baselineCompleted;
    private int _warned;

    internal ParseBudgetPaceWarning(
        TimeSpan limit,
        TimeProvider clock,
        TimeSpan elapsedBeforeStart = default,
        string retryCommand = "motif trial --max-seconds",
        int minimumWords = DefaultMinimumWords,
        TimeSpan? minimumElapsed = null,
        double margin = DefaultMargin,
        Func<TimeSpan>? excludedWait = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _limit = limit;
        _clock = clock;
        _createdAt = clock.GetTimestamp();
        _elapsedBeforeStart = elapsedBeforeStart < TimeSpan.Zero ? TimeSpan.Zero : elapsedBeforeStart;
        _excludedWait = excludedWait;
        _waitAtStart = ClampNonNegative(excludedWait?.Invoke() ?? TimeSpan.Zero);
        _retryCommand = retryCommand;
        _minimumWords = Math.Max(1, minimumWords);
        _minimumElapsed = minimumElapsed ?? DefaultMinimumElapsed;
        _margin = margin < 1.0 ? 1.0 : margin;
    }

    /// <summary>
    /// Records live progress using the configured <see cref="TimeProvider"/> and returns a warning message
    /// at most once per run when pace projects exceeding the remaining budget.
    /// </summary>
    internal string? Observe(int completed, int total)
    {
        if (Volatile.Read(ref _warned) != 0) return null;
        if (total <= 0 || completed < 0) return null;

        TimeSpan parsingElapsed;
        TimeSpan totalElapsed;
        int baseline;
        lock (_gate)
        {
            if (_warned != 0) return null;
            var now = _clock.GetTimestamp();
            var currentWait = ClampNonNegative(_excludedWait?.Invoke() ?? TimeSpan.Zero);
            if (_parseStarted is null)
            {
                _parseStarted = now;
                _waitAtParseStart = currentWait;
                _baselineCompleted = completed;
                return null;
            }
            baseline = _baselineCompleted;
            var waitSinceParse = ClampNonNegative(currentWait - _waitAtParseStart);
            var waitSinceStart = ClampNonNegative(currentWait - _waitAtStart);
            parsingElapsed = ClampNonNegative(_clock.GetElapsedTime(_parseStarted.Value, now) - waitSinceParse);
            totalElapsed = _elapsedBeforeStart + ClampNonNegative(_clock.GetElapsedTime(_createdAt, now) - waitSinceStart);
        }

        var message = Evaluate(
            _limit, completed, total, parsingElapsed, totalElapsed, baseline,
            _retryCommand, _minimumWords, _minimumElapsed, _margin);
        if (message is null) return null;
        return Interlocked.CompareExchange(ref _warned, 1, 0) == 0 ? message : null;
    }

    /// <summary>
    /// Raises <see cref="InvocationOutput.Notice"/> with <see cref="NoticeKinds.Warning"/> if <see cref="Observe"/>
    /// triggers for this progress update.
    /// </summary>
    internal bool ObserveAndNotice(int completed, int total)
    {
        if (Observe(completed, total) is not { } message) return false;
        InvocationOutput.Notice(NoticeKinds.Warning, message);
        return true;
    }

    /// <summary>
    /// Evaluates whether the current measured pace will miss <paramref name="limit"/> with the given margin.
    /// </summary>
    internal static string? Evaluate(
        TimeSpan limit,
        int completed,
        int total,
        TimeSpan parsingElapsed,
        TimeSpan totalElapsed,
        int resumed = 0,
        string retryCommand = "motif trial --max-seconds",
        int minimumWords = DefaultMinimumWords,
        TimeSpan? minimumElapsed = null,
        double margin = DefaultMargin)
    {
        if (limit <= TimeSpan.Zero || total <= 0) return null;
        var wordsRemaining = total - completed;
        if (wordsRemaining <= 0) return null;
        var measuredWords = completed - resumed;
        var requiredWords = Math.Max(1, minimumWords);
        var requiredElapsed = minimumElapsed ?? DefaultMinimumElapsed;
        if (measuredWords < requiredWords || parsingElapsed <= TimeSpan.Zero || parsingElapsed < requiredElapsed)
            return null;

        var remainingBudgetSeconds = limit.TotalSeconds - totalElapsed.TotalSeconds;
        if (remainingBudgetSeconds <= 0) return null;

        var secondsPerWord = parsingElapsed.TotalSeconds / measuredWords;
        var projectedRemainingSeconds = wordsRemaining * secondsPerWord;
        var effectiveMargin = margin < 1.0 ? 1.0 : margin;
        if (projectedRemainingSeconds <= remainingBudgetSeconds * effectiveMargin) return null;

        var rateWordsPerSecond = measuredWords / parsingElapsed.TotalSeconds;
        var projectedTotalSeconds = totalElapsed.TotalSeconds + projectedRemainingSeconds;
        var suggestedSeconds = Math.Ceiling(projectedTotalSeconds * SuggestionSafetyFactor / 300) * 300;
        var guidance = suggestedSeconds > LongestSuggestedSeconds
            ? "The projected run exceeds 24 hours: parse fewer words or inspect slow rules."
            : string.Create(CultureInfo.InvariantCulture,
                $"Run again with `{retryCommand} {suggestedSeconds:0}` or inspect slow rules.");

        return string.Create(CultureInfo.InvariantCulture,
            $"warning: At the current pace ({rateWordsPerSecond:0.##} words/s; {completed} done, {wordsRemaining} remaining), " +
            $"this run is projected to take ~{projectedTotalSeconds:0}s against a {limit.TotalSeconds:0}s limit. ") +
            guidance;
    }

    private static TimeSpan ClampNonNegative(TimeSpan value) => value > TimeSpan.Zero ? value : TimeSpan.Zero;
}
