using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Adds a Dry Run warning for an affix template the operations leave without a slot, and for a touched template with
/// slots whose Final value is false while no derivational affix takes
/// its category as input. A word can end only after a final template or after a derivation that continues from it, so
/// such a template never completes a word and its words stay unparsed. This reads the project's analyses, not a parse.
/// </summary>
internal static class NonFinalTemplateWarnings
{
    internal static void Append(LcmCache cache, IReadOnlyList<OperationEnvelope> operations, List<ExpectedEffect> effects)
    {
        var touched = TouchedTemplates(cache, operations);
        if (touched.Count == 0) return;
        // Templates these operations add, or take a slot from.
        var emptied = operations.Where(operation => operation.Kind is PartOfSpeechAffixTemplatesOperationKinds.Create
                or MoInflAffixTemplatePrefixSlotsOperationKinds.RemoveRefPrefixSlots
                or MoInflAffixTemplateSuffixSlotsOperationKinds.RemoveRefSuffixSlots)
            .Select(operation => (operation.EntityId ?? operation.Target)?.ToGuid()).ToHashSet();
        var derivations = cache.ServiceLocator.GetInstance<IMoDerivAffMsaRepository>().AllInstances().ToArray();
        foreach (var template in touched.Values)
        {
            if (template.Owner is not IPartOfSpeech category) continue;
            var categoryName = Name(category);
            var templateName = template.Name.BestAnalysisAlternative.Text is { Length: > 0 } text && text != "***"
                ? text : CanonicalId.FromGuid(template.Guid).Value;
            // The parser skips a template with no slot, so its Final value has no effect.
            if (AffixTemplateSlots.None(template))
            {
                if (emptied.Contains(template.Guid))
                    Add(effects, template, $"{GrammarFindingCodes.TemplateHasNoSlots}: Template '{templateName}' for " +
                        $"{categoryName} has no slots, so the parser skips it and its Final value has no effect. " +
                        "Attach a slot with compose-edit-affix-template (compose-author-affix-slot makes one), " +
                        "or leave the template out.");
                continue;
            }
            if (template.Final) continue;
            if (derivations.Any(msa => msa.FromPartOfSpeechRA is { } from &&
                    (LexicalFormAuthoring.InCategoryOrAncestor(category, from) ||
                     LexicalFormAuthoring.InCategoryOrAncestor(from, category)))) continue;
            var others = category.AffixTemplatesOS.Count(other => other.Guid != template.Guid && other.Final);
            var elsewhere = others == 0
                ? $"it is the only template for {categoryName} that can end a word"
                : $"{categoryName} has {others} other final template(s), but this one still ends no word";
            var warning = $"Template '{templateName}' for {categoryName} has Final set to false, and no derivational " +
                $"affix continues from {categoryName} ({elsewhere}), so a word cannot end after it and its words will not parse. " +
                "Set Final to true unless a derivation continues from this template.";
            Add(effects, template, warning);
        }
    }

    private static void Add(List<ExpectedEffect> effects, IMoInflAffixTemplate template, string warning) =>
        effects.Add(new(CanonicalId.FromGuid(template.Guid), ExpectedEffect.WarningField, new Dictionary<string, string>(),
            new Dictionary<string, string> { ["warning"] = warning },
            System.Text.Json.JsonSerializer.SerializeToElement(new { warning })));

    private static string Name(IPartOfSpeech category) =>
        category.Name.BestAnalysisAlternative.Text is { Length: > 0 } text && text != "***"
            ? text : CanonicalId.FromGuid(category.Guid).Value;

    private static Dictionary<Guid, IMoInflAffixTemplate> TouchedTemplates(
        LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var touched = new Dictionary<Guid, IMoInflAffixTemplate>();
        foreach (var operation in operations)
            foreach (var id in new[] { operation.Target, operation.EntityId })
                if (id is { } value && repository.TryGetObject(value.ToGuid(), out var found) &&
                    found is IMoInflAffixTemplate template)
                    touched[template.Guid] = template;
        return touched;
    }
}
