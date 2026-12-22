using System.Globalization;
using System.Text.Json;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Affected;

/// <summary>What the stored Baseline times say about parsing a list of words.</summary>
/// <param name="Parse">The time to parse them on both sides, less the rows a Trial reuses.</param>
/// <param name="Analysed">The words, normalized, that a stored parse gave a reading.</param>
internal sealed record StoredParseTimes(TimeSpan Parse, IReadOnlySet<string> Analysed);

/// <summary>
/// The rule of <c>--scope auto</c>: a screen that costs half as much as parsing the words, or more, is not run, and one that is
/// run gets no more than that. Estimates are wall time of the parser; slot waits are in neither.
/// </summary>
internal static class ScreenCostRule
{
    /// <summary>The share of the parse cost at which a screen stops paying.</summary>
    internal const double Share = 0.5;

    /// <summary>A parse this quick is not worth testing a screen against: start-up alone is seconds a side.</summary>
    internal static readonly TimeSpan ShortParse = TimeSpan.FromSeconds(60);

    /// <summary>The longest the one-word test may take, load and query builds included.</summary>
    internal static readonly TimeSpan ProbeLimit = ShortParse * Share;

    /// <summary>The longer test gets the one-word test's time, this much over for a loaded machine, and <see cref="ProbeWindow"/>.</summary>
    internal const double ProbeNoise = 1.25;

    // PanGloss stops itself a tenth before Motif's cap, so this leaves about a second of words.
    internal static readonly TimeSpan ProbeWindow = TimeSpan.FromSeconds(1.5);

    /// <summary>The parsing time a sample parse is cut off at.</summary>
    internal static readonly TimeSpan ParseSampleWindow = TimeSpan.FromSeconds(1);

    /// <summary>The words the longer test is asked about beyond the one that measures start-up.</summary>
    internal const int ProbeWords = 200;

    /// <summary>The most words a sample parse is given, far more than any grammar finishes in its window.</summary>
    internal const int ParseSampleWords = 20_000;

    // A screen and a parse each read the Baseline and the after-grammar.
    private const int Sides = 2;

    /// <summary>Decides whether to screen, and screens when it pays.</summary>
    internal static MarkedScreenRun Run(IProbedScreenSource source, MarkedScreenInput input, MotifDatabase database,
        SIL.Motif.Contract.Baselines.BaselineToken baseline, TrialLimits? limits, long seed, CancellationToken cancellationToken)
    {
        var stored = source.ParserSha256 is { } sha
            ? StoredParse(new AssessmentRepository(database), input.Words, limits, sha,
                JsonSerializer.Serialize(baseline, SIL.Motif.Contract.MotifJson.CreateOptions()))
            : null;
        return Run(source, input, stored, limits, seed, cancellationToken);
    }

