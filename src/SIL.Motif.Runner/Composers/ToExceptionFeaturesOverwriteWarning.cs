using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Warns at compose time when a derivational affix whose To Exception Features set was empty receives its first
/// feature while stems in the project carry exception features.
/// </summary>
public static class ToExceptionFeaturesOverwriteWarning
{
    /// <summary>The kind the warning carries in the related objects of a composed intent.</summary>
    public const string Kind = "to-exception-features-overwrite";

    /// <summary>Returns the warning for <c>compose-add-exception-features</c> when adding to the To side.</summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadForAdd(LcmCache cache, AddExceptionFeaturesIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        return intent.Side == "to" && intent.ExceptionFeatures.Count > 0 ? Read(cache, intent.Msas) : [];
    }

    /// <summary>Returns the warning for <c>compose-edit-derivational-affix-restriction</c> when setting To Exception Features.</summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadForEdit(
        LcmCache cache, EditDerivationalAffixRestrictionIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        return intent.ToExceptionFeatures is { Count: > 0 }
            ? Read(cache, [intent.Msa, .. intent.AlsoMsas ?? []])
            : [];
    }

    private static IReadOnlyList<ComposedRelatedObject> Read(LcmCache cache, IEnumerable<CanonicalId> msaIds)
    {
        var objects = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var newlySet = new List<CanonicalId>();
        foreach (var id in msaIds)
        {
            if (objects.TryGetObject(id.ToGuid(), out var found) && found is IMoDerivAffMsa { ToProdRestrictRC.Count: 0 })
                newlySet.Add(LexicalFormAuthoring.Normalize(id));
        }
        if (newlySet.Count == 0) return [];
        var anyStemCarriesFeature = cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances()
            .Any(stem => stem.ProdRestrictRC.Count > 0);
        if (!anyStemCarriesFeature) return [];
        var subject = newlySet.Count == 1
            ? $"This derivational affix ({newlySet[0].Value}) had no To Exception Features"
            : $"{newlySet.Count} derivational affixes (starting with {newlySet[0].Value}) had no To Exception Features";
        return
        [
            new(Kind, newlySet[0].Value,
                $"{subject}, and stems in the project carry exception features. Non-empty To Exception Features " +
                "replace (overwrite) the stem's existing exception features in PanGloss rather than adding to them, " +
                "so derived forms will lose those stem features. Check affected stems in a Trial before Apply."),
        ];
    }
}
