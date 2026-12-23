using System.Globalization;
using System.Text.Json;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Affected;

/// <summary>The project's newest screen, as the Trial that ran it recorded it.</summary>
/// <param name="Finished">Whether it answered for the words on both sides.</param>
/// <param name="Seconds">The seconds both sides took.</param>
/// <param name="ParseSeconds">The full parse recorded beside it; null when the Trial recorded none.</param>
internal sealed record RecordedScreen(bool Finished, double Seconds, double? ParseSeconds);

/// <summary>
/// The rule of <c>--scope auto</c>: a screen runs only when the project's last one finished in under half the time of parsing
/// every word once, and is stopped at that half. Nothing is run to find out. Both times are wall time on
/// <see cref="ScreenThreads"/> threads, with waits for a parser slot left out.
/// </summary>
internal static class ScreenCostRule
{
    /// <summary>The share of the parse cost at which a screen stops paying.</summary>
    internal const double Share = 0.5;

    /// <summary>
    /// The full parse from which a screen is tried with no record to go by. A try that fails loses half the parse, and stored
    /// parses either end within a few minutes, where a screen's start-up and two sides seldom fit in half, or take over twenty.
    /// </summary>
    internal static readonly TimeSpan LongParse = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The factor, up or down, by which the parse time must move before a screen that did not pay is forgotten; load alone
    /// moves stored times by less.
    /// </summary>
    internal const double ParseChange = 2;

    /// <summary>The share of the words that stored times must cover before they speak for the rest.</summary>
    internal const double StoredCoverage = 0.1;

    // PanGloss screens on the logical CPUs, at most 8, unless told otherwise.
    internal static int ScreenThreads => Math.Min(Environment.ProcessorCount, 8);

    /// <summary>Screens when the project's records say it pays, and otherwise says in one line why not.</summary>
    internal static MarkedScreenRun Run(ICostedScreenSource source, MarkedScreenInput input, MotifDatabase database,
        TrialLimits? limits, CancellationToken cancellationToken)
    {
        var parse = source.ParserSha256 is { } sha
            ? StoredParse(new AssessmentRepository(database), input.Words, limits, sha)
            : null;
        return Run(source, input, parse, LastScreen(database), cancellationToken);
    }

    /// <summary>As the overload that reads the store, with the full parse time and the last screen it gives.</summary>
    internal static MarkedScreenRun Run(IMarkedScreenSource source, MarkedScreenInput input, TimeSpan? parse, RecordedScreen? last,
        CancellationToken cancellationToken)
    {
        double? parseSeconds = parse is { } time ? Math.Round(time.TotalSeconds, 1) : null;
        TrialScreenCost Cost(string decision, string line) => new(decision, line, parseSeconds, last?.Seconds);
        MarkedScreenRun Skip(string line) =>
            new([], [], AffectedFallbacks.ScreenSkippedCost, "none (cost)", 0) { Cost = Cost(TrialScreenCost.Skipped, line) };

        if (parse is not { } full)
            return Skip("No screen: this project has no recorded parse times to judge its cost by.");
        var cap = full * Share;
        var parsing = $"parsing everything takes about {Seconds(full.TotalSeconds)}";
        var paid = last is { Finished: true } && last.Seconds < cap.TotalSeconds;
        var remembered = !paid && last is not null && (last.ParseSeconds is { } then
            ? full.TotalSeconds < then * ParseChange && full.TotalSeconds * ParseChange > then
            : last.Finished);
        if (remembered)
            return Skip(last!.Finished
                ? $"No screen: the last one took {Seconds(last.Seconds)}, not under half of parsing everything ({Seconds(full.TotalSeconds)})."
                : $"No screen: the last one did not finish, and {parsing}.");
        if (!paid && full < LongParse)
            return Skip($"No screen: none has paid yet, and {parsing}, under the {Seconds(LongParse.TotalSeconds)} a first try needs.");

        var screen = source.Screen(input with { CostCap = cap }, _ => { }, cancellationToken);
        return screen with
        {
            Cost = screen.WholeCorpusReason == AffectedFallbacks.ScreenStoppedCost
                ? Cost(TrialScreenCost.Stopped, $"Screen stopped after {Seconds(cap.TotalSeconds)}, half the parse cost: {parsing}.")
                : Cost(TrialScreenCost.Screened, paid
                    ? $"Screened: the last one took {Seconds(last!.Seconds)}, and {parsing}."
                    : $"Screened as a first try, stopped at {Seconds(cap.TotalSeconds)}: {parsing}."),
        };
    }

    /// <summary>
    /// The newest screen a Trial of this project recorded; null when none did. A Trial that ran no screen records none,
    /// and one that never got a parser slot says nothing about the screen.
    /// </summary>
    internal static RecordedScreen? LastScreen(MotifDatabase database)
    {
        var options = SIL.Motif.Contract.MotifJson.CreateOptions();
        foreach (var json in new JobRepository(database).TrialAffectedNewestFirst())
        {
            if (JsonSerializer.Deserialize<TrialAffected>(json, options) is not { Screen.Backend: MarkedScreenSource.Name } affected ||
                affected.WholeCorpusReason == AffectedBudget.SlotsReason)
                continue;
            var finished = affected.Fallbacks.Count == 0 &&
                affected.WholeCorpusReason is null or AffectedRunner.BaselineRowsMissing;
            return new RecordedScreen(finished, affected.Screen.Seconds, affected.ScreenCost?.ParseSeconds);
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
