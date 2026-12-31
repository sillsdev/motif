using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Grammar;

/// <summary>What one measure computed: a value, or the reason there is none.</summary>
/// <param name="Value">The structured value, or null when the measure is unavailable.</param>
/// <param name="Unavailable">Why there is no value; null when there is one.</param>
internal sealed record MeasureResult(object? Value, string? Unavailable)
{
    public static MeasureResult Of(object value) => new(value, null);

    public static MeasureResult None(string reason) => new(null, reason);
}

/// <summary>A declared gate word set, reduced to what a measure needs.</summary>
internal sealed record GateWords(string Id, string Role, IReadOnlyList<string> Words);

/// <summary>
/// The stored corpus parse the coverage, correctness and cost measures read: the Selection's words, what each word
/// is worth in tokens, and the stored row of each word the run measured. Nothing here runs a parser.
/// </summary>
/// <param name="SelectionName">The Selection the parse ran over.</param>
/// <param name="SelectionSha256">That Selection's content hash.</param>
/// <param name="Words">The Selection's words.</param>
/// <param name="Tokens">Places of each word in the corpus, or null when the Selection has no counts to read.</param>
/// <param name="Measured">The stored row of each measured word, keyed by spelling.</param>
/// <param name="PerWordTimeoutMs">The per-word time limit the run recorded, or null when it recorded none.</param>
/// <param name="ParserWorkLimit">The per-word parser work limit the run recorded, or null when unbounded or unrecorded.</param>
internal sealed record StoredParse(string SelectionName, string SelectionSha256, IReadOnlyList<string> Words,
    IReadOnlyDictionary<string, int>? Tokens, IReadOnlyDictionary<string, AssessedWord> Measured, long? PerWordTimeoutMs,
    long? ParserWorkLimit)
{
    /// <summary>The Guide's applied ambiguity patterns as the doubled-word statistics read them; null when none was read.</summary>
    internal PatternRead? Patterns { get; init; }
}

/// <summary>
/// The measures of the progress report that read the stored corpus parse, the gate sets and the lexicon. Each is a pure
/// function of its inputs. A measure whose input is missing returns its reason, never a number. Every coverage figure
/// states its denominator and counts the words it leaves out, as ADR 0019 section 8 requires.
/// </summary>
internal static class GrammarProgressMeasures
{
    /// <summary>The frequency bands of measure 3: first and last place count, the last open-ended.</summary>
    internal static readonly IReadOnlyList<(string Label, int First, int? Last)> Bands =
        [("1", 1, 1), ("2-4", 2, 4), ("5-19", 5, 19), ("20-99", 20, 99), ("100+", 100, null)];

    /// <summary>The words of the Approved strict-share measure: the most used.</summary>
    internal const int StrictTopWords = 500;

    private const string NoCounts =
        "The Selection has no place counts: choose Texts for it, or give its word list counts, and assess again.";

    // How one selection word stands in the stored parse.
    private enum Standing { Analysed, NoAnalysis, Incomplete, Skipped, NotMeasured }

    private static Standing StandingOf(StoredParse parse, string word)
    {
        if (!parse.Measured.TryGetValue(word, out var row)) return Standing.NotMeasured;
        if (!row.Outcome.TryParseStoredOutcome(out var outcome)) return Standing.NotMeasured;
        return outcome switch
        {
            WordOutcome.Analysed => Standing.Analysed,
            WordOutcome.NoAnalysis => Standing.NoAnalysis,
            WordOutcome.TimedOut or WordOutcome.Capped or WordOutcome.MemoryCapped => Standing.Incomplete,
            _ => Standing.Skipped,
        };
    }

