using System.Text;
using SIL.LCModel;
using SIL.Motif.Contract.Diagnostics;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Host.Review;

/// <summary>Reads lexicon forms, sense glosses, and phoneme graphemes from an <see cref="LcmCache"/> for diagnostics.</summary>
public static class SurfaceEchoSweep
{
    /// <summary>Reads every entry's lexeme/citation/allomorph forms and every sense gloss from <paramref name="cache"/>.</summary>
    public static (IReadOnlyList<LexiconFormFact> Entries, IReadOnlyList<SenseGlossFact> Senses) ReadFacts(
        LcmCache cache,
        IReadOnlyDictionary<string, List<string>>? parsedWordsByEntry = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var entries = new List<LexiconFormFact>();
        var senses = new List<SenseGlossFact>();
        var vernWs = cache.DefaultVernWs;
        var analWs = cache.DefaultAnalWs;

        foreach (var entry in cache.LanguageProject.LexDbOA.Entries)
        {
            var entryId = CanonicalId.FromGuid(entry.Guid).Value;
            var isAffix = entry.LexemeFormOA is IMoAffixForm;
            var forms = new List<string>();

            void AddForm(IMultiUnicode? text)
            {
                if (text is null) return;
                var value = vernWs != 0 ? text.get_String(vernWs)?.Text : null;
                if (string.IsNullOrWhiteSpace(value))
                    value = text.BestVernacularAlternative?.Text;
                if (!string.IsNullOrWhiteSpace(value) && value != "***" && !forms.Contains(value, StringComparer.Ordinal))
                    forms.Add(value);
            }

            AddForm(entry.LexemeFormOA?.Form);
            AddForm(entry.CitationForm);
            foreach (var alternate in entry.AlternateFormsOS)
                AddForm(alternate.Form);

            IReadOnlyList<string>? parsedWords = null;
            if (parsedWordsByEntry is not null && parsedWordsByEntry.TryGetValue(entryId, out var found))
                parsedWords = found;

            entries.Add(new LexiconFormFact(entryId, isAffix, forms, parsedWords));

            foreach (var sense in entry.AllSenses)
            {
                var gloss = analWs != 0 ? sense.Gloss.get_String(analWs)?.Text : null;
                if (string.IsNullOrWhiteSpace(gloss))
                    gloss = sense.Gloss.BestAnalysisAlternative?.Text;
                if (string.IsNullOrWhiteSpace(gloss) || gloss == "***")
                    continue;
                senses.Add(new SenseGlossFact(entryId, CanonicalId.FromGuid(sense.Guid).Value, isAffix, gloss));
            }
        }

        return (entries, senses);
    }

    /// <summary>Builds a <see cref="SurfaceEchoIndex"/> directly from <paramref name="cache"/>.</summary>
    public static SurfaceEchoIndex BuildIndex(
        LcmCache cache,
        IReadOnlyDictionary<string, List<string>>? parsedWordsByEntry = null)
    {
        var (entries, senses) = ReadFacts(cache, parsedWordsByEntry);
        return SurfaceEchoDetector.BuildIndex(entries, senses);
    }

    /// <summary>Runs a lexicon-only sweep when no saved readings are available.</summary>
    public static SurfaceEchoSummary RunLexiconOnly(LcmCache cache)
    {
        var index = BuildIndex(cache);
        return SurfaceEchoDetector.Summarize(index, readings: null, totalRunningWords: null, readingsAvailable: false);
    }

    /// <summary>Builds a resolver mapping an <see cref="ApprovedMorph"/>'s Form/MSA GUID to its owning entry's canonical id.</summary>
    public static Func<ApprovedMorph, string?> BuildEntryResolver(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var objects = cache.ServiceLocator.ObjectRepository;
        var memo = new Dictionary<Guid, string?>(64);

        string? ResolveGuid(string? raw)
        {
            if (string.IsNullOrEmpty(raw) || !Guid.TryParse(raw, out var guid))
                return null;
            if (memo.TryGetValue(guid, out var cached))
                return cached;
            string? resolved = null;
            if (objects.TryGetObject(guid, out var found))
            {
                var owner = found switch
                {
                    IMoForm form => form.Owner as ILexEntry,
                    IMoMorphSynAnalysis msa => msa.Owner as ILexEntry,
                    ILexEntry entry => entry,
                    _ => null,
                };
                if (owner is not null)
                    resolved = CanonicalId.FromGuid(owner.Guid).Value;
            }
            memo[guid] = resolved;
            return resolved;
        }

        return morph => ResolveGuid(morph.Form) ?? ResolveGuid(morph.Msa);
    }

