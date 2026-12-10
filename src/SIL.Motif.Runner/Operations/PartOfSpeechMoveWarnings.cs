using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Says, for each part of speech a Draft moves, what moves with it and what its new ancestors change. The category
/// keeps its identity, so its subcategories, inflection classes, affix slots and templates, and every analysis that
/// names it (stem, inflectional, unclassified and derivational from/to) go with it unchanged. What does change is the
/// ancestor chain, which HermitCrab reads three ways (FieldWorks HCLoader): an affix template or analysis naming a
/// category reaches that category and all its subcategories, a slot is found by walking up the owners, and a part of
/// speech without a default inflection class takes its parent's. So an ancestor only the old chain holds stops
/// reaching the moved subtree, and one only the new chain holds starts to. The warning carries the counts; the
/// preview carries the ancestors and every named object. It runs after the operations, from the scratch project.
/// </summary>
internal static class PartOfSpeechMoveWarnings
{
    private const int Examples = 5;

    internal static void Append(LcmCache cache, IReadOnlyList<OperationEnvelope> operations, List<ExpectedEffect> effects)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        foreach (var operation in operations.Where(op => op.Kind == PartOfSpeechMoveOperationKinds.MoveToOwner))
        {
            if (operation.After is not { } after || operation.Target is not { } target ||
                !repository.TryGetObject(target.ToGuid(), out var found) || found is not IPartOfSpeech moved) continue;
            var payload = PartOfSpeechMovePayload.Parse(after);
            var oldChain = repository.TryGetObject(payload.FromOwner.ToGuid(), out var from) ? Chain(from) : [];
            var newChain = Chain(moved.Owner);
            var lost = oldChain.Where(item => newChain.All(other => other.Guid != item.Guid)).ToArray();
            var gained = newChain.Where(item => oldChain.All(other => other.Guid != item.Guid)).ToArray();
            var subtree = Subtree(moved).ToArray();
            var descendants = subtree.Length - 1;

            var classes = subtree.Sum(item => item.InflectionClassesOC.Count);
            var slots = subtree.Sum(item => item.AffixSlotsOC.Count);
            var templates = subtree.Sum(item => item.AffixTemplatesOS.Count);
            var referrers = subtree.SelectMany(item => item.ReferringObjects).DistinctBy(item => item.Guid).ToArray();
            var stems = referrers.OfType<IMoStemMsa>().Count();
            var inflectional = referrers.OfType<IMoInflAffMsa>().Count();
            var unclassified = referrers.OfType<IMoUnclassifiedAffixMsa>().Count();
            var derivational = referrers.OfType<IMoDerivAffMsa>().Count();

            var moves = $"{Name(moved)} moves from {ChainName(oldChain)} to {ChainName(newChain)} with its {descendants} subcategories, " +
                        $"{classes} inflection classes, {slots} affix slots, {templates} affix templates and the {stems} stem, " +
                        $"{inflectional} inflectional affix, {unclassified} unclassified affix and {derivational} derivational affix analyses that name the subtree; " +
                        "all keep their identity and nothing is rewritten.";
            var reach = new List<string>();
            var objects = new List<object>();
            foreach (var (direction, changed) in new[] { ("stop reaching", lost), ("start reaching", gained) })
            {
                if (changed.Length == 0) continue;
                var ancestorTemplates = changed.SelectMany(item => item.AffixTemplatesOS).ToArray();
                var ancestorAnalyses = changed.SelectMany(item => item.ReferringObjects)
                    .Where(item => item is IMoInflAffMsa or IMoUnclassifiedAffixMsa or IMoDerivAffMsa).DistinctBy(item => item.Guid).ToArray();
                var defaults = changed.Count(item => item.DefaultInflectionClassRA is not null);
                if (ancestorTemplates.Length + ancestorAnalyses.Length + defaults == 0) continue;
                reach.Add($"{ancestorTemplates.Length} affix templates and {ancestorAnalyses.Length} affix analyses of {string.Join(", ", changed.Select(Name))} " +
                          $"{direction} {Name(moved)} and its subcategories" + (defaults > 0 ? $", and a default inflection class there {(direction == "stop reaching" ? "is no longer inherited" : "is now inherited")}" : ""));
                objects.AddRange(ancestorTemplates.Select(item => new { direction, kind = "affix template", id = CanonicalId.FromGuid(item.Guid).Value }));
                objects.AddRange(ancestorAnalyses.Select(item => new { direction, kind = item.ClassName, id = CanonicalId.FromGuid(item.Guid).Value }));
            }
            var warning = $"Moving part of speech {moves}" + (reach.Count == 0
                ? " The old and new ancestors name no affix template, analysis or default class, so no affix reaches the subtree differently."
                : " Reach changes: " + string.Join("; ", reach.Take(Examples)) + ". Run a Trial to count the words that change.");
            effects.Add(new(CanonicalId.FromGuid(moved.Guid), ExpectedEffect.WarningField, new Dictionary<string, string>(),
                new Dictionary<string, string> { ["warning"] = warning },
                JsonSerializer.SerializeToElement(new
                {
                    warning, kind = "part-of-speech-move",
                    movesWith = new { subcategories = descendants, inflectionClasses = classes, affixSlots = slots, affixTemplates = templates,
                        stemAnalyses = stems, inflectionalAffixAnalyses = inflectional, unclassifiedAffixAnalyses = unclassified, derivationalAffixAnalyses = derivational },
                    lostAncestors = lost.Select(item => new { id = CanonicalId.FromGuid(item.Guid).Value, name = Name(item) }).ToArray(),
                    gainedAncestors = gained.Select(item => new { id = CanonicalId.FromGuid(item.Guid).Value, name = Name(item) }).ToArray(),
                    objects,
                })));
        }
    }

    private static IEnumerable<IPartOfSpeech> Subtree(IPartOfSpeech root)
    {
        yield return root;
        foreach (var child in root.SubPossibilitiesOS.OfType<IPartOfSpeech>())
            foreach (var item in Subtree(child)) yield return item;
    }

    private static List<IPartOfSpeech> Chain(ICmObject? owner)
    {
        var chain = new List<IPartOfSpeech>();
        for (var current = owner; current is IPartOfSpeech item; current = current.Owner)
            chain.Add(item);
        return chain;
    }

    private static string ChainName(List<IPartOfSpeech> chain) => chain.Count == 0 ? "the top level" : Name(chain[0]);

    private static string Name(IPartOfSpeech item) =>
        item.Name.BestAnalysisAlternative.Text is { Length: > 0 } text && text != "***"
            ? text : CanonicalId.FromGuid(item.Guid).Value;
}
