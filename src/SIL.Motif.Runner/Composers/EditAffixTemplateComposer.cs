using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Builds explicit, identity-anchored membership, order, and rename edits for an existing affix template.</summary>
public static class EditAffixTemplateComposer
{
    private const string ConstructName = "EditAffixTemplate";
    private const string Rationale = "Authored by the EditAffixTemplate composer.";

    /// <summary>Requires exact expected values, then emits rename and/or slot add, remove and move operations.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, EditAffixTemplateIntent intent,
        bool checkExpected = true)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var template = ReferenceFieldLowering.Resolve<IMoInflAffixTemplate>(cache, intent.Target, ConstructName);
        var operations = new List<OperationEnvelope>();
        if (intent.Rename is { } rename)
            operations.AddRange(BuildRename(cache, template, intent.Target, rename, checkExpected));
        var hasSlots = intent.ExpectedPrefixSlots is not null || intent.PrefixSlots is not null ||
                       intent.ExpectedSuffixSlots is not null || intent.SuffixSlots is not null;
        if (!hasSlots) return operations;
        if (intent.ExpectedPrefixSlots is null || intent.PrefixSlots is null ||
            intent.ExpectedSuffixSlots is null || intent.SuffixSlots is null)
            throw new InvalidOperationException(
                $"'{ConstructName}': expectedPrefixSlots, prefixSlots, expectedSuffixSlots and suffixSlots must all be supplied together.");
        var currentPrefix = template.PrefixSlotsRS.Select(slot => CanonicalId.FromGuid(slot.Guid)).ToArray();
        var currentSuffix = template.SuffixSlotsRS.Select(slot => CanonicalId.FromGuid(slot.Guid)).ToArray();
        if (checkExpected)
        {
            RequireExpected(intent.Target, "prefix", intent.ExpectedPrefixSlots, currentPrefix);
            RequireExpected(intent.Target, "suffix", intent.ExpectedSuffixSlots, currentSuffix);
        }
        RequireUnique(intent.Target, "prefix", intent.PrefixSlots);
        RequireUnique(intent.Target, "suffix", intent.SuffixSlots);
        RequireSlotsOfCategory(cache, template, intent.PrefixSlots, intent.SuffixSlots);

        operations.AddRange(Edits(intent.Target, currentPrefix, intent.PrefixSlots,
                MoInflAffixTemplatePrefixSlotsOperationKinds.AddRefPrefixSlots,
                MoInflAffixTemplatePrefixSlotsOperationKinds.RemoveRefPrefixSlots,
                MoInflAffixTemplatePrefixSlotsOperationKinds.MovePrefixSlots)
            .Concat(Edits(intent.Target, currentSuffix, intent.SuffixSlots,
                MoInflAffixTemplateSuffixSlotsOperationKinds.AddRefSuffixSlots,
                MoInflAffixTemplateSuffixSlotsOperationKinds.RemoveRefSuffixSlots,
                MoInflAffixTemplateSuffixSlotsOperationKinds.MoveSuffixSlots)));
        return operations;
    }

    private static IEnumerable<OperationEnvelope> BuildRename(LcmCache cache, IMoInflAffixTemplate template,
        CanonicalId target, EditAffixTemplateRename rename, bool checkExpected)
    {
        var ws = cache.WritingSystemFactory.GetWsFromStr(rename.WritingSystem);
        if (string.IsNullOrWhiteSpace(rename.WritingSystem) || ws == 0)
            throw new InvalidOperationException(
                $"'{ConstructName}': writing system tag '{rename.WritingSystem}' is not known to this project.");
        SoundSystemAuthoring.RequireName(rename.Name);
        var current = template.Name.get_String(ws)?.Text ?? string.Empty;
        if (checkExpected && !string.Equals(current.Normalize(NormalizationForm.FormC),
                rename.ExpectedName.Normalize(NormalizationForm.FormC), StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"'{ConstructName}': target '{target.Value}' is named '{current}' in '{rename.WritingSystem}'; " +
                $"the intent expected '{rename.ExpectedName}'.");
        var desiredC = rename.Name.Normalize(NormalizationForm.FormC);
        if (template.Owner is IPartOfSpeech category &&
            category.AffixTemplatesOS.Any(other => other.Guid != template.Guid &&
                string.Equals((other.Name.get_String(ws)?.Text ?? string.Empty).Normalize(NormalizationForm.FormC),
                    desiredC, StringComparison.Ordinal)))
            throw new InvalidOperationException(
                $"'{ConstructName}': category '{CanonicalId.FromGuid(category.Guid).Value}' already has an affix template named '{rename.Name}' in '{rename.WritingSystem}'.");
        if (string.Equals(current, rename.Name.Normalize(NormalizationForm.FormD), StringComparison.Ordinal)) yield break;
        yield return new OperationEnvelope(CanonicalId.Mint(), MoInflAffixTemplateNameOperationKinds.SetName,
            target: target, after: JsonSerializer.SerializeToElement(new
            {
                ws = rename.WritingSystem,
                text = rename.Name.Normalize(NormalizationForm.FormD),
            }), rationale: Rationale);
    }

    private static IEnumerable<OperationEnvelope> Edits(CanonicalId target, IReadOnlyList<CanonicalId> current,
        IReadOnlyList<CanonicalId> desired, string addKind, string removeKind, string moveKind) =>
        OrderedSequenceDiff.Create(current, desired).Select(edit => new OperationEnvelope(CanonicalId.Mint(),
            edit.Kind switch
            {
                OrderedSequenceEditKind.Add => addKind,
                OrderedSequenceEditKind.Remove => removeKind,
                OrderedSequenceEditKind.Move => moveKind,
                _ => throw new InvalidOperationException("Unsupported template slot edit."),
            },
            target: target,
            after: JsonSerializer.SerializeToElement(new { member = edit.Member.Value }),
            placement: edit.Kind == OrderedSequenceEditKind.Remove ? null : edit.Placement,
            rationale: Rationale));

    private static void RequireExpected(CanonicalId target, string side,
        IReadOnlyList<CanonicalId> expected, IReadOnlyList<CanonicalId> current)
    {
        if (!expected.SequenceEqual(current, CanonicalId.ByGuid))
            throw new InvalidOperationException(
                $"'{ConstructName}': target '{target.Value}' {side} slots differ from the expected order.");
    }

    private static void RequireUnique(CanonicalId target, string side, IReadOnlyList<CanonicalId> desired)
    {
        if (desired.Distinct(CanonicalId.ByGuid).Count() != desired.Count)
            throw new InvalidOperationException(
                $"'{ConstructName}': {side} slots of target '{target.Value}' must contain unique identities.");
    }

    private static void RequireSlotsOfCategory(LcmCache cache, IMoInflAffixTemplate template,
        IReadOnlyList<CanonicalId> prefixSlots, IReadOnlyList<CanonicalId> suffixSlots)
    {
        var slotIds = prefixSlots.Concat(suffixSlots).ToArray();
        if (slotIds.Distinct(CanonicalId.ByGuid).Count() != slotIds.Length)
            throw new InvalidOperationException(
                $"'{ConstructName}': a slot cannot appear more than once across the prefix and suffix lists.");
        var category = template.Owner as IPartOfSpeech;
        foreach (var slotId in slotIds)
        {
            var slot = ReferenceFieldLowering.Resolve<IMoInflAffixSlot>(cache, slotId, ConstructName);
            if (!BelongsToCategoryOrAncestor(slot, category))
                throw new InvalidOperationException(
                    $"'{ConstructName}': slot '{slotId.Value}' does not belong to the template category or one of its ancestors.");
        }
    }

    private static bool BelongsToCategoryOrAncestor(IMoInflAffixSlot slot, IPartOfSpeech? category)
    {
        var owner = slot.Owner as IPartOfSpeech;
        for (var current = category; current is not null; current = current.Owner as IPartOfSpeech)
            if (owner?.Guid == current.Guid) return true;
        return false;
    }
}
