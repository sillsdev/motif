using SIL.Motif.Contract.HandAnalysis;

namespace SIL.Motif.Contract.Review;

/// <summary>Which readings a word had before and has no counterpart for after.</summary>
public static class LostReadingPairing
{
    /// <summary>
    /// The readings of <paramref name="old"/> that <paramref name="current"/> does not carry, one entry per identity. A
    /// reading carried into a merged entry or a widened sense is the same reading.
    /// </summary>
    public static IReadOnlyList<ReadingSignature> Unpaired(IReadOnlyList<ReadingSignature> old,
        IReadOnlyList<ReadingSignature> current, EntryMergeMap? merges = null) => Pair(old, current, merges).Unpaired;

    /// <summary>
    /// <see cref="Unpaired"/> split into the readings lost outright and those that came back with only their feature
    /// values changed, which are the same reading.
    /// </summary>
    public static (IReadOnlyList<ReadingSignature> Lost,
        IReadOnlyList<(ReadingSignature Old, ReadingSignature Now)> FeatureOnly) Split(
            IReadOnlyList<ReadingSignature> old, IReadOnlyList<ReadingSignature> current, EntryMergeMap? merges = null)
    {
        var (unpaired, added) = Pair(old, current, merges);
        var lost = new List<ReadingSignature>();
        var changed = new List<(ReadingSignature, ReadingSignature)>();
        foreach (var reading in unpaired)
        {
            var bare = WithoutFeatures(reading);
            var at = added.FindIndex(candidate =>
            {
                var other = WithoutFeatures(candidate);
                return other.SenseFree().Id == bare.SenseFree().Id && ReadingDeltaBuilder.SensesKept(bare, other);
            });
            if (at < 0)
            {
                lost.Add(reading);
                continue;
            }
            changed.Add((reading, added[at]));
            added.RemoveAt(at);
        }
        return (lost, changed);
    }

    private static ReadingSignature WithoutFeatures(ReadingSignature reading) =>
        new([.. reading.Morphemes.Select(morpheme => morpheme with { FeatureValues = [] })]);

    // Added are the current readings no old reading was paired with.
    private static (List<ReadingSignature> Unpaired, List<ReadingSignature> Added) Pair(
        IReadOnlyList<ReadingSignature> old, IReadOnlyList<ReadingSignature> current, EntryMergeMap? merges)
    {
        var oldIds = old.Select(reading => reading.Id).ToHashSet(StringComparer.Ordinal);
        var currentIds = current.Select(reading => reading.Id).ToHashSet(StringComparer.Ordinal);
        var added = current.Where(reading => !oldIds.Contains(reading.Id)).DistinctBy(reading => reading.Id).ToList();
        var unpaired = new List<ReadingSignature>();
        foreach (var lost in old.Where(reading => !currentIds.Contains(reading.Id)).DistinctBy(reading => reading.Id)
                     .OrderBy(reading => reading.Id, StringComparer.Ordinal))
        {
            // Two readings a merge joins are one, so the survivor may be a reading the word already had.
            if (merges?.Remap(lost) is { } carried && !ReferenceEquals(carried, lost) && current.Any(candidate =>
                    candidate.SenseFree().Id == carried.SenseFree().Id && ReadingDeltaBuilder.SensesKept(carried, candidate)))
                continue;
            var at = added.FindIndex(candidate => candidate.SenseFree().Id == lost.SenseFree().Id &&
                ReadingDeltaBuilder.SensesKept(lost, candidate));
            if (at < 0) unpaired.Add(lost);
            else added.RemoveAt(at);
        }
        return (unpaired, added);
    }
}
