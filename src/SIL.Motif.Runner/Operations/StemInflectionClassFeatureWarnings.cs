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

/// <summary>One closed feature value on a stem that no affix restricted to the stem's new class accepts.</summary>
public sealed record StemFeatureConflict(string FeatureName, string StemValueName, IReadOnlyList<string> AcceptedValueNames);

/// <summary>
/// Checks whether a stem analysis set to an inflection class still carries closed <c>MsFeatures</c> that conflict
/// with every affix restricted to that class or one of its ancestor classes.
/// </summary>
public static class StemInflectionClassFeatureWarnings
{
    private readonly record struct ClosedEntry(string Key, string FeatureName, Guid ValueId, string ValueName);

    /// <summary>Returns closed feature values on <paramref name="msa"/> that conflict with <paramref name="inflectionClass"/>'s affixes.</summary>
    public static IReadOnlyList<StemFeatureConflict> FindConflicts(LcmCache cache, IMoStemMsa msa, IMoInflClass inflectionClass)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(msa);
        ArgumentNullException.ThrowIfNull(inflectionClass);
        var stemValues = new List<ClosedEntry>();
        CollectClosedValues(msa.MsFeaturesOA, "", "", stemValues, new HashSet<Guid>());
        if (stemValues.Count == 0) return [];
        var index = AffixFeatureIndex.Build(cache);
        return index.FindConflicts(msa, inflectionClass, stemValues);
    }

    private sealed class AffixFeatureIndex
    {
        private sealed record IndexedInflMsa(IPartOfSpeech? PartOfSpeech, ClosedEntry[] Features);
        private sealed record IndexedDerivMsa(IPartOfSpeech? FromPartOfSpeech, ClosedEntry[] Features);
        private sealed record IndexedAffixForm(Guid FormGuid, ClosedEntry[] AllomorphFeatures,
            IndexedInflMsa[] InflMsas, IndexedDerivMsa[] DerivMsas);

        private readonly Dictionary<Guid, List<IndexedAffixForm>> _formsByClass;
        private readonly Dictionary<Guid, List<IndexedDerivMsa>> _derivsByClass;
        private readonly Dictionary<(Guid ClassGuid, Guid StemPosGuid), Dictionary<string, Dictionary<Guid, string>>> _acceptedCache = new();

        private AffixFeatureIndex(Dictionary<Guid, List<IndexedAffixForm>> formsByClass,
            Dictionary<Guid, List<IndexedDerivMsa>> derivsByClass)
        {
            _formsByClass = formsByClass;
            _derivsByClass = derivsByClass;
        }

        public static AffixFeatureIndex Build(LcmCache cache)
        {
            var formsByClass = new Dictionary<Guid, List<IndexedAffixForm>>();
            foreach (var form in cache.ServiceLocator.GetInstance<IMoAffixFormRepository>().AllInstances())
            {
                if (form.InflectionClassesRC.Count == 0 || form.Owner is not ILexEntry entry) continue;
                var allomorphFeatures = form is IMoAffixAllomorph allomorph
                    ? CollectClosedArray(allomorph.MsEnvFeaturesOA)
                    : [];
                var inflMsas = entry.MorphoSyntaxAnalysesOC.OfType<IMoInflAffMsa>()
                    .Select(affMsa => new IndexedInflMsa(affMsa.PartOfSpeechRA, CollectClosedArray(affMsa.InflFeatsOA)))
                    .ToArray();
                var derivMsas = entry.MorphoSyntaxAnalysesOC.OfType<IMoDerivAffMsa>()
                    .Select(affMsa => new IndexedDerivMsa(affMsa.FromPartOfSpeechRA, CollectClosedArray(affMsa.FromMsFeaturesOA)))
                    .ToArray();
                var indexed = new IndexedAffixForm(form.Guid, allomorphFeatures, inflMsas, derivMsas);
                foreach (var cls in form.InflectionClassesRC)
                {
                    if (!formsByClass.TryGetValue(cls.Guid, out var list)) formsByClass[cls.Guid] = list = [];
                    list.Add(indexed);
                }
            }
            // A derivational affix may name the class on its MSA and not on any allomorph.
            var derivsByClass = new Dictionary<Guid, List<IndexedDerivMsa>>();
            foreach (var affMsa in cache.ServiceLocator.GetInstance<IMoDerivAffMsaRepository>().AllInstances())
            {
                if (affMsa.FromInflectionClassRA is not { } from) continue;
                if (!derivsByClass.TryGetValue(from.Guid, out var list)) derivsByClass[from.Guid] = list = [];
                list.Add(new IndexedDerivMsa(affMsa.FromPartOfSpeechRA, CollectClosedArray(affMsa.FromMsFeaturesOA)));
            }
            return new AffixFeatureIndex(formsByClass, derivsByClass);
        }

        public IReadOnlyList<StemFeatureConflict> FindConflicts(IMoStemMsa msa, IMoInflClass inflectionClass,
            List<ClosedEntry> stemValues)
        {
            var stemPos = msa.PartOfSpeechRA;
            var cacheKey = (inflectionClass.Guid, stemPos?.Guid ?? Guid.Empty);
            if (!_acceptedCache.TryGetValue(cacheKey, out var acceptedByFeature))
            {
                acceptedByFeature = new Dictionary<string, Dictionary<Guid, string>>(StringComparer.Ordinal);
                var reach = new HashSet<Guid>();
                var visitedForms = new HashSet<Guid>();
                for (ICmObject? current = inflectionClass; current is IMoInflClass cls && reach.Add(cls.Guid); current = cls.Owner)
                {
                    if (_formsByClass.TryGetValue(cls.Guid, out var forms))
                    {
                        foreach (var form in forms)
                        {
                            if (!visitedForms.Add(form.FormGuid)) continue;
                            var matchingInfl = form.InflMsas.Where(affMsa => stemPos is null || affMsa.PartOfSpeech is null ||
                                LexicalFormAuthoring.InCategoryOrAncestor(affMsa.PartOfSpeech, stemPos)).ToArray();
                            if (form.InflMsas.Length > 0 && matchingInfl.Length == 0) continue;
                            var matchingDeriv = form.DerivMsas.Where(affMsa => AttachesTo(affMsa.FromPartOfSpeech, stemPos)).ToArray();
                            if (form.InflMsas.Length == 0 && form.DerivMsas.Length > 0 && matchingDeriv.Length == 0) continue;
                            RecordEntries(form.AllomorphFeatures, acceptedByFeature);
                            foreach (var affMsa in matchingInfl) RecordEntries(affMsa.Features, acceptedByFeature);
                            foreach (var affMsa in matchingDeriv) RecordEntries(affMsa.Features, acceptedByFeature);
                        }
                    }
                    if (_derivsByClass.TryGetValue(cls.Guid, out var derivs))
                        foreach (var affMsa in derivs)
                            if (AttachesTo(affMsa.FromPartOfSpeech, stemPos))
                                RecordEntries(affMsa.Features, acceptedByFeature);
                }
                _acceptedCache[cacheKey] = acceptedByFeature;
            }
            var conflicts = new List<StemFeatureConflict>();
            var reported = new HashSet<string>(StringComparer.Ordinal);
            foreach (var stemValue in stemValues)
            {
                if (!acceptedByFeature.TryGetValue(stemValue.Key, out var accepted)) continue;
                if (accepted.ContainsKey(stemValue.ValueId)) continue;
                if (!reported.Add(stemValue.Key)) continue;
                conflicts.Add(new(stemValue.FeatureName, stemValue.ValueName,
                    accepted.Values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()));
            }
            return conflicts.OrderBy(item => item.FeatureName, StringComparer.Ordinal).ToArray();
        }
    }

    private static bool AttachesTo(IPartOfSpeech? fromPartOfSpeech, IPartOfSpeech? stemPos) =>
        stemPos is null || fromPartOfSpeech is null ||
        LexicalFormAuthoring.InCategoryOrAncestor(fromPartOfSpeech, stemPos);

    /// <summary>Formats the advisory/warning message naming the stem, new class, conflicting values, and fixes.</summary>
    public static string Message(IMoStemMsa msa, IMoInflClass inflectionClass, IReadOnlyList<StemFeatureConflict> conflicts)
    {
        ArgumentNullException.ThrowIfNull(msa);
        ArgumentNullException.ThrowIfNull(inflectionClass);
        ArgumentNullException.ThrowIfNull(conflicts);
        var id = CanonicalId.FromGuid(msa.Guid).Value;
        var stem = msa.Owner is ILexEntry entry && entry.HeadWord?.Text is { Length: > 0 } headWord
            ? $"'{headWord}' [{id}]"
            : $"[{id}]";
        var className = Label(inflectionClass.Name, CanonicalId.FromGuid(inflectionClass.Guid).Value);
        var details = string.Join(", ", conflicts.Select(conflict =>
            $"{conflict.FeatureName}={conflict.StemValueName} (accepted: {string.Join(", ", conflict.AcceptedValueNames)})"));
        return $"Stem {stem} moved to inflection class '{className}' still carries MsFeatures that none of that class's " +
            $"restricted affixes accept: {details}. Re-run with clearFeatures: true to clear MsFeatures with the move, " +
            "or remove the conflicting feature(s) with compose-remove-feature-value.";
    }

    internal static void Append(LcmCache cache, IReadOnlyList<OperationEnvelope> operations, List<ExpectedEffect> effects)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var seen = new HashSet<Guid>();
        AffixFeatureIndex? index = null;
        foreach (var operation in operations)
        {
            if (operation.Kind != MoStemMsaInflectionClassOperationKinds.SetInflectionClass) continue;
            if (operation.Target is not { } target || !seen.Add(target.ToGuid())) continue;
            if (!repository.TryGetObject(target.ToGuid(), out var found) || found is not IMoStemMsa msa) continue;
            if (msa.InflectionClassRA is not { } inflectionClass) continue;
            var stemValues = new List<ClosedEntry>();
            CollectClosedValues(msa.MsFeaturesOA, "", "", stemValues, new HashSet<Guid>());
            if (stemValues.Count == 0) continue;
            index ??= AffixFeatureIndex.Build(cache);
            var conflicts = index.FindConflicts(msa, inflectionClass, stemValues);
            if (conflicts.Count == 0) continue;
            var warning = Message(msa, inflectionClass, conflicts);
            effects.Add(new(CanonicalId.FromGuid(msa.Guid), ExpectedEffect.WarningField, new Dictionary<string, string>(),
                new Dictionary<string, string> { ["warning"] = warning },
                JsonSerializer.SerializeToElement(new
                {
                    warning,
                    analysis = CanonicalId.FromGuid(msa.Guid).Value,
                    inflectionClass = CanonicalId.FromGuid(inflectionClass.Guid).Value,
                    conflicts = conflicts.Select(conflict => new
                    {
                        feature = conflict.FeatureName,
                        value = conflict.StemValueName,
                        accepted = conflict.AcceptedValueNames,
                    }).ToArray(),
                })));
        }
    }

    private static ClosedEntry[] CollectClosedArray(IFsFeatStruc? structure)
    {
        if (structure is null) return [];
        var entries = new List<ClosedEntry>();
        CollectClosedValues(structure, "", "", entries, new HashSet<Guid>());
        return entries.Count == 0 ? [] : entries.ToArray();
    }

    private static void RecordEntries(ClosedEntry[] entries, Dictionary<string, Dictionary<Guid, string>> accepted)
    {
        foreach (var entry in entries)
        {
            if (!accepted.TryGetValue(entry.Key, out var values)) accepted[entry.Key] = values = [];
            values[entry.ValueId] = entry.ValueName;
        }
    }

    private static void CollectClosedValues(IFsFeatStruc? structure, string keyPrefix, string namePrefix,
        List<ClosedEntry> results, HashSet<Guid> visited)
    {
        if (structure is null || !visited.Add(structure.Guid)) return;
        foreach (var spec in structure.FeatureSpecsOC)
        {
            if (spec.FeatureRA is not { } feature) continue;
            var key = keyPrefix.Length == 0 ? feature.Guid.ToString("D") : $"{keyPrefix}/{feature.Guid:D}";
            var featureName = namePrefix.Length == 0
                ? Label(feature.Name, CanonicalId.FromGuid(feature.Guid).Value)
                : $"{namePrefix}.{Label(feature.Name, CanonicalId.FromGuid(feature.Guid).Value)}";
            if (spec is IFsClosedValue { ValueRA: { } value })
                results.Add(new(key, featureName, value.Guid, Label(value.Name, CanonicalId.FromGuid(value.Guid).Value)));
            else if (spec is IFsComplexValue { ValueOA: IFsFeatStruc nested })
                CollectClosedValues(nested, key, featureName, results, visited);
        }
    }

    private static string Label(IMultiAccessorBase name, string fallback) =>
        name.BestAnalysisAlternative.Text is { Length: > 0 } text && text != "***" ? text : fallback;
}
