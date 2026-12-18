namespace SIL.Motif.Analysis;

/// <summary>Options controlling residue (unparsed word) stem-matching and root-proposal analysis.</summary>
public sealed record ResidueOptions(
    ResidueSide Side = ResidueSide.Both,
    IReadOnlyDictionary<string, string>? ExternalStems = null,
    int MinTokens = 5,
    int MinStemLen = 3,
    int Limit = 50,
    ScriptFilterMode ScriptFilter = ScriptFilterMode.None,
    bool StripCombining = false,
    IReadOnlyDictionary<string, WordStemResult>? StemsMap = null);

/// <summary>Example unparsed word matched to a known stem.</summary>
public sealed record ResidueExample(string Word, string Stem, int Tokens);

/// <summary>Leftover affix-like residue grouped across one or more known stems.</summary>
public sealed record ResidueAffixGroup(
    string Leftover,
    string Side,
    int Tokens,
    int Types,
    int DistinctStems,
    string DominantStemFinal,
    double DominantStemFinalShare,
    string GapKind,
    bool NameLike,
    IReadOnlyList<ResidueExample> Examples,
    IReadOnlyList<TargetEquivalent>? Equivalents);

/// <summary>Leftover residue summary for a single stem.</summary>
public sealed record LeftoverSummary(string Leftover, string Side, int Tokens, int Types);

/// <summary>A known stem whose unparsed derivatives account for residue tokens.</summary>
public sealed record StemFailure(
    string Stem,
    string Gloss,
    string StemFinalRune,
    int Tokens,
    int Types,
    IReadOnlyList<LeftoverSummary> Leftovers,
    bool NameLike,
    IReadOnlyList<TargetEquivalent>? Equivalents);

/// <summary>An unmatched (or unexplained) unparsed word with optional target equivalents.</summary>
public sealed record UnmatchedWord(
    string Word,
    int Tokens,
    bool NameLike,
    IReadOnlyList<TargetEquivalent>? Equivalents);

/// <summary>Unmatched words grouped by their final 3 runes.</summary>
public sealed record UnmatchedFinalSummary(
    string Final3,
    int Tokens,
    int Types,
    IReadOnlyList<string> Examples);

/// <summary>Unknown stem proposed across unparsed words by <see cref="IStemFinder"/> candidates.</summary>
public sealed record ProposedRootGroup(
    string Stem,
    string Pos,
    int TotalTokens,
    int Types,
    int MaxAffixCount,
    IReadOnlyList<WordExample> Examples);

/// <summary>Result of <see cref="ResidueAnalyzer.Analyze"/>.</summary>
public sealed record ResidueReport(
    ResidueSide Side,
    int MinTokens,
    int MinStemLen,
    ScriptFilterMode ScriptFilter,
    bool StripCombining,
    int AnalysedTokens,
    int AmbiguousTokens,
    int UnparsedTokens,
    int UnparsedTypes,
    int KnownStemsCount,
    int MatchedKnownStemTokens,
    int MatchedKnownStemTypes,
    int UnmatchedTokens,
    int UnmatchedTypes,
    int FilteredNonVernacularTokens,
    int FilteredNonVernacularTypes,
    int UnknownStemKnownAffixesTokens,
    int UnknownStemKnownAffixesTypes,
    int UnknownStemBareTokens,
    int UnknownStemBareTypes,
    int UnexplainedTokens,
    int UnexplainedTypes,
    IReadOnlyList<ResidueAffixGroup> AffixGroups,
    IReadOnlyList<StemFailure> StemFailures,
    IReadOnlyList<ProposedRootGroup> ProposedRoots,
    IReadOnlyList<UnmatchedWord> UnexplainedTop,
    IReadOnlyList<UnmatchedFinalSummary> UnmatchedFinal3);

/// <summary>Matches unparsed words against known stems to surface missing affixes, sandhi gaps, and missing roots.</summary>
public static class ResidueAnalyzer
{
    sealed record StemEntry(
        string Key,
        int KeyRuneLen,
        string OriginalStem,
        string Gloss,
        string StemFinalRune);

