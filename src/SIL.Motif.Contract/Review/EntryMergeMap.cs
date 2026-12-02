using System.Collections.Immutable;
using SIL.Motif.Contract.HandAnalysis;

namespace SIL.Motif.Contract.Review;

/// <summary>
/// The entries a Proposal merges away, each mapped to the entry that survives. A Reading that names a retired entry
/// names the survivor after the merge, so the map says which differences between two Readings are only that rename.
/// </summary>
public sealed class EntryMergeMap
{
    /// <summary>A map of no merges.</summary>
    public static readonly EntryMergeMap Empty = new(new Dictionary<string, string>(StringComparer.Ordinal));

    private readonly IReadOnlyDictionary<string, string> survivors;

    private EntryMergeMap(IReadOnlyDictionary<string, string> survivors) => this.survivors = survivors;

    /// <summary>Whether the Proposal merges no entry.</summary>
    public bool IsEmpty => survivors.Count == 0;

    /// <summary>The retired entries, each with the survivor of its chain of merges.</summary>
    public IReadOnlyDictionary<string, string> Survivors => survivors;

    /// <summary>Builds the map from merge steps in order; entries merged into an entry that is later merged resolve to the last survivor.</summary>
    /// <param name="steps">Each retired entry id with the entry id it merges into, as canonical ids.</param>
    public static EntryMergeMap From(IEnumerable<(string Retired, string Survivor)> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var direct = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (retired, survivor) in steps)
            if (retired != survivor) direct[retired] = survivor;
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var retired in direct.Keys)
        {
            var current = direct[retired];
            for (var hops = 0; hops < direct.Count && direct.TryGetValue(current, out var next); hops++) current = next;
            if (current != retired) resolved[retired] = current;
        }
        return resolved.Count == 0 ? Empty : new EntryMergeMap(resolved);
    }

    /// <summary>The entry that survives <paramref name="entryId"/>, or the id itself when it is not merged away.</summary>
    public string? Map(string? entryId) => entryId is not null && survivors.TryGetValue(entryId, out var survivor) ? survivor : entryId;

    /// <summary>Whether <paramref name="entryId"/> is an entry the Proposal merges away.</summary>
    public bool Merged(string? entryId) => entryId is not null && survivors.ContainsKey(entryId);
}

/// <summary>Reading comparisons that look through an entry merge.</summary>
internal static class EntryMergeReadings
{
    /// <summary>
    /// The Reading with its merged-away morphemes renamed to their survivors and stripped of the facts a merge can move:
    /// MSA, allomorph and features. Two Readings with equal cores differ at most in those facts.
    /// </summary>
    internal static ReadingSignature Core(ReadingSignature reading, EntryMergeMap merges, bool[] positions) =>
        new([.. reading.Morphemes.Select((morpheme, index) => positions[index]
            ? morpheme with { EntryId = merges.Map(morpheme.EntryId), MsaId = null, AllomorphId = null, FeatureValues = [] }
            : morpheme)]);

    /// <summary>Which morphemes of the retired Reading name a merged-away entry.</summary>
    internal static bool[] Positions(ReadingSignature retired, EntryMergeMap merges) =>
        [.. retired.Morphemes.Select(morpheme => merges.Merged(morpheme.EntryId))];

    /// <summary>Whether the Readings differ at most in the MSA, allomorph and features of merged morphemes, once entries are renamed.</summary>
    internal static bool SameCore(ReadingSignature retired, ReadingSignature added, EntryMergeMap merges)
    {
        if (retired.Morphemes.Length != added.Morphemes.Length) return false;
        var positions = Positions(retired, merges);
        if (!positions.Contains(true)) return false;
        return Core(retired, merges, positions) == Core(added, merges, positions);
    }

    /// <summary>The retired Reading with merged morphemes renamed to their survivors and MSA and allomorph mapped where the maps know them.</summary>
    internal static ReadingSignature Remap(ReadingSignature retired, EntryMergeMap merges,
        IReadOnlyDictionary<string, string> msas, IReadOnlyDictionary<string, string> allomorphs) =>
        new([.. retired.Morphemes.Select(morpheme => merges.Merged(morpheme.EntryId)
            ? morpheme with
            {
                EntryId = merges.Map(morpheme.EntryId),
                MsaId = morpheme.MsaId is { } msa && msas.TryGetValue(msa, out var mapped) ? mapped : morpheme.MsaId,
                AllomorphId = morpheme.AllomorphId is { } form && allomorphs.TryGetValue(form, out var moved) ? moved : morpheme.AllomorphId,
            }
            : morpheme)]);

    /// <summary>The MSA and allomorph pairs one aligned retired and added Reading show at the retired Reading's merged morphemes.</summary>
    internal static IEnumerable<(bool IsMsa, string Retired, string Added)> Moves(ReadingSignature retired, ReadingSignature added,
        EntryMergeMap merges)
    {
        for (var index = 0; index < retired.Morphemes.Length; index++)
        {
            if (!merges.Merged(retired.Morphemes[index].EntryId)) continue;
            var (before, after) = (retired.Morphemes[index], added.Morphemes[index]);
            if (before.MsaId is { } msa && after.MsaId is { } newMsa) yield return (true, msa, newMsa);
            if (before.AllomorphId is { } form && after.AllomorphId is { } newForm) yield return (false, form, newForm);
        }
    }

    /// <summary>The feature values the added Reading gains and loses at merged morphemes, as sorted labels with + and -.</summary>
    internal static string FeatureChange(ReadingSignature retired, ReadingSignature added, EntryMergeMap merges)
    {
        var gained = new SortedSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < Math.Min(retired.Morphemes.Length, added.Morphemes.Length); index++)
        {
            if (!merges.Merged(retired.Morphemes[index].EntryId)) continue;
            var before = Labels(retired.Morphemes[index].FeatureValues);
            var after = Labels(added.Morphemes[index].FeatureValues);
            foreach (var label in after.Except(before)) gained.Add("+" + label);
            foreach (var label in before.Except(after)) gained.Add("-" + label);
        }
        return gained.Count == 0 ? "no-feature-change" : string.Join("; ", gained);
    }

    private static HashSet<string> Labels(ImmutableArray<ReadingFeatureValue> features) =>
        [.. features.SelectMany(feature => feature.ValueIds.Select(value =>
            $"{feature.Role.ToString().ToLowerInvariant()} {string.Join('/', feature.FeaturePath)}={value}"))];
}
