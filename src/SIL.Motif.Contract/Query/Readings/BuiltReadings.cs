using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Query.Readings;

/// <summary>How every reading of a word is built from parts.</summary>
public static class BuiltKinds
{
    /// <summary>Every reading has at least one stem and at least one derivational affix (and no reading is a compound).</summary>
    public const string Derived = "derived";

    /// <summary>Every reading has two or more stems (and no reading is purely derived).</summary>
    public const string Compound = "compound";

    /// <summary>Both compound and derived structure appear within a reading or across readings.</summary>
    public const string Mixed = "mixed";

    /// <summary>All built classification values.</summary>
    public static IReadOnlyList<string> All { get; } = [Derived, Compound, Mixed];
}

/// <summary>Span-free classification and gloss rendering for words read only through their parts.</summary>
public static class BuiltReadings
{
    /// <summary>
    /// Classifies <paramref name="word"/> when every reading is built (compound or derived) and every morph has a known kind;
    /// returns <see cref="BuiltKinds.Compound"/>, <see cref="BuiltKinds.Derived"/>, <see cref="BuiltKinds.Mixed"/>, or <see langword="null"/>.
    /// </summary>
    public static string? Classify(WordReadings? word)
    {
        if (word is null || word.Readings.Count == 0) return null;
        var hasCompound = false;
        var hasDerived = false;
        foreach (var reading in word.Readings)
        {
            if (reading.Morphs.Count == 0) return null;
            var stems = 0;
            var derivations = 0;
            foreach (var morph in reading.Morphs)
            {
                if (morph.KindId is null) return null;
                if (morph.KindId == MorphKinds.Stem) stems++;
                else if (morph.KindId == MorphKinds.Derivational) derivations++;
            }
            var isCompound = stems >= 2;
            var isDerived = stems >= 1 && derivations >= 1;
            if (!isCompound && !isDerived) return null;
            hasCompound |= isCompound;
            hasDerived |= isDerived;
        }
        return (hasCompound, hasDerived) switch
        {
            (true, false) => BuiltKinds.Compound,
            (false, true) => BuiltKinds.Derived,
            (true, true) => BuiltKinds.Mixed,
            _ => null,
        };
    }

    /// <summary>
    /// Distinct span-free gloss sequences for <paramref name="word"/> in reading order, morphs joined by
    /// <see cref="ReadingColumns.MorphSeparator"/>. Never reads <see cref="ReadingMorph.Text"/> or <see cref="ReadingMorph.Place"/>.
    /// </summary>
    public static IReadOnlyList<string> PartsGlosses(WordReadings? word)
    {
        if (word is null || word.Readings.Count == 0) return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(word.Readings.Count);
        foreach (var reading in word.Readings)
        {
            if (reading.Morphs.Count == 0) continue;
            var sequence = OutputText.Nfc(string.Join(ReadingColumns.MorphSeparator, reading.Morphs.Select(PartLabel)));
            if (seen.Add(sequence)) result.Add(sequence);
        }
        return result;
    }

    private static string PartLabel(ReadingMorph morph)
    {
        if (morph.Lexicon?.GlossLabel is { Length: > 0 } gloss) return gloss;
        if (morph.Lexicon?.Headword is { Length: > 0 } headword) return headword;
        if (morph.ListedForm is { Length: > 0 } listed) return listed;
        return morph.Msa.Length >= 8 ? morph.Msa[..8] : morph.Msa;
    }
}
