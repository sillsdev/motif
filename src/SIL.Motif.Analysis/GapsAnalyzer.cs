namespace SIL.Motif.Analysis;

/// <summary>Options controlling paradigm-gap detection in <see cref="GapsAnalyzer"/>.</summary>
public sealed record GapsOptions(
    int MinStemTokens = 20,
    int MinStemCells = 2,
    int MinCellTokens = 50,
    double MinExpected = 5.0,
    double MaxP = 0.05,
    int MinCohortStems = 5,
    int MinSharedCells = 2,
    IReadOnlyList<string>? Cells = null,
    IReadOnlyList<string>? Exclude = null,
    int Limit = 50);

/// <summary>A statistically unexpected missing paradigm cell for a stem relative to its cohort.</summary>
public sealed record GapEntry(
    string Stem,
    int StemTokens,
    int AttestedCellCount,
    IReadOnlyDictionary<string, int> AttestedCells,
    IReadOnlyList<WordExample> StemForms,
    string MissingCell,
    int CohortStems,
    int CohortTotalTokens,
    int CohortCellTokens,
    double CohortRate,
    double Expected,
    double PZero,
    IReadOnlyList<WordExample> UnparsedHints);

/// <summary>Result of <see cref="GapsAnalyzer.Analyze"/>.</summary>
public sealed record GapsReport(
    int AnalysedWords,
    int AmbiguousWords,
    int UnparsedWords,
    int CandidateStems,
    int CandidateCells,
    int TotalGapsFound,
    IReadOnlyList<GapEntry> Gaps);

/// <summary>Detects missing paradigm cells using cohort-scoped exact binomial expectations.</summary>
public static class GapsAnalyzer
{
    sealed class StemAccumulator
    {
        public int Id { get; }
        public string Key { get; }
        public int TotalTokens { get; set; }
        public Dictionary<int, int> CellTokens { get; } = new();
        public Dictionary<string, int> SurfaceCounts { get; } = new(StringComparer.Ordinal);
        public int[] ScopeCellIds { get; set; } = [];
        public int[] CandidateCellIds { get; set; } = [];
        public int[] CandidateCellCounts { get; set; } = [];
        public bool IsEligible { get; set; }

        public StemAccumulator(int id, string key)
        {
            Id = id;
            Key = key;
        }
    }

    /// <summary>Finds cohort-scoped paradigm gaps across <paramref name="segments"/>.</summary>
    public static GapsReport Analyze(IReadOnlyList<IParsedSegment> segments, GapsOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var opts = options ?? new GapsOptions();
        ValidateOptions(opts, out var explicitCells, out var excludeSet);

        var analysed = 0;
        var ambiguous = 0;
        var unparsed = 0;

        var cellIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var cellNames = new List<string>();
        var cellTotals = new List<int>();

        int GetCellId(string cellName)
        {
            if (cellIds.TryGetValue(cellName, out var id))
                return id;
            id = cellNames.Count;
            cellIds[cellName] = id;
            cellNames.Add(cellName);
            cellTotals.Add(0);
            return id;
        }

        var stemMap = new Dictionary<string, StemAccumulator>(StringComparer.Ordinal);
        var stems = new List<StemAccumulator>();
        var unparsedCounts = new Dictionary<string, int>(StringComparer.Ordinal);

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
                        var wNfc = AnalysisUnits.Nfc(word.Surface);
                        if (wNfc.Length > 0)
                            unparsedCounts[wNfc] = unparsedCounts.GetValueOrDefault(wNfc) + 1;
                        continue;
                    default:
                        continue;
                }

                var reading = AnalysisUnits.SelectReading(word);
                if (reading is null || reading.Morphs.Count == 0)
                    continue;

                IParsedMorph? stemMorph = null;
                var affixes = new List<string>();
                foreach (var morph in reading.Morphs)
                {
                    if (morph.Role.IsBoundAffix())
                    {
                        var gloss = AnalysisUnits.Nfc(morph.Gloss);
                        if (gloss.Length > 0 && !excludeSet.Contains(gloss))
                            affixes.Add(gloss);
                    }
                    else if (morph.Role == MorphRole.Stem && stemMorph is null)
                    {
                        stemMorph = morph;
                    }
                }

                if (stemMorph is null)
                    continue;

                var stemText = AnalysisUnits.Nfc(stemMorph.Text);
                var stemGloss = AnalysisUnits.Nfc(stemMorph.Gloss);
                var stemKey = string.IsNullOrEmpty(stemGloss) ? stemText : stemGloss;
                if (stemKey.Length == 0)
                    continue;

