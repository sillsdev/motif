using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Model;

namespace SIL.Motif.Runner.Operations;

/// <summary>Checks native inflectional affix requirements after the complete Proposal graph exists.</summary>
internal static class InflFeatsSemanticValidator
{
    private static readonly HashSet<string> RequirementKinds = new(StringComparer.Ordinal)
    {
        MoInflAffMsaInflFeatsOperationKinds.CreateInflFeats,
        LexEntryInflTypeOperationKinds.CreateInflFeats,
        LexEntryInflTypeOperationKinds.DeleteInflFeats,
        MoAffixAllomorphMsEnvFeaturesOperationKinds.CreateMsEnvFeatures,
        MoDerivAffMsaMsFeaturesOperationKinds.CreateFromMsFeatures,
        MoDerivAffMsaMsFeaturesOperationKinds.CreateToMsFeatures,
        MoInflAffMsaPartOfSpeechOperationKinds.SetPartOfSpeech,
        MoInflAffMsaPartOfSpeechOperationKinds.ClearPartOfSpeech,
        FsFeatStrucFeatureSpecsOperationKinds.CreateFeatureSpecs,
        FsFeatStrucFeatureSpecsOperationKinds.DeleteFeatureSpecs,
        FsFeatureSpecificationFeatureOperationKinds.SetFeature,
        FsFeatureSpecificationFeatureOperationKinds.ClearFeature,
        FsClosedValueValueOperationKinds.SetValue,
        FsClosedValueValueOperationKinds.ClearValue,
        FsFeatStrucTypeFeaturesOperationKinds.AddRefFeatures,
        FsFeatStrucTypeFeaturesOperationKinds.RemoveRefFeatures,
        FsClosedFeatureValuesOperationKinds.Create,
    };

    internal static void RequireSelection(LcmCache cache, IFsFeatStruc structure, IFsClosedFeature feature)
    {
        if (structure.Owner is IMoDerivAffMsa derivational)
        {
            RequireDerivationalOwner(derivational, structure);
        }
        else if (structure.Owner is IMoInflAffMsa msa) RequireOwner(cache, msa, structure);
        else if (structure.Owner is IMoAffixAllomorph allomorph)
        {
            if (allomorph.MsEnvFeaturesOA?.Guid != structure.Guid)
                throw new InvalidOperationException("Required Features must occupy their allomorph's MsEnvFeatures slot.");
        }
        else if (structure.Owner is ILexEntryInflType inflType)
        {
            if (inflType.InflFeatsOA?.Guid != structure.Guid)
                throw new InvalidOperationException("Variant type InflFeats must occupy its variant type's InflFeats slot.");
        }
        else return;
        var system = cache.LangProject.MsFeatureSystemOA ??
            throw new InvalidOperationException("InflFeats requires the current morphosyntactic feature system.");
        if (feature.Guid == Guid.Empty || feature.Owner?.Guid != system.Guid || !system.FeaturesOC.Contains(feature))
            throw new InvalidOperationException("InflFeats requires a closed feature in the current morphosyntactic feature system.");
        if (structure.TypeRA is { } type &&
            (type.Owner?.Guid != system.Guid || !system.TypesOC.Contains(type) || !type.FeaturesRS.Contains(feature)))
            throw new InvalidOperationException("InflFeats requires a morphosyntactic type containing the selected feature.");
    }

