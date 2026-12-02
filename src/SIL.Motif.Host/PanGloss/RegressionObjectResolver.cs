using SIL.LCModel;
using SIL.LCModel.DomainServices;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// What one recorded morpheme, allomorph or MSA of a Regression word derived to at Baseline publishes: the items, and the
/// publish it first failed to resolve at, if it has.
/// </summary>
/// <param name="Source">The recorded item, <c>kind:guid</c>.</param>
/// <param name="Items">The derived <c>kind:guid</c> items, sorted; kept from the last publish that resolved them.</param>
/// <param name="UnresolvedAt">The publish the item first failed to resolve at, or null while it resolves.</param>
public sealed record RegressionDerivedSource(string Source, IReadOnlyList<string> Items, string? UnresolvedAt);

/// <summary>
/// Derives, from the grammar data a Baseline holds, the objects a parsed word's named morphemes belong to: the owning entry,
/// and what each MSA declares (its inflection class, its features, the slots an affix MSA can fill and their templates).
/// These are declared on the MSA, not filled in the parse; the parser does not report what an analysis actually filled.
/// </summary>
public static class RegressionObjectResolver
{
    /// <summary>The kinds this resolver adds.</summary>
    public static readonly IReadOnlyList<string> Kinds = ["entry", "feature", "inflection-class", "slot-declared", "template-declared"];

    /// <summary>
    /// Resolves each <c>allomorph</c>, <c>msa</c> and <c>morpheme</c> item of <paramref name="recorded"/> against the cache. An item
    /// that no longer resolves (or is not a GUID) keeps the items it last derived and is flagged with the publish it first
    /// failed at, <paramref name="publishId"/> unless <paramref name="previous"/> already failed it.
    /// </summary>
    public static IReadOnlyList<RegressionDerivedSource> Derive(LcmCache cache, IEnumerable<string> recorded,
        IEnumerable<RegressionDerivedSource> previous, string publishId)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var objects = cache.ServiceLocator.ObjectRepository;
        var before = previous.ToDictionary(source => source.Source, StringComparer.Ordinal);
        var result = new List<RegressionDerivedSource>();
        foreach (var item in recorded.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var colon = item.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0 || item[..colon] is not ("allomorph" or "msa" or "morpheme")) continue;
            if (Guid.TryParse(item[(colon + 1)..], out var guid) && objects.TryGetObject(guid, out var found))
            {
                var derived = new SortedSet<string>(StringComparer.Ordinal);
                if (found is IMoForm form && form.Owner is ILexEntry formEntry) derived.Add("entry:" + formEntry.Guid.ToString("D"));
                if (found is ILexEntry entry) derived.Add("entry:" + entry.Guid.ToString("D"));
                if (found is IMoMorphSynAnalysis msa) AddFromMsa(derived, msa);
                result.Add(new RegressionDerivedSource(item, derived.ToArray(), null));
                continue;
            }
            before.TryGetValue(item, out var last);
            result.Add(new RegressionDerivedSource(item, last?.Items ?? [], last?.UnresolvedAt ?? publishId));
        }
        return result;
    }

    private static void AddFromMsa(SortedSet<string> derived, IMoMorphSynAnalysis msa)
    {
        if (msa.Owner is ILexEntry entry) derived.Add("entry:" + entry.Guid.ToString("D"));
        switch (msa)
        {
            case IMoStemMsa stem:
                AddClass(derived, stem.InflectionClassRA);
                AddFeatures(derived, stem.MsFeaturesOA);
                break;
            case IMoInflAffMsa inflectional:
                AddFeatures(derived, inflectional.InflFeatsOA);
                foreach (var slot in inflectional.SlotsRC) AddSlot(derived, slot);
                break;
            case IMoDerivAffMsa derivational:
                AddClass(derived, derivational.FromInflectionClassRA);
                AddClass(derived, derivational.ToInflectionClassRA);
                AddFeatures(derived, derivational.FromMsFeaturesOA);
                AddFeatures(derived, derivational.ToMsFeaturesOA);
                break;
        }
    }

    private static void AddClass(SortedSet<string> derived, IMoInflClass? inflectionClass)
    {
        if (inflectionClass is not null) derived.Add("inflection-class:" + inflectionClass.Guid.ToString("D"));
    }

    private static void AddSlot(SortedSet<string> derived, IMoInflAffixSlot slot)
    {
        derived.Add("slot-declared:" + slot.Guid.ToString("D"));
        if (slot.Owner is not IPartOfSpeech partOfSpeech) return;
        foreach (var template in partOfSpeech.AffixTemplatesOS)
            if (template.PrefixSlotsRS.Contains(slot) || template.SuffixSlotsRS.Contains(slot))
                derived.Add("template-declared:" + template.Guid.ToString("D"));
    }

    private static void AddFeatures(SortedSet<string> derived, IFsFeatStruc? structure)
    {
        if (structure is null) return;
        foreach (var specification in structure.FeatureSpecsOC)
        {
            if (specification.FeatureRA is { } feature) derived.Add("feature:" + feature.Guid.ToString("D"));
            if (specification is IFsComplexValue { ValueOA: IFsFeatStruc inner }) AddFeatures(derived, inner);
        }
    }
}
