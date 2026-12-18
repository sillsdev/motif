namespace SIL.Motif.Analysis;

/// <summary>Options controlling word-internal morpheme co-occurrence analysis in <see cref="CoocAnalyzer"/>.</summary>
public sealed record CoocOptions(
    CoocScope Scope = CoocScope.AffixAffix,
    bool Ordered = false,
    int MinCount = 20,
    double MinExpected = 5.0,
    double MinLlr = 10.0,
    CoocDirection Direction = CoocDirection.Both,
    IReadOnlyList<string>? Exclude = null,
    int Limit = 30);

/// <summary>Co-occurrence statistics for a pair of morpheme glosses.</summary>
public sealed record CoocPair(
    string A,
    string B,
    int Observed,
    double Expected,
    double Ratio,
    int CountA,
    int CountB,
    double Llr,
    CoocDirection Direction,
    IReadOnlyList<WordExample> Examples);

/// <summary>Result of <see cref="CoocAnalyzer.Analyze"/>.</summary>
public sealed record CoocReport(
    CoocScope Scope,
    bool Ordered,
    int AnalysedWords,
    int AmbiguousWords,
    int UnparsedWords,
    int MultiPartWords,
    int DenominatorN,
    int TotalUnderFound,
    int TotalOverFound,
    IReadOnlyList<CoocPair> Under,
    IReadOnlyList<CoocPair> Over);

/// <summary>Computes word-internal morpheme co-occurrence (unordered 2x2 and ordered 1-df tests).</summary>
public static class CoocAnalyzer
{
    sealed record WordTypeEntry(
        string Word,
        int Tokens,
        List<(string Gloss, int FirstIdx, int LastIdx)> Items);

    /// <summary>Analyzes word-internal morpheme co-occurrence across <paramref name="segments"/>.</summary>
    public static CoocReport Analyze(IReadOnlyList<IParsedSegment> segments, CoocOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var opts = options ?? new CoocOptions();
        ValidateOptions(opts, out var excludeSet);

        var isAffixScope = opts.Scope == CoocScope.AffixAffix;
        var analysed = 0;
        var ambiguous = 0;
        var unparsed = 0;
        var multiPart = 0;

        var rawWordTypes = new Dictionary<string, (string Word, IReadOnlyList<IParsedMorph> Morphs, int Tokens)>(StringComparer.Ordinal);

        foreach (var segment in segments)
        {
            foreach (var word in segment.Words)
            {
                switch (word.Kind)
                {
                    case ParsedWordKind.Analysed:
                        analysed++;
                        var reading = AnalysisUnits.SelectReading(word);
                        var morphs = reading?.Morphs ?? Array.Empty<IParsedMorph>();
                        var wNfc = AnalysisUnits.Nfc(word.Surface);
                        var key = BuildWordTypeKey(wNfc, morphs);
                        if (rawWordTypes.TryGetValue(key, out var cur))
                            rawWordTypes[key] = (cur.Word, cur.Morphs, cur.Tokens + 1);
                        else
                            rawWordTypes[key] = (wNfc, morphs, 1);
                        break;
                    case ParsedWordKind.Ambiguous:
                        ambiguous++;
                        break;
                    case ParsedWordKind.Unparsed:
                        unparsed++;
                        break;
                }
            }
        }

        var wordTypes = new List<WordTypeEntry>(rawWordTypes.Count);
        var itemCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var (_, (word, morphs, tokens)) in rawWordTypes)
        {
            if (morphs.Count > 1)
                multiPart += tokens;
            if (isAffixScope && morphs.Count <= 1)
                continue;

            var spans = new Dictionary<string, (int First, int Last)>(StringComparer.Ordinal);
            for (var i = 0; i < morphs.Count; i++)
            {
                var morph = morphs[i];
                var gloss = AnalysisUnits.Nfc(morph.Gloss);
                if (gloss.Length == 0)
                    continue;
                if (isAffixScope && !morph.Role.IsBoundAffix())
                    continue;
                if (excludeSet.Contains(gloss))
                    continue;

                if (spans.TryGetValue(gloss, out var sp))
                    spans[gloss] = (sp.First, i);
                else
                    spans[gloss] = (i, i);
            }

            if (spans.Count == 0)
                continue;

            var items = new List<(string Gloss, int FirstIdx, int LastIdx)>(spans.Count);
            foreach (var (gloss, (first, last)) in spans)
            {
                items.Add((gloss, first, last));
                itemCounts[gloss] = itemCounts.GetValueOrDefault(gloss) + tokens;
            }
            wordTypes.Add(new WordTypeEntry(word, tokens, items));
        }