    internal static void ValidateProposal(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var addressed = operations.Where(operation => RequirementKinds.Contains(operation.Kind))
            .SelectMany(operation => new[] { operation.Target, operation.EntityId })
            .OfType<SIL.Motif.Contract.Ids.CanonicalId>().Select(id => id.ToGuid()).ToHashSet();
        if (addressed.Count == 0) return;
        ValidateDerivational(cache, addressed);
        ValidateAllomorphs(cache, addressed);
        ValidateVariantTypes(cache, addressed);
        foreach (var msa in cache.ServiceLocator.GetInstance<IMoInflAffMsaRepository>().AllInstances())
        {
            if (msa.InflFeatsOA is not { } structure) continue;
            var graph = new List<ICmObject> { msa, structure };
            if (msa.Owner is { } owner) graph.Add(owner);
            if (msa.PartOfSpeechRA is { } category) graph.Add(category);
            if (structure.TypeRA is { } type) graph.Add(type);
            foreach (var spec in structure.FeatureSpecsOC)
            {
                graph.Add(spec);
                if (spec.FeatureRA is { } feature) graph.Add(feature);
                if (spec is IFsClosedValue closed && closed.ValueRA is { } value) graph.Add(value);
            }
            if (!graph.Any(item => addressed.Contains(item.Guid))) continue;
            RequireOwner(cache, msa, structure);
            if (structure.TypeRA is { } declaredType &&
                !cache.LangProject.MsFeatureSystemOA.TypesOC.Contains(declaredType))
                throw new InvalidOperationException("InflFeats type must belong to the current morphosyntactic feature system.");
            var features = new HashSet<Guid>();
            foreach (var spec in structure.FeatureSpecsOC)
            {
                if (spec.Guid == Guid.Empty)
                    throw new InvalidOperationException("InflFeats specifications must have nonzero identities.");
                // Native complex branches are incumbent grammar, outside the closed-selection authoring contract.
                if (spec is IFsComplexValue) continue;
                if (spec is not IFsClosedValue closed)
                    throw new InvalidOperationException("InflFeats specifications must be closed values with nonzero identities.");
                if (closed.FeatureRA is null)
                {
                    if (closed.ValueRA is not null)
                        throw new InvalidOperationException("An InflFeats value requires its feature reference.");
                    continue;
                }
                if (closed.FeatureRA is not IFsClosedFeature feature)
                    throw new InvalidOperationException("InflFeats requires a closed feature.");
                RequireSelection(cache, structure, feature);
                if (!features.Add(feature.Guid))
                    throw new InvalidOperationException("A feature may occur only once in InflFeats.");
                if (closed.ValueRA is { } value && (value.Guid == Guid.Empty ||
                    value.Owner?.Guid != feature.Guid || !feature.ValuesOC.Contains(value)))
                    throw new InvalidOperationException("InflFeats value must belong to its exact closed feature.");
            }
        }
    }

    private static void RequireDerivationalOwner(IMoDerivAffMsa msa, IFsFeatStruc structure)
    {
        if (msa.Guid == Guid.Empty || structure.Guid == Guid.Empty ||
            (msa.FromMsFeaturesOA?.Guid != structure.Guid && msa.ToMsFeaturesOA?.Guid != structure.Guid) ||
            msa.Owner is not ILexEntry entry || !entry.MorphoSyntaxAnalysesOC.Contains(msa))
            throw new InvalidOperationException(
                "FromMsFeatures and ToMsFeatures must occupy their derivational MSA's owning slots in a lexical entry.");
    }

    private static void ValidateDerivational(LcmCache cache, HashSet<Guid> addressed)
    {
        foreach (var msa in cache.ServiceLocator.GetInstance<IMoDerivAffMsaRepository>().AllInstances())
        foreach (var structure in new[] { msa.FromMsFeaturesOA, msa.ToMsFeaturesOA })
        {
            if (structure is null) continue;
            var graph = new List<ICmObject> { msa, structure };
            if (structure.TypeRA is { } type) graph.Add(type);
            foreach (var spec in structure.FeatureSpecsOC)
            {
                graph.Add(spec);
                if (spec.FeatureRA is { } feature) graph.Add(feature);
                if (spec is IFsClosedValue closed && closed.ValueRA is { } value) graph.Add(value);
            }
            if (!graph.Any(item => addressed.Contains(item.Guid))) continue;
            RequireDerivationalOwner(msa, structure);
            if (structure.TypeRA is { } declaredType &&
                !cache.LangProject.MsFeatureSystemOA.TypesOC.Contains(declaredType))
                throw new InvalidOperationException("Derivational feature structure type must belong to the current morphosyntactic feature system.");
            var features = new HashSet<Guid>();
            foreach (var spec in structure.FeatureSpecsOC)
            {
                if (spec.Guid == Guid.Empty)
                    throw new InvalidOperationException("Derivational feature specifications must have nonzero identities.");
                if (spec is IFsComplexValue) continue;
                if (spec is not IFsClosedValue closed)
                    throw new InvalidOperationException("Derivational feature specifications must be closed values with nonzero identities.");
                if (closed.FeatureRA is null)
                {
                    if (closed.ValueRA is not null)
                        throw new InvalidOperationException("A derivational feature value requires its feature reference.");
                    continue;
                }
                if (closed.FeatureRA is not IFsClosedFeature feature)
                    throw new InvalidOperationException("Derivational features require a closed feature.");
                RequireSelection(cache, structure, feature);
                if (!features.Add(feature.Guid))
                    throw new InvalidOperationException("A feature may occur only once in a derivational feature structure.");
                if (closed.ValueRA is { } value && (value.Guid == Guid.Empty ||
                    value.Owner?.Guid != feature.Guid || !feature.ValuesOC.Contains(value)))
                    throw new InvalidOperationException("A derivational feature value must belong to its exact closed feature.");
            }
        }
    }

