using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Projection;

namespace SIL.Motif.Commands.Queries;

/// <summary>Reads names and forms from LibLCM objects of an open Baseline copy, spelling ids the way a composer's intent names them.</summary>
public static class LexiconReader
{
    internal static string Id(ICmObject target) => CanonicalId.FromGuid(target.Guid).Value;

    internal static string? Text(LcmCache cache, IMultiAccessorBase? accessor) =>
        accessor is null ? null : WritingSystemTextReader.BestAnalysis(cache, accessor).Text is { Length: > 0 } text
            ? text : WritingSystemTextReader.First(cache, accessor).Text;

    internal static string? FormText(LcmCache cache, IMoForm form) => WritingSystemTextReader.First(cache, form.Form).Text;
}

/// <summary>Lexicon facts the subject readers share: the slots and templates an entry reaches, and the classes, categories and environments of its analyses.</summary>
public sealed class LexiconFilter
{
    /// <summary>The environments that condition <paramref name="form"/>; only stem and affix allomorphs have any.</summary>
    public static IEnumerable<IPhEnvironment> EnvironmentsOf(IMoForm form) => form switch
    {
        IMoStemAllomorph stem => stem.PhoneEnvRC,
        IMoAffixAllomorph affix => affix.PhoneEnvRC,
        _ => [],
    };

    private IReadOnlyDictionary<Guid, List<IMoInflAffixTemplate>>? _templatesBySlot;

    // Each affix slot with the templates that list it, built once per filter.
    private IReadOnlyDictionary<Guid, List<IMoInflAffixTemplate>> TemplatesBySlot(LcmCache cache)
    {
        if (_templatesBySlot is not null) return _templatesBySlot;
        var index = new Dictionary<Guid, List<IMoInflAffixTemplate>>();
        foreach (var template in cache.ServiceLocator.GetInstance<IMoInflAffixTemplateRepository>().AllInstances())
            foreach (var slot in template.PrefixSlotsRS.Concat(template.SuffixSlotsRS).Concat(template.SlotsRS))
            {
                if (!index.TryGetValue(slot.Guid, out var list)) index[slot.Guid] = list = [];
                if (!list.Contains(template)) list.Add(template);
            }
        return _templatesBySlot = index;
    }

    /// <summary>The affix slots the inflectional analyses of <paramref name="entry"/> fill, and the templates that list those slots.</summary>
    public JsonObject UsesOf(LcmCache cache, ILexEntry entry, Func<IMultiAccessorBase, string?> nameOf)
    {
        var slots = entry.MorphoSyntaxAnalysesOC.OfType<IMoInflAffMsa>().SelectMany(msa => msa.SlotsRC)
            .DistinctBy(slot => slot.Guid).ToList();
        var templates = slots.SelectMany(slot => TemplatesBySlot(cache).GetValueOrDefault(slot.Guid) ?? [])
            .DistinctBy(template => template.Guid).ToList();
        return new JsonObject
        {
            ["slots"] = new JsonArray(slots.Select(slot => (JsonNode)new JsonObject
                { ["id"] = LexiconReader.Id(slot), ["name"] = nameOf(slot.Name) }).ToArray()),
            ["templates"] = new JsonArray(templates.Select(template => (JsonNode)new JsonObject
                { ["id"] = LexiconReader.Id(template), ["name"] = nameOf(template.Name) }).ToArray()),
        };
    }

    /// <summary>Every inflection class an analysis or affix form of <paramref name="entry"/> names.</summary>
    public static IEnumerable<IMoInflClass> InflectionClasses(ILexEntry entry)
    {
        var msaClasses = entry.MorphoSyntaxAnalysesOC.SelectMany(msa => msa switch
        {
            IMoStemMsa stem => new[] { stem.InflectionClassRA },
            IMoDerivAffMsa deriv => new[] { deriv.FromInflectionClassRA, deriv.ToInflectionClassRA },
            _ => [],
        }).OfType<IMoInflClass>();
        var formClasses = (entry.LexemeFormOA is { } lexeme ? entry.AlternateFormsOS.Prepend(lexeme) : entry.AlternateFormsOS)
            .OfType<IMoAffixForm>().SelectMany(form => form.InflectionClassesRC);
        return msaClasses.Concat(formClasses);
    }


    /// <summary>Every category any analysis of <paramref name="entry"/> names, including a derivation's source and target.</summary>
    public static IEnumerable<IPartOfSpeech> MsaCategories(ILexEntry entry) => entry.MorphoSyntaxAnalysesOC.SelectMany(msa => msa switch
    {
        IMoStemMsa stem => new[] { stem.PartOfSpeechRA },
        IMoInflAffMsa infl => new[] { infl.PartOfSpeechRA },
        IMoDerivAffMsa deriv => new[] { deriv.FromPartOfSpeechRA, deriv.ToPartOfSpeechRA },
        IMoDerivStepMsa step => new[] { step.PartOfSpeechRA },
        IMoUnclassifiedAffixMsa unclassified => new[] { unclassified.PartOfSpeechRA },
        _ => [],
    }).OfType<IPartOfSpeech>();
}