                var cellKey = affixes.Count == 0 ? "BARE" : string.Join("+", affixes);
                var cid = GetCellId(cellKey);
                cellTotals[cid]++;

                if (!stemMap.TryGetValue(stemKey, out var stem))
                {
                    stem = new StemAccumulator(stems.Count, stemKey);
                    stemMap[stemKey] = stem;
                    stems.Add(stem);
                }

                stem.TotalTokens++;
                stem.CellTokens[cid] = stem.CellTokens.GetValueOrDefault(cid) + 1;
                if (stemText.Length > 0)
                    stem.SurfaceCounts[stemText] = stem.SurfaceCounts.GetValueOrDefault(stemText) + 1;
            }
        }

        var candidateCellSet = new HashSet<int>();
        var candidateCellList = new List<int>();
        int candidateCellNamesCount;

        if (explicitCells is not null)
        {
            candidateCellNamesCount = explicitCells.Count;
            foreach (var cellName in explicitCells)
            {
                if (cellIds.TryGetValue(cellName, out var cid) && candidateCellSet.Add(cid))
                    candidateCellList.Add(cid);
            }
        }
        else
        {
            for (var cid = 0; cid < cellNames.Count; cid++)
            {
                if (cellTotals[cid] >= opts.MinCellTokens)
                {
                    candidateCellSet.Add(cid);
                    candidateCellList.Add(cid);
                }
            }
            candidateCellNamesCount = candidateCellList.Count;
        }

        var candidateCellIds = candidateCellList.ToArray();
        Array.Sort(candidateCellIds);

        var candidateStems = new List<StemAccumulator>();
        var minEligibleScopeCells = explicitCells is not null && opts.MinSharedCells == 0 ? 1 : opts.MinSharedCells;
        var stemsByScopeCell = new Dictionary<int, List<int>>();
        var eligibleStems = new List<StemAccumulator>();

        foreach (var s in stems)
        {
            var scopeCells = new List<int>();
            var candCells = new List<(int Cid, int Count)>();

            foreach (var (cid, cnt) in s.CellTokens)
            {
                if (explicitCells is null || candidateCellSet.Contains(cid))
                    scopeCells.Add(cid);
                if (candidateCellSet.Contains(cid))
                    candCells.Add((cid, cnt));
            }

            scopeCells.Sort();
            candCells.Sort((a, b) => a.Cid.CompareTo(b.Cid));

            s.ScopeCellIds = scopeCells.ToArray();
            s.CandidateCellIds = candCells.Select(x => x.Cid).ToArray();
            s.CandidateCellCounts = candCells.Select(x => x.Count).ToArray();

            if (s.ScopeCellIds.Length >= minEligibleScopeCells)
            {
                s.IsEligible = true;
                eligibleStems.Add(s);
                if (opts.MinSharedCells >= 1)
                {
                    foreach (var cid in s.ScopeCellIds)
                    {
                        if (!stemsByScopeCell.TryGetValue(cid, out var list))
                            stemsByScopeCell[cid] = list = new List<int>();
                        list.Add(s.Id);
                    }
                }
            }

            if (s.TotalTokens >= opts.MinStemTokens && s.ScopeCellIds.Length >= opts.MinStemCells)
                candidateStems.Add(s);
        }

        var globalEligibleCount = eligibleStems.Count;
        var globalEligibleTokens = 0;
        var globalCellTokens = new int[cellNames.Count];
        if (opts.MinSharedCells == 0)
        {
            foreach (var o in eligibleStems)
            {
                globalEligibleTokens += o.TotalTokens;
                for (var i = 0; i < o.CandidateCellIds.Length; i++)
                    globalCellTokens[o.CandidateCellIds[i]] += o.CandidateCellCounts[i];
            }
        }

        var sharedCounts = new int[stems.Count];
        var touched = new List<int>();
        var cohortCellTokens = new int[cellNames.Count];
        var rawGaps = new List<(StemAccumulator Stem, int MissingCid, int CohortStems, int CohortTotalTokens, int CohortCellTokens, double CohortRate, double Expected, double PZero)>();

        foreach (var s in candidateStems)
        {
            if (candidateCellIds.Length == 0)
                continue;

            int cohortCount;
            int cohortTotalTokens;

            if (opts.MinSharedCells == 0)
            {
                cohortCount = globalEligibleCount - (s.IsEligible ? 1 : 0);
                if (cohortCount < opts.MinCohortStems)
                    continue;

                cohortTotalTokens = globalEligibleTokens - (s.IsEligible ? s.TotalTokens : 0);
                if (cohortTotalTokens <= 0)
                    continue;

                EvaluateMissingCells(s, candidateCellIds, cohortCount, cohortTotalTokens, globalCellTokens, opts, rawGaps);
                continue;
            }

            foreach (var cid in s.ScopeCellIds)
            {
                if (!stemsByScopeCell.TryGetValue(cid, out var bucket))
                    continue;
                foreach (var otherId in bucket)
                {
                    if (otherId == s.Id)
                        continue;
                    if (sharedCounts[otherId] == 0)
                        touched.Add(otherId);
                    sharedCounts[otherId]++;
                }
            }

            cohortCount = 0;
            cohortTotalTokens = 0;
            Array.Clear(cohortCellTokens);

            foreach (var otherId in touched)
            {
                var shared = sharedCounts[otherId];
                sharedCounts[otherId] = 0;
                if (shared < opts.MinSharedCells)
                    continue;

                var other = stems[otherId];
                cohortCount++;
                cohortTotalTokens += other.TotalTokens;
                for (var i = 0; i < other.CandidateCellIds.Length; i++)
                    cohortCellTokens[other.CandidateCellIds[i]] += other.CandidateCellCounts[i];
            }
            touched.Clear();

            if (cohortCount < opts.MinCohortStems || cohortTotalTokens <= 0)
                continue;

            EvaluateMissingCells(s, candidateCellIds, cohortCount, cohortTotalTokens, cohortCellTokens, opts, rawGaps);
        }

        var sortedGaps = rawGaps
            .OrderByDescending(g => g.Expected)
            .ThenByDescending(g => g.Stem.TotalTokens)
            .ThenBy(g => g.Stem.Key, StringComparer.Ordinal)
            .ThenBy(g => cellNames[g.MissingCid], StringComparer.Ordinal)
            .ToList();

        var totalGapsFound = sortedGaps.Count;
        var topGaps = sortedGaps.Take(opts.Limit).ToList();

        var unparsedByPrefix3 = topGaps.Count > 0 && unparsedCounts.Count > 0
            ? BuildUnparsedIndex(unparsedCounts)
            : null;

        var stemCache = new Dictionary<int, (IReadOnlyDictionary<string, int> AttestedCells, IReadOnlyList<WordExample> StemForms, IReadOnlyList<WordExample> Hints)>();
        var entries = new List<GapEntry>(topGaps.Count);

        foreach (var g in topGaps)
        {
            if (!stemCache.TryGetValue(g.Stem.Id, out var cached))
            {
                var attested = g.Stem.CellTokens
                    .OrderByDescending(kv => kv.Value)
                    .ThenBy(kv => cellNames[kv.Key], StringComparer.Ordinal)
                    .ToDictionary(kv => cellNames[kv.Key], kv => kv.Value, StringComparer.Ordinal);

                var forms = g.Stem.SurfaceCounts
                    .OrderByDescending(kv => kv.Value)
                    .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => new WordExample(kv.Key, kv.Value))
                    .ToList();

                var hints = FindUnparsedHints(g.Stem.SurfaceCounts.Keys, unparsedByPrefix3);
                cached = (attested, forms, hints);
                stemCache[g.Stem.Id] = cached;
            }

            entries.Add(new GapEntry(
                g.Stem.Key,
                g.Stem.TotalTokens,
                g.Stem.CellTokens.Count,
                cached.AttestedCells,
                cached.StemForms,
                cellNames[g.MissingCid],
                g.CohortStems,
                g.CohortTotalTokens,
                g.CohortCellTokens,
                g.CohortRate,
                g.Expected,
                g.PZero,
                cached.Hints));
        }

        return new GapsReport(
            analysed,
            ambiguous,
            unparsed,
            candidateStems.Count,
            candidateCellNamesCount,
            totalGapsFound,
            entries);
    }

    static void ValidateOptions(GapsOptions opts, out HashSet<string>? explicitCells, out HashSet<string> excludeSet)
    {
        if (opts.MinStemTokens < 1)
            throw new ArgumentOutOfRangeException(nameof(opts), "MinStemTokens must be at least 1.");
        if (opts.MinStemCells < 1)
            throw new ArgumentOutOfRangeException(nameof(opts), "MinStemCells must be at least 1.");
        if (opts.MinCellTokens < 1)
            throw new ArgumentOutOfRangeException(nameof(opts), "MinCellTokens must be at least 1.");
        if (!double.IsFinite(opts.MinExpected) || opts.MinExpected <= 0)
            throw new ArgumentOutOfRangeException(nameof(opts), "MinExpected must be greater than 0.");
        if (!double.IsFinite(opts.MaxP) || opts.MaxP <= 0 || opts.MaxP > 1.0)
            throw new ArgumentOutOfRangeException(nameof(opts), "MaxP must be in (0, 1].");
        if (opts.MinCohortStems < 1)
            throw new ArgumentOutOfRangeException(nameof(opts), "MinCohortStems must be at least 1.");
        if (opts.MinSharedCells < 0)
            throw new ArgumentOutOfRangeException(nameof(opts), "MinSharedCells must be at least 0.");
        if (opts.Limit < 1)
            throw new ArgumentOutOfRangeException(nameof(opts), "Limit must be at least 1.");

        explicitCells = null;
        if (opts.Cells is not null)
        {
            explicitCells = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in opts.Cells)
            {
                var trimmed = AnalysisUnits.Nfc(raw.Trim());
                if (trimmed.Length > 0)
                    explicitCells.Add(trimmed);
            }
            if (explicitCells.Count == 0)
                throw new ArgumentException("Cells must list at least one non-empty cell.", nameof(opts));
        }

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

    static void EvaluateMissingCells(
        StemAccumulator s,
        int[] candidateCellIds,
        int cohortCount,
        int cohortTotalTokens,
        int[] cohortCellTokens,
        GapsOptions opts,
        List<(StemAccumulator Stem, int MissingCid, int CohortStems, int CohortTotalTokens, int CohortCellTokens, double CohortRate, double Expected, double PZero)> rawGaps)
    {
        foreach (var cid in candidateCellIds)
        {
            if (s.CellTokens.ContainsKey(cid))
                continue;

            var cellToks = cohortCellTokens[cid];
            if (cellToks <= 0)
                continue;

            var pC = (double)cellToks / cohortTotalTokens;
            var expected = s.TotalTokens * pC;
            if (expected < opts.MinExpected)
                continue;

            var pZero = AnalysisUnits.BinomialPZero(pC, s.TotalTokens);
            if (pZero > opts.MaxP)
                continue;

            rawGaps.Add((s, cid, cohortCount, cohortTotalTokens, cellToks, pC, expected, pZero));
        }
    }

    static Dictionary<string, List<(string Word, int Tokens)>> BuildUnparsedIndex(Dictionary<string, int> unparsedCounts)
    {
        var index = new Dictionary<string, List<(string Word, int Tokens)>>(StringComparer.Ordinal);
        foreach (var (word, tokens) in unparsedCounts)
        {
            var p3 = FirstThreeRunes(word);
            if (p3 is null)
                continue;
            if (!index.TryGetValue(p3, out var list))
                index[p3] = list = new List<(string Word, int Tokens)>();
            list.Add((word, tokens));
        }
        return index;
    }

    static List<WordExample> FindUnparsedHints(
        IEnumerable<string> surfaceForms,
        Dictionary<string, List<(string Word, int Tokens)>>? unparsedByPrefix3)
    {
        if (unparsedByPrefix3 is null)
            return [];

        var prefixes = new List<(string Prefix, int RuneLen)>();
        var seenPrefixes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var form in surfaceForms)
        {
            var norm = AnalysisUnits.StripTrailingNonSpacingMarks(form);
            var rlen = AnalysisUnits.RuneLength(norm);
            if (rlen >= 3 && seenPrefixes.Add(norm))
                prefixes.Add((norm, rlen));
        }

        if (prefixes.Count == 0)
            return [];
        prefixes.Sort((a, b) => b.RuneLen.CompareTo(a.RuneLen));

        var matches = new Dictionary<string, (int Tokens, int PrefixRuneLen)>(StringComparer.Ordinal);
        foreach (var (prefix, rlen) in prefixes)
        {
            var p3 = FirstThreeRunes(prefix);
            if (p3 is null || !unparsedByPrefix3.TryGetValue(p3, out var bucket))
                continue;

            foreach (var (word, tokens) in bucket)
            {
                if (!word.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                if (!matches.TryGetValue(word, out var prev) || rlen > prev.PrefixRuneLen)
                    matches[word] = (tokens, rlen);
            }
        }

        return matches
            .OrderByDescending(kv => kv.Value.Tokens)
            .ThenByDescending(kv => kv.Value.PrefixRuneLen)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Take(5)
            .Select(kv => new WordExample(kv.Key, kv.Value.Tokens))
            .ToList();
    }

    static string? FirstThreeRunes(string s)
    {
        var count = 0;
        var utf16End = 0;
        foreach (var r in s.EnumerateRunes())
        {
            utf16End += r.Utf16SequenceLength;
            count++;
            if (count == 3)
                return s[..utf16End];
        }
        return null;
    }
}
