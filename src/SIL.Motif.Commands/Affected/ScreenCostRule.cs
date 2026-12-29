using System.Globalization;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Affected;

/// <summary>The figures of the project's newest screen for one class of change, as its Trials recorded them.</summary>
/// <param name="Seconds">The seconds both sides took.</param>
/// <param name="Share">The share of the words the screen left in the set; null when it did not finish.</param>
/// <param name="Skips">The Trials since then that parsed everything because of these figures.</param>
internal sealed record RecordedScreen(double Seconds, double? Share, int Skips = 0);

/// <summary>
/// The rule of <c>--scope auto</c>: a screen runs when the last one of its class took less than the parsing it saved on one
/// side, and is stopped at half of parsing every word once. Nothing is run to find out. Both times are wall time on
/// <see cref="ScreenThreads"/> threads, with waits for a parser slot left out.
/// </summary>
internal static class ScreenCostRule
{
    /// <summary>The share of the parse cost at which a screen is stopped.</summary>
    internal const double Share = 0.5;

    /// <summary>The Trials that parse everything on one screen's figures before a screen is tried again.</summary>
    internal const int SkipsBeforeRetry = 5;

    /// <summary>The share of the words that stored times must cover before they speak for the rest.</summary>
    internal const double StoredCoverage = 0.1;

    // PanGloss screens on the logical CPUs, at most 8, unless told otherwise.
    internal static int ScreenThreads => Math.Min(Environment.ProcessorCount, 8);

    /// <summary>A change that marks only roots and affixes is lexical; any other mark makes it a grammar change.</summary>
    internal static string ClassOf(AffectedMarks marks) =>
        marks.Queries.SelectMany(query => query.Before.Concat(query.After))
            .All(item => item.Kind == MarkKinds.Wire(MarkKind.Root) || item.Kind == MarkKinds.Wire(MarkKind.Affix))
            ? TrialScreenCost.Lexical : TrialScreenCost.Grammar;

    /// <summary>Screens when the project's records say it pays, and otherwise says in one line why not.</summary>
    internal static MarkedScreenRun Run(ICostedScreenSource source, MarkedScreenInput input, MotifDatabase database,
        TrialLimits? limits, CancellationToken cancellationToken, Action<string>? notice = null)
    {
        var parse = source.ParserSha256 is { } sha
            ? StoredParse(new AssessmentRepository(database), input.Words, limits, sha)
            : null;
        return Run(source, input, parse, LastScreen(database, source.ParserVersion, ClassOf(input.Marks)), cancellationToken, notice);
    }

    /// <summary>As the overload that reads the store, with the full parse time and the last screen it gives.</summary>
    internal static MarkedScreenRun Run(IMarkedScreenSource source, MarkedScreenInput input, TimeSpan? parse, RecordedScreen? last,
        CancellationToken cancellationToken, Action<string>? notice = null)
    {
        double? parseSeconds = parse is { } time ? Math.Round(time.TotalSeconds, 1) : null;
        var markClass = ClassOf(input.Marks);
        var changes = markClass == TrialScreenCost.Lexical ? "word and affix changes" : "grammar changes";
        TrialScreenCost Cost(string decision, string line) =>
            new(decision, line, parseSeconds, last?.Seconds) { Class = markClass };

        MarkedScreenRun Skip(TrialScreenCost cost) =>
            new([], [], AffectedFallbacks.ScreenSkippedCost, "none (cost)", 0) { Cost = cost };

        if (parse is not { } full)
            return Skip(Cost(TrialScreenCost.Skipped, "No screen: this project has no recorded parse times to judge its cost by."));

        var cap = full * Share;
        var parsing = $"parsing everything takes about {Seconds(full.TotalSeconds)}";
        double? saved = last?.Share is { } share ? full.TotalSeconds * (1 - share) : null;
        var paid = last is not null && saved is { } gain && last.Seconds < gain && last.Seconds < cap.TotalSeconds;
        var outcome = last is null ? "" : saved is { } worth
            ? $"took {Seconds(last.Seconds)} and saved {Seconds(worth)}"
            : $"did not finish in {Seconds(last.Seconds)}";
        if (last is not null && !paid && last.Skips < SkipsBeforeRetry)
        {
            var left = SkipsBeforeRetry - last.Skips - 1;
            var again = left == 0 ? "the next one tries again" : $"tried again after {left} more {(left == 1 ? "Trial" : "Trials")}";
            // A screen that paid back its own time but not under the limit is named by the limit.
            var over = saved > last.Seconds ? $", over the limit of {Seconds(cap.TotalSeconds)} (half the parse cost)" : "";
            return Skip(Cost(TrialScreenCost.Skipped, $"Parsed everything: the last look-up for {changes} {outcome}{over}; {again}.")
                with { Share = last.Share, Skips = last.Skips + 1 });
        }

        var screen = source.Screen(input with { CostCap = cap }, notice ?? (_ => { }), cancellationToken);
        if (ScreenRecords.Failed(screen.WholeCorpusReason))
        {
            var stands = last is null ? "no screen figure is recorded" : "the figures of earlier Trials stand";
            return screen with
            {
                Cost = Cost(TrialScreenCost.Screened,
                    $"Screen failed ({screen.WholeCorpusReason}), so every word is parsed; {stands}."),
            };
        }
        return screen with
        {
            Cost = screen.WholeCorpusReason == AffectedFallbacks.ScreenStoppedCost
                ? Cost(TrialScreenCost.Stopped, $"Screen stopped after {Seconds(cap.TotalSeconds)}, half the parse cost: {parsing}.")
                : Cost(TrialScreenCost.Screened, paid
                    ? $"Screened: the last look-up for {changes} {outcome}."
                    : last is null
                        ? $"Screened as a first try for {changes}, stopped at {Seconds(cap.TotalSeconds)}: {parsing}."
                        : $"Screened again after {SkipsBeforeRetry} Trials parsed everything, stopped at {Seconds(cap.TotalSeconds)}: {parsing}."),
        };
    }

