namespace SIL.Motif.Contract.Query.Readings;

/// <summary>Span-free classification of words whose every reading uses a structurally stub entry.</summary>
public static class StubReadings
{
    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="word"/> has at least one reading and every reading has at
    /// least one morph whose lexicon entry is marked <see cref="MorphLexicon.IsStub"/>; <see langword="false"/> when
    /// the word has zero readings or any reading uses no known stub entry; and <see langword="null"/> when the word has
    /// no parse result (<see langword="null"/> or <see cref="ReadingStates.NotParsed"/>).
    /// </summary>
    public static bool? Classify(WordReadings? word)
    {
        if (word is null || word.State == ReadingStates.NotParsed) return null;
        if (word.Readings.Count == 0) return false;
        foreach (var reading in word.Readings)
            if (!reading.Morphs.Any(morph => morph.Lexicon is { Found: true, IsStub: true }))
                return false;
        return true;
    }
}
