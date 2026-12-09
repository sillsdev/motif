using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands;

/// <summary>Writes a Reading signature the way a person checks it against an outside analysis: each morpheme as its headword and gloss.</summary>
internal static class ExpectReadingText
{
    /// <summary>
    /// The Reading as <c>headword (gloss) + headword (gloss)</c>, in surface order. The gloss is the morpheme's resolved sense, or its entry's
    /// first sense when the Reading resolves none. A morpheme the lexicon does not name shows as its entry id, so the text is never empty.
    /// </summary>
    internal static ExpectReadingView Describe(LcmCache cache, ReadingSignature reading)
    {
        var parts = reading.Morphemes.Select(morpheme => Morpheme(cache, morpheme));
        return new ExpectReadingView(reading.Id, string.Join(" + ", parts));
    }

    private static string Morpheme(LcmCache cache, ReadingMorpheme morpheme)
    {
        if (morpheme.EntryId is null || !TryGet<ILexEntry>(cache, morpheme.EntryId, out var entry)) return morpheme.EntryId ?? "?";
        var head = Text(entry.HeadWord) is { Length: > 0 } text ? text : morpheme.EntryId;
        var sense = morpheme.SenseId is not null && TryGet<ILexSense>(cache, morpheme.SenseId, out var resolved) ? resolved : entry.SensesOS.FirstOrDefault();
        var gloss = sense is null ? null : Text(sense.Gloss.BestAnalysisAlternative);
        return gloss is { Length: > 0 } ? $"{head} ({gloss})" : head;
    }

    private static string? Text(ITsString? text)
    {
        var value = text?.Text;
        return string.IsNullOrWhiteSpace(value) || value.StartsWith("***", StringComparison.Ordinal) ? null : value;
    }

    private static bool TryGet<T>(LcmCache cache, string id, out T found) where T : class
    {
        found = null!;
        if (!CanonicalId.TryParse(id, out var parsed) ||
            !cache.ServiceLocator.ObjectRepository.TryGetObject(parsed.ToGuid(), out var any) || any is not T typed) return false;
        found = typed;
        return true;
    }
}
