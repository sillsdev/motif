using System.Collections.Immutable;
using SIL.Motif.Contract.HandAnalysis;

namespace SIL.Motif.Contract.Review;

/// <summary>One entry merge as the merge recorded it while it ran.</summary>
/// <param name="Entry">The entry that was merged away.</param>
/// <param name="Into">The entry that survived.</param>
/// <param name="Senses">Each sense LibLCM absorbed into a survivor sense, retired id to survivor id; a sense that moved keeps its id and is not listed.</param>
/// <param name="Msas">Each MSA absorbed into a survivor MSA.</param>
/// <param name="Allomorphs">Each form absorbed into a survivor form.</param>
public sealed record EntryMergeStep(string Entry, string Into,
    IReadOnlyDictionary<string, string> Senses, IReadOnlyDictionary<string, string> Msas, IReadOnlyDictionary<string, string> Allomorphs);

/// <summary>
/// What a Proposal's entry merges did to ids, as recorded when the merges ran: the entries merged away, and the senses, MSAs
/// and allomorphs LibLCM absorbed into survivor objects. A Reading that equals another once these ids are renamed is the
/// same Reading. Nothing here is inferred from Readings.
/// </summary>
public sealed class EntryMergeMap
{
    /// <summary>A map of no merges.</summary>
    public static readonly EntryMergeMap Empty = new([], [], [], []);

    private readonly IReadOnlyDictionary<string, string> entries, senses, msas, allomorphs;

    private EntryMergeMap(Dictionary<string, string> entries, Dictionary<string, string> senses,
        Dictionary<string, string> msas, Dictionary<string, string> allomorphs) =>
        (this.entries, this.senses, this.msas, this.allomorphs) = (entries, senses, msas, allomorphs);

    /// <summary>Whether the Proposal merges no entry.</summary>
    public bool IsEmpty => entries.Count == 0;

    /// <summary>The retired entries, each with the survivor of its chain of merges.</summary>
    public IReadOnlyDictionary<string, string> Survivors => entries;

    /// <summary>The senses, MSAs and allomorphs that were absorbed, each with the object that holds it after every step.</summary>
    public IReadOnlyDictionary<string, string> Senses => senses;

    /// <inheritdoc cref="Senses"/>
    public IReadOnlyDictionary<string, string> Msas => msas;

    /// <inheritdoc cref="Senses"/>
    public IReadOnlyDictionary<string, string> Allomorphs => allomorphs;

    /// <summary>Builds the map from merge steps in the order they ran; an object absorbed by an object that a later step absorbs resolves to the last one.</summary>
    /// <param name="steps">The recorded merges.</param>
    public static EntryMergeMap From(IEnumerable<EntryMergeStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        Dictionary<string, string> entries = new(StringComparer.Ordinal), senses = new(StringComparer.Ordinal),
            msas = new(StringComparer.Ordinal), allomorphs = new(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            if (step.Entry == step.Into) continue;
            entries[step.Entry] = step.Into;
            foreach (var (table, absorbed) in new[] { (senses, step.Senses), (msas, step.Msas), (allomorphs, step.Allomorphs) })
                foreach (var (retired, survivor) in absorbed)
                    if (retired != survivor) table[retired] = survivor;
        }
        return entries.Count == 0 ? Empty : new EntryMergeMap(Resolve(entries), Resolve(senses), Resolve(msas), Resolve(allomorphs));
    }

