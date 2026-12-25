using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Builds an optionality write for one existing affix slot and reads its shared users.</summary>
public static class EditAffixSlotComposer
{
    private const string ConstructName = "EditAffixSlot";
    private const string Rationale = "Authored by the EditAffixSlot composer.";

    /// <summary>Resolves the slot and its expected value without changing the project.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, EditAffixSlotIntent intent,
        bool checkExpected = true)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var slot = ReferenceFieldLowering.Resolve<IMoInflAffixSlot>(cache, intent.Target, ConstructName);
        var operations = new List<OperationEnvelope>();
        if (intent.Rename is { } rename) operations.AddRange(BuildRename(cache, slot, intent.Target, rename, checkExpected));
        if (intent.Optional is not { } optional) return operations;
        if (checkExpected && slot.Optional != intent.ExpectedOptional)
            throw new InvalidOperationException(
                $"'{ConstructName}': target '{intent.Target.Value}' has Optional={slot.Optional}; " +
                $"the intent expected Optional={intent.ExpectedOptional}.");
        if (slot.Optional == optional) return operations;
        operations.Add(new OperationEnvelope(CanonicalId.Mint(), MoInflAffixSlotOptionalOperationKinds.SetOptional,
            target: intent.Target, after: JsonSerializer.SerializeToElement(new { value = optional }),
            rationale: Rationale));
        return operations;
    }

    private static IEnumerable<OperationEnvelope> BuildRename(LcmCache cache, IMoInflAffixSlot slot,
        CanonicalId target, EditAffixSlotRename rename, bool checkExpected)
    {
        var ws = cache.WritingSystemFactory.GetWsFromStr(rename.WritingSystem);
        if (string.IsNullOrWhiteSpace(rename.WritingSystem) || ws == 0)
            throw new InvalidOperationException(
                $"'{ConstructName}': writing system tag '{rename.WritingSystem}' is not known to this project.");
        SoundSystemAuthoring.RequireName(rename.Name);
        var current = slot.Name.get_String(ws)?.Text ?? string.Empty;
        if (checkExpected && !string.Equals(current.Normalize(NormalizationForm.FormC), rename.ExpectedName.Normalize(NormalizationForm.FormC), StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"'{ConstructName}': target '{target.Value}' is named '{current}' in '{rename.WritingSystem}'; " +
                $"the intent expected '{rename.ExpectedName}'.");
        if (string.Equals(current, rename.Name.Normalize(NormalizationForm.FormD), StringComparison.Ordinal)) yield break;
        yield return new OperationEnvelope(CanonicalId.Mint(), MoInflAffixSlotNameOperationKinds.SetName,
            target: target, after: JsonSerializer.SerializeToElement(new
            {
                ws = rename.WritingSystem,
                text = rename.Name.Normalize(NormalizationForm.FormD),
            }), rationale: Rationale);
    }

    /// <summary>Returns every inflectional MSA and template whose grammar uses the slot.</summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadAffectedUsers(LcmCache cache,
        EditAffixSlotIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var slot = ReferenceFieldLowering.Resolve<IMoInflAffixSlot>(cache, intent.Target, ConstructName);
        var objects = cache.ServiceLocator.GetInstance<ICmObjectRepository>().AllInstances();
        var users = objects.OfType<IMoInflAffMsa>()
            .Where(msa => msa.SlotsRC.Contains(slot))
            .Select(msa => new ComposedRelatedObject("inflectional-affix", Id(msa), AffixName(msa)))
            .Concat(objects.OfType<IMoInflAffixTemplate>()
                .Where(template => template.PrefixSlotsRS.Contains(slot) || template.SuffixSlotsRS.Contains(slot))
                .Select(template => new ComposedRelatedObject("affix-template", Id(template), Text(template.Name))))
            .OrderBy(user => user.Kind, StringComparer.Ordinal)
            .ThenBy(user => user.Id, StringComparer.Ordinal)
            .ToArray();
        return users;
    }

    private static string AffixName(IMoInflAffMsa msa)
    {
        var entry = msa.Owner as ILexEntry;
        var headword = entry?.HeadWord?.Text ?? string.Empty;
        var gloss = entry?.AllSenses.FirstOrDefault(sense => sense.MorphoSyntaxAnalysisRA == msa)?.Gloss
            .BestAnalysisAlternative?.Text;
        return string.IsNullOrWhiteSpace(gloss) ? headword : $"{headword} ‘{gloss}’";
    }

    private static string Text(IMultiAccessorBase? text) =>
        text?.BestAnalysisAlternative?.Text is { Length: > 0 } value && value != "***" ? value : string.Empty;

    private static string Id(ICmObject value) => CanonicalId.FromGuid(value.Guid).Value;
}