    /// <summary>The <see cref="CoverageWord"/> a stored row stands as.</summary>
    internal static char StandingCharOf(AssessedWord word)
    {
        if (!word.Outcome.TryParseStoredOutcome(out var outcome)) return CoverageWord.Skipped;
        return outcome switch
        {
            WordOutcome.Analysed => Readings(word) >= 2 ? CoverageWord.Doubled : CoverageWord.Parsed,
            WordOutcome.NoAnalysis => CoverageWord.Unparsed,
            WordOutcome.Capped => CoverageWord.Stopped,
            WordOutcome.TimedOut or WordOutcome.MemoryCapped => CoverageWord.StoppedByClock,
            _ => CoverageWord.Skipped,
        };
    }

    /// <summary>A row the measures read as <paramref name="standing"/>, holding no reading but their number.</summary>
    internal static AssessedWord WordOf(string word, char standing)
    {
        var outcome = standing switch
        {
            CoverageWord.Parsed or CoverageWord.Doubled => WordOutcome.Analysed,
            CoverageWord.Unparsed => WordOutcome.NoAnalysis,
            CoverageWord.Stopped => WordOutcome.Capped,
            CoverageWord.StoppedByClock => WordOutcome.TimedOut,
            _ => WordOutcome.Skipped,
        };
        var readings = standing == CoverageWord.Doubled ? 2 : standing == CoverageWord.Parsed ? 1 : 0;
        return new AssessedWord(word, outcome.ToStoredOutcome(),
            [.. Enumerable.Range(0, readings).Select(at => new ParsedAnalysis(null, [], at, string.Empty))]);
    }

    private static long TokensOf(StoredParse parse, string word) => parse.Tokens?.GetValueOrDefault(word) ?? 0;

    // Words and tokens by standing.
    private sealed record Tally(int Analysed, int NoAnalysis, int Incomplete, int Skipped, int NotMeasured,
        long AnalysedTokens, long NoAnalysisTokens, long IncompleteTokens, long SkippedTokens, long NotMeasuredTokens)
    {
        public int Words => Analysed + NoAnalysis + Incomplete + Skipped + NotMeasured;

        public int Adjudicated => Analysed + NoAnalysis;

        public long AdjudicatedTokens => AnalysedTokens + NoAnalysisTokens;

        public long Tokens => AdjudicatedTokens + IncompleteTokens + SkippedTokens + NotMeasuredTokens;
    }

    private static Tally Count(StoredParse parse, IEnumerable<string> words)
    {
        int analysed = 0, none = 0, incomplete = 0, skipped = 0, unmeasured = 0;
        long analysedTokens = 0, noneTokens = 0, incompleteTokens = 0, skippedTokens = 0, unmeasuredTokens = 0;
        foreach (var word in words)
        {
            var tokens = TokensOf(parse, word);
            switch (StandingOf(parse, word))
            {
                case Standing.Analysed: analysed++; analysedTokens += tokens; break;
                case Standing.NoAnalysis: none++; noneTokens += tokens; break;
                case Standing.Incomplete: incomplete++; incompleteTokens += tokens; break;
                case Standing.Skipped: skipped++; skippedTokens += tokens; break;
                default: unmeasured++; unmeasuredTokens += tokens; break;
            }
        }
        return new Tally(analysed, none, incomplete, skipped, unmeasured,
            analysedTokens, noneTokens, incompleteTokens, skippedTokens, unmeasuredTokens);
    }

    private static double? Share(long part, long whole) => whole == 0 ? null : (double)part / whole;

    // The one place a type coverage figure is made: GrammarCoverageFigure, over the words the run measured.
    private static GrammarCoverageFigure Figure(StoredParse parse, string grammar)
    {
        var measured = parse.Words.Where(word => parse.Measured.ContainsKey(word)).ToArray();
        var words = measured.Select((word, index) => new WordAnalysis(index, word, 0,
            parse.Measured[word].Outcome.TryParseStoredOutcome(out var outcome) ? outcome : WordOutcome.Skipped, string.Empty)).ToArray();
        var batch = new BatchAnalysis(words, parse.PerWordTimeoutMs is { } ms ? (int)Math.Min(ms, int.MaxValue) : null,
            string.Empty, []);
        return GrammarCoverageFigure.Compute(batch, new Selection(parse.SelectionName, measured, parse.SelectionSha256), grammar);
    }

