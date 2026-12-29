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
        var neededCategories = new HashSet<Guid>();
        foreach (var (_, categories) in forms)
            foreach (var category in categories)
                neededCategories.Add(category.Guid);
        var defaultByPos = new Dictionary<Guid, IMoInflClass?>();
        IMoInflClass? GetDefault(IPartOfSpeech category)
        {
            if (defaultByPos.TryGetValue(category.Guid, out var cached)) return cached;
            var found = DefaultOf(category);
            defaultByPos[category.Guid] = found;
            return found;
        }
        var stemsByCategory = new Dictionary<Guid, CategoryStems>();
        var visited = new HashSet<Guid>();
        foreach (var stem in cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances())
        {
            if (stem.PartOfSpeechRA is not { } pos || stem.InflectionClassRA is not null || stem.Owner is not ILexEntry owner)
                continue;
            var defaultClass = GetDefault(pos);
            visited.Clear();
            for (IPartOfSpeech? current = pos; current is not null && visited.Add(current.Guid);
                 current = current.Owner as IPartOfSpeech)
            {
                if (!neededCategories.Contains(current.Guid)) continue;
                if (!stemsByCategory.TryGetValue(current.Guid, out var stats))
                    stemsByCategory[current.Guid] = stats = new CategoryStems();
                stats.Add(owner.Guid, defaultClass);
            }
        }
        var categoryNames = new Dictionary<Guid, string>();
        string CategoryName(IPartOfSpeech category)
        {
            if (categoryNames.TryGetValue(category.Guid, out var cached)) return cached;
            var text = Name(category);
            categoryNames[category.Guid] = text;
            return text;
        }
        foreach (var (form, categories) in forms)
        {
            var allowed = Allowed(form);
            var affix = form.Owner is ILexEntry entry ? entry.HeadWord?.Text ?? CanonicalId.FromGuid(entry.Guid).Value
                : CanonicalId.FromGuid(form.Guid).Value;
            string? restrictedNames = null;
            foreach (var category in categories)
            {
                if (!stemsByCategory.TryGetValue(category.Guid, out var stats)) continue;
                var name = CategoryName(category);
                if (stats.NoDefaultEntries.Count > 0)
                    Add(effects, form, $"{stats.NoDefaultEntries.Count} unclassed stems of {name} cannot take {affix}: the affix is restricted to " +
                        "inflection classes and these stems have none and no default. Set a default inflection class " +
                        "(compose-edit-part-of-speech-inflection-class-default) under the class the affix requires, or " +
                        $"give the stems a class. See {InflectionClassRecipe.HelpPage}.");
                foreach (var bucket in stats.Defaults)
                {
                    if (allowed.Contains(bucket.DefaultClass.Guid)) continue;
                    restrictedNames ??= string.Join(", ", form.InflectionClassesRC.Select(ClassName));
                    Add(effects, form, $"default class {ClassName(bucket.DefaultClass)} of {name} is outside " +
                        $"{restrictedNames}; {bucket.Entries.Count} unclassed stems cannot take " +
                        $"{affix}. Set the default under the class the affix requires. See {InflectionClassRecipe.HelpPage}.");
                }
            }
        }
    }

    private sealed class CategoryStems
    {
        public HashSet<Guid> NoDefaultEntries { get; } = [];
        public List<DefaultBucket> Defaults { get; } = [];
        private readonly Dictionary<Guid, DefaultBucket> _defaultsById = [];

        public void Add(Guid entryGuid, IMoInflClass? defaultClass)
        {
            if (defaultClass is null)
            {
                NoDefaultEntries.Add(entryGuid);
                return;
            }
            if (!_defaultsById.TryGetValue(defaultClass.Guid, out var bucket))
            {
                bucket = new DefaultBucket(defaultClass);
                _defaultsById[defaultClass.Guid] = bucket;
                Defaults.Add(bucket);
            }
            bucket.Entries.Add(entryGuid);
        }
    }

    private sealed class DefaultBucket(IMoInflClass defaultClass)
    {
        public IMoInflClass DefaultClass { get; } = defaultClass;
        public HashSet<Guid> Entries { get; } = [];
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
        var categories = new Dictionary<Guid, IPartOfSpeech>();
        foreach (var operation in operations)
            foreach (var id in new[] { operation.Target, operation.EntityId })
            {
                if (id is not { } value || !repository.TryGetObject(value.ToGuid(), out var found)) continue;
                switch (found)
                {
                    case IMoAffixForm { Owner: ILexEntry owner }: entries[owner.Guid] = owner; break;
                    case ILexEntry entry: entries[entry.Guid] = entry; break;
                    case IPartOfSpeech category: categories.TryAdd(category.Guid, category); break;
                    case IMoStemMsa { PartOfSpeechRA: { } stemCategory }: categories.TryAdd(stemCategory.Guid, stemCategory); break;
                    case IMoInflClass cls when InflectionAuthoring.OwningCategory(cls) is { } owning: categories.TryAdd(owning.Guid, owning); break;
                }
            }
        if (categories.Count > 0)
        {
            var touchedSet = new HashSet<Guid>(categories.Keys);
            var touchedAndAncestors = new HashSet<Guid>();
            foreach (var touched in categories.Values)
                for (IPartOfSpeech? current = touched; current is not null && touchedAndAncestors.Add(current.Guid);
                     current = current.Owner as IPartOfSpeech) { }
            var servesTouchedCache = new Dictionary<Guid, bool>();
            var visited = new HashSet<Guid>();
            bool ServesTouched(IPartOfSpeech pos)
            {
                if (servesTouchedCache.TryGetValue(pos.Guid, out var cached)) return cached;
                var serves = touchedAndAncestors.Contains(pos.Guid);
                if (!serves)
                {
                    visited.Clear();
                    for (IPartOfSpeech? current = pos; current is not null && visited.Add(current.Guid);
                         current = current.Owner as IPartOfSpeech)
                    {
                        if (!touchedSet.Contains(current.Guid)) continue;
                        serves = true;
                        break;
                    }
                }
                servesTouchedCache[pos.Guid] = serves;
                return serves;
            }
            foreach (var entry in cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances())
                if (!entries.ContainsKey(entry.Guid) && entry.MorphoSyntaxAnalysesOC.OfType<IMoInflAffMsa>()
                        .Any(msa => msa.PartOfSpeechRA is { } pos && ServesTouched(pos)))
                    entries[entry.Guid] = entry;
        }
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
