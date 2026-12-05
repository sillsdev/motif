using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Builds a reviewable slot creation and any requested inflectional MSA assignments.</summary>
public static class AuthorAffixSlotComposer
{
    private const string ConstructName = "AuthorAffixSlot";
    private const string Rationale = "Authored by the AuthorAffixSlot composer.";

    /// <summary>Authors a category-owned slot without mutating the caller's project.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(
        LcmCache cache, AuthorAffixSlotIntent intent, Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        SoundSystemAuthoring.RequireName(intent.Name);
        if (string.IsNullOrWhiteSpace(intent.WritingSystem) ||
            cache.WritingSystemFactory.GetWsFromStr(intent.WritingSystem) == 0)
            throw new InvalidOperationException(
                $"'{ConstructName}': writing system tag '{intent.WritingSystem}' is not known to this project.");

        var category = ReferenceFieldLowering.Resolve<IPartOfSpeech>(cache, intent.Category, ConstructName);
        var assignments = intent.Assignments ?? [];
        if (assignments.Distinct().Count() != assignments.Count)
            throw new InvalidOperationException($"'{ConstructName}': assignments must not contain duplicate MSA ids.");
        RefuseNameInScope(category, intent.Name);
        if (intent.CopyAssignmentsFrom is { } source)
        {
            var original = ReferenceFieldLowering.Resolve<IMoInflAffixSlot>(cache, source, ConstructName);
            assignments = assignments.Concat(cache.ServiceLocator.GetInstance<ICmObjectRepository>().AllInstances()
                    .OfType<IMoInflAffMsa>().Where(msa => msa.SlotsRC.Contains(original))
                    .Select(msa => CanonicalId.FromGuid(msa.Guid)))
                .Distinct().ToArray();
        }

        var mint = mintId ?? (() => CanonicalId.Mint());
        var slotId = mint();
        var createOperationId = mint();
        var dependency = new[] { new OperationDependency(createOperationId) };
        var operations = new List<OperationEnvelope>
        {
            new(createOperationId, PartOfSpeechAffixSlotsOperationKinds.Create,
                entityId: slotId, target: intent.Category,
                after: JsonSerializer.SerializeToElement(new { }), rationale: Rationale),
            new(mint(), MoInflAffixSlotNameOperationKinds.SetName, target: slotId,
                after: JsonSerializer.SerializeToElement(new
                {
                    ws = intent.WritingSystem,
                    text = intent.Name.Normalize(NormalizationForm.FormD),
                }), dependsOn: dependency, rationale: Rationale),
            new(mint(), MoInflAffixSlotOptionalOperationKinds.SetOptional, target: slotId,
                after: JsonSerializer.SerializeToElement(new { value = intent.Optional }),
                dependsOn: dependency, rationale: Rationale),
        };

        foreach (var msa in assignments.OrderBy(id => id.Value, StringComparer.Ordinal))
            operations.Add(EditInflectionalAffixComposer.BuildAssignmentForCreatedSlot(
                cache, msa, slotId, category, createOperationId, mint));

        return operations;
    }

    private static void RefuseNameInScope(IPartOfSpeech category, string name)
    {
        var wanted = name.Normalize(NormalizationForm.FormD);
        for (var scope = category; scope != null; scope = scope.Owner as IPartOfSpeech)
            foreach (var slot in scope.AffixSlotsOC)
            {
                var existing = slot.Name.BestAnalysisVernacularAlternative.Text;
                if (existing == null || !string.Equals(existing.Normalize(NormalizationForm.FormD), wanted, StringComparison.Ordinal))
                    continue;
                var id = CanonicalId.FromGuid(slot.Guid).Value;
                throw new InflectionReferenceRefusal(RefusalCodes.InflectionSlotNameInScope, ConstructName, "slot", id,
                    $"a slot named '{name}' ({id}) is already in scope of this category. The parser resolves a template's " +
                    "slots by name, keeps the first and drops the rest, so a second slot with this name would do nothing. " +
                    "Give the twin a different name.");
            }
    }
}
