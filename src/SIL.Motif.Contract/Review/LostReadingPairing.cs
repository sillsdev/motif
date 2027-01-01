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
            var at = added.FindIndex(candidate => reading.SameSenseAndFeatureFree(candidate) &&
                ReadingDeltaBuilder.ListedSensesKept(reading, candidate));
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

    // Added are the current readings no old reading was paired with.
    private static (List<ReadingSignature> Unpaired, List<ReadingSignature> Added) Pair(
        IReadOnlyList<ReadingSignature> old, IReadOnlyList<ReadingSignature> current, EntryMergeMap? merges)
    {
        static bool ContainsId(IReadOnlyList<ReadingSignature> list, string id)
        {
            for (var i = 0; i < list.Count; i++)
                if (string.Equals(list[i].Id, id, StringComparison.Ordinal)) return true;
            return false;
        }
        static bool ContainsListId(List<ReadingSignature> list, string id)
        {
            for (var i = 0; i < list.Count; i++)
                if (string.Equals(list[i].Id, id, StringComparison.Ordinal)) return true;
            return false;
        }
        var added = new List<ReadingSignature>();
        var lostCandidates = new List<ReadingSignature>();
        if (old.Count <= 8 && current.Count <= 8)
        {
            for (var i = 0; i < current.Count; i++)
            {
                var sig = current[i];
                if (!ContainsId(old, sig.Id) && !ContainsListId(added, sig.Id))
                    added.Add(sig);
            }
            for (var i = 0; i < old.Count; i++)
            {
                var sig = old[i];
                if (!ContainsId(current, sig.Id) && !ContainsListId(lostCandidates, sig.Id))
                    lostCandidates.Add(sig);
            }
        }
        else
        {
            var oldIds = new HashSet<string>(old.Count, StringComparer.Ordinal);
            for (var i = 0; i < old.Count; i++) oldIds.Add(old[i].Id);
            var currentIds = new HashSet<string>(current.Count, StringComparer.Ordinal);
            for (var i = 0; i < current.Count; i++) currentIds.Add(current[i].Id);
            var seenAdded = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < current.Count; i++)
            {
                var sig = current[i];
                if (!oldIds.Contains(sig.Id) && seenAdded.Add(sig.Id))
                    added.Add(sig);
            }
            var seenLost = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < old.Count; i++)
            {
                var sig = old[i];
                if (!currentIds.Contains(sig.Id) && seenLost.Add(sig.Id))
                    lostCandidates.Add(sig);
            }
        }
        if (lostCandidates.Count > 1)
            lostCandidates.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        var unpaired = new List<ReadingSignature>();
        for (var i = 0; i < lostCandidates.Count; i++)
        {
            var lost = lostCandidates[i];
            // Two readings a merge joins are one, so the survivor may be a reading the word already had.
            if (merges?.Remap(lost) is { } carried && !ReferenceEquals(carried, lost))
            {
                var matched = false;
                for (var j = 0; j < current.Count; j++)
                    if (ReadingDeltaBuilder.SensesKept(carried, current[j])) { matched = true; break; }
                if (matched) continue;
            }
            var at = -1;
            for (var j = 0; j < added.Count; j++)
                if (ReadingDeltaBuilder.SensesKept(lost, added[j])) { at = j; break; }
            if (at < 0) unpaired.Add(lost);
            else added.RemoveAt(at);
        }
        return (unpaired, added);
    }
}
