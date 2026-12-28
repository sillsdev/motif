using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>Which readings a word had before and has no counterpart for after.</summary>
internal static class LostReadingPairing
{
    /// <summary>
    /// The readings of <paramref name="old"/> that <paramref name="current"/> does not carry, one entry per identity. A
    /// reading carried into a merged entry or a widened sense is the same reading.
    /// </summary>
    internal static IReadOnlyList<ReadingSignature> Unpaired(IReadOnlyList<ReadingSignature> old,
        IReadOnlyList<ReadingSignature> current)
    {
        var oldIds = old.Select(reading => reading.Id).ToHashSet(StringComparer.Ordinal);
        var currentIds = current.Select(reading => reading.Id).ToHashSet(StringComparer.Ordinal);
        var added = current.Where(reading => !oldIds.Contains(reading.Id)).DistinctBy(reading => reading.Id).ToList();
        var unpaired = new List<ReadingSignature>();
        foreach (var lost in old.Where(reading => !currentIds.Contains(reading.Id)).DistinctBy(reading => reading.Id)
                     .OrderBy(reading => reading.Id, StringComparer.Ordinal))
        {
            var at = added.FindIndex(candidate => candidate.SenseFree().Id == lost.SenseFree().Id &&
                ReadingDeltaBuilder.SensesKept(lost, candidate));
            if (at < 0) unpaired.Add(lost);
            else added.RemoveAt(at);
        }
        return unpaired;
    }
}