    private static void ValidateAllomorphs(LcmCache cache, HashSet<Guid> addressed)
    {
        foreach (var form in cache.ServiceLocator.GetInstance<IMoAffixAllomorphRepository>().AllInstances())
        {
            if (form.MsEnvFeaturesOA is not { } structure) continue;
            var graph = new List<ICmObject> { form, structure };
            if (structure.TypeRA is { } type) graph.Add(type);
            foreach (var spec in structure.FeatureSpecsOC)
            {
                graph.Add(spec);
                if (spec.FeatureRA is { } feature) graph.Add(feature);
                if (spec is IFsClosedValue closed && closed.ValueRA is { } value) graph.Add(value);
            }
            if (!graph.Any(item => addressed.Contains(item.Guid))) continue;
            if (structure.TypeRA is { } declaredType &&
                !cache.LangProject.MsFeatureSystemOA.TypesOC.Contains(declaredType))
                throw new InvalidOperationException("Required Features type must belong to the current morphosyntactic feature system.");
            var features = new HashSet<Guid>();
            foreach (var spec in structure.FeatureSpecsOC)
            {
                if (spec is IFsComplexValue) continue;
                if (spec is not IFsClosedValue closed)
                    throw new InvalidOperationException("Required Features specifications must be closed values.");
                if (closed.FeatureRA is null)
                {
                    if (closed.ValueRA is not null)
                        throw new InvalidOperationException("A Required Features value requires its feature reference.");
                    continue;
                }
                if (closed.FeatureRA is not IFsClosedFeature feature)
                    throw new InvalidOperationException("Required Features require a closed feature.");
                RequireSelection(cache, structure, feature);
                if (!features.Add(feature.Guid))
                    throw new InvalidOperationException("A feature may occur only once in Required Features.");
                if (closed.ValueRA is { } value && !feature.ValuesOC.Contains(value))
                    throw new InvalidOperationException("A Required Features value must belong to its exact closed feature.");
            }
        }
    }

    private static void ValidateVariantTypes(LcmCache cache, HashSet<Guid> addressed)
    {
        foreach (var inflType in cache.ServiceLocator.GetInstance<ILexEntryInflTypeRepository>().AllInstances())
        {
            if (inflType.InflFeatsOA is not { } structure) continue;
            var graph = new List<ICmObject> { inflType, structure };
            if (structure.TypeRA is { } type) graph.Add(type);
            foreach (var spec in structure.FeatureSpecsOC)
            {
                graph.Add(spec);
                if (spec.FeatureRA is { } feature) graph.Add(feature);
                if (spec is IFsClosedValue closed && closed.ValueRA is { } value) graph.Add(value);
            }
            if (!graph.Any(item => addressed.Contains(item.Guid))) continue;
            if (structure.TypeRA is { } declaredType &&
                (cache.LangProject.MsFeatureSystemOA is not { } system || !system.TypesOC.Contains(declaredType)))
                throw new InvalidOperationException("Variant type InflFeats type must belong to the current morphosyntactic feature system.");
            var features = new HashSet<Guid>();
            foreach (var spec in structure.FeatureSpecsOC)
            {
                if (spec is IFsComplexValue) continue;
                if (spec is not IFsClosedValue closed)
                    throw new InvalidOperationException("Variant type InflFeats specifications must be closed values.");
                if (closed.FeatureRA is null)
                {
                    if (closed.ValueRA is not null)
                        throw new InvalidOperationException("A variant type InflFeats value requires its feature reference.");
                    continue;
                }
                if (closed.FeatureRA is not IFsClosedFeature feature)
                    throw new InvalidOperationException("Variant type InflFeats requires a closed feature.");
                RequireSelection(cache, structure, feature);
                if (!features.Add(feature.Guid))
                    throw new InvalidOperationException("A feature may occur only once in a variant type's InflFeats.");
                if (closed.ValueRA is { } value && (value.Guid == Guid.Empty ||
                    value.Owner?.Guid != feature.Guid || !feature.ValuesOC.Contains(value)))
                    throw new InvalidOperationException("A variant type InflFeats value must belong to its exact closed feature.");
            }
        }
    }

    private static void RequireOwner(LcmCache cache, IMoInflAffMsa msa, IFsFeatStruc structure)
    {
        if (msa.Guid == Guid.Empty || structure.Guid == Guid.Empty || msa.InflFeatsOA?.Guid != structure.Guid ||
            msa.Owner is not ILexEntry entry || !entry.MorphoSyntaxAnalysesOC.Contains(msa))
            throw new InvalidOperationException("InflFeats must occupy its inflectional MSA's owning slot in a lexical entry.");
        if (msa.PartOfSpeechRA is { } category &&
            !cache.LangProject.PartsOfSpeechOA.ReallyReallyAllPossibilities.Contains(category))
            throw new InvalidOperationException("The inflectional MSA category must belong to the project's parts-of-speech list.");
    }
}