    internal sealed record CoverageValue(string Selection, string SelectionSha256, string Grammar, double? Share,
        long Analysed, long Adjudicated, long NoAnalysis, long Incomplete, long Skipped, long NotMeasured, long InSelection,
        bool LowerBound, long? PerWordTimeoutMs, long? ParserWorkLimit, string Statement);

    /// <summary>Measure 1: the share of the corpus's tokens whose word the grammar parsed.</summary>
    internal static MeasureResult TokenCoverage(StoredParse parse, string grammar)
    {
        if (parse.Tokens is not { Count: > 0 } || parse.Words.Sum(word => TokensOf(parse, word)) == 0) return MeasureResult.None(NoCounts);
        var tally = Count(parse, parse.Words);
        var share = Share(tally.AnalysedTokens, tally.AdjudicatedTokens);
        return MeasureResult.Of(new CoverageValue(parse.SelectionName, parse.SelectionSha256, grammar, share,
            tally.AnalysedTokens, tally.AdjudicatedTokens, tally.NoAnalysisTokens, tally.IncompleteTokens, tally.SkippedTokens,
            tally.NotMeasuredTokens, tally.Tokens, tally.Incomplete > 0, parse.PerWordTimeoutMs, parse.ParserWorkLimit,
            $"{tally.AnalysedTokens:N0} of {tally.AdjudicatedTokens:N0} tokens in words whose search completed; " +
            $"{tally.IncompleteTokens:N0} tokens in words that stopped at a limit, {tally.SkippedTokens:N0} skipped and " +
            $"{tally.NotMeasuredTokens:N0} in words the stored parse did not measure are not in that count."));
    }

    /// <summary>Measure 2: the share of the corpus's word types the grammar parsed.</summary>
    internal static MeasureResult TypeCoverage(StoredParse parse, string grammar)
    {
        if (parse.Measured.Count == 0) return MeasureResult.None("The stored parse measured none of the Selection's words.");
        var tally = Count(parse, parse.Words);
        var figure = Figure(parse, grammar);
        return MeasureResult.Of(new CoverageValue(parse.SelectionName, parse.SelectionSha256, grammar, figure.Fraction,
            figure.Analysed, figure.Adjudicated, tally.NoAnalysis, figure.IncompleteCount, figure.SkippedCount, tally.NotMeasured,
            tally.Words, figure.IsIncomplete, parse.PerWordTimeoutMs, parse.ParserWorkLimit,
            $"{figure.Analysed:N0} of {figure.Adjudicated:N0} word types whose search completed; {figure.IncompleteCount:N0} " +
            $"({figure.CappedCount:N0} capped, {figure.TimedOutCount:N0} timed out) stopped at a limit, {figure.SkippedCount:N0} " +
            $"were skipped and {tally.NotMeasured:N0} were not measured, and none of those is in the count."));
    }

    private sealed record BandValue(string Band, int FirstPlaces, int? LastPlaces, int Types, long Analysed, long Adjudicated,
        double? TypeShare, long Tokens, long AnalysedTokens, long AdjudicatedTokens, double? TokenShare, long Incomplete, long NotMeasured);

    private sealed record BandsValue(string Selection, string SelectionSha256, string Grammar, string Basis, IReadOnlyList<BandValue> Bands);

