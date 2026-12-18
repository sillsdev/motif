using System.Text.RegularExpressions;

namespace SIL.Motif.Analysis;

/// <summary>Options controlling ambiguity classification in <see cref="DoublesAnalyzer"/>.</summary>
public sealed record DoublesOptions(
    int Limit = 50,
    bool StripParens = false);

/// <summary>Token and type totals for one ambiguity class.</summary>
public sealed record DoublesClassCount(string Class, int Types, int Tokens);

/// <summary>Pair of surface forms sharing an identical gloss sequence across competing readings.</summary>
public sealed record DuplicateRoutePair(
    string Gloss,
    string TextA,
    string TextB,
    int Types,
    int Tokens,
    IReadOnlyList<string> Examples);

/// <summary>Ambiguous surface word ranked by frequency with its classification and readings.</summary>
public sealed record DoublesWordEntry(
    string Word,
    int Tokens,
    int AltCount,
    string Class,
    IReadOnlyList<string> Alts,
    IReadOnlyList<TargetEquivalent>? Equivalents);

/// <summary>Result of <see cref="DoublesAnalyzer.Analyze"/>.</summary>
public sealed record DoublesReport(
    int AnalysedWords,
    int AmbiguousWords,
    int UnparsedWords,
    int AmbiguousTypes,
    IReadOnlyList<DoublesClassCount> ClassCounts,
    IReadOnlyList<DuplicateRoutePair> DuplicateRoutePairs,
    IReadOnlyList<DoublesWordEntry> TopAmbiguous);

/// <summary>Classifies ambiguous words by whether competing readings share morphs, glosses, or stems.</summary>
public static partial class DoublesAnalyzer
{
    /// <summary>All competing readings have identical morph text and gloss sequences.</summary>
    public const string IdenticalMorphsAndGloss = "identical-morphs-and-gloss";

    /// <summary>At least two readings have identical gloss sequences but differ in morph surface segmentation.</summary>
    public const string IdenticalGlossDiffSurface = "identical-gloss-diff-surface";

    /// <summary>Readings share the same stem morph(s) and differ only in affix tags.</summary>
    public const string SameStemDiffTags = "same-stem-diff-tags";

    /// <summary>Readings differ in stem form or stem sense/gloss.</summary>
    public const string DiffStemOrSense = "diff-stem-or-sense";

    static readonly string[] ClassOrder =
    [
        IdenticalMorphsAndGloss,
        IdenticalGlossDiffSurface,
        SameStemDiffTags,
        DiffStemOrSense,
    ];

    [GeneratedRegex(@"\s*\([^)]*\)")]
    private static partial Regex ParenQualifierRegex();

    sealed record NormalizedMorph(string Text, string Gloss, MorphRole Role);

