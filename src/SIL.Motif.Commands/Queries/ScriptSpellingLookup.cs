using SIL.LCModel;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Texts;

namespace SIL.Motif.Commands.Queries;

/// <summary>Reads one word's other-vernacular spelling from a project copy for the single-word answers.</summary>
internal static class ScriptSpellingLookup
{
    /// <summary>The wordform's spelling in the other vernacular writing system, or null when it has none or the copy cannot be read.</summary>
    internal static string? Of(string fwDataPath, string word)
    {
        try
        {
            using var reader = BaselineReadCache.Open(fwDataPath);
            return WordformSpellings.ScriptByDefault(reader.Cache)
                .GetValueOrDefault(word.Normalize(System.Text.NormalizationForm.FormD));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or LcmInitializationException)
        {
            return null;
        }
    }
}
