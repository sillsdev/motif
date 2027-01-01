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
/// Adds a Dry Run warning for each grammatical analysis (stem, inflectional affix, derivational affix or unclassified
/// affix, including the member analyses of a compound rule) whose part of speech a Draft changes. The warning names the
/// category before and after, the senses that use the analysis, and what the analysis held before the change (its
/// inflection class, inflection features and slots) against what it holds after it: an item the change removed is
/// dropped, and an item still held that the new category or its ancestors do not carry is outside it. Both are read from
/// the scratch project the Draft ran on, so they are what the change did, not a reading of the model. A warning stops nothing.
/// </summary>
internal static class MsaCategoryChangeWarnings
{
    private const int Examples = 5;

    private static readonly HashSet<string> ChangeKinds =
    [
        MoStemMsaPartOfSpeechOperationKinds.SetPartOfSpeech,
        MoInflAffMsaPartOfSpeechOperationKinds.SetPartOfSpeech,
        MoUnclassifiedAffixMsaPartOfSpeechOperationKinds.SetPartOfSpeech,
        MoDerivAffMsaFromPartOfSpeechOperationKinds.SetFromPartOfSpeech,
        MoDerivAffMsaToPartOfSpeechOperationKinds.SetToPartOfSpeech,
        // Clearing a To category is a change too: LibLCM deletes the To inflection class with it.
        MoDerivAffMsaToPartOfSpeechOperationKinds.ClearToPartOfSpeech,
    ];

    internal sealed record Held(string Kind, Guid Id, string Name, string? Value = null);

    internal sealed record Before(Guid? PartOfSpeech, IReadOnlyList<Held> Items);

    /// <summary>The part of speech and held items of every analysis a Draft retargets, read before any operation runs.</summary>
    internal static Dictionary<(Guid Msa, string Side), Before> Read(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var result = new Dictionary<(Guid, string), Before>();
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        foreach (var operation in operations.Where(op => ChangeKinds.Contains(op.Kind)))
            if (operation.Target is { } target && repository.TryGetObject(target.ToGuid(), out var found) && found is IMoMorphSynAnalysis msa)
            {
                var side = Side(operation.Kind);
                result.TryAdd((msa.Guid, side), new(PartOfSpeech(msa, side)?.Guid, Items(msa, side)));
            }
        return result;
    }

