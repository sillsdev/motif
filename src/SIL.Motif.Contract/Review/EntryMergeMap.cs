using System.Collections.Immutable;
using SIL.Motif.Contract.HandAnalysis;

namespace SIL.Motif.Contract.Review;

/// <summary>One entry merge as the merge recorded it while it ran.</summary>
/// <param name="Entry">The entry that was merged away.</param>
/// <param name="Into">The entry that survived.</param>
/// <param name="Msas">Each MSA absorbed into a survivor MSA.</param>
/// <param name="Allomorphs">Each form absorbed into a survivor form.</param>
/// <param name="Senses">Each sense merged into a survivor sense; an entry merge records none, a sense merge records its pair with the entry both belong to as <paramref name="Entry"/> and <paramref name="Into"/>.</param>
public sealed record EntryMergeStep(string Entry, string Into,
    IReadOnlyDictionary<string, string> Msas, IReadOnlyDictionary<string, string> Allomorphs,
    IReadOnlyDictionary<string, string> Senses);

/// <summary>
/// What a Proposal's entry and sense merges did to ids, as recorded when the merges ran: the entries merged away, and the
/// MSAs, allomorphs and senses LibLCM absorbed into survivor objects. A Reading that equals another once these ids are renamed is the
/// same Reading. Nothing here is inferred from Readings.
/// </summary>
public sealed class EntryMergeMap
{
    /// <summary>A map of no merges.</summary>
    public static readonly EntryMergeMap Empty = new([], [], [], []);

    private readonly IReadOnlyDictionary<string, string> entries, msas, allomorphs, senses;

    private EntryMergeMap(Dictionary<string, string> entries,
        Dictionary<string, string> msas, Dictionary<string, string> allomorphs, Dictionary<string, string> senses) =>
        (this.entries, this.msas, this.allomorphs, this.senses) = (entries, msas, allomorphs, senses);

    /// <summary>Whether the Proposal merges no entry and no sense.</summary>
    public bool IsEmpty => entries.Count == 0 && senses.Count == 0;

    /// <summary>The retired entries, each with the survivor of its chain of merges.</summary>
    public IReadOnlyDictionary<string, string> Survivors => entries;

    /// <summary>The MSAs and allomorphs that were absorbed, each with the object that holds it after every step.</summary>
    public IReadOnlyDictionary<string, string> Msas => msas;

    /// <inheritdoc cref="Msas"/>
    public IReadOnlyDictionary<string, string> Allomorphs => allomorphs;

    /// <summary>The senses that were merged into another sense, each with the sense that holds it after every step.</summary>
    public IReadOnlyDictionary<string, string> Senses => senses;

    /// <summary>Builds the map from merge steps in the order they ran; an object absorbed by an object that a later step absorbs resolves to the last one.</summary>
    /// <param name="steps">The recorded merges.</param>
    public static EntryMergeMap From(IEnumerable<EntryMergeStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        Dictionary<string, string> entries = new(StringComparer.Ordinal), msas = new(StringComparer.Ordinal),
            allomorphs = new(StringComparer.Ordinal), senses = new(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            if (step.Entry != step.Into) entries[step.Entry] = step.Into;
            foreach (var (table, absorbed) in new[] { (msas, step.Msas), (allomorphs, step.Allomorphs), (senses, step.Senses) })
                foreach (var (retired, survivor) in absorbed)
                    if (retired != survivor) table[retired] = survivor;
        }
        return entries.Count == 0 && senses.Count == 0 ? Empty
            : new EntryMergeMap(Resolve(entries), Resolve(msas), Resolve(allomorphs), Resolve(senses));
    }

    // Each id maps to the last survivor of its chain; a cycle leaves the id unmapped.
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
        Lookup(entries, morpheme.EntryId) != morpheme.EntryId ||
        Lookup(msas, morpheme.MsaId) != morpheme.MsaId || Lookup(allomorphs, morpheme.AllomorphId) != morpheme.AllomorphId ||
        Lookup(senses, morpheme.SenseId) != morpheme.SenseId || morpheme.SenseCandidates.Any(id => Lookup(senses, id) != id);

    private ReadingMorpheme Rename(ReadingMorpheme morpheme)
    {
        var renamed = morpheme with
        {
            EntryId = Lookup(entries, morpheme.EntryId),
            MsaId = Lookup(msas, morpheme.MsaId),
            AllomorphId = Lookup(allomorphs, morpheme.AllomorphId),
            SenseId = Lookup(senses, morpheme.SenseId),
        };
        if (renamed.SenseStatus != ReadingSenseStatus.Ambiguous) return renamed;
        // Merged senses are one candidate; a single one left is a resolved sense.
        var candidates = morpheme.SenseCandidates.Select(id => Lookup(senses, id)!).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToImmutableArray();
        return candidates.Length == 1
            ? renamed with { SenseId = candidates[0], SenseCandidates = [], SenseStatus = ReadingSenseStatus.Resolved }
            : renamed with { SenseCandidates = candidates };
    }

    private static string? Lookup(IReadOnlyDictionary<string, string> table, string? id) =>
        id is not null && table.TryGetValue(id, out var survivor) ? survivor : id;
}

/// <summary>Reading comparisons that look through an entry merge.</summary>
internal static class EntryMergeReadings
{
    /// <summary>
    /// Whether the retired Reading, with every recorded id renamed, equals the added Reading except that each sense it
    /// resolved or listed is still resolved or listed there (the survivor's MSA now has the moved senses beside its own).
    /// A feature or any other difference is not explained by the merge.
    /// </summary>
    internal static bool ExplainedByMerge(ReadingSignature retired, ReadingSignature added, EntryMergeMap merges)
    {
        // Only an entry merge moves senses onto another entry's analysis; a sense-only merge explains no ambiguity.
        if (merges.IsEmpty || merges.Survivors.Count == 0 || retired.Morphemes.Length != added.Morphemes.Length) return false;
        if (!retired.Morphemes.Any(merges.Touches)) return false;
        var renamed = merges.Remap(retired);
        return renamed.Id != added.Id && ReadingDeltaBuilder.SensesKept(renamed, added);
    }

    /// <summary>Names the senses the added Reading now lists where the retired one had a resolved sense.</summary>
    internal static string SenseChange(ReadingSignature retired, ReadingSignature added)
    {
        var changes = new List<string>();
        for (var index = 0; index < Math.Min(retired.Morphemes.Length, added.Morphemes.Length); index++)
        {
            var kept = added.Morphemes[index];
            if (kept.SenseStatus == ReadingSenseStatus.Ambiguous && kept.SenseCandidates.Length > 1)
                changes.Add("sense now ambiguous between " + string.Join(" and ", kept.SenseCandidates.Order(StringComparer.Ordinal)));
        }
        return changes.Count == 0 ? "sense unchanged" : string.Join("; ", changes);
    }
}
