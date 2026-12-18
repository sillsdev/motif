using System.Globalization;
using System.Text;

namespace SIL.Motif.Analysis;

/// <summary>Segmentation unit for phonological context extraction.</summary>
public enum UnitKind
{
    /// <summary>Unicode scalar values (runes).</summary>
    Rune,

    /// <summary>Unicode extended grapheme clusters.</summary>
    Grapheme,
}

/// <summary>Filter mode for non-vernacular tokens in residue analysis.</summary>
public enum ScriptFilterMode
{
    /// <summary>Infer dominant non-ASCII script block from analysed words and exclude zero-letter or out-of-block tokens.</summary>
    Auto,

    /// <summary>Keep all unparsed tokens without script filtering.</summary>
    None,
}

/// <summary>Which side(s) to scan when matching known stems against unparsed words.</summary>
public enum ResidueSide
{
    /// <summary>Known stem on the left, leftover on the right.</summary>
    Suffix,

    /// <summary>Known stem on the right, leftover on the left.</summary>
    Prefix,

    /// <summary>Try both sides and keep the longer stem match.</summary>
    Both,
}

/// <summary>Which morphemes participate in co-occurrence counts.</summary>
public enum CoocScope
{
    /// <summary>Bound affixes only, restricted to multi-morpheme words.</summary>
    AffixAffix,

    /// <summary>All morphemes across all analysed words.</summary>
    All,
}

/// <summary>Direction filter for co-occurrence results.</summary>
public enum CoocDirection
{
    /// <summary>Report both over-represented and under-represented pairs.</summary>
    Both,

    /// <summary>Report only pairs occurring more often than expected.</summary>
    Over,

    /// <summary>Report only pairs occurring less often than expected.</summary>
    Under,
}

/// <summary>Unicode normalization, unit splitting, script filtering, and distributional statistics helpers.</summary>
public static class AnalysisUnits
{
    /// <summary>Normalizes a string to Unicode Normalization Form C.</summary>
    public static string Nfc(string s) => s.Normalize(NormalizationForm.FormC);

    /// <summary>Counts Unicode scalar values in <paramref name="s"/>.</summary>
    public static int RuneLength(string s)
    {
        var count = 0;
        foreach (var _ in s.EnumerateRunes())
            count++;
        return count;
    }

    /// <summary>Splits <paramref name="s"/> into NFC-normalized runes or grapheme clusters.</summary>
    public static List<string> Split(string s, UnitKind kind)
    {
        var nfc = Nfc(s);
        var result = new List<string>();
        if (kind == UnitKind.Rune)
        {
            foreach (var r in nfc.EnumerateRunes())
                result.Add(r.ToString());
            return result;
        }

        var en = StringInfo.GetTextElementEnumerator(nfc);
        while (en.MoveNext())
            result.Add(en.GetTextElement());
        return result;
    }

    /// <summary>Returns the first <paramref name="count"/> units of <paramref name="s"/>.</summary>
    public static string HeadUnits(string s, int count, UnitKind kind)
    {
        if (count <= 0)
            throw new ArgumentOutOfRangeException(nameof(count), "Context count must be at least 1.");
        var units = Split(s, kind);
        return units.Count == 0 ? "" : string.Concat(units.Take(Math.Min(count, units.Count)));
    }

    /// <summary>Returns the last <paramref name="count"/> units of <paramref name="s"/>.</summary>
    public static string TailUnits(string s, int count, UnitKind kind)
    {
        if (count <= 0)
            throw new ArgumentOutOfRangeException(nameof(count), "Context count must be at least 1.");
        var units = Split(s, kind);
        if (units.Count == 0)
            return "";
        var skip = Math.Max(0, units.Count - count);
        return string.Concat(units.Skip(skip));
    }

    /// <summary>Returns the final rune of <paramref name="s"/> after NFC normalization, or null if empty.</summary>
    public static string? LastRune(string s)
    {
        string? last = null;
        foreach (var r in Nfc(s).EnumerateRunes())
            last = r.ToString();
        return last;
    }

    /// <summary>Strips leading and trailing morpheme boundary markers (<c>-</c> and <c>=</c>).</summary>
    public static string StripAffixMarkers(string s) => s.Trim('-', '=');

