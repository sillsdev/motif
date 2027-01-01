using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Sets the part of speech of one stem MSA; null for the expected value denotes none today.</summary>
public sealed record SetStemPartOfSpeechIntent(CanonicalId Target, CanonicalId? ExpectedPartOfSpeech,
    CanonicalId PartOfSpeech);

/// <summary>One inflection class, feature or slot that a stem category move cannot keep.</summary>
public sealed record CategoryMoveDrop(
    CanonicalId MsaId,
    string Stem,
    string ItemKind,
    string Name,
    string? Value = null);

/// <summary>Parses a closed stem part-of-speech edit with a required nullable expected value and a required new value.</summary>
public static class SetStemPartOfSpeechIntentParser
{
    public static SetStemPartOfSpeechIntent Parse(JsonElement input)
    {
        SoundSystemIntentParsing.Object(input, "SetStemPartOfSpeech",
            "target", "expectedPartOfSpeech", "partOfSpeech");
        if (!input.TryGetProperty("expectedPartOfSpeech", out var expected))
            throw new ContractParseException("'expectedPartOfSpeech' is required and must be an identity or null.");
        return new(LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(input, "target")),
            expected.ValueKind == JsonValueKind.Null ? null
                : LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(input, "expectedPartOfSpeech")),
            LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(input, "partOfSpeech")));
    }
}

/// <summary>Sets a stem MSA's part of speech after checking the expected current value.</summary>
public static class SetStemPartOfSpeechComposer
{
    /// <summary>The rationale each operation carries; a Draft still needs its own Rationale to finalize.</summary>
    public const string OperationRationale =
        "Authored by the SetStemPartOfSpeech composer: the stem analysis takes the named part of speech.";

    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, SetStemPartOfSpeechIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        const string construct = "SetStemPartOfSpeech";
        var msa = LexicalFormAuthoring.Resolve<ICmObject>(cache, intent.Target, construct) as IMoStemMsa
            ?? throw new InvalidOperationException("The target must be a stem analysis.");
        var category = LexicalFormAuthoring.Resolve<IPartOfSpeech>(cache, intent.PartOfSpeech, construct);
        if (msa.PartOfSpeechRA?.Guid != intent.ExpectedPartOfSpeech?.ToGuid())
            throw new InvalidOperationException(
                "The stem analysis's part of speech differs from the expected part of speech.");
        if (msa.PartOfSpeechRA?.Guid == category.Guid) return [];

        var target = LexicalFormAuthoring.Normalize(intent.Target);
        var setPosId = CanonicalId.Mint();
        var afterSetPos = new[] { new OperationDependency(setPosId) };
        var drops = UnrestorableDrops(msa, category);
        var operations = new List<OperationEnvelope>
        {
            new(setPosId, MoStemMsaPartOfSpeechOperationKinds.SetPartOfSpeech,
                target: target,
                after: JsonSerializer.SerializeToElement(new { @ref = LexicalFormAuthoring.Normalize(intent.PartOfSpeech).Value }),
                rationale: OperationRationale + FormatLossWarning(drops)),
        };

        // LibLCM clears nested inflection classes because AllInflectionClasses lists only top-level classes.
        if (msa.InflectionClassRA is { } cls && cls.Owner is IMoInflClass &&
            category.AllInflectionClasses.Contains(TopLevelClass(cls)))
        {
            operations.Add(new(CanonicalId.Mint(), MoStemMsaInflectionClassOperationKinds.SetInflectionClass,
                target: target,
                after: JsonSerializer.SerializeToElement(new { @ref = CanonicalId.FromGuid(cls.Guid).Value }),
                dependsOn: afterSetPos,
                rationale: "Authored by the SetStemPartOfSpeech composer: restores the nested inflection class under the new category."));
        }