    internal static void Append(LcmCache cache, IReadOnlyList<OperationEnvelope> operations,
        Dictionary<(Guid Msa, string Side), Before> before, List<ExpectedEffect> effects)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var done = new HashSet<(Guid, string)>();
        foreach (var operation in operations.Where(op => ChangeKinds.Contains(op.Kind)))
        {
            if (operation.Target is not { } target || !repository.TryGetObject(target.ToGuid(), out var found) ||
                found is not IMoMorphSynAnalysis msa) continue;
            var side = Side(operation.Kind);
            if (!before.TryGetValue((msa.Guid, side), out var was) || !done.Add((msa.Guid, side))) continue;
            var now = PartOfSpeech(msa, side);
            if (now?.Guid == was.PartOfSpeech) continue;
            var old = was.PartOfSpeech is { } oldGuid && repository.TryGetObject(oldGuid, out var oldFound) ? oldFound as IPartOfSpeech : null;
            var after = Items(msa, side);
            var dropped = was.Items.Where(item => after.All(kept => kept.Id != item.Id)).ToList();
            var outside = now is null ? [] : after.Where(item => !Fits(repository, item, now)).ToList();
            var senses = Senses(msa);
            var subject = Subject(msa, side);
            var notes = new List<string>();
            if (msa.Owner is IMoCompoundRule rule)
                notes.AddRange(CompoundNotes(rule));
            var warning = $"The part of speech of {subject} changes from {Name(old)} to {Name(now)}. " +
                (senses.Count == 0 ? "No sense uses it. " : $"{senses.Count} sense(s) use it: {List(senses.Select(sense => $"{sense.Text} [{sense.Id}]"), senses.Count)}. ") +
                (dropped.Count == 0 ? "It lost no inflection class, feature or slot. " : $"The change dropped {List(dropped.Select(Text), dropped.Count)}. ") +
                (outside.Count == 0 ? "" : $"It still holds {List(outside.Select(Text), outside.Count)}, which {Name(now)} and its ancestors do not carry. ") +
                string.Concat(notes.Select(note => note + " ")) +
                "Run a Trial on words that use it.";
            effects.Add(new(CanonicalId.FromGuid(msa.Guid), ExpectedEffect.WarningField, new Dictionary<string, string>(),
                new Dictionary<string, string> { ["warning"] = warning.TrimEnd() },
                JsonSerializer.SerializeToElement(new
                {
                    warning = warning.TrimEnd(), analysis = CanonicalId.FromGuid(msa.Guid).Value,
                    stem = (msa.Owner as ILexEntry)?.HeadWord?.Text ?? CanonicalId.FromGuid(msa.Guid).Value,
                    side = side.Length == 0 ? null : side,
                    before = Ref(old), after = Ref(now),
                    senses = senses.Select(sense => new { id = sense.Id, gloss = sense.Text }).ToArray(),
                    dropped = dropped.Select(Describe).ToArray(), outside = outside.Select(Describe).ToArray(), notes,
                })));
        }
    }

    private static string Side(string kind) => kind == MoDerivAffMsaFromPartOfSpeechOperationKinds.SetFromPartOfSpeech ? "from"
        : kind is MoDerivAffMsaToPartOfSpeechOperationKinds.SetToPartOfSpeech
            or MoDerivAffMsaToPartOfSpeechOperationKinds.ClearToPartOfSpeech ? "to" : "";

    private static IPartOfSpeech? PartOfSpeech(IMoMorphSynAnalysis msa, string side) => msa switch
    {
        IMoStemMsa stem => stem.PartOfSpeechRA,
        IMoInflAffMsa infl => infl.PartOfSpeechRA,
        IMoUnclassifiedAffixMsa unclassified => unclassified.PartOfSpeechRA,
        IMoDerivAffMsa derivational => side == "from" ? derivational.FromPartOfSpeechRA : derivational.ToPartOfSpeechRA,
        _ => null,
    };

    private static List<Held> Items(IMoMorphSynAnalysis msa, string side)
    {
        var items = new List<Held>();
        void Class(IMoInflClass? item) { if (item is not null) items.Add(new("inflection class", item.Guid, Name(item.Name))); }
        void Features(IFsFeatStruc? structure, string label)
        {
            if (structure is null) return;
            foreach (var spec in structure.FeatureSpecsOC)
                if (spec.FeatureRA is { } feature)
                {
                    var value = spec is IFsClosedValue { ValueRA: { } closedValue } ? Name(closedValue.Name) : null;
                    items.Add(new(label, feature.Guid, Name(feature.Name), value));
                }
        }
        void Slots(IEnumerable<IMoInflAffixSlot> slots)
        {
            foreach (var slot in slots) items.Add(new("slot", slot.Guid, Name(slot.Name)));
        }
        switch (msa)
        {
            case IMoStemMsa stem: Class(stem.InflectionClassRA); Features(stem.MsFeaturesOA, "feature"); Slots(stem.SlotsRC); break;
            case IMoInflAffMsa infl: Features(infl.InflFeatsOA, "feature"); Slots(infl.SlotsRC); break;
            case IMoDerivAffMsa derivational when side == "from":
                Class(derivational.FromInflectionClassRA); Features(derivational.FromMsFeaturesOA, "feature"); break;
            case IMoDerivAffMsa derivational:
                Class(derivational.ToInflectionClassRA); Features(derivational.ToMsFeaturesOA, "feature"); break;
        }
        return items;
    }

    private static bool Fits(ICmObjectRepository repository, Held item, IPartOfSpeech category)
    {
        if (!repository.TryGetObject(item.Id, out var found)) return true;
        switch (found)
        {
            case IMoInflClass inflectionClass:
                return category.AllInflectionClasses.Contains(SetStemPartOfSpeechComposer.TopLevelClass(inflectionClass));
            case IFsFeatDefn feature:
                for (var current = category; current is not null; current = current.Owner as IPartOfSpeech)
                    if (current.InflectableFeatsRC.Contains(feature)) return true;
                return false;
            case IMoInflAffixSlot slot: return LexicalFormAuthoring.SlotServesCategory(slot.Owner as IPartOfSpeech, category);
            default: return true;
        }
    }

    private static List<(string Id, string Text)> Senses(IMoMorphSynAnalysis msa) => msa.Owner is ILexEntry entry
        ? entry.AllSenses.Where(sense => sense.MorphoSyntaxAnalysisRA?.Guid == msa.Guid)
            .Select(sense => (CanonicalId.FromGuid(sense.Guid).Value, Name(sense.Gloss))).ToList()
        : [];

    private static string Subject(IMoMorphSynAnalysis msa, string side)
    {
        var id = CanonicalId.FromGuid(msa.Guid).Value;
        var kind = msa switch
        {
            IMoStemMsa => "stem analysis",
            IMoInflAffMsa => "inflectional affix analysis",
            IMoUnclassifiedAffixMsa => "unclassified affix analysis",
            _ => $"derivational affix analysis ({side} category)",
        };
        if (msa.Owner is IMoCompoundRule rule && rule is IMoBinaryCompoundRule binary)
        {
            var member = binary.LeftMsaOA?.Guid == msa.Guid ? "left member" : binary.RightMsaOA?.Guid == msa.Guid ? "right member" : "result";
            return $"the {member} of compound rule '{Name(rule.Name)}' [{CanonicalId.FromGuid(rule.Guid).Value}]";
        }
        return msa.Owner is ILexEntry entry ? $"the {kind} [{id}] of entry '{entry.HeadWord?.Text}'" : $"the {kind} [{id}]";
    }

    private static IEnumerable<string> CompoundNotes(IMoCompoundRule rule)
    {
        var output = CompoundRule.OutputCategory(rule);
        var result = (rule as IMoExoCompound)?.ToMsaOA ?? (rule as IMoEndoCompound)?.OverridingMsaOA;
        if (result?.InflectionClassRA is { } resultClass && output is not null &&
            !output.AllInflectionClasses.Contains(SetStemPartOfSpeechComposer.TopLevelClass(resultClass)))
            yield return $"The compound's own category is now {Name(output)}, which does not carry its result inflection class {Name(resultClass.Name)}; set another with compose-edit-compound-rule.";
        if (rule is IMoBinaryCompoundRule binary && rule.Owner is IMoMorphData data)
            foreach (var other in data.CompoundRulesOS.OfType<IMoBinaryCompoundRule>().Where(other => other.Guid != rule.Guid &&
                         other.GetType() == rule.GetType() &&
                         other.LeftMsaOA?.PartOfSpeechRA?.Guid == binary.LeftMsaOA?.PartOfSpeechRA?.Guid &&
                         other.RightMsaOA?.PartOfSpeechRA?.Guid == binary.RightMsaOA?.PartOfSpeechRA?.Guid))
                yield return $"The rule now joins the same member categories as compound rule '{Name(other.Name)}' [{CanonicalId.FromGuid(other.Guid).Value}].";
    }

    private static object Describe(Held item) => new
    {
        kind = item.Kind, id = CanonicalId.FromGuid(item.Id).Value, name = item.Name, value = item.Value,
    };

    private static object? Ref(IPartOfSpeech? category) =>
        category is null ? null : new { id = CanonicalId.FromGuid(category.Guid).Value, name = Name(category) };

    private static string Text(Held item) => item.Value is { Length: > 0 } value
        ? $"{item.Kind} {item.Name}={value}"
        : $"{item.Kind} {item.Name}";

    private static string List(IEnumerable<string> items, int count)
    {
        var shown = items.Take(Examples).ToArray();
        return string.Join("; ", shown) + (count > Examples ? $" and {count - Examples} more (all {count} are in this warning's preview)" : "");
    }

    private static string Name(IPartOfSpeech? category) => category is null ? "(none)" : Name(category.Name);

    private static string Name(IMultiAccessorBase name) =>
        name.BestAnalysisAlternative.Text is { Length: > 0 } text && text != "***" ? text : "(unnamed)";
}
