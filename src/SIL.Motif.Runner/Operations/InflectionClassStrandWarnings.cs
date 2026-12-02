using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Adds a Dry Run warning when a class-restricted inflectional affix form would strand stems that have no inflection
/// class: FieldWorks gives such a stem no class feature, so every class restriction fails for it unless its part of
/// speech, or one of the parents, has a default class. Counts are read from the scratch project after the Draft, so an
/// inherited default clears the warning. Only forms the Draft touches are checked: the form, its entry, or any form of
/// a part of speech or class the Draft touches.
/// </summary>
internal static class InflectionClassStrandWarnings
{
    internal static void Append(LcmCache cache, IReadOnlyList<OperationEnvelope> operations, List<ExpectedEffect> effects)
    {
        var forms = TouchedRestrictedForms(cache, operations);
        if (forms.Count == 0) return;
        var stems = cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances()
            .Where(stem => stem.PartOfSpeechRA is not null && stem.InflectionClassRA is null && stem.Owner is ILexEntry)
            .ToArray();
        foreach (var (form, categories) in forms)
        {
            foreach (var category in categories)
            {
                var allowed = Allowed(form);
                var affix = form.Owner is ILexEntry entry ? entry.HeadWord?.Text ?? CanonicalId.FromGuid(entry.Guid).Value
                    : CanonicalId.FromGuid(form.Guid).Value;
                var name = Name(category);
                var inCategory = stems.Where(stem => LexicalFormAuthoring.InCategoryOrAncestor(category, stem.PartOfSpeechRA)).ToArray();
                var noDefault = inCategory.Where(stem => DefaultOf(stem.PartOfSpeechRA) is null)
                    .Select(stem => stem.Owner.Guid).Distinct().Count();
                if (noDefault > 0)
                    Add(effects, form, $"{noDefault} unclassed stems of {name} cannot take {affix}: the affix is restricted to " +
                        "inflection classes and these stems have none and no default. Set a default inflection class " +
                        "(compose-edit-part-of-speech-inflection-class-default) under the class the affix requires, or " +
                        $"give the stems a class. See {InflectionClassRecipe.HelpPage}.");
                foreach (var group in inCategory.Where(stem => DefaultOf(stem.PartOfSpeechRA) is { } d && !allowed.Contains(d.Guid))
                             .GroupBy(stem => DefaultOf(stem.PartOfSpeechRA)!.Guid))
                {
                    var outside = group.Select(stem => stem.Owner.Guid).Distinct().Count();
                    var defaultClass = group.First().PartOfSpeechRA is { } pos ? DefaultOf(pos)! : null!;
                    Add(effects, form, $"default class {ClassName(defaultClass)} of {name} is outside " +
                        $"{string.Join(", ", form.InflectionClassesRC.Select(ClassName))}; {outside} unclassed stems cannot take " +
                        $"{affix}. Set the default under the class the affix requires. See {InflectionClassRecipe.HelpPage}.");
                }
            }
        }
    }

    private static void Add(List<ExpectedEffect> effects, IMoAffixForm form, string warning) =>
        effects.Add(new(CanonicalId.FromGuid(form.Guid), ExpectedEffect.WarningField, new Dictionary<string, string>(),
            new Dictionary<string, string> { ["warning"] = warning },
            JsonSerializer.SerializeToElement(new { warning })));

    private static IMoInflClass? DefaultOf(IPartOfSpeech category)
    {
        var visited = new HashSet<Guid>();
        for (IPartOfSpeech? current = category; current is not null && visited.Add(current.Guid);
             current = current.Owner as IPartOfSpeech)
            if (current.DefaultInflectionClassRA is { } found) return found;
        return null;
    }

    /// <summary>The classes the form requires and all their subclasses, which the parser admits too.</summary>
    private static HashSet<Guid> Allowed(IMoAffixForm form)
    {
        var allowed = new HashSet<Guid>();
        void Add(IMoInflClass item)
        {
            if (!allowed.Add(item.Guid)) return;
            foreach (var child in item.SubclassesOC) Add(child);
        }
        foreach (var item in form.InflectionClassesRC) Add(item);
        return allowed;
    }

    private static string ClassName(IMoInflClass item) =>
        item.Name.BestAnalysisAlternative.Text is { Length: > 0 } text && text != "***"
            ? text : CanonicalId.FromGuid(item.Guid).Value;

    private static List<(IMoAffixForm Form, IPartOfSpeech[] Categories)> TouchedRestrictedForms(
        LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var entries = new Dictionary<Guid, ILexEntry>();
        var categories = new List<IPartOfSpeech>();
        foreach (var operation in operations)
            foreach (var id in new[] { operation.Target, operation.EntityId })
            {
                if (id is not { } value || !repository.TryGetObject(value.ToGuid(), out var found)) continue;
                switch (found)
                {
                    case IMoAffixForm { Owner: ILexEntry owner }: entries[owner.Guid] = owner; break;
                    case ILexEntry entry: entries[entry.Guid] = entry; break;
                    case IPartOfSpeech category: categories.Add(category); break;
                    case IMoStemMsa { PartOfSpeechRA: { } stemCategory }: categories.Add(stemCategory); break;
                    case IMoInflClass cls when InflectionAuthoring.OwningCategory(cls) is { } owning: categories.Add(owning); break;
                }
            }
        foreach (var entry in cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances())
            if (!entries.ContainsKey(entry.Guid) && entry.MorphoSyntaxAnalysesOC.OfType<IMoInflAffMsa>()
                    .Any(msa => msa.PartOfSpeechRA is { } pos && categories.Any(touched => LexicalFormAuthoring.SlotServesCategory(pos, touched))))
                entries[entry.Guid] = entry;
        var result = new List<(IMoAffixForm, IPartOfSpeech[])>();
        foreach (var entry in entries.Values.OrderBy(item => item.Guid))
        {
            var cats = entry.MorphoSyntaxAnalysesOC.OfType<IMoInflAffMsa>()
                .Select(msa => msa.PartOfSpeechRA).OfType<IPartOfSpeech>().DistinctBy(pos => pos.Guid).ToArray();
            if (cats.Length == 0) continue;
            var affixForms = entry.AlternateFormsOS.Concat(entry.LexemeFormOA is { } lexeme ? [lexeme] : [])
                .OfType<IMoAffixForm>().ToArray();
            // An unrestricted form of the entry still takes unclassed stems, so only an all-restricted entry strands them.
            if (affixForms.Any(item => item.InflectionClassesRC.Count == 0)) continue;
            foreach (var form in affixForms)
                result.Add((form, cats));
        }
        return result;
    }

    private static string Name(IPartOfSpeech category) =>
        category.Name.BestAnalysisAlternative.Text is { Length: > 0 } text && text != "***"
            ? text : CanonicalId.FromGuid(category.Guid).Value;
}
