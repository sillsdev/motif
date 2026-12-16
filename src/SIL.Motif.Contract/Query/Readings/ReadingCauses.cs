
namespace SIL.Motif.Contract.Query.Readings;

/// <summary>Why a word has more than one reading; the kinds are tried in this order.</summary>
public static class ReadingCause
{
    /// <summary>One reading has a single stem over a span that another covers with a root and derivational affixes.</summary>
    public const string LexicalisedVsDerived = "lexicalised-vs-derived";
    /// <summary>The readings hold the same morphs in a different order.</summary>
    public const string SameMorphsReordered = "same-morphs-reordered";
    /// <summary>The readings differ only in inflectional affixes that spell the same but have different analyses (SM versus OM); harmless.</summary>
    public const string HomophonousAffix = "homophonous-affix";
    /// <summary>The readings segment the word identically (same morph texts at the same spans) and differ only in which entry or analysis carries a morph.</summary>
    public const string SameSegmentation = "same-segmentation";
    /// <summary>One reading has a single stem over a span that another splits into several morphs (a clitic, an inflectional affix or a short stem), when the pair is not lexicalised-vs-derived.</summary>
    public const string CliticOrStemSplit = "clitic-or-stem-split";
    /// <summary>The readings have the same number of morphs but cut the word at different places.</summary>
    public const string BoundaryShift = "boundary-shift";
    /// <summary>The readings carry different derivational affixes (a null one included), so a derivation applies in one reading that another does not, as when a class a derivation now accepts lets it stack on another.</summary>
    public const string DerivationInteraction = "derivation-interaction";
    /// <summary>None of the above.</summary>
    public const string Other = "other";

    /// <summary>Every kind in priority order.</summary>
    public static IReadOnlyList<string> All { get; } =
        [LexicalisedVsDerived, SameMorphsReordered, HomophonousAffix, SameSegmentation, CliticOrStemSplit, BoundaryShift, DerivationInteraction, Other];

    /// <summary>The sub-label of <see cref="SameSegmentation"/> when every differing morph is a stem (homograph roots).</summary>
    public const string Stems = "stems";
    /// <summary>The sub-label when every differing morph is an affix.</summary>
    public const string Affixes = "affixes";
    /// <summary>The sub-label when stems and affixes both differ, or a class is unknown.</summary>
    public const string Mixed = "mixed";

    /// <summary>Whether the cause only reflects spelling and does not change what the word means.</summary>
    public static bool Benign(string cause) => cause == HomophonousAffix;

    /// <summary>The most readings of one word compared pairwise; the rest are compared to the first.</summary>
    public const int PairwiseLimit = 40;

    /// <summary>The cause of a word's extra readings.</summary>
    public static string Of(IReadOnlyList<WordReading> readings) => Classify(readings).Cause;

    /// <summary>
    /// The cause and its sub-label. Each word gets its most specific cause: the structural kinds that any pair shows come first
    /// (lexicalised, reordered); then the kinds that must hold for every differing pair, narrowest first (homophonous inflectional
    /// affixes are a case of same segmentation, so they rank before it); then the segmentation differences any pair shows.
    /// </summary>
    public static (string Cause, string? Detail) Classify(IReadOnlyList<WordReading> readings)
    {
        var pairs = Pairs(readings).Where(pair => !SameMorphs(pair.A, pair.B)).ToList();
        if (pairs.Count == 0) return (Other, null);
        if (pairs.Any(pair => IsLexicalisedVsDerived(pair.A, pair.B) || IsLexicalisedVsDerived(pair.B, pair.A))) return (LexicalisedVsDerived, null);
        if (pairs.Any(pair => IsReordered(pair.A, pair.B))) return (SameMorphsReordered, null);
        if (pairs.All(pair => IsHomophonous(pair.A, pair.B))) return (HomophonousAffix, null);
        if (pairs.All(pair => SameSegmentationOf(pair.A, pair.B) is not null))
        {
            var labels = pairs.Select(pair => SameSegmentationOf(pair.A, pair.B)!).Distinct().ToList();
            return (SameSegmentation, labels.Count == 1 ? labels[0] : Mixed);
        }
        if (pairs.Any(pair => IsSplit(pair.A, pair.B) || IsSplit(pair.B, pair.A))) return (CliticOrStemSplit, null);
        if (pairs.Any(pair => IsBoundaryShift(pair.A, pair.B))) return (BoundaryShift, null);
        if (pairs.Any(pair => IsDerivationInteraction(pair.A, pair.B))) return (DerivationInteraction, null);
        return (Other, null);
    }

