using SIL.Motif.Contract.HandAnalysis;

namespace SIL.Motif.Contract.Review;

/// <summary>Which readings a word had before and has no counterpart for after.</summary>
public static class LostReadingPairing
{
    /// <summary>
    /// The readings of <paramref name="old"/> that <paramref name="current"/> does not carry, one entry per identity. A
    /// reading carried into a merged entry, widened sense, narrowed unresolved sense candidates, feature-only change, or
    /// affix allomorph swap is the same reading.
    /// </summary>
    public static IReadOnlyList<ReadingSignature> Unpaired(IReadOnlyList<ReadingSignature> old,
        IReadOnlyList<ReadingSignature> current, EntryMergeMap? merges = null) =>
        WordComparisonEngine.PairReadings(old, current, merges).Lost;

    /// <summary>
    /// <see cref="Unpaired"/> split into the readings lost outright and those that came back with only their feature
    /// values changed, which are the same reading.
    /// </summary>
    public static (IReadOnlyList<ReadingSignature> Lost,
        IReadOnlyList<(ReadingSignature Old, ReadingSignature Now)> FeatureOnly) Split(
            IReadOnlyList<ReadingSignature> old, IReadOnlyList<ReadingSignature> current, EntryMergeMap? merges = null)
    {
        var pairing = WordComparisonEngine.PairReadings(old, current, merges);
        var changed = new List<(ReadingSignature, ReadingSignature)>();
        for (var i = 0; i < pairing.Pairs.Count; i++)
        {
            var pair = pairing.Pairs[i];
            if (pair.Kind == ReadingPairKind.FeatureOnly)
                changed.Add((pair.Before, pair.After));
        }
        return (pairing.Lost, changed);
    }
}