    /// <summary>Measure 3: coverage in each frequency band, a band being the words that occur that many times in the corpus.</summary>
    internal static MeasureResult BandCoverage(StoredParse parse, string grammar)
    {
        if (parse.Tokens is not { Count: > 0 } || parse.Words.Sum(word => TokensOf(parse, word)) == 0) return MeasureResult.None(NoCounts);
        var bands = new List<BandValue>();
        foreach (var (label, first, last) in Bands)
        {
            var words = parse.Words.Where(word => TokensOf(parse, word) is var places && places >= first && (last is null || places <= last)).ToArray();
            var tally = Count(parse, words);
            bands.Add(new BandValue(label, first, last, words.Length, tally.Analysed, tally.Adjudicated,
                Share(tally.Analysed, tally.Adjudicated), tally.Tokens, tally.AnalysedTokens, tally.AdjudicatedTokens,
                Share(tally.AnalysedTokens, tally.AdjudicatedTokens), tally.Incomplete, tally.NotMeasured));
        }
        var none = parse.Words.Count(word => TokensOf(parse, word) < 1);
        return MeasureResult.Of(new BandsValue(parse.SelectionName, parse.SelectionSha256, grammar,
            "A word's band is its number of places in the corpus. Shares are over words whose search completed." +
            (none > 0 ? $" {none:N0} Selection words have no place and are in no band." : ""), bands));
    }

    private sealed record GateSetValue(string Id, string Role, int Words, int Measured, int Parsed, double? Share);

    private sealed record GoldValue(int Words, int Measured, int Parsed, int NotMeasured, double? Share,
        IReadOnlyList<string> Lost, IReadOnlyList<GateSetValue> Sets);

    /// <summary>Measure 7a: the share of the declared gold words the grammar parses.</summary>
    internal static MeasureResult GoldAcceptance(StoredParse parse, IReadOnlyList<GateWords> sets, string? gateProblem)
    {
        if (gateProblem is not null) return MeasureResult.None(gateProblem);
        var gold = sets.Where(set => SIL.Motif.Contract.Review.CompetingParse.IsGoldRole(set.Role)).ToArray();
        if (gold.Length == 0)
            return MeasureResult.None("The project declares no gold word set (a reference or regression review word set named in gateWordSets).");
        var names = Names(parse);
        var all = Distinct(gold, names);
        var tally = Count(parse, all);
        if (tally.Words - tally.NotMeasured == 0)
            return MeasureResult.None("The stored parse measured none of the gold words.");
        var lost = all.Where(word => StandingOf(parse, word) is Standing.NoAnalysis or Standing.Incomplete).Take(20).Select(SIL.Motif.Contract.Responses.OutputText.Nfc).ToArray();
        return MeasureResult.Of(new GoldValue(all.Length, tally.Words - tally.NotMeasured, tally.Analysed, tally.NotMeasured,
            Share(tally.Analysed, tally.Words - tally.NotMeasured), lost, [.. gold.Select(set => SetValue(parse, set, names))]));
    }

    private sealed record NegativesValue(int Words, int Measured, int Accepted, int NotMeasured, double? Share,
        IReadOnlyList<string> AcceptedWords, IReadOnlyList<GateSetValue> Sets);

    /// <summary>Measure 8: how many declared negative words the grammar parses, which it should not.</summary>
    internal static MeasureResult NegativesAccepted(StoredParse parse, IReadOnlyList<GateWords> sets, string? gateProblem)
    {
        if (gateProblem is not null) return MeasureResult.None(gateProblem);
        var negatives = sets.Where(set => set.Role == "negative").ToArray();
        if (negatives.Length == 0)
            return MeasureResult.None("The project declares no negative word set (a negative review word set named in gateWordSets).");
        var names = Names(parse);
        var all = Distinct(negatives, names);
        var tally = Count(parse, all);
        if (tally.Words - tally.NotMeasured == 0)
            return MeasureResult.None("The stored parse measured none of the negative words.");
        var accepted = all.Where(word => StandingOf(parse, word) == Standing.Analysed).ToArray();
        return MeasureResult.Of(new NegativesValue(all.Length, tally.Words - tally.NotMeasured, tally.Analysed, tally.NotMeasured,
            Share(tally.Analysed, tally.Words - tally.NotMeasured), [.. accepted.Take(20).Select(SIL.Motif.Contract.Responses.OutputText.Nfc)],
            [.. negatives.Select(set => SetValue(parse, set, names))]));
    }