    /// <summary>Classifies ambiguous words across <paramref name="segments"/>.</summary>
    public static DoublesReport Analyze(
        IReadOnlyList<IParsedSegment> segments,
        DoublesOptions? options = null,
        TargetCorpusIndex? target = null)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var opts = options ?? new DoublesOptions();
        if (opts.Limit <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Limit must be at least 1.");

        var analysed = 0;
        var ambiguous = 0;
        var unparsed = 0;

        var ambigMap = new Dictionary<string, (int Tokens, IReadOnlyList<IParsedReading> Readings)>(StringComparer.Ordinal);
        var ambigSegments = target is null ? null : new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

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
                        var wNfc = AnalysisUnits.Nfc(word.Surface);
                        if (ambigMap.TryGetValue(wNfc, out var cur))
                            ambigMap[wNfc] = (cur.Tokens + 1, cur.Readings);
                        else
                            ambigMap[wNfc] = (1, word.Readings);

                        if (ambigSegments is not null && !string.IsNullOrEmpty(segment.Id))
                        {
                            if (!ambigSegments.TryGetValue(wNfc, out var set))
                                ambigSegments[wNfc] = set = new HashSet<string>(StringComparer.Ordinal);
                            set.Add(segment.Id);
                        }
                        break;
                    case ParsedWordKind.Unparsed:
                        unparsed++;
                        break;
                }
            }
        }

        var classTypes = ClassOrder.ToDictionary(c => c, _ => 0, StringComparer.Ordinal);
        var classTokens = ClassOrder.ToDictionary(c => c, _ => 0, StringComparer.Ordinal);
        var dupPairs = new Dictionary<(string Gloss, string TextA, string TextB), (int Types, int Tokens, List<(string Word, int Tokens)> Words)>();
        var classifiedWords = new List<(string Word, int Tokens, int AltCount, string Class, IReadOnlyList<string> Alts)>();

        foreach (var (word, (tokens, readings)) in ambigMap)
        {
            var parsedAlts = readings
                .Select(r => r.Morphs
                    .Select(m => new NormalizedMorph(AnalysisUnits.Nfc(m.Text), AnalysisUnits.Nfc(m.Gloss), m.Role))
                    .ToList())
                .ToList();

            var formattedAlts = parsedAlts
                .Select(ms => string.Join(' ', ms.Select(m => $"{m.Text}/{m.Gloss}")))
                .ToList();

            var classifyAlts = opts.StripParens
                ? parsedAlts
                    .Select(ms => ms.Select(m => new NormalizedMorph(m.Text, ParenQualifierRegex().Replace(m.Gloss, "").Trim(), m.Role)).ToList())
                    .ToList()
                : parsedAlts;

            var (cls, pairs) = Classify(classifyAlts);
            classTypes[cls] = classTypes[cls] + 1;
            classTokens[cls] = classTokens[cls] + tokens;

            foreach (var pair in pairs)
            {
                if (!dupPairs.TryGetValue(pair, out var acc))
                    acc = (0, 0, new List<(string, int)>());
                acc.Types += 1;
                acc.Tokens += tokens;
                acc.Words.Add((word, tokens));
                dupPairs[pair] = acc;
            }

            classifiedWords.Add((word, tokens, parsedAlts.Count, cls, formattedAlts));
        }

        var classCounts = ClassOrder
            .Select(c => new DoublesClassCount(c, classTypes[c], classTokens[c]))
            .ToList();

        var dupRoutePairs = dupPairs
            .Select(kv => new DuplicateRoutePair(
                kv.Key.Gloss,
                kv.Key.TextA,
                kv.Key.TextB,
                kv.Value.Types,
                kv.Value.Tokens,
                kv.Value.Words
                    .OrderByDescending(w => w.Tokens)
                    .ThenBy(w => w.Word, StringComparer.Ordinal)
                    .Take(5)
                    .Select(w => w.Word)
                    .ToList()))
            .OrderByDescending(p => p.Tokens)
            .ThenByDescending(p => p.Types)
            .ThenBy(p => p.Gloss, StringComparer.Ordinal)
            .ThenBy(p => p.TextA, StringComparer.Ordinal)
            .ThenBy(p => p.TextB, StringComparer.Ordinal)
            .Take(opts.Limit)
            .ToList();

        var topWords = classifiedWords
            .OrderByDescending(w => w.Tokens)
            .ThenBy(w => w.Word, StringComparer.Ordinal)
            .Take(opts.Limit)
            .Select(w =>
            {
                IReadOnlyList<TargetEquivalent>? eqs = null;
                if (target is not null && ambigSegments is not null)
                {
                    var segIds = ambigSegments.GetValueOrDefault(w.Word) ?? (IReadOnlyCollection<string>)Array.Empty<string>();
                    eqs = target.TopEquivalents(segIds, 3);
                }
                return new DoublesWordEntry(w.Word, w.Tokens, w.AltCount, w.Class, w.Alts, eqs);
            })
            .ToList();

        return new DoublesReport(
            analysed,
            ambiguous,
            unparsed,
            ambigMap.Count,
            classCounts,
            dupRoutePairs,
            topWords);
    }

    static (string Class, HashSet<(string Gloss, string TextA, string TextB)> Pairs) Classify(List<List<NormalizedMorph>> alts)
    {
        var pairs = new HashSet<(string Gloss, string TextA, string TextB)>();
        if (alts.Count <= 1)
            return (IdenticalMorphsAndGloss, pairs);

        var first = alts[0];
        if (alts.Skip(1).All(a => MorphsEqual(first, a)))
            return (IdenticalMorphsAndGloss, pairs);

        for (var i = 0; i < alts.Count; i++)
        {
            for (var j = i + 1; j < alts.Count; j++)
            {
                var a = alts[i];
                var b = alts[j];
                if (a.Count != b.Count)
                    continue;

                var sameGloss = true;
                var sameSurface = true;
                for (var k = 0; k < a.Count; k++)
                {
                    if (a[k].Gloss != b[k].Gloss)
                    {
                        sameGloss = false;
                        break;
                    }
                    if (a[k].Text != b[k].Text)
                        sameSurface = false;
                }
                if (!sameGloss || sameSurface)
                    continue;

                for (var k = 0; k < a.Count; k++)
                {
                    if (a[k].Text == b[k].Text)
                        continue;
                    var cmp = StringComparer.Ordinal.Compare(a[k].Text, b[k].Text);
                    var (tA, tB) = cmp <= 0 ? (a[k].Text, b[k].Text) : (b[k].Text, a[k].Text);
                    pairs.Add((a[k].Gloss, tA, tB));
                }
            }
        }

        if (pairs.Count > 0)
            return (IdenticalGlossDiffSurface, pairs);

        var firstStems = StemMorphs(first);
        if (alts.Skip(1).All(a => MorphsEqual(firstStems, StemMorphs(a))))
            return (SameStemDiffTags, pairs);

        return (DiffStemOrSense, pairs);
    }

    static List<NormalizedMorph> StemMorphs(List<NormalizedMorph> morphs)
    {
        var stems = morphs.Where(m => !m.Role.IsBoundAffix()).ToList();
        return stems.Count > 0 ? stems : morphs;
    }

    static bool MorphsEqual(List<NormalizedMorph> a, List<NormalizedMorph> b)
    {
        if (a.Count != b.Count)
            return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].Text != b[i].Text || a[i].Gloss != b[i].Gloss)
                return false;
        }
        return true;
    }
}
