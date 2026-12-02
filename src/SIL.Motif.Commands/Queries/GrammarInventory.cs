using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Projection;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Counts what a grammar holds by reading LibLCM's own collections, the way the grammar check's advisories do, and
/// never the project file's XML. Each kind is the rows behind one count, built from the same walk.
/// </summary>
internal sealed class GrammarInventory
{
    internal const string TemplatesKind = "templates";
    internal const string InflectionClassesKind = "inflection-classes";
    internal const string ProhibitionsKind = "prohibitions";
    internal const string GlossesKind = "glosses";
    internal const string AlternatesKind = "alternates";
    internal const string WholeWordKind = "whole-word-environments";

    internal static readonly IReadOnlyList<string> KindNames =
        [TemplatesKind, InflectionClassesKind, ProhibitionsKind, GlossesKind, AlternatesKind, WholeWordKind];

    private GrammarInventory(InventoryCounts counts, IReadOnlyDictionary<string, IReadOnlyList<InventoryRow>> kinds)
    {
        Counts = counts;
        Kinds = kinds;
    }

    internal InventoryCounts Counts { get; }

    internal IReadOnlyDictionary<string, IReadOnlyList<InventoryRow>> Kinds { get; }

    internal static GrammarInventory Read(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var categories = Categories(cache.LangProject.PartsOfSpeechOA?.PossibilitiesOS ?? Enumerable.Empty<ICmPossibility>()).ToArray();
        var morphology = cache.LangProject.MorphologicalDataOA;
        var phonology = cache.LangProject.PhonologicalDataOA;
        var guideLinks = GdrSyncChecker.LinkedObjects(cache);

        var templateRows = new List<InventoryRow>();
        var slotCount = 0;
        var templateCount = 0;
        foreach (var category in categories.Where(item => item.AffixTemplatesOS.Count > 0))
        {
            var slots = category.AffixTemplatesOS.Sum(template => SlotsOf(template));
            slotCount += slots;
            templateCount += category.AffixTemplatesOS.Count;
            templateRows.Add(new InventoryRow(Name(cache, category.Name, "unnamed part of speech"), null,
                category.AffixTemplatesOS.Count, Id(category), $"{slots} slot(s)"));
        }

        var stems = StemsByClass(cache);
        var classRows = categories
            .SelectMany(category => category.InflectionClassesOC.SelectMany(Classes)
                .Select(item => (category, item)))
            .Select(pair => new InventoryRow(Name(cache, pair.item.Name, "unnamed class"),
                Name(cache, pair.category.Name, "unnamed part of speech"),
                stems.GetValueOrDefault(pair.item.Guid), Id(pair.item), null))
            .OrderBy(row => row.Count).ThenBy(row => row.Group, StringComparer.Ordinal)
            .ThenBy(row => row.Name, StringComparer.Ordinal).ThenBy(row => row.Id, StringComparer.Ordinal).ToArray();

        var number = 0;
        var prohibitions = (morphology?.AdhocCoProhibitionsOC ?? Enumerable.Empty<IMoAdhocProhib>())
            .OrderBy(item => item.Guid).Select(item => (item, number: ++number)).ToArray();
        var prohibitionRows = prohibitions.Select(pair => new InventoryRow($"Ad hoc rule {pair.number}", pair.item.ClassName,
            Members(pair.item), Id(pair.item),
            GdrSyncChecker.IsLinked(pair.item, guideLinks) ? "in a Guide section" : "no Guide section")).ToArray();

        var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances().ToArray();
        var entriesByGloss = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in entries)
            foreach (var gloss in entry.SensesOS.Select(sense => Name(cache, sense.Gloss, "")).Where(text => text.Length > 0)
                         .Distinct(StringComparer.Ordinal))
                entriesByGloss[gloss] = entriesByGloss.GetValueOrDefault(gloss) + 1;
        var glossRows = entriesByGloss.Where(pair => pair.Value > 1)
            .OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new InventoryRow(pair.Key, null, pair.Value, null, null)).ToArray();

        var environments = (phonology?.EnvironmentsOS ?? Enumerable.Empty<IPhEnvironment>()).OrderBy(item => item.Guid).ToArray();
        var alternates = entries.SelectMany(entry => entry.AlternateFormsOS.OfType<IMoStemAllomorph>()).ToArray();
        var alternatesByEnvironment = alternates.SelectMany(form => form.PhoneEnvRC.Select(env => env.Guid))
            .GroupBy(guid => guid).ToDictionary(group => group.Key, group => group.Count());
        var alternateRows = environments.Where(env => alternatesByEnvironment.ContainsKey(env.Guid))
            .Select(env => new InventoryRow(Pattern(env), null, alternatesByEnvironment[env.Guid], Id(env), null))
            .OrderByDescending(row => row.Count).ThenBy(row => row.Name, StringComparer.Ordinal).ToArray();

        var allomorphsByEnvironment = cache.ServiceLocator.GetInstance<IMoFormRepository>().AllInstances()
            .SelectMany(form => form switch
            {
                IMoStemAllomorph stem => stem.PhoneEnvRC.Select(env => env.Guid),
                IMoAffixAllomorph affix => affix.PhoneEnvRC.Select(env => env.Guid),
                _ => [],
            }).GroupBy(guid => guid).ToDictionary(group => group.Key, group => group.Count());
        var wholeWordRows = environments.Where(IsWholeWord)
            .Select(env => new InventoryRow(Pattern(env), null, allomorphsByEnvironment.GetValueOrDefault(env.Guid), Id(env), null))
            .OrderByDescending(row => row.Count).ThenBy(row => row.Name, StringComparer.Ordinal).ToArray();

        var featureSystem = cache.LangProject.MsFeatureSystemOA;
        var closed = (featureSystem?.FeaturesOC ?? Enumerable.Empty<IFsFeatDefn>()).OfType<IFsClosedFeature>().ToArray();
        var counts = new InventoryCounts(
            categories.Length,
            templateCount,
            templateRows.Count,
            slotCount,
            classRows.Length,
            classRows.Count(row => row.Count == 1),
            phonology?.NaturalClassesOS.Count ?? 0,
            phonology?.PhonRulesOS.Count ?? 0,
            cache.ServiceLocator.GetInstance<IMoFormRepository>().AllInstances().OfType<IMoAffixProcess>().Count(),
            featureSystem?.FeaturesOC.Count ?? 0,
            closed.Sum(feature => feature.ValuesOC.Count),
            prohibitionRows.Length,
            prohibitions.Count(pair => GdrSyncChecker.IsLinked(pair.item, guideLinks)),
            entries.Length,
            entriesByGloss.Count,
            glossRows.Length,
            entriesByGloss.Values.DefaultIfEmpty(0).Max(),
            environments.Length,
            alternates.Length,
            alternates.Count(form => form.PhoneEnvRC.Count == 0),
            alternateRows.Length,
            wholeWordRows.Length);
        var kinds = new Dictionary<string, IReadOnlyList<InventoryRow>>(StringComparer.Ordinal)
        {
            [TemplatesKind] = templateRows.OrderByDescending(row => row.Count).ThenBy(row => row.Name, StringComparer.Ordinal)
                .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            [InflectionClassesKind] = classRows,
            [ProhibitionsKind] = prohibitionRows,
            [GlossesKind] = glossRows,
            [AlternatesKind] = alternateRows,
            [WholeWordKind] = wholeWordRows,
        };
        return new GrammarInventory(counts, kinds);
    }

    /// <summary>
    /// The names the Frame has to cover: word classes, affix slots, inflection classes, phonemes, and the abbreviations of the
    /// closed inflection features' values, which FieldWorks shows as the glosses of inflectional morphemes. Each is a
    /// (kind, name) from <see cref="GuideFrame.Kinds"/>, once, in a stable order.
    /// </summary>
    internal static IReadOnlyList<GuideFrameObject> FrameObjects(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var categories = Categories(cache.LangProject.PartsOfSpeechOA?.PossibilitiesOS ?? Enumerable.Empty<ICmPossibility>()).ToArray();
        var featureSystem = cache.LangProject.MsFeatureSystemOA;
        var entries = new List<GuideFrameObject>();
        entries.AddRange(categories.Select(item => Entry("word class", Name(cache, item.Name, ""))));
        entries.AddRange(categories.SelectMany(item => item.AffixSlotsOC).Select(item => Entry("slot", Name(cache, item.Name, ""))));
        entries.AddRange(categories.SelectMany(item => item.InflectionClassesOC.SelectMany(Classes))
            .Select(item => Entry("class", Name(cache, item.Name, ""))));
        entries.AddRange((cache.LangProject.PhonologicalDataOA?.PhonemeSetsOS ?? Enumerable.Empty<IPhPhonemeSet>())
            .SelectMany(set => set.PhonemesOC).Select(item => Phoneme(cache, item)));
        entries.AddRange((featureSystem?.FeaturesOC ?? Enumerable.Empty<IFsFeatDefn>()).OfType<IFsClosedFeature>()
            .SelectMany(feature => feature.ValuesOC).Select(item => Entry("gloss", Name(cache, item.Abbreviation, ""))));
        return entries.Where(item => item.Name.Length > 0).GroupBy(item => (item.Kind, item.Name)).Select(group => group.First())
            .OrderBy(item => GuideFrame.Kinds.ToList().IndexOf(item.Kind)).ThenBy(item => item.Name, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Each affix template's slot names in word order: prefix slots outermost first (FieldWorks stores them nearest the stem
    /// first), then suffix slots nearest the stem first. A slot named twice in one template keeps its first place.
    /// </summary>
    internal static IReadOnlyList<GuideFrameTemplate> FrameTemplates(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var categories = Categories(cache.LangProject.PartsOfSpeechOA?.PossibilitiesOS ?? Enumerable.Empty<ICmPossibility>());
        return [.. categories.SelectMany(category => category.AffixTemplatesOS.Select(template =>
        {
            var categoryName = Composed(Name(cache, category.Name, ""));
            var name = Composed(Name(cache, template.Name, ""));
            var slots = template.PrefixSlotsRS.Reverse().Concat(template.SuffixSlotsRS)
                .Select(slot => Composed(Name(cache, slot.Name, ""))).Where(text => text.Length > 0).Distinct().ToArray();
            return new GuideFrameTemplate(name.Length > 0 ? name : categoryName, categoryName, slots);
        })).Where(item => item.Slots.Count > 1)];
    }

    private static GuideFrameObject Entry(string kind, string name) => new(kind, Composed(name));

    private static string Composed(string name) => name.Trim().Normalize(System.Text.NormalizationForm.FormC);

    // A phoneme is shown by its first code in FieldWorks, and its Name may describe it; the Frame may use either.
    private static GuideFrameObject Phoneme(LcmCache cache, IPhPhoneme phoneme)
    {
        var spellings = phoneme.CodesOS.SelectMany(code => code.Representation.AvailableWritingSystemIds
                .Select(ws => code.Representation.get_String(ws)?.Text)).OfType<string>().Select(Composed)
            .Where(text => text.Length > 0).ToArray();
        var name = Composed(Name(cache, phoneme.Name, ""));
        var shown = name.Length > 0 ? name : spellings.FirstOrDefault() ?? "";
        return new GuideFrameObject("phoneme", shown, [.. spellings.Where(text => text != shown).Distinct()]);
    }

    // The first morpheme or allomorph and the ones it may not meet.
    private static int Members(IMoAdhocProhib item) => item switch
    {
        IMoMorphAdhocProhib morph => 1 + morph.RestOfMorphsRS.Count,
        IMoAlloAdhocProhib allo => 1 + allo.RestOfAllosRS.Count,
        _ => 1,
    };

    private static int SlotsOf(IMoInflAffixTemplate template) =>
        template.PrefixSlotsRS.Concat(template.SuffixSlotsRS).Concat(template.SlotsRS)
            .Concat(template.ProcliticSlotsRS).Concat(template.EncliticSlotsRS).Select(slot => slot.Guid).Distinct().Count();

    // Stems per class, subclasses included.
    private static Dictionary<Guid, int> StemsByClass(LcmCache cache)
    {
        var counts = new Dictionary<Guid, int>();
        foreach (var msa in cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances())
            for (ICmObject? at = msa.InflectionClassRA; at is IMoInflClass; at = at.Owner)
                counts[at.Guid] = counts.GetValueOrDefault(at.Guid) + 1;
        return counts;
    }

    private static bool IsWholeWord(IPhEnvironment environment)
    {
        var intent = GrammarAdvisorySweep.Intent(environment.StringRepresentation?.Text ?? string.Empty);
        return intent is { } value && ProposalCommands.SpellsWholeWord(value);
    }

    private static string Pattern(IPhEnvironment environment) => environment.StringRepresentation?.Text ?? string.Empty;

    private static string Id(ICmObject item) => CanonicalId.FromGuid(item.Guid).Value;

    private static IEnumerable<IMoInflClass> Classes(IMoInflClass item) =>
        new[] { item }.Concat(item.SubclassesOC.SelectMany(Classes));

    private static IEnumerable<IPartOfSpeech> Categories(IEnumerable<ICmPossibility> items)
    {
        foreach (var category in items.OfType<IPartOfSpeech>())
        {
            yield return category;
            foreach (var child in Categories(category.SubPossibilitiesOS)) yield return child;
        }
    }

    private static string Name(LcmCache cache, IMultiAccessorBase? name, string fallback)
    {
        if (name is null) return fallback;
        var text = WritingSystemTextReader.BestAnalysis(cache, name).Text;
        if (text.Length == 0) text = WritingSystemTextReader.First(cache, name).Text;
        return text.Length == 0 ? fallback : text;
    }
}