    /// <summary>
    /// The newest figures of a screen of <paramref name="markClass"/> under this PanGloss version; null when no Trial has any.
    /// </summary>
    internal static RecordedScreen? LastScreen(MotifDatabase database, string? parserVersion, string markClass)
    {
        using var connection = database.OpenConnection();
        foreach (var (_, affected, version) in JobRepository.ScreenRecordsNewestFirst(connection))
        {
            if (version != parserVersion || affected.ScreenCost is not { } cost || cost.Class != markClass) continue;
            if (cost is { Skips: { } skips, ScreenSeconds: { } seconds }) return new RecordedScreen(seconds, cost.Share, skips);
            // A set replaced for want of Baseline parses says nothing about what the screen saved.
            if (affected.WholeCorpusReason == AffectedRunner.BaselineRowsMissing) continue;
            double? share = affected.WholeCorpusReason is null && affected.UniverseWords > 0
                ? Math.Min(1.0, (double)affected.Count / affected.UniverseWords) : null;
            return new RecordedScreen(affected.Screen.Seconds, share);
        }
        return null;
    }

    /// <summary>
    /// The time to parse every word once on <see cref="ScreenThreads"/> threads, from the per-word times saved under this parser
    /// and these limits; null when they cover too few words. A word with no saved time takes the mean of those with one.
    /// </summary>
    internal static TimeSpan? StoredParse(AssessmentRepository repository, IReadOnlyList<string> words, TrialLimits? limits,
        string parserSha256)
    {
        var usable = new Dictionary<string, string>(StringComparer.Ordinal);
        var rows = new Dictionary<string, (string SavedUtc, int Ms)>(StringComparer.Ordinal);
        repository.ForEachBaselineBudget(
            [AssessmentKind.Coverage.ToStoredKind(), AssessmentKind.Correctness.ToStoredKind()],
            headers =>
            {
                foreach (var header in headers)
                    if (header.Invocation is { } run && run.ExecutableBytesSha256 == parserSha256 &&
                        (limits is null || run.PerWordParserWorkLimit == limits.PerWordParserWorkLimit &&
                            run.PerWordTimeoutMs == (int?)limits.PerWordLimit?.TotalMilliseconds))
                        usable[header.AssessmentId] = header.SavedUtc;
                return usable.Count > 0;
            },
            (header, word) =>
            {
                if (word.ElapsedMs is not { } elapsed || !usable.TryGetValue(header.AssessmentId, out var savedUtc)) return;
                var key = AffectedSet.Normalize(word.Word);
                if (!rows.TryGetValue(key, out var held) || string.CompareOrdinal(savedUtc, held.SavedUtc) > 0)
                    rows[key] = (savedUtc, elapsed);
            });
        double timed = 0;
        var found = 0;
        foreach (var word in words)
            if (rows.TryGetValue(word, out var row))
            {
                found++;
                timed += row.Ms;
            }
        if (found == 0 || found < words.Count * StoredCoverage) return null;
        return TimeSpan.FromMilliseconds(timed / found * words.Count / ScreenThreads);
    }

    private static string Seconds(double seconds) =>
        seconds.ToString(seconds < 10 ? "0.#" : "N0", CultureInfo.InvariantCulture) + " s";
}