    /// <summary>Collects the distinct entry ids (and stem-only entry ids) referenced by a word's analyses.</summary>
    public static IReadOnlyList<string> EntryIdsOf(
        ParseWordEvidence? evidence,
        Func<Guid, (string EntryId, bool IsAffix)?> resolveObjectToEntry,
        out IReadOnlyList<string> stemEntryIds)
    {
        stemEntryIds = [];
        if (evidence is null || evidence.InvalidShape || evidence.Refusal is not null || evidence.Analyses.Count == 0)
            return [];
        List<string>? ids = null;
        List<string>? stems = null;
        foreach (var analysis in evidence.Analyses)
        {
            if (analysis.Signature is { } sig)
            {
                foreach (var morpheme in sig.Morphemes)
                {
                    if (string.IsNullOrEmpty(morpheme.EntryId)) continue;
                    AddDistinct(ref ids, morpheme.EntryId);
                    if (morpheme.IsStem)
                        AddDistinct(ref stems, morpheme.EntryId);
                }
                continue;
            }
            foreach (var morph in analysis.Morphs)
            {
                var info = (morph.Form is not null && Guid.TryParse(morph.Form, out var fg) ? resolveObjectToEntry(fg) : null)
                    ?? (morph.Msa is not null && Guid.TryParse(morph.Msa, out var mg) ? resolveObjectToEntry(mg) : null);
                if (info is not { } resolved || string.IsNullOrEmpty(resolved.EntryId)) continue;
                AddDistinct(ref ids, resolved.EntryId);
                if (!resolved.IsAffix)
                    AddDistinct(ref stems, resolved.EntryId);
            }
        }
        stemEntryIds = stems ?? (IReadOnlyList<string>)[];
        return ids ?? (IReadOnlyList<string>)[];
    }

    /// <summary>Creates a memoized object-GUID to canonical entry-id and affix-flag lookup over <paramref name="cache"/>.</summary>
    public static Func<Guid, (string EntryId, bool IsAffix)?> BuildGuidToEntryInfoLookup(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var objects = cache.ServiceLocator.ObjectRepository;
        var memo = new Dictionary<Guid, (string EntryId, bool IsAffix)?>(64);
        return guid =>
        {
            if (memo.TryGetValue(guid, out var cached))
                return cached;
            (string EntryId, bool IsAffix)? resolved = null;
            if (objects.TryGetObject(guid, out var found))
            {
                var owner = found switch
                {
                    IMoForm form => form.Owner as ILexEntry,
                    IMoMorphSynAnalysis msa => msa.Owner as ILexEntry,
                    ILexEntry entry => entry,
                    _ => null,
                };
                if (owner is not null)
                    resolved = (CanonicalId.FromGuid(owner.Guid).Value, owner.LexemeFormOA is IMoAffixForm);
            }
            memo[guid] = resolved;
            return resolved;
        };
    }

    /// <summary>Reads the distinct <c>PhCode</c> graphemes for the default vernacular writing system.</summary>
    public static List<string> ReadPhCodeGraphemes(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var graphemes = new List<string>();
        var id = cache.DefaultVernWs;
        if (id == 0) return graphemes;
        foreach (var set in cache.LangProject.PhonologicalDataOA?.PhonemeSetsOS ?? Enumerable.Empty<IPhPhonemeSet>())
            foreach (var phoneme in set.PhonemesOC)
                foreach (var code in phoneme.CodesOS)
                    if (code.Representation.get_String(id)?.Text is { Length: > 0 } text && !graphemes.Contains(text, StringComparer.Ordinal))
                        graphemes.Add(text);
        return graphemes;
    }

    /// <summary>Maps an NFD word to running-word uses when counts are available.</summary>
    public static long? LookupUses(IReadOnlyDictionary<string, long>? usesByWordFormD, string word)
    {
        if (usesByWordFormD is null) return null;
        var key = word.IsNormalized(NormalizationForm.FormD) ? word : word.Normalize(NormalizationForm.FormD);
        return usesByWordFormD.TryGetValue(key, out var uses) ? uses : null;
    }

    private static void AddDistinct(ref List<string>? list, string value)
    {
        list ??= [];
        if (!list.Contains(value, StringComparer.Ordinal))
            list.Add(value);
    }
}