    sealed record StemMatch(
        StemEntry Entry,
        string Side,
        string Leftover);

    sealed class ProposedRootAccumulator
    {
        public string Stem { get; }
        public string Pos { get; set; }
        public int TotalTokens { get; set; }
        public int Types { get; set; }
        public int MaxAffixCount { get; set; }
        public List<WordExample> Words { get; } = new();

        public ProposedRootAccumulator(string stem, string pos)
        {
            Stem = stem;
            Pos = pos;
        }
    }

    /// <summary>Analyzes unparsed residue tokens across <paramref name="segments"/>.</summary>
    public static ResidueReport Analyze(
        IReadOnlyList<IParsedSegment> segments,
        ResidueOptions? options = null,
        TargetCorpusIndex? target = null)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var opts = options ?? new ResidueOptions();
        if (opts.MinTokens < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MinTokens must be at least 1.");
        if (opts.MinStemLen < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MinStemLen must be at least 1.");
        if (opts.Limit <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Limit must be at least 1.");

        var analysedToks = 0;
        var ambiguousToks = 0;
        var unparsedToks = 0;
        var knownStems = new Dictionary<string, string>(StringComparer.Ordinal);
        var unparsedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var unparsedSegments = target is null ? null : new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var analysedSurfaces = opts.ScriptFilter == ScriptFilterMode.Auto ? new List<string>() : null;

        foreach (var segment in segments)
        {
            foreach (var word in segment.Words)
            {
                switch (word.Kind)
                {
                    case ParsedWordKind.Analysed:
                        analysedToks++;
                        var reading = AnalysisUnits.SelectReading(word);
                        if (reading is not null)
                        {
                            foreach (var morph in reading.Morphs)
                            {
                                if (morph.Role != MorphRole.Stem)
                                    continue;
                                var stemText = AnalysisUnits.Nfc(morph.Text);
                                if (AnalysisUnits.RuneLength(stemText) >= opts.MinStemLen)
                                    knownStems.TryAdd(stemText, AnalysisUnits.Nfc(morph.Gloss));
                            }
                        }
                        if (analysedSurfaces is not null)
                            analysedSurfaces.Add(AnalysisUnits.Nfc(word.Surface));
                        break;

                    case ParsedWordKind.Ambiguous:
                        ambiguousToks++;
                        break;

                    case ParsedWordKind.Unparsed:
                        unparsedToks++;
                        var wNfc = AnalysisUnits.Nfc(word.Surface);
                        if (wNfc.Length > 0)
                        {
                            unparsedCounts[wNfc] = unparsedCounts.GetValueOrDefault(wNfc) + 1;
                            if (unparsedSegments is not null && !string.IsNullOrEmpty(segment.Id))
                            {
                                if (!unparsedSegments.TryGetValue(wNfc, out var set))
                                    unparsedSegments[wNfc] = set = new HashSet<string>(StringComparer.Ordinal);
                                set.Add(segment.Id);
                            }
                        }
                        break;
                }
            }
        }

        if (opts.ExternalStems is not null)
        {
            foreach (var (rawStem, rawGloss) in opts.ExternalStems)
            {
                var stem = AnalysisUnits.Nfc(rawStem.Trim());
                if (AnalysisUnits.RuneLength(stem) < opts.MinStemLen)
                    continue;
                var gloss = AnalysisUnits.Nfc((rawGloss ?? "").Trim());
                knownStems.TryAdd(stem, gloss);
            }
        }

        var (suffixIndex, prefixIndex, strippedIndex) = BuildIndices(knownStems, opts.MinStemLen, opts.StripCombining);

        var filteredNonVernacularTokens = 0;
        var filteredNonVernacularTypes = 0;
        Dictionary<string, int> activeUnparsedCounts;
        if (opts.ScriptFilter == ScriptFilterMode.Auto)
        {
            var dominantBlock = ScriptFilter.ResolveDominantNonAsciiBlock(analysedSurfaces!);
            activeUnparsedCounts = new Dictionary<string, int>(unparsedCounts.Count, StringComparer.Ordinal);
            foreach (var (word, tok) in unparsedCounts)
            {
                if (ScriptFilter.IsVernacularWord(word, dominantBlock))
                {
                    activeUnparsedCounts[word] = tok;
                }
                else
                {
                    filteredNonVernacularTokens += tok;
                    filteredNonVernacularTypes++;
                }
            }
        }
        else
        {
            activeUnparsedCounts = unparsedCounts;
        }

        var stemsMap = opts.StemsMap;
        var matchedTokens = 0;
        var matchedTypes = 0;
        var unmatchedTokens = 0;
        var unmatchedTypes = 0;
        var unknownStemKnownAffixesTokens = 0;
        var unknownStemKnownAffixesTypes = 0;
        var unknownStemBareTokens = 0;
        var unknownStemBareTypes = 0;
        var unexplainedTokens = 0;
        var unexplainedTypes = 0;

        var matchedList = new List<(string Word, int Tokens, StemMatch Match)>();
        var unmatchedList = new List<(string Word, int Tokens)>();
        var unexplainedList = new List<(string Word, int Tokens)>();
        var proposedRootMap = new Dictionary<string, ProposedRootAccumulator>(StringComparer.Ordinal);

        foreach (var (word, tok) in activeUnparsedCounts)
        {
            var m = MatchWord(word, opts.Side, suffixIndex, prefixIndex);
            if (m is not null)
            {
                matchedTokens += tok;
                matchedTypes++;
                matchedList.Add((word, tok, m));
                continue;
            }

            unmatchedTokens += tok;
            unmatchedTypes++;
            unmatchedList.Add((word, tok));

            if (stemsMap is not null)
            {
                if (stemsMap.TryGetValue(word, out var ws) && ws.Candidates.Count > 0)
                {
                    var affixChoice = ws.Candidates.FirstOrDefault(c => c.AffixCount >= 1);
                    if (affixChoice is not null)
                    {
                        unknownStemKnownAffixesTokens += tok;
                        unknownStemKnownAffixesTypes++;
                        var stemKey = AnalysisUnits.Nfc(affixChoice.Stem);
                        var pos = FormatPos(ws.Candidates);
                        if (!proposedRootMap.TryGetValue(stemKey, out var acc))
                        {
                            acc = new ProposedRootAccumulator(stemKey, pos);
                            proposedRootMap[stemKey] = acc;
                        }
                        else if (string.IsNullOrEmpty(acc.Pos) && !string.IsNullOrEmpty(pos))
                        {
                            acc.Pos = pos;
                        }
                        acc.TotalTokens += tok;
                        acc.Types++;
                        if (affixChoice.AffixCount > acc.MaxAffixCount)
                            acc.MaxAffixCount = affixChoice.AffixCount;
                        acc.Words.Add(new WordExample(word, tok));
                    }
                    else
                    {
                        unknownStemBareTokens += tok;
                        unknownStemBareTypes++;
                    }
                }
                else
                {
                    unexplainedTokens += tok;
                    unexplainedTypes++;
                    unexplainedList.Add((word, tok));
                }
            }
            else
            {
                unexplainedTokens += tok;
                unexplainedTypes++;
                unexplainedList.Add((word, tok));
            }
        }

        var proposedRoots = stemsMap is null
            ? new List<ProposedRootGroup>()
            : proposedRootMap.Values
                .Select(acc => new ProposedRootGroup(
                    acc.Stem,
                    acc.Pos,
                    acc.TotalTokens,
                    acc.Types,
                    acc.MaxAffixCount,
                    acc.Words
                        .OrderByDescending(x => x.Tokens)
                        .ThenBy(x => x.Word, StringComparer.Ordinal)
                        .Take(5)
                        .ToList()))
                .OrderByDescending(r => r.TotalTokens)
                .ThenByDescending(r => r.Types)
                .ThenBy(r => r.Stem, StringComparer.Ordinal)
                .Take(opts.Limit)
                .ToList();

        var displayUnmatched = stemsMap is not null ? unexplainedList : unmatchedList;

        var affixGroups = BuildAffixGroups(matchedList, knownStems, strippedIndex, opts, target, unparsedSegments);
        var stemFailures = BuildStemFailures(matchedList, opts, target, unparsedSegments);
        var unexplainedTop = BuildUnmatchedTop(displayUnmatched, opts.Limit, target, unparsedSegments);
        var unmatchedFinal3 = BuildUnmatchedFinal3(displayUnmatched, opts.Limit);

        return new ResidueReport(
            opts.Side,
            opts.MinTokens,
            opts.MinStemLen,
            opts.ScriptFilter,
            opts.StripCombining,
            analysedToks,
            ambiguousToks,
            unparsedToks,
            unparsedCounts.Count,
            knownStems.Count,
            matchedTokens,
            matchedTypes,
            unmatchedTokens,
            unmatchedTypes,
            filteredNonVernacularTokens,
            filteredNonVernacularTypes,
            unknownStemKnownAffixesTokens,
            unknownStemKnownAffixesTypes,
            unknownStemBareTokens,
            unknownStemBareTypes,
            unexplainedTokens,
            unexplainedTypes,
            affixGroups,
            stemFailures,
            proposedRoots,
            unexplainedTop,
            unmatchedFinal3);
    }

    static string FormatPos(IReadOnlyList<StemCandidate> candidates)
    {
        if (candidates.Count == 0)
            return "";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var parts = new List<string>();
        foreach (var c in candidates)
        {
            if (!string.IsNullOrEmpty(c.Category) && seen.Add(c.Category))
                parts.Add(c.Category);
        }
        return parts.Count == 0 ? "" : string.Join("/", parts);
    }

    static (Dictionary<string, StemEntry> SuffixIndex, Dictionary<string, StemEntry> PrefixIndex, HashSet<string> StrippedKeys) BuildIndices(
        Dictionary<string, string> knownStems,
        int minStemLen,
        bool stripCombining)
    {
        var suffixIndex = new Dictionary<string, StemEntry>(StringComparer.Ordinal);
        var prefixIndex = new Dictionary<string, StemEntry>(StringComparer.Ordinal);
        var strippedKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (stem, gloss) in knownStems)
        {
            var runeLen = AnalysisUnits.RuneLength(stem);
            var finalRune = AnalysisUnits.LastRune(stem) ?? "";
            var exact = new StemEntry(stem, runeLen, stem, gloss, finalRune);
            suffixIndex[stem] = exact;
            prefixIndex[stem] = exact;

            var stripped = stripCombining
                ? AnalysisUnits.StripTrailingCombiningMarks(stem)
                : AnalysisUnits.StripTrailingNonSpacingMarks(stem);
            if (stripped.Length > 0 && stripped != stem)
            {
                var strippedLen = AnalysisUnits.RuneLength(stripped);
                if (strippedLen >= minStemLen)
                {
                    strippedKeys.Add(stripped);
                    if (!suffixIndex.ContainsKey(stripped))
                        suffixIndex[stripped] = new StemEntry(stripped, strippedLen, stem, gloss, finalRune);
                }
            }
        }

        return (suffixIndex, prefixIndex, strippedKeys);
    }

    static StemMatch? MatchWord(
        string word,
        ResidueSide side,
        Dictionary<string, StemEntry> suffixIndex,
        Dictionary<string, StemEntry> prefixIndex)
    {
        StemMatch? suf = null;
        if (side is ResidueSide.Suffix or ResidueSide.Both)
        {
            for (var len = word.Length - 1; len >= 1; len--)
            {
                if (char.IsLowSurrogate(word[len]))
                    continue;
                var candidate = word[..len];
                if (suffixIndex.TryGetValue(candidate, out var entry))
                {
                    suf = new StemMatch(entry, "suffix", word[len..]);
                    break;
                }
            }
        }

        StemMatch? pre = null;
        if (side is ResidueSide.Prefix or ResidueSide.Both)
        {
            for (var start = 1; start < word.Length; start++)
            {
                if (char.IsLowSurrogate(word[start]))
                    continue;
                var candidate = word[start..];
                if (prefixIndex.TryGetValue(candidate, out var entry))
                {
                    pre = new StemMatch(entry, "prefix", word[..start]);
                    break;
                }
            }
        }

        if (suf is null)
            return pre;
        if (pre is null)
            return suf;
        return pre.Entry.KeyRuneLen > suf.Entry.KeyRuneLen ? pre : suf;
    }

    static List<ResidueAffixGroup> BuildAffixGroups(
        List<(string Word, int Tokens, StemMatch Match)> matchedList,
        Dictionary<string, string> knownStems,
        HashSet<string> strippedKeys,
        ResidueOptions opts,
        TargetCorpusIndex? target,
        Dictionary<string, HashSet<string>>? unparsedSegments)
    {
        return matchedList
            .GroupBy(x => (x.Match.Side, x.Match.Leftover))
            .Select(g =>
            {
                var items = g.ToList();
                var tokens = items.Sum(x => x.Tokens);
                var types = items.Count;
                var stems = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var item in items)
                    stems.TryAdd(item.Match.Entry.OriginalStem, item.Match.Entry.StemFinalRune);

                var distinctStems = stems.Count;
                var (domFinal, domCount) = stems.Values
                    .GroupBy(r => r, StringComparer.Ordinal)
                    .Select(rg => (Rune: rg.Key, Count: rg.Count()))
                    .OrderByDescending(x => x.Count)
                    .ThenBy(x => x.Rune, StringComparer.Ordinal)
                    .First();
                var domShare = distinctStems > 0 ? (double)domCount / distinctStems : 0.0;

                var leftover = g.Key.Leftover;
                var strippedLeftover = opts.StripCombining
                    ? AnalysisUnits.StripTrailingCombiningMarks(leftover)
                    : AnalysisUnits.StripTrailingNonSpacingMarks(leftover);
                var isCompound = AnalysisUnits.RuneLength(leftover) >= opts.MinStemLen &&
                    (knownStems.ContainsKey(leftover)
                     || strippedKeys.Contains(leftover)
                     || knownStems.ContainsKey(strippedLeftover));

                var gapKind = isCompound
                    ? "possible-compound"
                    : distinctStems >= 3 && domShare >= 0.75
                        ? "missing-rule-or-sandhi"
                        : distinctStems >= 3
                            ? "missing-affix-or-allomorph"
                            : "single-stem-or-few";

                var examples = items
                    .OrderByDescending(x => x.Tokens)
                    .ThenBy(x => x.Word, StringComparer.Ordinal)
                    .Take(6)
                    .Select(x => new ResidueExample(x.Word, x.Match.Entry.OriginalStem, x.Tokens))
                    .ToList();

                IReadOnlyList<TargetEquivalent>? eqs = null;
                var nameLike = false;
                if (target is not null && unparsedSegments is not null)
                {
                    var segIds = CollectSegments(items.Select(x => x.Word), unparsedSegments);
                    eqs = target.TopEquivalents(segIds, 5);
                    nameLike = target.IsNameLike(eqs.FirstOrDefault()?.Token);
                }

                return new ResidueAffixGroup(
                    leftover,
                    g.Key.Side,
                    tokens,
                    types,
                    distinctStems,
                    domFinal,
                    domShare,
                    gapKind,
                    nameLike,
                    examples,
                    eqs);
            })
            .Where(g => g.Tokens >= opts.MinTokens)
            .OrderByDescending(g => g.Tokens)
            .ThenBy(g => g.Side, StringComparer.Ordinal)
            .ThenBy(g => g.Leftover, StringComparer.Ordinal)
            .Take(opts.Limit)
            .ToList();
    }

