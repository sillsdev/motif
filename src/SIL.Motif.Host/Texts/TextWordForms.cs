using SIL.LCModel;

namespace SIL.Motif.Host.Texts;

/// <summary>What one wordform in a Text counts as for Text Coverage.</summary>
public enum TextWordKind
{
    /// <summary>A word in the default vernacular writing system; Text Coverage counts it whether or not it parses.</summary>
    Vernacular,

    /// <summary>A token of digits only, counted separately because it is not a word to parse.</summary>
    Digits,

    /// <summary>A word with no spelling in the default vernacular writing system, counted separately.</summary>
    OtherWritingSystem,
}

/// <summary>Splits a Text wordform's spelling in the default vernacular writing system into the word that counts and the tokens that do not.</summary>
public static class TextWordForms
{
    /// <summary>
    /// Classifies <paramref name="wordform"/> by its spelling in the default vernacular writing system alone: the word when it
    /// has a non-empty one that is not digits only, <see cref="TextWordKind.Digits"/> when that spelling is digits
    /// only, and <see cref="TextWordKind.OtherWritingSystem"/> when it has none there (it needs <c>forms transduce</c> when another vernacular writing system records it), whatever other vernacular
    /// writing systems record.
    /// </summary>
    /// <param name="cache">The project the wordform belongs to, which names its vernacular writing systems.</param>
    /// <param name="wordform">The wordform an occurrence in a Text refers to.</param>
    /// <param name="normalize">Applied to the spelling.</param>
    public static (TextWordKind Kind, string[] Forms) Classify(
        LcmCache cache, IWfiWordform wordform, Func<string, string> normalize)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(wordform);
        ArgumentNullException.ThrowIfNull(normalize);
        var handle = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Handle;
        var text = wordform.Form.AvailableWritingSystemIds.Contains(handle)
            ? wordform.Form.get_String(handle)?.Text?.Trim() : null;
        if (string.IsNullOrEmpty(text)) return (TextWordKind.OtherWritingSystem, []);
        if (text.All(char.IsDigit)) return (TextWordKind.Digits, []);
        var form = normalize(text);
        return form.Length > 0 ? (TextWordKind.Vernacular, [form]) : (TextWordKind.OtherWritingSystem, []);
    }

    /// <summary>
    /// The language tag of the first vernacular writing system other than the default vernacular writing system in which
    /// <paramref name="wordform"/> has a spelling, or null when it has none.
    /// </summary>
    public static string? RecordedElsewhere(LcmCache cache, IWfiWordform wordform)
    {
        var corpus = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Handle;
        var available = wordform.Form.AvailableWritingSystemIds.ToHashSet();
        foreach (var writingSystem in cache.ServiceLocator.WritingSystems.VernacularWritingSystems)
        {
            if (writingSystem.Handle == corpus || !available.Contains(writingSystem.Handle)) continue;
            if (!string.IsNullOrWhiteSpace(wordform.Form.get_String(writingSystem.Handle)?.Text))
                return writingSystem.Id;
        }
        return null;
    }
}
