using System.Text;
using SIL.Motif.Contract.HandAnalysis;

namespace SIL.Motif.Contract.Review;

/// <summary>
/// Sorts the words that retired a reading into those that lost one outright and those whose readings only changed their
/// feature values, swapped an affix allomorph, or narrowed unresolved stem senses.
/// </summary>
public sealed class PartialLossTally
{
    private readonly HashSet<string> _lost = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(ReadingSignature Old, ReadingSignature Now)>> _featureChanged =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(ReadingSignature Old, ReadingSignature Now)>> _allomorphChanged =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(ReadingSignature Old, ReadingSignature Now)>> _senseReduced =
        new(StringComparer.Ordinal);

    /// <summary>Adds what one case of <paramref name="word"/> retired and gained.</summary>
    public void Add(string word, IReadOnlyList<ReadingSignature> old, IReadOnlyList<ReadingSignature> current) =>
        Add(word, WordComparisonEngine.PairReadings(old, current));

    /// <summary>Adds a precomputed pairing from <see cref="WordComparisonEngine"/> for one case of <paramref name="word"/>.</summary>
    public void Add(string word, ReadingPairingResult pairing)
    {
        ArgumentNullException.ThrowIfNull(pairing);
        var key = word.Normalize(NormalizationForm.FormC);
        if (pairing.Lost.Count > 0) _lost.Add(key);
        for (var i = 0; i < pairing.Pairs.Count; i++)
        {
            var pair = pairing.Pairs[i];
            switch (pair.Kind)
            {
                case ReadingPairKind.FeatureOnly:
                    AddPair(_featureChanged, key, pair);
                    break;
                case ReadingPairKind.AllomorphChange:
                    AddPair(_allomorphChanged, key, pair);
                    break;
                case ReadingPairKind.SenseReduced:
                    AddPair(_senseReduced, key, pair);
                    break;
            }
        }
    }

    private static void AddPair(
        Dictionary<string, List<(ReadingSignature Old, ReadingSignature Now)>> map,
        string key,
        ReadingPair pair)
    {
        if (!map.TryGetValue(key, out var pairs)) map[key] = pairs = [];
        pairs.Add((pair.Before, pair.After));
    }

    /// <summary>The counts, with entries, features, values, allomorphs, and senses still named by their ids.</summary>
    /// <param name="declaredWords">Words whose losses the author declared.</param>
    public TrialPartialLosses Summary(IEnumerable<string> declaredWords)
    {
        var declared = declaredWords.Select(word => word.Normalize(NormalizationForm.FormC))
            .ToHashSet(StringComparer.Ordinal);

        var featureOnly = _featureChanged.Where(item => !_lost.Contains(item.Key)).ToArray();
        var featureChanges = featureOnly
            .SelectMany(item => item.Value.SelectMany(FeatureDifferences).Distinct().Select(difference => (item.Key, difference)))
            .GroupBy(item => item.difference)
            .Select(group => new FeatureChangeGroup(group.Key.Morpheme, group.Key.Feature, group.Key.Value,
                group.Key.Change, group.Count(), group.Select(item => item.Key).Min(StringComparer.Ordinal)!))
            .OrderByDescending(group => group.Count)
            .ThenBy(group => group.Morpheme, StringComparer.Ordinal)
            .ThenBy(group => group.Feature, StringComparer.Ordinal)
            .ThenBy(group => group.Value, StringComparer.Ordinal)
            .ThenBy(group => group.Change, StringComparer.Ordinal)
            .ToArray();

        var allomorphOnly = _allomorphChanged.Where(item => !_lost.Contains(item.Key)).ToArray();
        var allomorphChanges = allomorphOnly
            .SelectMany(item => item.Value.SelectMany(AllomorphDifferences).Distinct().Select(difference => (item.Key, difference)))
            .GroupBy(item => item.difference)
            .Select(group => new AllomorphChangeGroup(group.Key.EntryId, group.Key.MsaId,
                group.Key.OldAllomorphId, group.Key.NewAllomorphId,
                group.Count(), group.Select(item => item.Key).Min(StringComparer.Ordinal)!))
            .OrderByDescending(group => group.Count)
            .ThenBy(group => group.EntryId, StringComparer.Ordinal)
            .ThenBy(group => group.MsaId, StringComparer.Ordinal)
            .ThenBy(group => group.OldAllomorphId, StringComparer.Ordinal)
            .ThenBy(group => group.NewAllomorphId, StringComparer.Ordinal)
            .ToArray();

        var senseReduced = _senseReduced.Where(item => !_lost.Contains(item.Key)).ToArray();
        var senseChanges = senseReduced
            .SelectMany(item => item.Value.SelectMany(SenseDifferences).Distinct().Select(difference => (item.Key, difference)))
            .GroupBy(item => item.difference)
            .Select(group => new SenseReducedGroup(group.Key.EntryId, group.Key.MsaId,
                group.Key.RemovedKey.Length == 0 ? [] : group.Key.RemovedKey.Split('\t'),
                group.Count(), group.Select(item => item.Key).Min(StringComparer.Ordinal)!))
            .OrderByDescending(group => group.Count)
            .ThenBy(group => group.EntryId, StringComparer.Ordinal)
            .ThenBy(group => group.MsaId, StringComparer.Ordinal)
            .ThenBy(group => string.Join('\t', group.RemovedSenseIds), StringComparer.Ordinal)
            .ToArray();

        return new TrialPartialLosses(_lost.Count, _lost.Count(word => !declared.Contains(word)))
        {
            FeatureOnly = featureOnly.Length == 0 ? null : new TrialFeatureOnlyChanges(featureOnly.Length, featureChanges),
            AllomorphOnly = allomorphOnly.Length == 0 ? null : new TrialAllomorphOnlyChanges(allomorphOnly.Length, allomorphChanges),
            SenseReduced = senseReduced.Length == 0 ? null : new TrialSenseReducedChanges(senseReduced.Length, senseChanges),
        };
    }

