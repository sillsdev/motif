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
                var stranded = stems.Where(stem => LexicalFormAuthoring.InCategoryOrAncestor(category, stem.PartOfSpeechRA)
                        && !HasDefault(stem.PartOfSpeechRA)).Select(stem => stem.Owner.Guid).Distinct().Count();
                if (stranded == 0) continue;
                var name = Name(category);
                var affix = form.Owner is ILexEntry entry ? entry.HeadWord?.Text ?? CanonicalId.FromGuid(entry.Guid).Value
                    : CanonicalId.FromGuid(form.Guid).Value;
                var warning = $"{stranded} unclassed stems of {name} cannot take {affix}: the affix is restricted to " +
                    "inflection classes and these stems have none and no default. Set a default inflection class " +
                    "(compose-edit-part-of-speech-inflection-class-default) under the class the affix requires, or " +
                    $"give the stems a class. See {InflectionClassRecipe.HelpPage}.";
                effects.Add(new(CanonicalId.FromGuid(form.Guid), "dryRunWarning", new Dictionary<string, string>(),
                    new Dictionary<string, string> { ["warning"] = warning },
                    JsonSerializer.SerializeToElement(new { warning })));
            }
        }
    }

    private static bool HasDefault(IPartOfSpeech category)
    {
        var visited = new HashSet<Guid>();
        for (IPartOfSpeech? current = category; current is not null && visited.Add(current.Guid);
             current = current.Owner as IPartOfSpeech)
            if (current.DefaultInflectionClassRA is not null) return true;
        return false;
    }

    private static List<(IMoAffixForm Form, IPartOfSpeech[] Categories)> TouchedRestrictedForms(
        LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var entries = new Dictionary<Guid, ILexEntry>();
        var categories = new HashSet<Guid>();
        foreach (var operation in operations)
            foreach (var id in new[] { operation.Target, operation.EntityId })
            {
                if (id is not { } value || !repository.TryGetObject(value.ToGuid(), out var found)) continue;
                switch (found)
                {
                    case IMoAffixForm { Owner: ILexEntry owner }: entries[owner.Guid] = owner; break;
                    case ILexEntry entry: entries[entry.Guid] = entry; break;
                    case IPartOfSpeech category: categories.Add(category.Guid); break;
                    case IMoInflClass cls when InflectionAuthoring.OwningCategory(cls) is { } owning: categories.Add(owning.Guid); break;
                }
            }
        foreach (var entry in cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances())
            if (!entries.ContainsKey(entry.Guid) && entry.MorphoSyntaxAnalysesOC.OfType<IMoInflAffMsa>()
                    .Any(msa => msa.PartOfSpeechRA is { } pos && categories.Contains(pos.Guid)))
                entries[entry.Guid] = entry;
        var result = new List<(IMoAffixForm, IPartOfSpeech[])>();
        foreach (var entry in entries.Values.OrderBy(item => item.Guid))
        {
            var cats = entry.MorphoSyntaxAnalysesOC.OfType<IMoInflAffMsa>()
                .Select(msa => msa.PartOfSpeechRA).OfType<IPartOfSpeech>().DistinctBy(pos => pos.Guid).ToArray();
            if (cats.Length == 0) continue;
            foreach (var form in entry.AlternateFormsOS.Concat(entry.LexemeFormOA is { } lexeme ? [lexeme] : [])
                         .OfType<IMoAffixForm>().Where(item => item.InflectionClassesRC.Count > 0))
                result.Add((form, cats));
        }
        return result;
    }

    private static string Name(IPartOfSpeech category) =>
        category.Name.BestAnalysisAlternative.Text is { Length: > 0 } text && text != "***"
            ? text : CanonicalId.FromGuid(category.Guid).Value;
}