        var n = isAffixScope ? multiPart : analysed;

        var eligibleItems = itemCounts
            .Where(kv => kv.Value >= opts.MinCount)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select((kv, idx) => (Gloss: kv.Key, Count: kv.Value, Id: idx))
            .ToList();

        var itemIdMap = new Dictionary<string, int>(eligibleItems.Count, StringComparer.Ordinal);
        foreach (var item in eligibleItems)
            itemIdMap[item.Gloss] = item.Id;

        var k = eligibleItems.Count;
        var bothCounts = new int[k * k];
        var pairExamples = new Dictionary<long, Dictionary<string, int>>();

        if (n > 0 && k >= 2)
        {
            foreach (var wt in wordTypes)
            {
                var present = new List<(int Id, int First, int Last)>();
                foreach (var (gloss, first, last) in wt.Items)
                {
                    if (itemIdMap.TryGetValue(gloss, out var id))
                        present.Add((id, first, last));
                }

                if (present.Count < 2)
                    continue;

                if (!opts.Ordered)
                {
                    present.Sort((x, y) => x.Id.CompareTo(y.Id));
                    for (var i = 0; i < present.Count; i++)
                    {
                        var idA = present[i].Id;
                        for (var j = i + 1; j < present.Count; j++)
                        {
                            var idB = present[j].Id;
                            RecordPair(idA, idB, k, wt.Word, wt.Tokens, bothCounts, pairExamples);
                        }
                    }
                }
                else
                {
                    for (var i = 0; i < present.Count; i++)
                    {
                        var (idA, firstA, _) = present[i];
                        for (var j = 0; j < present.Count; j++)
                        {
                            if (i == j)
                                continue;
                            var (idB, _, lastB) = present[j];
                            if (firstA < lastB)
                                RecordPair(idA, idB, k, wt.Word, wt.Tokens, bothCounts, pairExamples);
                        }
                    }
                }
            }
        }

        var underList = new List<CoocPair>();
        var overList = new List<CoocPair>();

        if (n > 0 && k >= 2)
        {
            for (var i = 0; i < k; i++)
            {
                var itemA = eligibleItems[i];
                var jStart = opts.Ordered ? 0 : i + 1;
                for (var j = jStart; j < k; j++)
                {
                    if (i == j)
                        continue;
                    var itemB = eligibleItems[j];

                    var expected = opts.Ordered
                        ? 0.5 * itemA.Count * itemB.Count / n
                        : (double)itemA.Count * itemB.Count / n;
                    if (expected < opts.MinExpected)
                        continue;

                    var obs = bothCounts[i * k + j];
                    if (obs == expected)
                        continue;

                    var llr = opts.Ordered
                        ? AnalysisUnits.LogLikelihoodOrdered1Df(obs, n, expected)
                        : AnalysisUnits.LogLikelihood2x2(obs, itemA.Count, itemB.Count, n);
                    if (llr < opts.MinLlr)
                        continue;

                    var dir = obs > expected ? CoocDirection.Over : CoocDirection.Under;
                    if (opts.Direction != CoocDirection.Both && opts.Direction != dir)
                        continue;

                    var ratio = expected > 0 ? obs / expected : 0.0;
                    var examples = BuildExamples(i, j, k, pairExamples);

                    var entry = new CoocPair(
                        itemA.Gloss,
                        itemB.Gloss,
                        obs,
                        expected,
                        ratio,
                        itemA.Count,
                        itemB.Count,
                        llr,
                        dir,
                        examples);

                    if (dir == CoocDirection.Under)
                        underList.Add(entry);
                    else
                        overList.Add(entry);
                }
            }
        }