    /// <summary>Returns true when <paramref name="text"/> represents a zero morpheme (<c>^0</c>, <c>∅</c>, or <c>0</c> after marker stripping).</summary>
    public static bool IsZeroMorpheme(string text) =>
        !string.IsNullOrEmpty(text) && StripAffixMarkers(text) is "^0" or "∅" or "0";

    /// <summary>Strips trailing Unicode non-spacing marks (<see cref="UnicodeCategory.NonSpacingMark"/>).</summary>
    public static string StripTrailingNonSpacingMarks(string s) =>
        StripTrailingMarks(s, includeSpacingCombining: false);

    /// <summary>Strips trailing Unicode combining marks (<see cref="UnicodeCategory.NonSpacingMark"/> and <see cref="UnicodeCategory.SpacingCombiningMark"/>).</summary>
    public static string StripTrailingCombiningMarks(string s) =>
        StripTrailingMarks(s, includeSpacingCombining: true);

    static string StripTrailingMarks(string s, bool includeSpacingCombining)
    {
        var runes = new List<Rune>();
        foreach (var r in Nfc(s).EnumerateRunes())
            runes.Add(r);

        while (runes.Count > 0)
        {
            var cat = Rune.GetUnicodeCategory(runes[^1]);
            if (cat == UnicodeCategory.NonSpacingMark
                || (includeSpacingCombining && cat == UnicodeCategory.SpacingCombiningMark))
            {
                runes.RemoveAt(runes.Count - 1);
            }
            else
            {
                break;
            }
        }

        if (runes.Count == 0)
            return "";
        var sb = new StringBuilder(s.Length);
        foreach (var r in runes)
            sb.Append(r.ToString());
        return sb.ToString();
    }

    /// <summary>Computes the 2x2 log-likelihood ratio (G-squared) for co-occurrence counts.</summary>
    /// <param name="k">Count of items with both A and B.</param>
    /// <param name="nA">Total items with A.</param>
    /// <param name="nB">Total items with B.</param>
    /// <param name="nTotal">Total number of items.</param>
    public static double LogLikelihood2x2(int k, int nA, int nB, int nTotal)
    {
        if (nTotal <= 0 || nA <= 0 || nB <= 0 || k < 0 || k > nA || k > nB || nA > nTotal || nB > nTotal)
            return 0.0;

        var a = k;
        var b = nA - k;
        var c = nB - k;
        var d = nTotal - nA - nB + k;
        if (d < 0)
            return 0.0;

        var t = 0.0;
        t += CellTerm(a, nA, nB, nTotal);
        t += CellTerm(b, nA, nTotal - nB, nTotal);
        t += CellTerm(c, nTotal - nA, nB, nTotal);
        t += CellTerm(d, nTotal - nA, nTotal - nB, nTotal);
        return Math.Max(0.0, 2.0 * t);

        static double CellTerm(int obs, int rowSum, int colSum, int total) =>
            obs > 0 ? obs * Math.Log((double)obs * total / ((double)rowSum * colSum)) : 0.0;
    }

    /// <summary>Computes the 1-df G-test statistic for an observed count against an expected count out of <paramref name="nTotal"/>.</summary>
    public static double LogLikelihoodOrdered1Df(int obs, int nTotal, double expected)
    {
        if (nTotal <= 0 || !double.IsFinite(expected) || expected <= 0.0 || obs < 0 || obs > nTotal)
            return 0.0;

        var term1 = obs > 0 ? obs * Math.Log(obs / expected) : 0.0;
        var remObs = nTotal - obs;
        var remExp = nTotal - expected;
        var term2 = remObs > 0 && remExp > 0
            ? remObs * Math.Log(remObs / remExp)
            : 0.0;
        return Math.Max(0.0, 2.0 * (term1 + term2));
    }

    /// <summary>Computes the exact binomial probability of zero successes, <c>(1 - rate)^trials</c>, using <see cref="double.LogP1"/>.</summary>
    public static double BinomialPZero(double rate, int trials)
    {
        if (trials <= 0 || !double.IsFinite(rate) || rate <= 0.0)
            return 1.0;
        if (rate >= 1.0)
            return 0.0;
        return Math.Exp(trials * double.LogP1(-rate));
    }

