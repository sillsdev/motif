using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Projection;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Computes advisory translation-readiness coverage for a Baseline: inflection feature mapping, derivational
/// POS transitions, and stem gloss/POS coverage. Read-only and never blocks Trials or Apply.
/// </summary>
internal static class TranslationReadinessSweep
{
    private const int TopUnmappedLimit = 10;
    private const int FlaggedDerivationalLimit = 20;

    // Standard Leipzig Glossing Rules abbreviations (case-insensitive match on feature-value abbreviations).
    private static readonly HashSet<string> LeipzigTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "1", "2", "3", "1SG", "2SG", "3SG", "1PL", "2PL", "3PL", "1DU", "2DU", "3DU",
        "SG", "PL", "DU", "PAUC", "COLL",
        "NOM", "ACC", "ERG", "ABS", "DAT", "GEN", "LOC", "INS", "ABL", "ALL", "VOC", "BEN", "COM", "OBL",
        "PART", "ELAT", "ILL", "INESS", "ADESS", "SUPER", "SUB",
        "M", "F", "N", "NEUT", "MASC", "FEM", "ANIM", "INAN", "HUM",
        "PRS", "PST", "FUT", "NPST", "NFUT", "REM", "REC", "HOD", "CRAS", "IMM",
        "PROG", "PFV", "IPFV", "PRF", "CONT", "HAB", "DUR", "ITER", "INCP", "TERM", "COMPL", "STAT", "DYN",
        "IND", "SBJV", "IMP", "OPT", "COND", "IRR", "REAL", "POT", "DEB", "JUSS", "HORT", "OBLIG", "VOL", "DES",
        "INF", "PTCP", "CVB", "GER", "NMLZ", "VN", "FIN", "NF", "NONF",
        "PASS", "ACT", "MID", "REFL", "RECP", "CAUS", "APPL", "ANTIP", "RES", "DETR", "TR", "INTR", "TRANS",
        "INCL", "EXCL", "DEF", "INDF", "DEM", "PROX", "DIST", "MED", "OBV",
        "NEG", "Q", "INTERR", "TOP", "FOC", "REL", "COMP", "CONJ", "CNJ", "DECL", "ASS",
        "EVID", "INFR", "REP", "CERT", "UNC", "HON", "POL", "DIM", "AUG",
        "POSS", "ALN", "INAL", "COP", "AUX", "CLF", "CLASS", "ADV", "ADJ", "ART", "DET", "NUM", "PRON",
        "PREP", "POST", "PTCL", "EXCLAM", "INTJ", "RED", "DUP", "LK", "LNK", "DEP", "SEQ", "SIM", "TEMP", "PURP",
        "DIR", "INV", "LOG", "COREF", "AG", "PAT", "TH", "EXP", "MOD", "EXH", "MOM",
    };

    internal static TranslationReadinessReport Run(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var englishHandles = EnglishAnalysisHandles(cache);
        var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
            .OrderBy(entry => entry.Guid)
            .ToArray();
        return new TranslationReadinessReport(
            CheckInflectionFeatures(cache, entries, englishHandles),
            CheckDerivationalTransitions(cache, entries, englishHandles),
            CheckStems(entries, englishHandles));
    }

    private static InflectionFeatureReadiness CheckInflectionFeatures(
        LcmCache cache, IReadOnlyList<ILexEntry> entries, IReadOnlyList<int> englishHandles)
    {
        var values = (cache.LangProject.MsFeatureSystemOA?.FeaturesOC.OfType<IFsClosedFeature>() ?? [])
            .SelectMany(feature => feature.ValuesOC)
            .OrderBy(value => value.Guid)
            .ToArray();

        var byCatalog = 0;
        var byLeipzig = 0;
        var unmappedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value.CatalogSourceId))
            {
                byCatalog++;
                continue;
            }
            var abbr = BestText(cache, value.Abbreviation);
            if (IsLeipzigTag(abbr))
            {
                byLeipzig++;
                continue;
            }
            var tag = abbr.Length > 0 ? abbr : BestText(cache, value.Name);
            if (tag.Length == 0) tag = "(unnamed)";
            unmappedCounts[tag] = unmappedCounts.GetValueOrDefault(tag) + 1;
        }

        var mapped = byCatalog + byLeipzig;
        var topUnmapped = unmappedCounts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Take(TopUnmappedLimit)
            .Select(pair => new UnmappedFeatureTag(pair.Key, pair.Value))
            .ToArray();

        var totalInflMsas = 0;
        var inflWithGlossOrFeatures = 0;
        foreach (var entry in entries)
        {
            foreach (var msa in entry.MorphoSyntaxAnalysesOC.OfType<IMoInflAffMsa>())
            {
                totalInflMsas++;
                var hasFeatures = msa.InflFeatsOA is { FeatureSpecsOC.Count: > 0 };
                var hasGloss = entry.AllSenses.Any(sense =>
                    sense.MorphoSyntaxAnalysisRA?.Guid == msa.Guid && HasEnglishText(sense.Gloss, englishHandles));
                if (hasFeatures || hasGloss) inflWithGlossOrFeatures++;
            }
        }

        return new InflectionFeatureReadiness(
            values.Length, mapped, byCatalog, byLeipzig, Percent(mapped, values.Length), topUnmapped,
            totalInflMsas, inflWithGlossOrFeatures);
    }

    private static DerivationalTransitionReadiness CheckDerivationalTransitions(
        LcmCache cache, IReadOnlyList<ILexEntry> entries, IReadOnlyList<int> englishHandles)
    {
        var total = 0;
        var complete = 0;
        var missingFrom = 0;
        var missingTo = 0;
        var missingGloss = 0;
        var flagged = new List<DerivationalTransitionGap>();

        foreach (var entry in entries)
        {
            foreach (var msa in entry.MorphoSyntaxAnalysesOC.OfType<IMoDerivAffMsa>().OrderBy(item => item.Guid))
            {
                total++;
                var missing = new List<string>(3);
                if (msa.FromPartOfSpeechRA is null)
                {
                    missingFrom++;
                    missing.Add("FromPartOfSpeech");
                }
                if (msa.ToPartOfSpeechRA is null)
                {
                    missingTo++;
                    missing.Add("ToPartOfSpeech");
                }
                var linkedSenses = entry.AllSenses
                    .Where(sense => sense.MorphoSyntaxAnalysisRA?.Guid == msa.Guid)
                    .ToArray();
                if (!linkedSenses.Any(sense => HasEnglishText(sense.Gloss, englishHandles)))
                {
                    missingGloss++;
                    missing.Add("EnglishGloss");
                }
                if (missing.Count == 0)
                {
                    complete++;
                    continue;
                }
                if (flagged.Count < FlaggedDerivationalLimit)
                {
                    var label = DerivationalLabel(cache, entry, linkedSenses, msa);
                    flagged.Add(new DerivationalTransitionGap(CanonicalId.FromGuid(msa.Guid).Value, label, missing));
                }
            }
        }

        return new DerivationalTransitionReadiness(total, complete, missingFrom, missingTo, missingGloss, flagged);
    }

    private static StemReadiness CheckStems(IReadOnlyList<ILexEntry> entries, IReadOnlyList<int> englishHandles)
    {
        var total = 0;
        var missingGlossOrDef = 0;
        var missingPosCatalog = 0;

        foreach (var entry in entries)
        {
            if (entry.LexemeFormOA is not IMoStemAllomorph) continue;
            if (IsSenselessMsalessVariant(entry)) continue;
            total++;
            var hasEnglish = entry.AllSenses.Any(sense =>
                HasEnglishText(sense.Gloss, englishHandles) || HasEnglishText(sense.Definition, englishHandles));
            if (!hasEnglish) missingGlossOrDef++;
            var hasPosCatalog = entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>()
                .Any(msa => !string.IsNullOrWhiteSpace(msa.PartOfSpeechRA?.CatalogSourceId));
            if (!hasPosCatalog) missingPosCatalog++;
        }

        var withEnglish = total - missingGlossOrDef;
        var withPosCatalog = total - missingPosCatalog;
        return new StemReadiness(
            total, missingGlossOrDef, missingPosCatalog,
            Percent(withEnglish, total), Percent(withPosCatalog, total));
    }

    // RefType=0 (krtVariant) entries without senses or MSAs inherit gloss and POS from ComponentLexemesRS.
    private static bool IsSenselessMsalessVariant(ILexEntry entry) =>
        entry.SensesOS.Count == 0 &&
        entry.MorphoSyntaxAnalysesOC.Count == 0 &&
        entry.EntryRefsOS.Any(reference =>
            reference.RefType == LexEntryRefTags.krtVariant && reference.ComponentLexemesRS.Count > 0);

    private static IReadOnlyList<int> EnglishAnalysisHandles(LcmCache cache)
    {
        var handles = new List<int>();
        foreach (var ws in cache.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems)
        {
            if (ws.Id.Equals("en", StringComparison.OrdinalIgnoreCase) ||
                ws.Id.StartsWith("en-", StringComparison.OrdinalIgnoreCase))
                handles.Add(ws.Handle);
        }
        return handles;
    }

    private static bool HasEnglishText(IMultiAccessorBase? field, IReadOnlyList<int> englishHandles)
    {
        if (field is null || englishHandles.Count == 0) return false;
        foreach (var handle in englishHandles)
        {
            var text = field.get_String(handle)?.Text;
            if (!string.IsNullOrWhiteSpace(text)) return true;
        }
        return false;
    }

    private static bool IsLeipzigTag(string abbreviation)
    {
        var trimmed = abbreviation.Trim().TrimEnd('.');
        if (trimmed.Length == 0) return false;
        if (LeipzigTags.Contains(trimmed)) return true;
        // Accept dot- or hyphen-joined compounds of standard Leipzig tags (e.g. "3.SG", "1SG-NOM").
        var parts = trimmed.Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 && parts.All(LeipzigTags.Contains);
    }

    private static string BestText(LcmCache cache, IMultiAccessorBase? field)
    {
        if (field is null) return string.Empty;
        var text = WritingSystemTextReader.BestAnalysis(cache, field).Text;
        if (text.Length == 0) text = WritingSystemTextReader.First(cache, field).Text;
        return text.Trim();
    }

    private static string DerivationalLabel(
        LcmCache cache, ILexEntry entry, IReadOnlyList<ILexSense> linkedSenses, IMoDerivAffMsa msa)
    {
        foreach (var sense in linkedSenses)
        {
            var gloss = BestText(cache, sense.Gloss);
            if (gloss.Length > 0) return gloss;
        }
        var form = BestText(cache, entry.LexemeFormOA?.Form);
        return form.Length > 0 ? form : CanonicalId.FromGuid(msa.Guid).Value;
    }

    private static double? Percent(int covered, int total) =>
        total == 0 ? null : Math.Round(100.0 * covered / total, 1, MidpointRounding.AwayFromZero);
}
