namespace SIL.Motif.Analysis;

/// <summary>Options controlling allomorph distribution analysis.</summary>
public sealed record AllomorphOptions(
    string? Gloss = null,
    int MinCount = 5,
    int Context = 1,
    UnitKind Unit = UnitKind.Rune,
    int Limit = 30);

/// <summary>An environment shared by two candidate allomorphs of the same gloss.</summary>
public sealed record EnvironmentOverlap(
    string Environment,
    int ACount,
    int BCount,
    IReadOnlyList<string> ExamplesA,
    IReadOnlyList<string> ExamplesB);

/// <summary>Distribution profile for a single surface allomorph of a gloss.</summary>
public sealed record AllomorphEntry(
    string Text,
    int Tokens,
    int Types,
    IReadOnlyDictionary<string, int> LeftUnits,
    IReadOnlyDictionary<string, int> RightUnits,
    IReadOnlyDictionary<string, int> LeftGlosses,
    IReadOnlyDictionary<string, int> RightGlosses,
    IReadOnlyList<WordExample> Examples,
    IReadOnlyList<TargetEquivalent>? Equivalents);

/// <summary>Pairwise complementary-distribution comparison between two allomorphs of the same gloss.</summary>
public sealed record AllomorphPair(
    string A,
    string B,
    int ATokens,
    int BTokens,
    string ConditioningSide,
    string Verdict,
    IReadOnlyList<EnvironmentOverlap> LeftOverlaps,
    IReadOnlyList<EnvironmentOverlap> RightOverlaps,
    IReadOnlyList<EnvironmentOverlap> LeftRightOverlaps);

/// <summary>Allomorph distribution report for one gloss.</summary>
public sealed record GlossAllomorphs(
    string Gloss,
    int TotalTokens,
    string ConditioningSide,
    IReadOnlyList<AllomorphEntry> Allomorphs,
    IReadOnlyList<AllomorphPair> Pairs);

/// <summary>Result of <see cref="AllomorphAnalyzer.Analyze"/>.</summary>
public sealed record AllomorphReport(
    UnitKind Unit,
    int Context,
    int MinCount,
    int AnalysedWords,
    int AmbiguousWords,
    int UnparsedWords,
    IReadOnlyList<GlossAllomorphs> Glosses);

/// <summary>Measures phonological and morphosyntactic environments of bound-affix allomorphs.</summary>
public static class AllomorphAnalyzer
{
    /// <summary>Verdict when either allomorph occurs fewer times than <see cref="AllomorphOptions.MinCount"/>.</summary>
    public const string VerdictTooFew = "too-few";

    /// <summary>Verdict when both allomorphs meet the minimum count and share zero conditioning environments.</summary>
    public const string VerdictComplementary = "complementary";

    /// <summary>Verdict when both allomorphs meet the minimum count and share at least one conditioning environment.</summary>
    public const string VerdictOverlapping = "overlapping";