    /// <summary>
    /// The sub-label when the readings have the same morph texts at the same spans and differ only in the entry or analysis of some
    /// morphs: <see cref="Stems"/>, <see cref="Affixes"/> or <see cref="Mixed"/>; null when they segment differently or a span is unplaced.
    /// </summary>
    internal static string? SameSegmentationOf(WordReading a, WordReading b)
    {
        if (a.Morphs.Count != b.Morphs.Count || SameMorphs(a, b)) return null;
        var stems = 0;
        var affixes = 0;
        var unknown = false;
        foreach (var (x, y) in a.Morphs.Zip(b.Morphs))
        {
            if (x.Start < 0 || x.Start != y.Start || x.End != y.End || x.Text.Length == 0 || !string.Equals(x.Text, y.Text, StringComparison.Ordinal)) return null;
            if (x.Key == y.Key) continue;
            if (x.Lexicon?.Kind is null || y.Lexicon?.Kind is null) unknown = true;
            else if (x.Lexicon?.Kind == MorphKinds.Stem && y.Lexicon?.Kind == MorphKinds.Stem) stems++;
            else if (x.Lexicon?.Kind != MorphKinds.Stem && y.Lexicon?.Kind != MorphKinds.Stem) affixes++;
            else unknown = true;
        }
        return unknown || stems > 0 && affixes > 0 ? Mixed : stems > 0 ? Stems : Affixes;
    }

    /// <summary>After the shared head and tail, <paramref name="single"/> keeps one stem over the span that <paramref name="split"/> covers with several morphs.</summary>
    internal static bool IsSplit(WordReading single, WordReading split)
    {
        var (left, right) = Middle(single, split);
        if (left.Count != 1 || right.Count < 2) return false;
        var one = left[0];
        if (one.Start < 0 || right.Any(morph => morph.Start < 0)) return false;
        if (one.Start != right.Min(morph => morph.Start) || one.End != right.Max(morph => morph.End)) return false;
        return one.Lexicon?.Kind == MorphKinds.Stem;
    }

    /// <summary>The derivational affixes of the two readings, by form and analysis, are not the same list; unplaced (null) affixes count.</summary>
    internal static bool IsDerivationInteraction(WordReading a, WordReading b) =>
        !Derivational(a).SequenceEqual(Derivational(b), StringComparer.Ordinal);

    private static IEnumerable<string> Derivational(WordReading reading) =>
        reading.Morphs.Where(morph => morph.Lexicon?.Kind == MorphKinds.Derivational).Select(morph => morph.Form + "/" + morph.Msa).Order(StringComparer.Ordinal);

    /// <summary>The same number of morphs, cut at different places.</summary>
    internal static bool IsBoundaryShift(WordReading a, WordReading b)
    {
        if (a.Morphs.Count != b.Morphs.Count || a.Morphs.Any(morph => morph.Start < 0) || b.Morphs.Any(morph => morph.Start < 0)) return false;
        return a.Morphs.Zip(b.Morphs).Any(pair => pair.First.Start != pair.Second.Start || pair.First.End != pair.Second.End);
    }

    private static IEnumerable<(WordReading A, WordReading B)> Pairs(IReadOnlyList<WordReading> readings)
    {
        var count = Math.Min(readings.Count, PairwiseLimit);
        for (var i = 0; i < count; i++)
            for (var j = i + 1; j < count; j++) yield return (readings[i], readings[j]);
        for (var j = count; j < readings.Count; j++) yield return (readings[0], readings[j]);
    }

    /// <summary>
    /// The morphs of <paramref name="reading"/> that are not shared by every reading in <paramref name="readings"/>, in surface order. A morph is shared
    /// when each other reading has a morph with the same identity (the analysis for an affix, the entry and analysis for a stem) at the same span.
    /// </summary>
    internal static List<ReadingMorph> Unshared(WordReading reading, IReadOnlyList<WordReading> readings) =>
        [.. reading.Morphs.Where(morph => !readings.All(other => ReferenceEquals(other, reading) || other.Morphs.Any(candidate => SameIdentityAt(morph, candidate))))];