    static List<StemFailure> BuildStemFailures(
        List<(string Word, int Tokens, StemMatch Match)> matchedList,
        ResidueOptions opts,
        TargetCorpusIndex? target,
        Dictionary<string, HashSet<string>>? unparsedSegments)
    {
        return matchedList
            .GroupBy(x => x.Match.Entry.OriginalStem, StringComparer.Ordinal)
            .Select(g =>
            {
                var items = g.ToList();
                var first = items[0].Match.Entry;
                var tokens = items.Sum(x => x.Tokens);
                var types = items.Count;
                var leftovers = items
                    .GroupBy(x => (x.Match.Leftover, x.Match.Side))
                    .Select(lg => new LeftoverSummary(lg.Key.Leftover, lg.Key.Side, lg.Sum(x => x.Tokens), lg.Count()))
                    .OrderByDescending(l => l.Tokens)
                    .ThenBy(l => l.Side, StringComparer.Ordinal)
                    .ThenBy(l => l.Leftover, StringComparer.Ordinal)
                    .Take(8)
                    .ToList();

                IReadOnlyList<TargetEquivalent>? eqs = null;
                var nameLike = false;
                if (target is not null && unparsedSegments is not null)
                {
                    var segIds = CollectSegments(items.Select(x => x.Word), unparsedSegments);
                    eqs = target.TopEquivalents(segIds, 3);
                    nameLike = target.IsNameLike(eqs.FirstOrDefault()?.Token);
                }

                return new StemFailure(
                    g.Key,
                    first.Gloss,
                    first.StemFinalRune,
                    tokens,
                    types,
                    leftovers,
                    nameLike,
                    eqs);
            })
            .Where(s => s.Tokens >= opts.MinTokens)
            .OrderByDescending(s => s.Tokens)
            .ThenBy(s => s.Stem, StringComparer.Ordinal)
            .Take(opts.Limit)
            .ToList();
    }

