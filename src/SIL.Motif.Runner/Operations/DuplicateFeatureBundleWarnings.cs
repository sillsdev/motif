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
/// Warns during Dry Run (and Apply, via the shared execution pass) when a Draft creates or edits phonemes
/// so that two or more phonemes in the first phoneme set share an identical non-empty phonological feature
/// bundle, which HermitCrab reports as <c>hc-duplicate-feature-bundle</c>. Only colliding bundles that
/// include at least one phoneme touched by the Draft are reported, so unrelated pre-existing collisions do
/// not create noise. Phonemes with no specified phonological features are ignored.
/// </summary>
internal static class DuplicateFeatureBundleWarnings
{
    internal const string Code = "hc-duplicate-feature-bundle";

    /// <summary>
    /// Records phonemes whose feature specifications will be deleted by <paramref name="operations"/>,
    /// before execution removes those specification objects from the project cache.
    /// </summary>
    internal static HashSet<Guid> Before(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var touched = new HashSet<Guid>();
        var firstSet = cache.LangProject.PhonologicalDataOA?.PhonemeSetsOS.FirstOrDefault();
        if (firstSet is null) return touched;
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var setMembers = firstSet.PhonemesOC.Select(phoneme => phoneme.Guid).ToHashSet();

        foreach (var operation in operations)
        {
            if (operation.Kind != FsFeatStrucFeatureSpecsOperationKinds.DeleteFeatureSpecs ||
                operation.Target is not { } target)
                continue;
            if (OwningPhoneme(repository, target.ToGuid(), setMembers) is { } phonemeGuid)
                touched.Add(phonemeGuid);
        }

        return touched;
    }

    internal static void Append(
        LcmCache cache,
        IReadOnlyList<OperationEnvelope> operations,
        HashSet<Guid> touchedBefore,
        List<ExpectedEffect> effects)
    {
        var firstSet = cache.LangProject.PhonologicalDataOA?.PhonemeSetsOS.FirstOrDefault();
        if (firstSet is null) return;

        var phonemes = firstSet.PhonemesOC.ToArray();
        if (phonemes.Length < 2) return;

        var setMembers = phonemes.Select(phoneme => phoneme.Guid).ToHashSet();
        var touched = new HashSet<Guid>(touchedBefore);
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();

        foreach (var operation in operations)
        {
            Guid? candidate = operation.Kind switch
            {
                PhPhonemeSetPhonemesOperationKinds.Create => operation.EntityId?.ToGuid(),
                PhPhonemeFeaturesOperationKinds.Create => operation.Target?.ToGuid(),
                FsFeatStrucFeatureSpecsOperationKinds.CreateFeatureSpecs =>
                    operation.Target is { } fsTarget &&
                    repository.TryGetObject(fsTarget.ToGuid(), out var fsObj) &&
                    fsObj is IFsFeatStruc { Owner: IPhPhoneme fsOwner }
                        ? fsOwner.Guid
                        : null,
                FsFeatureSpecificationFeatureOperationKinds.SetFeature or
                FsFeatureSpecificationFeatureOperationKinds.ClearFeature or
                FsClosedValueValueOperationKinds.SetValue or
                FsClosedValueValueOperationKinds.ClearValue =>
                    operation.Target is { } specTarget
                        ? OwningPhoneme(repository, specTarget.ToGuid(), setMembers)
                        : null,
                _ => null,
            };
            if (candidate is { } phonemeGuid && setMembers.Contains(phonemeGuid))
                touched.Add(phonemeGuid);
        }

        if (touched.Count == 0) return;

        var byBundle = new Dictionary<string, (Dictionary<Guid, Guid> Features, List<IPhPhoneme> Phonemes)>(StringComparer.Ordinal);
        foreach (var phoneme in phonemes)
        {
            var specified = NaturalClassMembershipChanges.Specified(phoneme.FeaturesOA);
            if (specified.Count == 0) continue;
            var key = string.Join(";", specified
                .OrderBy(pair => pair.Key)
                .Select(pair => $"{pair.Key:D}={pair.Value:D}"));
            if (!byBundle.TryGetValue(key, out var group))
            {
                group = (specified, new List<IPhPhoneme>());
                byBundle[key] = group;
            }
            group.Phonemes.Add(phoneme);
        }

        var collisions = byBundle.Values
            .Where(group => group.Phonemes.Count >= 2 && group.Phonemes.Any(phoneme => touched.Contains(phoneme.Guid)))
            .Select(group =>
            {
                var ordered = group.Phonemes
                    .OrderBy(phoneme => PhonemeLabel(cache, phoneme), StringComparer.Ordinal)
                    .ThenBy(phoneme => phoneme.Guid)
                    .ToArray();
                var features = DescribeBundle(cache, group.Features);
                return (Ordered: ordered, Features: features, SortKey: string.Join("|", ordered.Select(p => PhonemeLabel(cache, p) + ":" + p.Guid.ToString("D"))));
            })
            .OrderBy(item => item.SortKey, StringComparer.Ordinal);

        foreach (var collision in collisions)
        {
            var target = collision.Ordered.First(phoneme => touched.Contains(phoneme.Guid));
            var names = collision.Ordered.Select(phoneme => $"/{PhonemeLabel(cache, phoneme)}/").ToArray();
            var ids = collision.Ordered.Select(phoneme => CanonicalId.FromGuid(phoneme.Guid).Value).ToArray();
            var warning = $"{Code}: phonemes {string.Join(", ", names)} share identical phonological feature bundle" +
                (collision.Features.Length > 0 ? $" ({collision.Features})" : "") +
                ". Assign distinct phonological feature values to these phonemes before running a Trial.";

            effects.Add(new(
                CanonicalId.FromGuid(target.Guid),
                ExpectedEffect.WarningField,
                new Dictionary<string, string>(),
                new Dictionary<string, string> { ["warning"] = warning },
                JsonSerializer.SerializeToElement(new
                {
                    warning,
                    code = Code,
                    kind = Code,
                    phonemes = names,
                    phonemeIds = ids,
                    features = collision.Features,
                })));
        }
    }