        // Moving to a subcategory preserves closed stem features that neither category declared inflectable.
        if (msa.PartOfSpeechRA is { } oldPos && IsDescendantOrSame(category, oldPos) &&
            msa.MsFeaturesOA is { } structure)
        {
            var droppedSpecs = structure.FeatureSpecsOC.Where(spec => !Bears(category, spec.FeatureRA)).ToList();
            var restorable = droppedSpecs.OfType<IFsClosedValue>()
                .Where(spec => spec.FeatureRA is not null && spec.ValueRA is not null)
                .OrderBy(spec => spec.FeatureRA!.Guid)
                .ToList();
            if (restorable.Count > 0)
            {
                CanonicalId structureId;
                OperationDependency[] afterStructure;
                if (structure.FeatureSpecsOC.Count > droppedSpecs.Count)
                {
                    structureId = CanonicalId.FromGuid(structure.Guid);
                    afterStructure = afterSetPos;
                }
                else
                {
                    structureId = CanonicalId.Mint();
                    var createStructureId = CanonicalId.Mint();
                    operations.Add(new(createStructureId, MoStemMsaMsFeaturesOperationKinds.CreateMsFeatures,
                        entityId: structureId,
                        target: target,
                        after: JsonSerializer.SerializeToElement(new { }),
                        dependsOn: afterSetPos,
                        rationale: "Authored by the SetStemPartOfSpeech composer: restores the stem feature structure on subcategory move."));
                    afterStructure = [new OperationDependency(createStructureId)];
                }
                foreach (var spec in restorable)
                {
                    var specId = CanonicalId.Mint();
                    var createSpecId = CanonicalId.Mint();
                    var afterSpec = new[] { new OperationDependency(createSpecId) };
                    operations.Add(new(createSpecId, FsFeatStrucFeatureSpecsOperationKinds.CreateFeatureSpecs,
                        entityId: specId,
                        target: structureId,
                        after: JsonSerializer.SerializeToElement(new { }),
                        dependsOn: afterStructure,
                        rationale: "Authored by the SetStemPartOfSpeech composer: restores a stem feature specification on subcategory move."));
                    operations.Add(new(CanonicalId.Mint(), FsFeatureSpecificationFeatureOperationKinds.SetFeature,
                        target: specId,
                        after: JsonSerializer.SerializeToElement(new { @ref = CanonicalId.FromGuid(spec.FeatureRA!.Guid).Value }),
                        dependsOn: afterSpec,
                        rationale: "Authored by the SetStemPartOfSpeech composer: restores the stem feature on subcategory move."));
                    operations.Add(new(CanonicalId.Mint(), FsClosedValueValueOperationKinds.SetValue,
                        target: specId,
                        after: JsonSerializer.SerializeToElement(new { @ref = CanonicalId.FromGuid(spec.ValueRA!.Guid).Value }),
                        dependsOn: afterSpec,
                        rationale: "Authored by the SetStemPartOfSpeech composer: restores the stem feature value on subcategory move."));
                }
            }
        }

        return operations;
    }

    /// <summary>True when <paramref name="candidate"/> is <paramref name="ancestor"/> or one of its subcategories.</summary>
    internal static bool IsDescendantOrSame(IPartOfSpeech candidate, IPartOfSpeech ancestor)
    {
        for (var current = candidate; current is not null; current = current.Owner as IPartOfSpeech)
            if (current.Guid == ancestor.Guid) return true;
        return false;
    }

    /// <summary>The top-level inflection class that owns <paramref name="inflectionClass"/> (or itself).</summary>
    internal static IMoInflClass TopLevelClass(IMoInflClass inflectionClass)
    {
        var current = inflectionClass;
        while (current.Owner is IMoInflClass parent) current = parent;
        return current;
    }

    /// <summary>The items LibLCM drops on moving <paramref name="msa"/> to <paramref name="category"/> that follow-up operations cannot restore.</summary>
    public static IReadOnlyList<CategoryMoveDrop> UnrestorableDrops(IMoStemMsa msa, IPartOfSpeech category)
    {
        ArgumentNullException.ThrowIfNull(msa);
        ArgumentNullException.ThrowIfNull(category);
        if (msa.PartOfSpeechRA is not { } oldPos) return [];
        var drops = new List<CategoryMoveDrop>();
        var msaId = CanonicalId.FromGuid(msa.Guid);
        var stem = (msa.Owner as ILexEntry)?.HeadWord?.Text ?? msaId.Value;
        var isSubcategoryMove = IsDescendantOrSame(category, oldPos);
        if (msa.InflectionClassRA is { } cls && !category.AllInflectionClasses.Contains(TopLevelClass(cls)))
            drops.Add(new(msaId, stem, "inflection class", cls.ShortName));
        if (msa.MsFeaturesOA is { } structure)
        {
            foreach (var spec in structure.FeatureSpecsOC)
            {
                if (Bears(category, spec.FeatureRA)) continue;
                var canRestore = isSubcategoryMove && spec is IFsClosedValue { FeatureRA: not null, ValueRA: not null };
                if (canRestore) continue;
                var value = spec is IFsClosedValue { ValueRA: { } closedVal } ? closedVal.ShortName : null;
                drops.Add(new(msaId, stem, "feature", spec.FeatureRA?.ShortName ?? "(none)", value));
            }
        }
        return drops;
    }

    internal static string FormatLossWarning(IReadOnlyList<CategoryMoveDrop> drops)
    {
        if (drops.Count == 0) return "";
        var described = drops.Select(drop => drop.Value is { Length: > 0 } value
            ? $"{drop.ItemKind} {drop.Name}={value}"
            : $"{drop.ItemKind} {drop.Name}");
        return " Warning: the move drops " + string.Join(", ", described) +
            ", which neither the new category nor its ancestors hold; moving the stem back does not restore them; make the feature bearable by the category or an ancestor first to keep it.";
    }

    private static bool Bears(IPartOfSpeech category, IFsFeatDefn? feature)
    {
        if (feature is null) return false;
        for (var current = category; current is not null; current = current.Owner as IPartOfSpeech)
            if (current.InflectableFeatsRC.Contains(feature)) return true;
        return false;
    }
}
