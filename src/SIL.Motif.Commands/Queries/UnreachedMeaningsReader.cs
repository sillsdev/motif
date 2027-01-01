using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SIL.LCModel;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Projection;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Reads lexical entry analyses from a Baseline cache and combines them with saved readings (zero parses) to produce
/// an advisory <see cref="UnreachedMeaningsReport"/>.
/// </summary>
internal static class UnreachedMeaningsReader
{
    /// <summary>Extracts each lexical entry's MSAs and attached sense glosses from an already-open cache.</summary>
    internal static IReadOnlyList<EntryAnalysisCandidate> ReadEntries(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances();
        var candidates = new List<EntryAnalysisCandidate>();
        foreach (var entry in entries)
        {
            var msas = entry.MorphoSyntaxAnalysesOC.ToArray();
            if (msas.Length < 2) continue;

            var meaningsByMsa = new Dictionary<Guid, List<string>>();
            foreach (var msa in msas)
                meaningsByMsa[msa.Guid] = [];

            foreach (var sense in AllSenses(entry.SensesOS))
            {
                if (sense.MorphoSyntaxAnalysisRA is not { } msa) continue;
                if (!meaningsByMsa.TryGetValue(msa.Guid, out var list)) continue;
                var gloss = BestText(cache, sense.Gloss);
                if (!string.IsNullOrWhiteSpace(gloss))
                    list.Add(gloss);
            }

            var analyses = msas.Select(msa => new UnreachedMeaningAnalysis(
                msa.Guid.ToString("D"),
                MsaLabel(cache, msa),
                meaningsByMsa[msa.Guid].Distinct(StringComparer.OrdinalIgnoreCase).ToArray()))
                .ToArray();
            var headword = BestText(cache, entry.LexemeFormOA?.Form);
            if (string.IsNullOrWhiteSpace(headword)) headword = entry.ShortName;
            candidates.Add(new EntryAnalysisCandidate(entry.Guid.ToString("D"), headword, analyses));
        }
        return candidates;
    }

    /// <summary>Produces the advisory report from pre-read entries, saved readings, and optional Text occurrence counts.</summary>
    internal static UnreachedMeaningsReport Read(
        IReadOnlyList<EntryAnalysisCandidate> entries,
        IReadOnlyList<AssessmentWordResult> words,
        IReadOnlyDictionary<string, int>? runningWordsByForm)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(words);

        var uses = new List<SavedMsaUse>();
        foreach (var word in words)
        {
            if (word.IsIncomplete || word.Readings is not { Count: > 0 } readings) continue;
            var count = LookupCount(runningWordsByForm, word.Word);
            foreach (var reading in readings)
            {
                foreach (var morph in reading.Morphs)
                {
                    if (morph.Guessed || string.IsNullOrWhiteSpace(morph.GrammaticalInfoId)) continue;
                    uses.Add(new SavedMsaUse(word.Word, morph.GrammaticalInfoId, count));
                }
            }
        }
        return UnreachedMeaningsAnalyzer.Analyze(entries, uses);
    }

    private static IEnumerable<ILexSense> AllSenses(IEnumerable<ILexSense> senses)
    {
        foreach (var sense in senses)
        {
            yield return sense;
            foreach (var child in AllSenses(sense.SensesOS))
                yield return child;
        }
    }

    private static int LookupCount(IReadOnlyDictionary<string, int>? counts, string word)
    {
        if (counts is null) return 0;
        if (counts.TryGetValue(word, out var exact)) return exact;
        var formD = word.Normalize(NormalizationForm.FormD);
        return counts.TryGetValue(formD, out var normalized) ? normalized : 0;
    }

    private static string MsaLabel(LcmCache cache, IMoMorphSynAnalysis msa)
    {
        var interlinear = msa.InterlinearName;
        if (!string.IsNullOrWhiteSpace(interlinear)) return interlinear.Trim();
        var pos = msa switch
        {
            IMoStemMsa stem => stem.PartOfSpeechRA,
            IMoInflAffMsa infl => infl.PartOfSpeechRA,
            IMoDerivAffMsa deriv => deriv.ToPartOfSpeechRA ?? deriv.FromPartOfSpeechRA,
            _ => null,
        };
        var abbrev = BestText(cache, pos?.Abbreviation);
        return !string.IsNullOrWhiteSpace(abbrev) ? abbrev : msa.ClassName;
    }

    private static string BestText(LcmCache cache, IMultiAccessorBase? text)
    {
        if (text is null) return string.Empty;
        var value = WritingSystemTextReader.BestAnalysis(cache, text).Text;
        if (value.Length == 0) value = WritingSystemTextReader.First(cache, text).Text;
        return value.Trim();
    }
}