    // The two readings share their morphemes, so they are compared position by position.
    private static IEnumerable<(string Morpheme, string Feature, string Value, string Change)> FeatureDifferences(
        (ReadingSignature Old, ReadingSignature Now) pair)
    {
        for (var index = 0; index < pair.Old.Morphemes.Length; index++)
        {
            var before = pair.Old.Morphemes[index];
            var morpheme = before.EntryId ?? before.AllomorphId ?? before.MsaId ?? "(unknown)";
            var old = Values(before);
            var now = Values(pair.Now.Morphemes[index]);
            foreach (var (feature, value) in old.Except(now)) yield return (morpheme, feature, value, "removed");
            foreach (var (feature, value) in now.Except(old)) yield return (morpheme, feature, value, "added");
        }
    }

    private static IEnumerable<(string EntryId, string MsaId, string OldAllomorphId, string NewAllomorphId)> AllomorphDifferences(
        (ReadingSignature Old, ReadingSignature Now) pair)
    {
        for (var index = 0; index < pair.Old.Morphemes.Length; index++)
        {
            var before = pair.Old.Morphemes[index];
            var after = pair.Now.Morphemes[index];
            if (before.AllomorphId == after.AllomorphId) continue;
            yield return (
                before.EntryId ?? "(unknown)",
                before.MsaId ?? "(unknown)",
                before.AllomorphId ?? "(none)",
                after.AllomorphId ?? "(none)");
        }
    }

    private static IEnumerable<(string EntryId, string MsaId, string RemovedKey)> SenseDifferences(
        (ReadingSignature Old, ReadingSignature Now) pair)
    {
        for (var index = 0; index < pair.Old.Morphemes.Length; index++)
        {
            var before = pair.Old.Morphemes[index];
            var after = pair.Now.Morphemes[index];
            if (before.SenseId is not null || before.SenseCandidates.IsEmpty) continue;
            var removed = before.SenseCandidates
                .Where(id => after.SenseId != id && !after.SenseCandidates.Contains(id, StringComparer.Ordinal))
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (removed.Length == 0) continue;
            yield return (
                before.EntryId ?? "(unknown)",
                before.MsaId ?? "(unknown)",
                string.Join('\t', removed));
        }
    }

    private static HashSet<(string Feature, string Value)> Values(ReadingMorpheme morpheme) =>
        morpheme.FeatureValues
            .SelectMany(feature => feature.ValueIds.Select(value => (string.Join("/", feature.FeaturePath), value)))
            .ToHashSet();
}
