using SIL.LCModel;

namespace SIL.Motif.Commands.Queries;

/// <summary>The graphemes FieldWorks segments a form by: the grapheme codes of the project's phonemes in one writing system.</summary>
internal static class FormSegmentation
{
    /// <summary>The distinct grapheme codes of the phonemes in <paramref name="ws"/> (the default vernacular writing system when null); empty when the project has none.</summary>
    public static List<string> Graphemes(LcmCache cache, string? ws = null)
    {
        var graphemes = new List<string>();
        var id = ws is null ? cache.DefaultVernWs : cache.ServiceLocator.WritingSystemManager.GetWsFromStr(ws);
        if (id == 0) return graphemes;
        foreach (var set in cache.LangProject.PhonologicalDataOA?.PhonemeSetsOS ?? Enumerable.Empty<IPhPhonemeSet>())
            foreach (var phoneme in set.PhonemesOC)
                foreach (var code in phoneme.CodesOS)
                    if (code.Representation.get_String(id)?.Text is { Length: > 0 } text && !graphemes.Contains(text))
                        graphemes.Add(text);
        return graphemes;
    }

    /// <summary>The warning that names writing systems read as single code points for want of grapheme codes.</summary>
    public static string CodePointWarning(IEnumerable<string> systems) =>
        $"shape and syllables read {string.Join(", ", systems.Order(StringComparer.Ordinal))} as single code points: the project's phonemes have no grapheme codes there, so a digraph counts as two segments.";
}