    /// <summary>As the overload that reads the store, with what the stored times give, or null to parse a sample.</summary>
    internal static MarkedScreenRun Run(IProbedScreenSource source, MarkedScreenInput input, StoredParseTimes? stored,
        TrialLimits? limits, long seed, CancellationToken cancellationToken)
    {
        var budget = input.Budget!;
        var started = budget.Elapsed;
        var ranked = input.Words.OrderBy(word => TrialAffectedFreeze.Rank(seed, word), StringComparer.Ordinal).ToArray();
        var sampled = 0;
        TimeSpan parse;
        if (stored is not null) parse = stored.Parse;
        else if (source.SampleParse(input with { Words = [.. ranked.Take(ParseSampleWords)] }, limits, ParseSampleWindow,
                     cancellationToken) is { } sample)
        {
            sampled = sample.Words;
            parse = sample.Parsing / sample.Words * input.Words.Count * Sides;
        }
        // Nothing to compare the screen with: it runs under its budget alone.
        else return source.Screen(input, _ => { }, cancellationToken);

        var basis = stored is null ? "sample-parse" : "stored-times";
        var cap = parse * Share;
        var asked = 0;
        double? estimate = null;

        TrialScreenCost Cost(string decision, string line) => new(decision, line, Math.Round(parse.TotalSeconds, 1), estimate,
            basis, sampled, asked, seed);
        MarkedScreenRun Skip(string line) => new([], [], AffectedFallbacks.ScreenSkippedCost, "none (cost)",
            (budget.Elapsed - started).TotalSeconds) { Cost = Cost(TrialScreenCost.Skipped, line) };

        var parsing = $"parsing everything about {Seconds(parse.TotalSeconds)}";
        MarkedScreenRun Capped(string ran)
        {
            var screen = source.Screen(input with { CostCap = cap }, _ => { }, cancellationToken);
            return screen with
            {
                Cost = screen.WholeCorpusReason == AffectedFallbacks.ScreenStoppedCost
                    ? Cost(TrialScreenCost.Stopped, $"Screen stopped after {Seconds(cap.TotalSeconds)}, half the parse cost: {parsing}.")
                    : Cost(TrialScreenCost.Screened, ran),
            };
        }

        if (parse <= ShortParse)
            return Skip($"No screen: parsing everything takes about {Seconds(parse.TotalSeconds)}, too short for a screen to pay.");

        // A word that parsed is no plain no, so the queries are built for it and its time holds their build.
        var first = ranked.FirstOrDefault(word => stored?.Analysed.Contains(AffectedSet.Normalize(word)) == true) ?? ranked[0];
        asked = 1;
        var one = source.Probe(input with { Words = [first] }, ProbeLimit, cancellationToken);
        if (one.Failed is { } failed) return failed;
        if (!one.Answered)
            return Capped($"Screened: its test had not answered after {Seconds((budget.Elapsed - started).TotalSeconds)}, {parsing}.");

        var startUp = one.Elapsed.TotalSeconds;
        if (Sides * startUp >= cap.TotalSeconds)
        {
            estimate = Math.Round(Sides * startUp, 1);
            return Skip($"No screen: starting it on both sides takes about {Seconds(estimate.Value)}, {parsing}.");
        }

        var words = ranked.Where(word => word != first).Take(ProbeWords).Append(first).Order(StringComparer.Ordinal).ToArray();
        asked = words.Length;
        var many = words.Length > 1
            ? source.Probe(input with { Words = words }, one.Elapsed * ProbeNoise + ProbeWindow, cancellationToken)
            : one;
        if (many.Failed is { } failedLater) return failedLater;

        if (!many.Answered)
        {
            // With no build measured, the time past start-up may be the build and says nothing about a word.
            if (one.BuildSeconds > 0)
            {
                var perWord = Math.Max(0, (many.Elapsed - one.Elapsed).TotalSeconds) / (words.Length - 1);
                var least = Math.Round(Sides * (startUp + perWord * input.Words.Count), 1);
                if (least >= cap.TotalSeconds)
                {
                    estimate = least;
                    return Skip($"No screen: it would cost at least about {Seconds(least)}, {parsing}.");
                }
            }
            return Capped($"Screened: its test had not answered after {Seconds((budget.Elapsed - started).TotalSeconds)}, {parsing}.");
        }

        if (many.BuildSeconds <= 0) return Capped($"Screened: its test could not measure the query build, {parsing}.");

        // Start-up and the query build are paid once a side; only the time per word grows with the list.
        var each = Math.Max(0, many.RunSeconds - many.BuildSeconds) / words.Length;
        var once = Math.Max(0, startUp - one.BuildSeconds) + many.BuildSeconds;
        estimate = Math.Round(Sides * (once + each * input.Words.Count), 1);
        return estimate >= cap.TotalSeconds
            ? Skip($"No screen: it would cost about {Seconds(estimate.Value)}, {parsing}.")
            : Capped($"Screened: it costs about {Seconds(estimate.Value)}, {parsing}.");
    }

    /// <summary>
    /// The parse cost the stored Baseline times give under this parser and these limits; null when none match. A word saved against
    /// the current Baseline is not parsed again on the before side, and a word with no saved time takes the mean of those with one.
    /// </summary>
    internal static StoredParseTimes? StoredParse(AssessmentRepository repository, IReadOnlyList<string> words, TrialLimits? limits,
        string parserSha256, string currentToken)
    {
        var usable = new Dictionary<string, (int Threads, bool Current, string SavedUtc)>(StringComparer.Ordinal);
        var rows = new Dictionary<string, (string SavedUtc, double Ms, bool Current)>(StringComparer.Ordinal);
        var analysed = new HashSet<string>(StringComparer.Ordinal);
        repository.ForEachBaselineBudget(
            [AssessmentKind.Coverage.ToStoredKind(), AssessmentKind.Correctness.ToStoredKind()],
            headers =>
            {
                foreach (var header in headers)
                    if (header.Invocation is { } run && run.ExecutableBytesSha256 == parserSha256 &&
                        (limits is null || run.PerWordParserWorkLimit == limits.PerWordParserWorkLimit &&
                            run.PerWordTimeoutMs == (int?)limits.PerWordLimit?.TotalMilliseconds))
                        usable[header.AssessmentId] = (Math.Max(1, run.Threads), header.BaselineToken == currentToken, header.SavedUtc);
                return usable.Count > 0;
            },
            (header, word) =>
            {
                if (word.ElapsedMs is not { } elapsed || !usable.TryGetValue(header.AssessmentId, out var run)) return;
                var key = AffectedSet.Normalize(word.Word);
                if (word.Outcome == "analysed") analysed.Add(key);
                if (!rows.TryGetValue(key, out var held) || string.CompareOrdinal(run.SavedUtc, held.SavedUtc) > 0)
                    rows[key] = (run.SavedUtc, (double)elapsed / run.Threads, run.Current);
            });
        double known = 0, timed = 0;
        var found = 0;
        foreach (var word in words)
            if (rows.TryGetValue(word, out var row))
            {
                found++;
                timed += row.Ms;
                known += row.Current ? row.Ms : row.Ms * Sides;
            }
        if (found == 0) return null;
        return new StoredParseTimes(TimeSpan.FromMilliseconds(known + timed / found * Sides * (words.Count - found)), analysed);
    }

    private static string Seconds(double seconds) =>
        seconds.ToString(seconds < 10 ? "0.#" : "N0", CultureInfo.InvariantCulture) + " s";
}