    internal static IParsedReading? SelectReading(IParsedWord word)
    {
        if (word.Readings.Count == 0)
            return null;
        for (var i = 0; i < word.Readings.Count; i++)
        {
            if (word.Readings[i].Approved)
                return word.Readings[i];
        }
        return word.Readings[0];
    }
}

/// <summary>Identifies the dominant non-ASCII script block of analysed words and filters non-vernacular tokens.</summary>
public static class ScriptFilter
{
    /// <summary>
    /// Returns the dominant non-ASCII 128-codepoint block (<c>rune.Value &gt;&gt; 7</c>) when at least 80% of analysed
    /// letter-bearing words contain a rune in that block; otherwise returns <c>null</c>.
    /// </summary>
    public static int? ResolveDominantNonAsciiBlock(IEnumerable<string> analysedWords)
    {
        var blockWordCounts = new Dictionary<int, int>();
        var analysedLetterToks = 0;
        var seenBlocks = new HashSet<int>();

        foreach (var raw in analysedWords)
        {
            var word = AnalysisUnits.Nfc(raw);
            var hasLetter = false;
            seenBlocks.Clear();
            foreach (var r in word.EnumerateRunes())
            {
                if (!Rune.IsLetter(r))
                    continue;
                hasLetter = true;
                if (r.Value >= 0x80)
                    seenBlocks.Add(r.Value >> 7);
            }

            if (!hasLetter)
                continue;
            analysedLetterToks++;
            foreach (var b in seenBlocks)
                blockWordCounts[b] = blockWordCounts.GetValueOrDefault(b) + 1;
        }

        if (analysedLetterToks <= 0 || blockWordCounts.Count == 0)
            return null;

        var bestBlock = -1;
        var bestCount = 0;
        foreach (var (block, count) in blockWordCounts.OrderBy(kv => kv.Key))
        {
            if (count > bestCount)
            {
                bestCount = count;
                bestBlock = block;
            }
        }

        return (double)bestCount / analysedLetterToks >= 0.80 ? bestBlock : null;
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="word"/> contains at least one letter and (if <paramref name="dominantNonAsciiBlock"/>
    /// is non-null) at least one rune inside that block.
    /// </summary>
    public static bool IsVernacularWord(string word, int? dominantNonAsciiBlock)
    {
        var hasLetter = false;
        var hasDominantBlock = false;
        foreach (var r in AnalysisUnits.Nfc(word).EnumerateRunes())
        {
            if (Rune.IsLetter(r))
                hasLetter = true;
            if (dominantNonAsciiBlock is { } dom && r.Value >= 0x80 && (r.Value >> 7) == dom)
                hasDominantBlock = true;
        }

        if (!hasLetter)
            return false;
        if (dominantNonAsciiBlock is not null && !hasDominantBlock)
            return false;
        return true;
    }

    /// <summary>Checks whether <paramref name="word"/> should be kept under <paramref name="mode"/>.</summary>
    public static bool ShouldInclude(string word, ScriptFilterMode mode, int? dominantNonAsciiBlock) =>
        mode == ScriptFilterMode.None || IsVernacularWord(word, dominantNonAsciiBlock);
}

/// <summary>Paired target-language corpus index aligned by segment ID for 2x2 LLR and capitalization-based name detection.</summary>
public sealed class TargetCorpusIndex
{
    readonly Dictionary<string, HashSet<string>> _segmentTokens = new(StringComparer.Ordinal);
    readonly Dictionary<string, Dictionary<string, (int Cap, int Low)>> _segmentCaseCounts = new(StringComparer.Ordinal);
    readonly Dictionary<string, int> _segmentTotal = new(StringComparer.Ordinal);
    readonly Dictionary<string, (int Cap, int Low)> _corpusCaseCounts = new(StringComparer.Ordinal);

    /// <summary>Number of indexed target segments.</summary>
    public int TotalSegments => _segmentTokens.Count;

    /// <summary>Builds a target corpus index from aligned target segments.</summary>
    public TargetCorpusIndex(IEnumerable<TargetSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);

        foreach (var seg in segments)
        {
            if (string.IsNullOrEmpty(seg.Id))
                continue;

            var isNewSegment = !_segmentTokens.TryGetValue(seg.Id, out var distinct);
            if (isNewSegment)
            {
                distinct = new HashSet<string>(StringComparer.Ordinal);
                _segmentTokens[seg.Id] = distinct;
                _segmentCaseCounts[seg.Id] = new Dictionary<string, (int Cap, int Low)>(StringComparer.Ordinal);
            }

            var segCases = _segmentCaseCounts[seg.Id];
            foreach (var rawToken in seg.Tokens)
            {
                var nfc = AnalysisUnits.Nfc(rawToken);
                if (!HasLetterOrDigit(nfc))
                    continue;

                var key = nfc.ToLowerInvariant();
                if (key.Length == 0)
                    continue;

                if (distinct!.Add(key))
                    _segmentTotal[key] = _segmentTotal.GetValueOrDefault(key) + 1;

                var isCap = key != "i" && IsLeadingUpper(nfc);
                var corpusCur = _corpusCaseCounts.GetValueOrDefault(key);
                _corpusCaseCounts[key] = isCap
                    ? (corpusCur.Cap + 1, corpusCur.Low)
                    : (corpusCur.Cap, corpusCur.Low + 1);

                var segCur = segCases.GetValueOrDefault(key);
                segCases[key] = isCap
                    ? (segCur.Cap + 1, segCur.Low)
                    : (segCur.Cap, segCur.Low + 1);
            }
        }
    }

    /// <summary>Computes top positively associated target tokens for the given source segment IDs.</summary>
    public IReadOnlyList<TargetEquivalent> TopEquivalents(IEnumerable<string> segmentIds, int top = 5)
    {
        ArgumentNullException.ThrowIfNull(segmentIds);
        if (top <= 0 || TotalSegments == 0)
            return [];

        var alignedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in segmentIds)
        {
            if (_segmentTokens.ContainsKey(id))
                alignedIds.Add(id);
        }

        var itemSegments = alignedIds.Count;
        if (itemSegments == 0)
            return [];

        var both = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in alignedIds)
        {
            foreach (var tok in _segmentTokens[id])
                both[tok] = both.GetValueOrDefault(tok) + 1;
        }