    /// <summary>The identity a morph is compared by across readings: the analysis for an affix, the entry and analysis for a stem.</summary>
    internal static string Identity(ReadingMorph morph) =>
        morph.Lexicon?.Kind is null or MorphKinds.Stem ? (morph.EntryId ?? morph.Form) + "/" + morph.Msa : morph.Msa;

    private static bool SameIdentityAt(ReadingMorph x, ReadingMorph y) => x.Start == y.Start && x.End == y.End && Identity(x) == Identity(y);

    /// <summary>The same morph (form, analysis) at the same span.</summary>
    private static bool SameAt(ReadingMorph x, ReadingMorph y) => x.Key == y.Key && x.Start == y.Start && x.End == y.End;

    private static bool SameMorphs(WordReading a, WordReading b) =>
        a.Morphs.Count == b.Morphs.Count && a.Morphs.Zip(b.Morphs).All(pair => SameAt(pair.First, pair.Second));

    /// <summary>The same morphs (form and analysis) in a different order.</summary>
    internal static bool IsReordered(WordReading a, WordReading b)
    {
        if (a.Morphs.Count != b.Morphs.Count || a.Morphs.Zip(b.Morphs).All(pair => pair.First.Key == pair.Second.Key)) return false;
        var left = a.Morphs.Select(morph => morph.Key).Order().ToList();
        var right = b.Morphs.Select(morph => morph.Key).Order().ToList();
        return left.SequenceEqual(right);
    }

    /// <summary>
    /// Same length, and every position is the same morph or one with the same text and a different analysis, both inflectional affixes
    /// (agreement markers that spell alike). A stem, a derivational affix or a morph of unknown class never counts as benign.
    /// </summary>
    internal static bool IsHomophonous(WordReading a, WordReading b)
    {
        if (a.Morphs.Count != b.Morphs.Count || SameMorphs(a, b)) return false;
        foreach (var (x, y) in a.Morphs.Zip(b.Morphs))
        {
            if (x.Key == y.Key) { if (x.Start != y.Start || x.End != y.End) return false; continue; }
            if (x.Msa == y.Msa || x.Text.Length == 0 || x.Start < 0 || x.Start != y.Start || !string.Equals(x.Text, y.Text, StringComparison.Ordinal)) return false;
            if (x.Lexicon?.Kind != MorphKinds.Inflectional || y.Lexicon?.Kind != MorphKinds.Inflectional) return false;
        }
        return true;
    }

    /// <summary>
    /// After the morphs the readings share at the start and end are removed, <paramref name="lexicalised"/> keeps one morph and
    /// <paramref name="derived"/> several, over the same stretch of the word. With the project's morph classes the one is a stem and
    /// the several are one or more stems and derivational affixes only; without them the shape of the spans decides.
    /// </summary>
    internal static bool IsLexicalisedVsDerived(WordReading lexicalised, WordReading derived)
    {
        var (left, right) = Middle(lexicalised, derived);
        if (left.Count != 1 || right.Count < 2) return false;
        var single = left[0];
        if (single.Start < 0 || right.Any(morph => morph.Start < 0)) return false;
        if (single.Start != right.Min(morph => morph.Start) || single.End != right.Max(morph => morph.End)) return false;
        var classified = single.Lexicon?.Kind is not null && right.All(morph => morph.Lexicon?.Kind is not null);
        if (!classified) return true;
        return single.Lexicon?.Kind == MorphKinds.Stem && right.Count(morph => morph.Lexicon?.Kind == MorphKinds.Stem) >= 1 &&
            right.All(morph => morph.Lexicon?.Kind is MorphKinds.Stem or MorphKinds.Derivational) && right.Any(morph => morph.Lexicon?.Kind == MorphKinds.Derivational);
    }

    private static (List<ReadingMorph> A, List<ReadingMorph> B) Middle(WordReading a, WordReading b)
    {
        var x = a.Morphs;
        var y = b.Morphs;
        var head = 0;
        while (head < x.Count && head < y.Count && SameAt(x[head], y[head])) head++;
        var tail = 0;
        while (tail < x.Count - head && tail < y.Count - head && SameAt(x[^(tail + 1)], y[^(tail + 1)])) tail++;
        return ([.. x.Skip(head).Take(x.Count - head - tail)], [.. y.Skip(head).Take(y.Count - head - tail)]);
    }
}