    private static Guid? OwningPhoneme(ICmObjectRepository repository, Guid specGuid, HashSet<Guid> setMembers)
    {
        if (!repository.TryGetObject(specGuid, out var found)) return null;
        if (found is IFsFeatureSpecification { Owner: IFsFeatStruc { Owner: IPhPhoneme phoneme } } &&
            setMembers.Contains(phoneme.Guid))
            return phoneme.Guid;
        return null;
    }

    private static string DescribeBundle(LcmCache cache, Dictionary<Guid, Guid> specified)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        return string.Join(", ", specified
            .Select(pair => (Feature: ObjectLabel(repository, pair.Key), Value: ObjectLabel(repository, pair.Value)))
            .OrderBy(pair => pair.Feature, StringComparer.Ordinal)
            .ThenBy(pair => pair.Value, StringComparer.Ordinal)
            .Select(pair => $"{pair.Feature}={pair.Value}"));
    }

    private static string ObjectLabel(ICmObjectRepository repository, Guid guid)
    {
        if (!repository.TryGetObject(guid, out var found)) return guid.ToString("D");
        var text = found switch
        {
            IFsFeatDefn defn => Best(defn.Name.BestAnalysisAlternative.Text, defn.Abbreviation.BestAnalysisAlternative.Text),
            IFsSymFeatVal value => Best(value.Abbreviation.BestAnalysisAlternative.Text, value.Name.BestAnalysisAlternative.Text),
            _ => null,
        };
        return text ?? guid.ToString("D");
    }

    private static string PhonemeLabel(LcmCache cache, IPhPhoneme phoneme)
    {
        var code = phoneme.CodesOS
            .Select(c => Best(c.Representation.get_String(cache.DefaultVernWs)?.Text, c.Representation.BestVernacularAlternative.Text))
            .FirstOrDefault(text => text is not null);
        if (code is not null) return code;
        return Best(phoneme.Name.BestVernacularAlternative.Text, phoneme.Name.BestAnalysisAlternative.Text)
            ?? CanonicalId.FromGuid(phoneme.Guid).Value;
    }

    private static string? Best(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) && first != "***" ? first
        : !string.IsNullOrWhiteSpace(second) && second != "***" ? second
        : null;
}