    static List<UnmatchedWord> BuildUnmatchedTop(
        List<(string Word, int Tokens)> unmatchedList,
        int limit,
        TargetCorpusIndex? target,
        Dictionary<string, HashSet<string>>? unparsedSegments)
    {
        return unmatchedList
            .OrderByDescending(x => x.Tokens)
            .ThenBy(x => x.Word, StringComparer.Ordinal)
            .Take(limit)
            .Select(x =>
            {
                IReadOnlyList<TargetEquivalent>? eqs = null;
                var nameLike = false;
                if (target is not null && unparsedSegments is not null)
                {
                    var segIds = unparsedSegments.GetValueOrDefault(x.Word) ?? (IReadOnlyCollection<string>)Array.Empty<string>();
                    eqs = target.TopEquivalents(segIds, 3);
                    nameLike = target.IsNameLike(eqs.FirstOrDefault()?.Token);
                }
                return new UnmatchedWord(x.Word, x.Tokens, nameLike, eqs);
            })
            .ToList();
    }

    static List<UnmatchedFinalSummary> BuildUnmatchedFinal3(List<(string Word, int Tokens)> unmatchedList, int limit)
    {
        return unmatchedList
            .GroupBy(x => AnalysisUnits.TailUnits(x.Word, 3, UnitKind.Rune), StringComparer.Ordinal)
            .Select(g => new UnmatchedFinalSummary(
                g.Key,
                g.Sum(x => x.Tokens),
                g.Count(),
                g.OrderByDescending(x => x.Tokens).ThenBy(x => x.Word, StringComparer.Ordinal).Take(5).Select(x => x.Word).ToList()))
            .OrderByDescending(x => x.Tokens)
            .ThenBy(x => x.Final3, StringComparer.Ordinal)
            .Take(limit)
            .ToList();
    }

    static HashSet<string> CollectSegments(IEnumerable<string> words, Dictionary<string, HashSet<string>> unparsedSegments)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var w in words)
        {
            if (unparsedSegments.TryGetValue(w, out var segs))
            {
                foreach (var id in segs)
                    set.Add(id);
            }
        }
        return set;
    }
}