    // Each id maps to the last survivor of its chain, whatever order the steps are given in; a cycle leaves the id unmapped.
    private static Dictionary<string, string> Resolve(Dictionary<string, string> table)
    {
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var start in table.Keys)
        {
            var current = table[start];
            for (var hops = 0; hops < table.Count && table.TryGetValue(current, out var next); hops++) current = next;
            if (current != start && !table.ContainsKey(current)) resolved[start] = current;
        }
        return resolved;
    }

    /// <summary>The entry that survives <paramref name="entryId"/>, or the id itself when it is not merged away.</summary>
    public string? Map(string? entryId) => Lookup(entries, entryId);

    /// <summary>Whether <paramref name="entryId"/> is an entry the Proposal merges away.</summary>
    public bool Merged(string? entryId) => entryId is not null && entries.ContainsKey(entryId);

    /// <summary>The Reading with every recorded id renamed to its survivor, in every morpheme; the Reading itself when nothing is renamed.</summary>
    public ReadingSignature Remap(ReadingSignature reading)
    {
        ArgumentNullException.ThrowIfNull(reading);
        if (IsEmpty) return reading;
        var changed = false;
        var morphemes = reading.Morphemes.Select(morpheme =>
        {
            changed |= Touches(morpheme);
            return Rename(morpheme);
        }).ToImmutableArray();
        return changed ? new ReadingSignature(morphemes) : reading;
    }

    /// <summary>Whether the merges rename an id of the morpheme.</summary>
    public bool Touches(ReadingMorpheme morpheme) =>
        Lookup(entries, morpheme.EntryId) != morpheme.EntryId || Lookup(senses, morpheme.SenseId) != morpheme.SenseId ||
        Lookup(msas, morpheme.MsaId) != morpheme.MsaId || Lookup(allomorphs, morpheme.AllomorphId) != morpheme.AllomorphId ||
        morpheme.SenseCandidates.Any(id => Lookup(senses, id) != id);

    private ReadingMorpheme Rename(ReadingMorpheme morpheme) => morpheme with
    {
        EntryId = Lookup(entries, morpheme.EntryId),
        SenseId = Lookup(senses, morpheme.SenseId),
        SenseCandidates = [.. morpheme.SenseCandidates.Select(id => Lookup(senses, id)!)],
        MsaId = Lookup(msas, morpheme.MsaId),
        AllomorphId = Lookup(allomorphs, morpheme.AllomorphId),
    };

    private static string? Lookup(IReadOnlyDictionary<string, string> table, string? id) =>
        id is not null && table.TryGetValue(id, out var survivor) ? survivor : id;
}

/// <summary>Reading comparisons that look through an entry merge.</summary>
internal static class EntryMergeReadings
{
    /// <summary>
    /// Whether the retired Reading, with every recorded id renamed, equals the added Reading except in the feature values of
    /// the morphemes the merge renamed: the survivor's MSA carries values the retired one lacked, or the reverse.
    /// </summary>
    internal static bool ExplainedByMerge(ReadingSignature retired, ReadingSignature added, EntryMergeMap merges)
    {
        if (merges.IsEmpty || retired.Morphemes.Length != added.Morphemes.Length) return false;
        var renamed = merges.Remap(retired);
        var touched = retired.Morphemes.Select(merges.Touches).ToArray();
        if (!touched.Contains(true)) return false;
        return WithoutFeatures(renamed, touched).Id == WithoutFeatures(added, touched).Id;
    }

    private static ReadingSignature WithoutFeatures(ReadingSignature reading, bool[] positions) =>
        new([.. reading.Morphemes.Select((morpheme, index) => positions[index] ? morpheme with { FeatureValues = [] } : morpheme)]);

    /// <summary>The feature values the added Reading gains (+) and loses (-) at the morphemes the merge renamed, sorted.</summary>
    internal static string FeatureChange(ReadingSignature retired, ReadingSignature added, EntryMergeMap merges)
    {
        var changes = new SortedSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < Math.Min(retired.Morphemes.Length, added.Morphemes.Length); index++)
        {
            if (!merges.Touches(retired.Morphemes[index])) continue;
            var before = Labels(retired.Morphemes[index].FeatureValues);
            var after = Labels(added.Morphemes[index].FeatureValues);
            foreach (var label in after.Except(before)) changes.Add("+" + label);
            foreach (var label in before.Except(after)) changes.Add("-" + label);
        }
        return changes.Count == 0 ? "no-feature-change" : string.Join("; ", changes);
    }

    private static HashSet<string> Labels(ImmutableArray<ReadingFeatureValue> features) =>
        [.. features.SelectMany(feature => feature.ValueIds.Select(value =>
            $"{feature.Role.ToString().ToLowerInvariant()} {string.Join('/', feature.FeaturePath)}={value}"))];
}
