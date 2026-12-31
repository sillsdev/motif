using System.Text;
using SIL.Motif.Contract.HandAnalysis;

namespace SIL.Motif.Contract.Review;

/// <summary>
/// Sorts the words that retired a reading into those that lost one outright and those whose readings only changed their
/// feature values.
/// </summary>
public sealed class PartialLossTally
{
    private readonly HashSet<string> _lost = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(ReadingSignature Old, ReadingSignature Now)>> _changed =
        new(StringComparer.Ordinal);

    /// <summary>Adds what one case of <paramref name="word"/> retired and gained.</summary>
    public void Add(string word, IReadOnlyList<ReadingSignature> old, IReadOnlyList<ReadingSignature> current)
    {
        var key = word.Normalize(NormalizationForm.FormC);
        var (lost, featureOnly) = LostReadingPairing.Split(old, current);
        if (lost.Count > 0) _lost.Add(key);
        if (featureOnly.Count == 0) return;
        if (!_changed.TryGetValue(key, out var pairs)) _changed[key] = pairs = [];
        pairs.AddRange(featureOnly);
    }

    /// <summary>The counts, with feature values still named by their ids.</summary>
    /// <param name="declaredWords">Words whose losses the author declared.</param>
    public TrialPartialLosses Summary(IEnumerable<string> declaredWords)
    {
        var declared = declaredWords.Select(word => word.Normalize(NormalizationForm.FormC))
            .ToHashSet(StringComparer.Ordinal);
        var featureOnly = _changed.Where(item => !_lost.Contains(item.Key)).ToArray();
        var changes = featureOnly
            .SelectMany(item => item.Value.SelectMany(Differences).Distinct().Select(difference => (item.Key, difference)))
            .GroupBy(item => item.difference)
            .Select(group => new FeatureChangeGroup(group.Key.Morpheme, group.Key.Feature, group.Key.Value,
                group.Key.Change, group.Count(), group.Select(item => item.Key).Min(StringComparer.Ordinal)!))
            .OrderByDescending(group => group.Count)
            .ThenBy(group => group.Morpheme, StringComparer.Ordinal)
            .ThenBy(group => group.Feature, StringComparer.Ordinal)
            .ThenBy(group => group.Value, StringComparer.Ordinal)
            .ThenBy(group => group.Change, StringComparer.Ordinal)
            .ToArray();
        return new TrialPartialLosses(_lost.Count, _lost.Count(word => !declared.Contains(word)))
        {
            FeatureOnly = featureOnly.Length == 0 ? null : new TrialFeatureOnlyChanges(featureOnly.Length, changes),
        };
    }

    // The two readings share their morphemes, so they are compared position by position.
    private static IEnumerable<(string Morpheme, string Feature, string Value, string Change)> Differences(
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

    private static HashSet<(string Feature, string Value)> Values(ReadingMorpheme morpheme) =>
        morpheme.FeatureValues
            .SelectMany(feature => feature.ValueIds.Select(value => (string.Join("/", feature.FeaturePath), value)))
            .ToHashSet();
}
