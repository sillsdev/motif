using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>Pure summaries of the per-word parse time and parser work an Assessment stored.</summary>
public static class TimingAggregation
{
    /// <summary>
    /// Builds median, nearest-rank 95th percentile, and the requested slowest words. Every time figure is null when a
    /// word's time was not kept.
    /// </summary>
    public static OverviewTiming SummarizeWords(IEnumerable<AssessedWord> words, int top = 3)
    {
        ArgumentNullException.ThrowIfNull(words);
        if (top < 0) throw new ArgumentOutOfRangeException(nameof(top));
        var materialized = words.ToArray();
        var timed = materialized.Select(word => (Word: word, TimeMs: WordTimeMs(word)))
            .Where(item => item.TimeMs is not null).ToArray();
        var durations = timed.Select(item => item.TimeMs!.Value).Order().ToArray();
        var median = durations.Length switch
        {
            0 => (double?)null,
            var length when length % 2 == 1 => durations[length / 2],
            var length => (durations[length / 2 - 1] + durations[length / 2]) / 2d,
        };
        double? percentile95 = durations.Length == 0
            ? null
            : durations[Math.Max(0, (int)Math.Ceiling(durations.Length * 0.95) - 1)];
        var slowest = SelectSlowestWords(materialized, top)
            .Select(word => new SlowWordTiming(word.Word, WordTimeMs(word)!.Value) { ParserWork = WorkOf(word) }).ToArray();
        var parserWorkLimited = materialized.Count(word => ParseEnding.Of(word.Outcome, word.Morphology).HitWorkLimit);
        var partial = materialized.Any(word => word.TimeNotKept);
        return new OverviewTiming(partial ? null : median, partial ? null : percentile95, partial ? null : slowest,
            parserWorkLimited)
        {
            MeasuredWordCount = partial ? null : durations.Length,
            TotalWordTimeMs = partial ? null : durations.Sum(),
            Work = SummarizeWork(materialized.Select(WorkOf)),
        };
    }

    /// <summary>
    /// A word's parser work, or null for a skipped word: it was never searched, so any stored count is not work
    /// that was measured and must not enter a total, median or share.
    /// </summary>
    public static long? WorkOf(AssessedWord word) => word.Outcome == "skipped" ? null : word.ParserWork;

    /// <summary>Adds up the work counts present and takes their per-word median and nearest-rank 95th percentile.</summary>
    public static WordWorkSummary SummarizeWork(IEnumerable<long?> parserWork)
    {
        ArgumentNullException.ThrowIfNull(parserWork);
        var counts = parserWork.OfType<long>().Order().ToArray();
        if (counts.Length == 0) return WordWorkSummary.None;
        var median = counts.Length % 2 == 1 ? counts[counts.Length / 2]
            : (counts[counts.Length / 2 - 1] + counts[counts.Length / 2]) / 2d;
        return new WordWorkSummary(counts.Length, counts.Sum(),
            median, counts[Math.Max(0, (int)Math.Ceiling(counts.Length * 0.95) - 1)]);
    }

    /// <summary>
    /// Returns the time-measured words with the most parser work first (words with no work count last), then by
    /// exact parse time, then by spelling.
    /// </summary>
    public static IReadOnlyList<AssessedWord> SelectSlowestWords(IEnumerable<AssessedWord> words, int top)
    {
        ArgumentNullException.ThrowIfNull(words);
        if (top < 0) throw new ArgumentOutOfRangeException(nameof(top));
        return words.Select(word => (Word: word, TimeMs: WordTimeMs(word)))
            .Where(item => item.TimeMs is not null)
            .OrderByDescending(item => WorkOf(item.Word) ?? -1)
            .ThenByDescending(item => item.TimeMs)
            .ThenBy(item => item.Word.Word, StringComparer.Ordinal)
            .Take(top).Select(item => item.Word).ToArray();
    }

    /// <summary>
    /// The recorded times added up. When a word's time was not kept, the run's stored total, or null without one: a
    /// sum of the times that were kept is never offered.
    /// </summary>
    public static double? TotalTimeMs(IReadOnlyList<AssessedWord> words, long? runMs) =>
        words.Any(word => word.TimeNotKept) ? runMs : words.Sum(word => word.ElapsedMs ?? 0d);

    /// <summary>A word's parse time in milliseconds, or null when none was recorded.</summary>
    public static double? WordTimeMs(AssessedWord word)
    {
        ArgumentNullException.ThrowIfNull(word);
        return word.ElapsedMs;
    }
}
