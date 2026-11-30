namespace SIL.Motif.Host.Texts;

/// <summary>The warning that a project's Texts hold words the parser cannot read.</summary>
public static class CorpusWritingSystemWarning
{
    /// <summary>
    /// The warning for Text occurrences whose wordform has no spelling in the default vernacular writing system
    /// but has one in another, or null when there are none.
    /// </summary>
    /// <param name="defaultVernacular">The default vernacular writing system's tag, the one the parser reads.</param>
    /// <param name="occurrencesByTag">The occurrences with no default spelling, by the tag that does record them.</param>
    public static string? Text(string? defaultVernacular, IReadOnlyDictionary<string, int> occurrencesByTag)
    {
        if (occurrencesByTag.Count == 0) return null;
        var recorded = string.Join(", ", occurrencesByTag.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Value:N0} in {pair.Key}"));
        return $"The default vernacular writing system ({defaultVernacular ?? "none"}) is not the writing system " +
               $"the Texts are written in: {recorded} Text occurrence(s) have no spelling in it, so they need " +
               "transduce and are left out of the parse until it runs. Run forms transduce from the Text " +
               "writing system into the default vernacular writing system.";
    }
}