        var n = TotalSegments;
        var list = new List<TargetEquivalent>();
        foreach (var (tok, k) in both)
        {
            var targetSegs = _segmentTotal[tok];
            if (k < 2 || (double)k / itemSegments <= (double)targetSegs / n)
                continue;

            var llr = AnalysisUnits.LogLikelihood2x2(k, itemSegments, targetSegs, n);
            if (llr <= 0.0)
                continue;

            list.Add(new TargetEquivalent(tok, k, itemSegments, targetSegs, (double)targetSegs / n, llr));
        }

        return list
            .OrderByDescending(x => x.Llr)
            .ThenBy(x => x.Token, StringComparer.Ordinal)
            .Take(top)
            .ToList();
    }

    /// <summary>Returns true when <paramref name="token"/> appears capitalized at least 60% of the time across the target corpus.</summary>
    public bool IsNameLike(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return false;
        var key = AnalysisUnits.Nfc(token).ToLowerInvariant();
        if (!_corpusCaseCounts.TryGetValue(key, out var counts))
            return false;
        var total = counts.Cap + counts.Low;
        return total > 0 && counts.Cap * 5 >= total * 3;
    }

    /// <summary>Returns true when <paramref name="token"/> appears capitalized at least 60% of the time across the specified segment IDs.</summary>
    public bool IsNameLike(string? token, IEnumerable<string> segmentIds)
    {
        ArgumentNullException.ThrowIfNull(segmentIds);
        if (string.IsNullOrWhiteSpace(token))
            return false;

        var key = AnalysisUnits.Nfc(token).ToLowerInvariant();
        var cap = 0;
        var low = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in segmentIds)
        {
            if (!seen.Add(id) || !_segmentCaseCounts.TryGetValue(id, out var segCases))
                continue;
            if (segCases.TryGetValue(key, out var counts))
            {
                cap += counts.Cap;
                low += counts.Low;
            }
        }
        var total = cap + low;
        return total > 0 && cap * 5 >= total * 3;
    }

    static bool HasLetterOrDigit(string s)
    {
        foreach (var r in s.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(r))
                return true;
        }
        return false;
    }

    static bool IsLeadingUpper(string s)
    {
        foreach (var r in s.EnumerateRunes())
            return Rune.IsUpper(r);
        return false;
    }
}