    sealed class AllomorphAccumulator
    {
        public string Text { get; }
        public int Tokens { get; set; }
        public Dictionary<string, int> WordCounts { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> LeftUnits { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> RightUnits { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> LeftRightUnits { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> LeftGlosses { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> RightGlosses { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, int>> LeftEnvWords { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, int>> RightEnvWords { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, int>> LeftRightEnvWords { get; } = new(StringComparer.Ordinal);
        public HashSet<string> SegmentIds { get; } = new(StringComparer.Ordinal);

        public AllomorphAccumulator(string text) => Text = text;

        public void Add(string segmentId, string word, string leftUnit, string rightUnit, string leftGloss, string rightGloss)
        {
            Tokens++;
            WordCounts[word] = WordCounts.GetValueOrDefault(word) + 1;
            LeftUnits[leftUnit] = LeftUnits.GetValueOrDefault(leftUnit) + 1;
            RightUnits[rightUnit] = RightUnits.GetValueOrDefault(rightUnit) + 1;
            var lr = $"{leftUnit}_{rightUnit}";
            LeftRightUnits[lr] = LeftRightUnits.GetValueOrDefault(lr) + 1;
            LeftGlosses[leftGloss] = LeftGlosses.GetValueOrDefault(leftGloss) + 1;
            RightGlosses[rightGloss] = RightGlosses.GetValueOrDefault(rightGloss) + 1;
            AddEnvWord(LeftEnvWords, leftUnit, word);
            AddEnvWord(RightEnvWords, rightUnit, word);
            AddEnvWord(LeftRightEnvWords, lr, word);
            if (!string.IsNullOrEmpty(segmentId))
                SegmentIds.Add(segmentId);
        }

        static void AddEnvWord(Dictionary<string, Dictionary<string, int>> map, string env, string word)
        {
            if (!map.TryGetValue(env, out var words))
                map[env] = words = new Dictionary<string, int>(StringComparer.Ordinal);
            words[word] = words.GetValueOrDefault(word) + 1;
        }
    }

    /// <summary>Analyzes allomorph distribution across <paramref name="segments"/>.</summary>
    public static AllomorphReport Analyze(
        IReadOnlyList<IParsedSegment> segments,
        AllomorphOptions? options = null,
        TargetCorpusIndex? target = null)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var opts = options ?? new AllomorphOptions();
        if (opts.Context <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Context must be at least 1.");
        if (opts.MinCount < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MinCount must be at least 1.");
        if (opts.Limit <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Limit must be at least 1.");

        var targetGloss = opts.Gloss is null ? null : AnalysisUnits.Nfc(opts.Gloss);
        var analysed = 0;
        var ambiguous = 0;
        var unparsed = 0;
        var byGloss = new Dictionary<string, Dictionary<string, AllomorphAccumulator>>(StringComparer.Ordinal);

        foreach (var segment in segments)
        {
            foreach (var word in segment.Words)
            {
                switch (word.Kind)
                {
                    case ParsedWordKind.Analysed:
                        analysed++;
                        break;
                    case ParsedWordKind.Ambiguous:
                        ambiguous++;
                        continue;
                    case ParsedWordKind.Unparsed:
                        unparsed++;
                        continue;
                    default:
                        continue;
                }

                var reading = AnalysisUnits.SelectReading(word);
                if (reading is null || reading.Morphs.Count < 2)
                    continue;

                var morphs = reading.Morphs;
                var wNfc = AnalysisUnits.Nfc(word.Surface);

                for (var i = 0; i < morphs.Count; i++)
                {
                    var morph = morphs[i];
                    var gloss = AnalysisUnits.Nfc(morph.Gloss);
                    var match = targetGloss is null
                        ? morph.Role.IsBoundAffix() && gloss.Length > 0
                        : gloss == targetGloss;
                    if (!match)
                        continue;

                    var leftUnit = ExtractLeftUnit(morphs, i, opts.Context, opts.Unit);
                    var rightUnit = ExtractRightUnit(morphs, i, opts.Context, opts.Unit);
                    var leftGloss = i == 0 ? "#" : AnalysisUnits.Nfc(morphs[i - 1].Gloss);
                    var rightGloss = i == morphs.Count - 1 ? "#" : AnalysisUnits.Nfc(morphs[i + 1].Gloss);

                    var text = AnalysisUnits.Nfc(morph.Text);
                    if (!byGloss.TryGetValue(gloss, out var allos))
                        byGloss[gloss] = allos = new Dictionary<string, AllomorphAccumulator>(StringComparer.Ordinal);
                    if (!allos.TryGetValue(text, out var acc))
                        allos[text] = acc = new AllomorphAccumulator(text);

                    acc.Add(segment.Id, wNfc, leftUnit, rightUnit, leftGloss, rightGloss);
                }
            }
        }

        var glossResults = byGloss
            .Where(kv => targetGloss is not null ? kv.Key == targetGloss : kv.Value.Count >= 2)
            .Select(kv => BuildGlossResult(kv.Key, kv.Value.Values.ToList(), opts, target))
            .OrderByDescending(g => g.TotalTokens)
            .ThenBy(g => g.Gloss, StringComparer.Ordinal)
            .Take(opts.Limit)
            .ToList();

        return new AllomorphReport(
            opts.Unit,
            opts.Context,
            opts.MinCount,
            analysed,
            ambiguous,
            unparsed,
            glossResults);
    }

    static string ExtractLeftUnit(IReadOnlyList<IParsedMorph> morphs, int index, int context, UnitKind unit)
    {
        for (var j = index - 1; j >= 0; j--)
        {
            var prev = morphs[j];
            var prevText = AnalysisUnits.Nfc(prev.Text);
            if (prev.IsZero || AnalysisUnits.IsZeroMorpheme(prevText))
                continue;
            var trimmed = AnalysisUnits.StripAffixMarkers(prevText);
            if (trimmed.Length == 0)
                continue;
            return AnalysisUnits.TailUnits(trimmed, context, unit);
        }
        return "#";
    }

    static string ExtractRightUnit(IReadOnlyList<IParsedMorph> morphs, int index, int context, UnitKind unit)
    {
        for (var j = index + 1; j < morphs.Count; j++)
        {
            var next = morphs[j];
            var nextText = AnalysisUnits.Nfc(next.Text);
            if (next.IsZero || AnalysisUnits.IsZeroMorpheme(nextText))
                continue;
            var trimmed = AnalysisUnits.StripAffixMarkers(nextText);
            if (trimmed.Length == 0)
                continue;
            return AnalysisUnits.HeadUnits(trimmed, context, unit);
        }
        return "#";
    }

    static GlossAllomorphs BuildGlossResult(
        string gloss,
        List<AllomorphAccumulator> accs,
        AllomorphOptions opts,
        TargetCorpusIndex? target)
    {
        var ordered = accs
            .OrderByDescending(a => a.Tokens)
            .ThenBy(a => a.Text, StringComparer.Ordinal)
            .ToList();
        var totalTokens = ordered.Sum(a => a.Tokens);
        var glossSide = ConditioningSideOf(
            ordered.Sum(a => a.LeftUnits.GetValueOrDefault("#")),
            ordered.Sum(a => a.RightUnits.GetValueOrDefault("#")),
            totalTokens);

        var entries = ordered.Select(a => new AllomorphEntry(
            a.Text,
            a.Tokens,
            a.WordCounts.Count,
            SortCounts(a.LeftUnits),
            SortCounts(a.RightUnits),
            SortCounts(a.LeftGlosses),
            SortCounts(a.RightGlosses),
            a.WordCounts
                .OrderByDescending(w => w.Value)
                .ThenBy(w => w.Key, StringComparer.Ordinal)
                .Take(5)
                .Select(w => new WordExample(w.Key, w.Value))
                .ToList(),
            target?.TopEquivalents(a.SegmentIds, 5))).ToList();

        var pairs = new List<AllomorphPair>();
        for (var i = 0; i < ordered.Count; i++)
        {
            for (var j = i + 1; j < ordered.Count; j++)
            {
                var a = ordered[i];
                var b = ordered[j];
                var leftOverlaps = ComputeOverlaps(a.LeftUnits, b.LeftUnits, a.LeftEnvWords, b.LeftEnvWords);
                var rightOverlaps = ComputeOverlaps(a.RightUnits, b.RightUnits, a.RightEnvWords, b.RightEnvWords);
                var lrOverlaps = ComputeOverlaps(a.LeftRightUnits, b.LeftRightUnits, a.LeftRightEnvWords, b.LeftRightEnvWords);

                var pairSide = ConditioningSideOf(
                    a.LeftUnits.GetValueOrDefault("#") + b.LeftUnits.GetValueOrDefault("#"),
                    a.RightUnits.GetValueOrDefault("#") + b.RightUnits.GetValueOrDefault("#"),
                    a.Tokens + b.Tokens);

                var condOverlaps = pairSide switch
                {
                    "left" => leftOverlaps,
                    "right" => rightOverlaps,
                    _ => lrOverlaps,
                };

                var verdict = (a.Tokens < opts.MinCount || b.Tokens < opts.MinCount)
                    ? VerdictTooFew
                    : condOverlaps.Count == 0
                        ? VerdictComplementary
                        : VerdictOverlapping;

                pairs.Add(new AllomorphPair(
                    a.Text,
                    b.Text,
                    a.Tokens,
                    b.Tokens,
                    pairSide,
                    verdict,
                    leftOverlaps,
                    rightOverlaps,
                    lrOverlaps));
            }
        }

        return new GlossAllomorphs(gloss, totalTokens, glossSide, entries, pairs);
    }

    static string ConditioningSideOf(int leftBoundaryCount, int rightBoundaryCount, int totalTokens)
    {
        if (totalTokens == 0)
            return "leftRight";
        if (rightBoundaryCount * 2 > totalTokens)
            return "left";
        if (leftBoundaryCount * 2 > totalTokens)
            return "right";
        return "leftRight";
    }

    static Dictionary<string, int> SortCounts(Dictionary<string, int> counts) =>
        counts.OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

    static List<EnvironmentOverlap> ComputeOverlaps(
        Dictionary<string, int> envA,
        Dictionary<string, int> envB,
        Dictionary<string, Dictionary<string, int>> wordsA,
        Dictionary<string, Dictionary<string, int>> wordsB)
    {
        var overlaps = new List<EnvironmentOverlap>();
        foreach (var (env, countA) in envA)
        {
            if (countA < 1 || !envB.TryGetValue(env, out var countB) || countB < 1)
                continue;
            var exA = TopWords(wordsA.GetValueOrDefault(env));
            var exB = TopWords(wordsB.GetValueOrDefault(env));
            overlaps.Add(new EnvironmentOverlap(env, countA, countB, exA, exB));
        }

        return overlaps
            .OrderByDescending(o => Math.Min(o.ACount, o.BCount))
            .ThenByDescending(o => o.ACount + o.BCount)
            .ThenBy(o => o.Environment, StringComparer.Ordinal)
            .ToList();
    }

    static List<string> TopWords(Dictionary<string, int>? words) =>
        words is null
            ? []
            : words.OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(3)
                .Select(kv => kv.Key)
                .ToList();
}