        var sortedUnder = underList
            .OrderByDescending(e => e.Llr)
            .ThenByDescending(e => e.Expected)
            .ThenBy(e => e.A, StringComparer.Ordinal)
            .ThenBy(e => e.B, StringComparer.Ordinal)
            .ToList();

        var sortedOver = overList
            .OrderByDescending(e => e.Llr)
            .ThenByDescending(e => e.Observed)
            .ThenBy(e => e.A, StringComparer.Ordinal)
            .ThenBy(e => e.B, StringComparer.Ordinal)
            .ToList();

        return new CoocReport(
            opts.Scope,
            opts.Ordered,
            analysed,
            ambiguous,
            unparsed,
            multiPart,
            n,
            sortedUnder.Count,
            sortedOver.Count,
            sortedUnder.Take(opts.Limit).ToList(),
            sortedOver.Take(opts.Limit).ToList());
    }

    static string BuildWordTypeKey(string surfaceNfc, IReadOnlyList<IParsedMorph> morphs)
    {
        if (morphs.Count == 0)
            return surfaceNfc;
        var parts = new string[morphs.Count];
        for (var i = 0; i < morphs.Count; i++)
        {
            var m = morphs[i];
            parts[i] = $"{(int)m.Role}:{AnalysisUnits.Nfc(m.Gloss)}";
        }
        return $"{surfaceNfc}\0{string.Join('\u001f', parts)}";
    }

    static void ValidateOptions(CoocOptions opts, out HashSet<string> excludeSet)
    {
        if (opts.MinCount < 1)
            throw new ArgumentOutOfRangeException(nameof(opts), "MinCount must be at least 1.");
        if (!double.IsFinite(opts.MinExpected) || opts.MinExpected <= 0)
            throw new ArgumentOutOfRangeException(nameof(opts), "MinExpected must be greater than 0.");
        if (!double.IsFinite(opts.MinLlr) || opts.MinLlr < 0)
            throw new ArgumentOutOfRangeException(nameof(opts), "MinLlr must be at least 0.");
        if (opts.Limit < 1)
            throw new ArgumentOutOfRangeException(nameof(opts), "Limit must be at least 1.");

        excludeSet = new HashSet<string>(StringComparer.Ordinal);
        if (opts.Exclude is not null)
        {
            foreach (var raw in opts.Exclude)
            {
                var trimmed = AnalysisUnits.Nfc(raw.Trim());
                if (trimmed.Length > 0)
                    excludeSet.Add(trimmed);
            }
        }
    }

    static void RecordPair(
        int idA,
        int idB,
        int k,
        string word,
        int tokens,
        int[] bothCounts,
        Dictionary<long, Dictionary<string, int>> pairExamples)
    {
        var idx = (long)idA * k + idB;
        bothCounts[idx] += tokens;
        if (word.Length == 0)
            return;
        if (!pairExamples.TryGetValue(idx, out var map))
            pairExamples[idx] = map = new Dictionary<string, int>(StringComparer.Ordinal);
        map[word] = map.GetValueOrDefault(word) + tokens;
    }

    static List<WordExample> BuildExamples(
        int idA,
        int idB,
        int k,
        Dictionary<long, Dictionary<string, int>> pairExamples)
    {
        var idx = (long)idA * k + idB;
        if (!pairExamples.TryGetValue(idx, out var map))
            return [];
        return map
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Take(5)
            .Select(kv => new WordExample(kv.Key, kv.Value))
            .ToList();
    }
}
