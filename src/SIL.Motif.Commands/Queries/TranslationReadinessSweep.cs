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
    private const int FlaggedAgreementLimit = 20;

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
            CheckStems(entries, englishHandles))
        {
            AgreementRoleAmbiguity = CheckAgreementRoleAmbiguity(cache, entries, englishHandles),
        };
    }

    private static InflectionFeatureReadiness CheckInflectionFeatures(
        LcmCache cache, IReadOnlyList<ILexEntry> entries, IReadOnlyList<int> englishHandles)
    {
        var values = (cache.LangProject.MsFeatureSystemOA?.FeaturesOC.OfType<IFsClosedFeature>() ?? [])
            .SelectMany(feature => feature.ValuesOC.Select(value => (Feature: feature, Value: value)))
            .OrderBy(item => item.Value.Guid)
            .ToArray();

        var byCatalog = 0;
        var byLeipzig = 0;
        var unmappedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var (feature, value) in values)
        {
            if (PanGlossCatalogTable.IsMappedByCatalogSourceId(feature.CatalogSourceId, value.CatalogSourceId))
            {
                byCatalog++;
                continue;
            }
            var glossAbbr = BestText(cache, value.GlossAbbreviation);
            if (PanGlossCatalogTable.IsStandardLeipzigTag(glossAbbr))
            {
                byLeipzig++;
                continue;
            }
            var tag = FirstNonEmpty(
                glossAbbr,
                BestText(cache, value.Abbreviation),
                value.CatalogSourceId?.Trim() ?? string.Empty,
                BestText(cache, value.Name));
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
        var mappedInflMsas = 0;
        foreach (var entry in entries)
        {
            foreach (var msa in entry.MorphoSyntaxAnalysesOC.OfType<IMoInflAffMsa>())
            {
                totalInflMsas++;
                var isVerb = IsVerbPos(cache, msa.PartOfSpeechRA);
                var hasFeatures = msa.InflFeatsOA is { FeatureSpecsOC.Count: > 0 };
                var linkedSenses = entry.AllSenses
                    .Where(sense => sense.MorphoSyntaxAnalysisRA?.Guid == msa.Guid)
                    .ToArray();
                var hasGloss = linkedSenses.Any(sense => HasEnglishText(sense.Gloss, englishHandles));
                if (hasFeatures || hasGloss) inflWithGlossOrFeatures++;

                var msaMapped = hasFeatures
                    ? AllClosedValuesMapped(cache, msa.InflFeatsOA!, inConcordContainer: false, isVerb)
                    : linkedSenses.Any(sense =>
                        PanGlossCatalogTable.IsStandardLeipzigTag(EnglishText(sense.Gloss, englishHandles), isVerb));
                if (msaMapped) mappedInflMsas++;
            }
        }

        return new InflectionFeatureReadiness(
            values.Length, mapped, byCatalog, byLeipzig, Percent(mapped, values.Length), topUnmapped,
            totalInflMsas, inflWithGlossOrFeatures)
        {
            MappedInflectionalMsas = mappedInflMsas,
            InflectionalMsaCoveragePercent = Percent(mappedInflMsas, totalInflMsas),
        };
    }

    private static bool AllClosedValuesMapped(
        LcmCache cache, IFsFeatStruc fs, bool inConcordContainer, bool isVerb)
    {
        var sawLeaf = false;
        foreach (var spec in fs.FeatureSpecsOC)
        {
            if (spec is IFsComplexValue { ValueOA: IFsFeatStruc nested } complex)
            {
                var containerCat = ContainerCatalogSourceId(complex.FeatureRA as IFsComplexFeature);
                if (!inConcordContainer && !PanGlossCatalogTable.IsAgreementContainer(containerCat))
                    continue;
                var nextConcord = inConcordContainer || PanGlossCatalogTable.IsConcordContainer(containerCat);
                if (!AllClosedValuesMapped(cache, nested, nextConcord, isVerb))
                    return false;
                sawLeaf = true;
            }
            else if (spec is IFsClosedValue { ValueRA: IFsSymFeatVal val } closed)
            {
                sawLeaf = true;
                var featCat = (closed.FeatureRA as IFsClosedFeature)?.CatalogSourceId;
                if (inConcordContainer && PanGlossCatalogTable.IsConcordClosedFeature(featCat))
                    continue;
                if (PanGlossCatalogTable.IsMappedByCatalogSourceId(featCat, val.CatalogSourceId))
                    continue;
                if (PanGlossCatalogTable.IsStandardLeipzigTag(BestText(cache, val.GlossAbbreviation), isVerb))
                    continue;
                return false;
            }
        }
        return sawLeaf;
    }

    private static AgreementRoleAmbiguityReadiness CheckAgreementRoleAmbiguity(
        LcmCache cache, IReadOnlyList<ILexEntry> entries, IReadOnlyList<int> englishHandles)
    {
        var templatesBySlot = BuildSlotTemplateMap(cache);
        var checkedMsas = 0;
        var ambiguousCount = 0;
        var ambiguousTemplates = new HashSet<string>(StringComparer.Ordinal);
        var flagged = new List<AgreementRoleAmbiguityGap>();

        foreach (var entry in entries)
        {
            foreach (var msa in entry.MorphoSyntaxAnalysesOC.OfType<IMoInflAffMsa>().OrderBy(item => item.Guid))
            {
                checkedMsas++;
                var isVerb = IsVerbPos(cache, msa.PartOfSpeechRA);
                var unroled = new List<string>();
                var hasFeatures = msa.InflFeatsOA is { FeatureSpecsOC.Count: > 0 };

                if (hasFeatures)
                {
                    CollectAmbiguousAgreementFeatures(
                        cache, msa.InflFeatsOA!, inAgreementContainer: false, isVerb, unroled);
                }
                else
                {
                    var linkedSenses = entry.AllSenses
                        .Where(sense => sense.MorphoSyntaxAnalysisRA?.Guid == msa.Guid)
                        .ToArray();
                    foreach (var sense in linkedSenses)
                    {
                        var gloss = EnglishText(sense.Gloss, englishHandles);
                        if (gloss.Length == 0 || PanGlossCatalogTable.HasExplicitRoleTag(gloss, isVerb))
                            continue;
                        var isPerson = PanGlossCatalogTable.IsPersonFeatureOrValue(null, null, gloss);
                        var isNumber = isVerb && PanGlossCatalogTable.IsNumberFeatureOrValue(null, null, gloss);
                        if (isPerson || isNumber)
                            AddUnique(unroled, $"gloss:{gloss}");
                    }
                }

                if (unroled.Count == 0) continue;

                ambiguousCount++;
                var msaTemplates = new List<string>();
                foreach (var slot in msa.SlotsRC)
                {
                    if (!templatesBySlot.TryGetValue(slot.Guid, out var names)) continue;
                    foreach (var templateName in names)
                    {
                        AddUnique(msaTemplates, templateName);
                        ambiguousTemplates.Add(templateName);
                    }
                }

                if (flagged.Count < FlaggedAgreementLimit)
                {
                    var linkedSenses = entry.AllSenses
                        .Where(sense => sense.MorphoSyntaxAnalysisRA?.Guid == msa.Guid)
                        .ToArray();
                    var label = AffixLabel(cache, entry, linkedSenses, msa.Guid);
                    flagged.Add(new AgreementRoleAmbiguityGap(
                        CanonicalId.FromGuid(msa.Guid).Value, label, unroled, msaTemplates));
                }
            }
        }

        return new AgreementRoleAmbiguityReadiness(
            checkedMsas, ambiguousCount, ambiguousTemplates.Count, flagged);
    }

    private static void CollectAmbiguousAgreementFeatures(
        LcmCache cache, IFsFeatStruc fs, bool inAgreementContainer, bool isVerb, List<string> unroled)
    {
        foreach (var spec in fs.FeatureSpecsOC)
        {
            if (spec is IFsComplexValue { ValueOA: IFsFeatStruc nested } complex)
            {
                var containerCat = ContainerCatalogSourceId(complex.FeatureRA as IFsComplexFeature);
                var nextInContainer = inAgreementContainer || PanGlossCatalogTable.IsAgreementContainer(containerCat);
                CollectAmbiguousAgreementFeatures(cache, nested, nextInContainer, isVerb, unroled);
                continue;
            }
            if (inAgreementContainer || spec is not IFsClosedValue { ValueRA: IFsSymFeatVal val } closed)
                continue;

            var feat = closed.FeatureRA as IFsClosedFeature;
            var featCat = feat?.CatalogSourceId;
            var valCat = val.CatalogSourceId;
            var gloss = BestText(cache, val.GlossAbbreviation);
            var catalogMapped = PanGlossCatalogTable.IsMappedByCatalogSourceId(featCat, valCat);
            // PanGloss ignores GlossAbbreviation when CatalogSourceId resolves the value.
            var effectiveGloss = catalogMapped ? null : gloss;
            if (!catalogMapped && PanGlossCatalogTable.HasExplicitRoleTag(gloss, isVerb))
                continue;

            var isPerson = PanGlossCatalogTable.IsPersonFeatureOrValue(featCat, valCat, effectiveGloss);
            var isNumber = isVerb && PanGlossCatalogTable.IsNumberFeatureOrValue(featCat, valCat, effectiveGloss);
            if (!isPerson && !isNumber) continue;

            var label = FirstNonEmpty(
                featCat?.Trim() ?? string.Empty,
                BestText(cache, feat?.Abbreviation),
                BestText(cache, feat?.Name),
                valCat?.Trim() ?? string.Empty,
                gloss);
            if (label.Length == 0) label = "(unnamed)";
            AddUnique(unroled, label);
        }
    }

    private static Dictionary<Guid, List<string>> BuildSlotTemplateMap(LcmCache cache)
    {
        var map = new Dictionary<Guid, List<string>>();
        foreach (var template in cache.ServiceLocator.GetInstance<IMoInflAffixTemplateRepository>()
            .AllInstances().OrderBy(item => item.Guid))
        {
            var name = FirstNonEmpty(BestText(cache, template.Name), CanonicalId.FromGuid(template.Guid).Value);
            var slots = template.PrefixSlotsRS
                .Concat(template.SuffixSlotsRS)
                .Concat(template.SlotsRS)
                .Concat(template.ProcliticSlotsRS)
                .Concat(template.EncliticSlotsRS);
            foreach (var slot in slots)
            {
                if (!map.TryGetValue(slot.Guid, out var list))
                {
                    list = [];
                    map[slot.Guid] = list;
                }
                AddUnique(list, name);
            }
        }
        return map;
    }

    private static string? ContainerCatalogSourceId(IFsComplexFeature? complex)
    {
        if (complex is null) return null;
        if (!string.IsNullOrWhiteSpace(complex.CatalogSourceId)) return complex.CatalogSourceId.Trim();
        var typeId = complex.TypeRA?.CatalogSourceId;
        return string.IsNullOrWhiteSpace(typeId) ? null : typeId.Trim();
    }

    private static DerivationalTransitionReadiness CheckDerivationalTransitions(
        LcmCache cache, IReadOnlyList<ILexEntry> entries, IReadOnlyList<int> englishHandles)
    {
        var total = 0;
        var complete = 0;
        var missingFrom = 0;
        var missingGloss = 0;
        var flagged = new List<DerivationalTransitionGap>();

        foreach (var entry in entries)
        {
            foreach (var msa in entry.MorphoSyntaxAnalysesOC.OfType<IMoDerivAffMsa>().OrderBy(item => item.Guid))
            {
                total++;
                var missing = new List<string>(2);
                if (msa.FromPartOfSpeechRA is null)
                {
                    missingFrom++;
                    missing.Add("FromPartOfSpeech");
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

        return new DerivationalTransitionReadiness(total, complete, missingFrom, missingGloss, flagged);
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
                .Any(msa => PanGlossCatalogTable.IsStandardPartOfSpeech(msa.PartOfSpeechRA?.CatalogSourceId));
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

    private static bool IsVerbPos(LcmCache cache, IPartOfSpeech? pos)
    {
        if (pos is null) return false;
        if (!string.IsNullOrWhiteSpace(pos.CatalogSourceId))
            return string.Equals(pos.CatalogSourceId.Trim(), "Verb", StringComparison.Ordinal);
        var name = BestText(cache, pos.Name).ToLowerInvariant();
        if (name.Length > 0 && name.Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1] == "verb")
            return true;
        var abbr = BestText(cache, pos.Abbreviation).ToLowerInvariant();
        return abbr is "v" or "vt" or "vi";
    }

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

    private static bool HasEnglishText(IMultiAccessorBase? field, IReadOnlyList<int> englishHandles) =>
        EnglishText(field, englishHandles).Length > 0;

    private static string EnglishText(IMultiAccessorBase? field, IReadOnlyList<int> englishHandles)
    {
        if (field is null || englishHandles.Count == 0) return string.Empty;
        foreach (var handle in englishHandles)
        {
            var text = field.get_String(handle)?.Text;
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }
        return string.Empty;
    }

    private static string BestText(LcmCache cache, IMultiAccessorBase? field)
    {
        if (field is null) return string.Empty;
        var text = WritingSystemTextReader.BestAnalysis(cache, field).Text;
        if (text.Length == 0) text = WritingSystemTextReader.First(cache, field).Text;
        return text.Trim();
    }

    private static string DerivationalLabel(
        LcmCache cache, ILexEntry entry, IReadOnlyList<ILexSense> linkedSenses, IMoDerivAffMsa msa) =>
        AffixLabel(cache, entry, linkedSenses, msa.Guid);

    private static string AffixLabel(
        LcmCache cache, ILexEntry entry, IReadOnlyList<ILexSense> linkedSenses, Guid msaGuid)
    {
        foreach (var sense in linkedSenses)
        {
            var gloss = BestText(cache, sense.Gloss);
            if (gloss.Length > 0) return gloss;
        }
        var form = BestText(cache, entry.LexemeFormOA?.Form);
        return form.Length > 0 ? form : CanonicalId.FromGuid(msaGuid).Value;
    }

    private static string FirstNonEmpty(params string[] values)
    {
        foreach (var value in values)
            if (value.Length > 0)
                return value;
        return string.Empty;
    }

    private static void AddUnique(List<string> list, string item)
    {
        if (!list.Contains(item, StringComparer.Ordinal))
            list.Add(item);
    }

    private static double? Percent(int covered, int total) =>
        total == 0 ? null : Math.Round(100.0 * covered / total, 1, MidpointRounding.AwayFromZero);
}