    // Normalised spelling to the spelling the Selection and the stored parse use, built once per measure.
    private sealed record WordNames(Dictionary<string, string> ByKey, Dictionary<string, string> Stored);

    private static WordNames Names(StoredParse parse) => new(
        parse.Words.ToDictionary(word => WordTypeKey.Of(word), word => word, StringComparer.Ordinal),
        parse.Measured.Keys.ToDictionary(word => WordTypeKey.Of(word), word => word, StringComparer.Ordinal));

    private static string[] Distinct(IEnumerable<GateWords> sets, WordNames names) =>
        [.. sets.SelectMany(set => set.Words).Select(word => WordTypeKey.Of(word)).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).Select(word => names.Stored.GetValueOrDefault(word) ?? names.ByKey.GetValueOrDefault(word) ?? word)];

    private static GateSetValue SetValue(StoredParse parse, GateWords set, WordNames names)
    {
        var words = Distinct([set], names);
        var tally = Count(parse, words);
        var measured = tally.Words - tally.NotMeasured;
        return new GateSetValue(set.Id, set.Role, words.Length, measured, tally.Analysed, Share(tally.Analysed, measured));
    }

    private sealed record StrictValue(int TopWords, int WithApproval, int Strict, int ParsedDifferently, int NotParsed, int Unknown,
        double? Share, string Basis);

    /// <summary>Measure 7b: of the most used words that have an approved reading, how many the grammar parses to exactly that reading.</summary>
    internal static MeasureResult ApprovedStrictShare(StoredParse parse)
    {
        if (parse.Tokens is not { Count: > 0 } || parse.Words.Sum(word => TokensOf(parse, word)) == 0) return MeasureResult.None(NoCounts);
        var forms = parse.Words.ToArray();
        var counts = forms.Select(word => TokensOf(parse, word)).ToArray();
        var top = RankedWords.Order(forms, counts).Take(StrictTopWords).Select(index => forms[index]).ToArray();
        int approved = 0, strict = 0, different = 0, none = 0, unknown = 0;
        foreach (var form in top)
        {
            if (!parse.Measured.TryGetValue(form, out var word)) continue;
            var comparison = CompareSemantics.Compare(new CompareWordFacts(word.ProjectStanding, word.Outcome, word.IsIncomplete,
                word.Morphology, word.ReadingGrades, word.MissedApprovedCount ?? 0) { AnalysisComparison = word.AnalysisComparison });
            var placement = CompareSemantics.PlacementOf(comparison);
            if (!StringComparer.Ordinal.Equals(placement.Standing, ProjectStanding.Approved)) continue;
            approved++;
            switch (placement.Column)
            {
                case CompareColumnKind.Match: strict++; break;
                case CompareColumnKind.NoMatch: different++; break;
                case CompareColumnKind.NoParse: none++; break;
                default: unknown++; break;
            }
        }
        if (approved == 0) return MeasureResult.None($"None of the {top.Length:N0} most used words has an approved reading in the project.");
        return MeasureResult.Of(new StrictValue(top.Length, approved, strict, different, none, unknown, Share(strict, approved),
            "Words with an approved reading among the most used, whose parse is exactly their approved readings (no approved reading missed, none rejected). " +
            "Ties in use are ordered by spelling."));
    }

    internal sealed record DoubledSplit(int Homograph, int Junk, int Ungraded);

    internal sealed record DoubledValue(int ParsedTypes, int DoubledTypes, double? TypeShare, long ParsedTokens, long DoubledTokens,
        double? TokenShare, DoubledSplit? Split, string Note, DoubledWordCounts DoubledWords);

    /// <summary>Measure 9: the share of parsed words with two or more readings, split into homographs and junk where approvals tell them apart.</summary>
    internal static MeasureResult DoubledShare(StoredParse parse)
    {
        var parsed = parse.Words.Where(word => StandingOf(parse, word) == Standing.Analysed).ToArray();
        if (parsed.Length == 0) return MeasureResult.None("The stored parse has no parsed word to count readings of.");
        var doubled = parsed.Where(word => Readings(parse.Measured[word]) >= 2).ToArray();
        int homograph = 0, junk = 0, ungraded = 0;
        foreach (var word in doubled)
        {
            var grades = parse.Measured[word].ReadingGrades ?? [];
            if (grades.Any(grade => grade == ReadingGrade.Disapproved)) junk++;
            else if (grades.Count(grade => grade == ReadingGrade.Approved) >= 2) homograph++;
            else ungraded++;
        }
        var distinguished = homograph + junk > 0;
        var parsedTokens = parsed.Sum(word => TokensOf(parse, word));
        var doubledTokens = doubled.Sum(word => TokensOf(parse, word));
        var note = distinguished
            ? "Junk: a doubled word with a rejected reading. Homograph: no rejected reading and two or more approved readings. " +
              "Ungraded: no approval distinguishes the readings, so they are neither."
            : "No approval or rejection distinguishes the doubled words' readings, so homographs and junk are one number here.";
        return MeasureResult.Of(new DoubledValue(parsed.Length, doubled.Length, Share(doubled.Length, parsed.Length),
            parsedTokens, doubledTokens, parse.Tokens is null ? null : Share(doubledTokens, parsedTokens),
            distinguished ? new DoubledSplit(homograph, junk, ungraded) : null, note, DoubledWords.Measure(parse).Counts));
    }

    private static int Readings(AssessedWord word) => Math.Max(word.Analyses.Count, word.Morphology?.Analyses.Count ?? 0);

    private sealed record CostValue(long? P95WorkUnits, long? MedianWorkUnits, long MaxWorkUnits, int WordsWithWork, int WordsWithoutWork,
        string Basis);

    /// <summary>Measure 11a: the 95th percentile of parser work per word over the measured words that recorded it.</summary>
    internal static MeasureResult WorkP95(StoredParse parse)
    {
        var work = parse.Words.Where(parse.Measured.ContainsKey).Select(word => parse.Measured[word].ParserWork).OfType<long>().Order().ToArray();
        if (work.Length == 0) return MeasureResult.None("The stored parse recorded no parser work for any word.");
        var missing = parse.Words.Count(word => parse.Measured.TryGetValue(word, out var row) && row.ParserWork is null);
        return MeasureResult.Of(new CostValue(work[Math.Max(0, (int)Math.Ceiling(work.Length * 0.95) - 1)], work[(work.Length - 1) / 2],
            work[^1], work.Length, missing, "Nearest-rank percentile over word types, one row per type; the unit is PanGloss parser work."));
    }

    private sealed record CapValue(int AtWorkLimit, int TimedOut, int MemoryCapped, long AtWorkLimitTokens, long? WorkLimit, int Measured);

    /// <summary>Measure 11b: how many word types stopped at the parser work limit.</summary>
    internal static MeasureResult WordsAtWorkCap(StoredParse parse)
    {
        var rows = parse.Words.Where(parse.Measured.ContainsKey).Select(word => (Word: word, Row: parse.Measured[word])).ToArray();
        if (rows.Length == 0) return MeasureResult.None("The stored parse measured none of the Selection's words.");
        var capped = rows.Where(item => item.Row.Outcome == WordOutcome.Capped.ToStoredOutcome()).ToArray();
        return MeasureResult.Of(new CapValue(capped.Length, rows.Count(item => item.Row.Outcome == WordOutcome.TimedOut.ToStoredOutcome()),
            rows.Count(item => item.Row.Outcome == WordOutcome.MemoryCapped.ToStoredOutcome()), capped.Sum(item => TokensOf(parse, item.Word)),
            parse.ParserWorkLimit, rows.Length));
    }
}
