using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Readings;

namespace SIL.Motif.Host.Gdr;

/// <summary>
/// Matches a word's readings to the ambiguity patterns of a Guide (#1467). The one matcher: the words and readings subjects both call it. A
/// pattern covers a word when the alternatives of the word's difference signature (<see cref="ReadingAmbiguity"/>, #1453) are exactly the
/// pattern's forms, compared by analysis identity and in surface order, and the word satisfies the pattern's narrowing.
/// </summary>
public sealed class GuidePatternMatcher
{
    private readonly IReadOnlyList<(GdrPattern Pattern, HashSet<string> Forms, IReadOnlyList<HashSet<Guid>> Carriers)> counting;

    private readonly Dictionary<Guid, List<(GdrPattern Pattern, Guid[] Form)>> starts = [];

    private GuidePatternMatcher(IReadOnlyList<(GdrPattern, HashSet<string>, IReadOnlyList<HashSet<Guid>>)> counting)
    {
        this.counting = counting;
        foreach (var (pattern, _, _) in counting)
            foreach (var form in pattern.Forms.Where(form => form.Morphemes.Count > 0))
            {
                if (!starts.TryGetValue(form.Morphemes[0], out var list)) starts[form.Morphemes[0]] = list = [];
                list.Add((pattern, [.. form.Morphemes]));
            }
    }

    /// <summary>How many patterns the Guide holds and how many count (<see cref="GuidePatternRules.Counts"/>).</summary>
    public int Total { get; private init; }

    /// <summary>How many patterns count.</summary>
    public int Counting => counting.Count;

    /// <summary>The matcher of the patterns <paramref name="index"/> holds; the narrowing carriers are read from <paramref name="cache"/> once.</summary>
    public static GuidePatternMatcher Build(LcmCache cache, GuideLinkIndex index)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(index);
        var all = index.Sections.SelectMany(section => section.Patterns).ToList();
        var narrowed = all.Any(pattern => GuidePatternRules.Counts(pattern) && pattern.Block is { } block && (block.Pos is not null || block.InflClass is not null || block.Slot is not null));
        return Of(all, narrowed ? Carriers(cache) : null);
    }

    /// <summary>The matcher of <paramref name="patterns"/>; <paramref name="carried"/> maps each narrowing object to the analyses that carry it, and is needed only for a narrowed pattern.</summary>
    public static GuidePatternMatcher Of(IReadOnlyList<GdrPattern> patterns, IReadOnlyDictionary<Guid, HashSet<Guid>>? carried = null)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        var counting = patterns.Where(GuidePatternRules.Counts).Select(pattern => (pattern, Forms: new HashSet<string>(pattern.Forms.Select(form => Key(form.Morphemes)), StringComparer.Ordinal),
            Carriers: (IReadOnlyList<HashSet<Guid>>)[.. new Guid?[] { pattern.Block?.Pos, pattern.Block?.InflClass, pattern.Block?.Slot }
                .Where(link => link is not null).Select(link => carried?.GetValueOrDefault(link!.Value) ?? [])])).ToList();
        return new GuidePatternMatcher(counting) { Total = patterns.Count };
    }

    /// <summary>The patterns that cover the word whose readings are <paramref name="readings"/>, in outline order; empty when none does.</summary>
    public IReadOnlyList<GdrPattern> Cover(IReadOnlyList<WordReading> readings)
    {
        if (counting.Count == 0 || readings.Count < 2) return [];
        if (Alternatives(readings) is not { Count: >= 2 } alternatives) return [];
        var sequences = new List<List<Guid>>();
        foreach (var alternative in alternatives)
        {
            var sequence = new List<Guid>();
            foreach (var morph in alternative)
            {
                if (MsaGuid(morph.Msa) is not { } msa) return [];
                sequence.Add(msa);
            }
            sequences.Add(sequence);
        }
        var key = new HashSet<string>(sequences.Select(Key), StringComparer.Ordinal);
        if (key.Count != sequences.Count) return [];
        var covered = new List<GdrPattern>();
        foreach (var (pattern, forms, carriers) in counting)
        {
            if (!forms.SetEquals(key)) continue;
            if (!NarrowingHolds(carriers, readings)) continue;
            covered.Add(pattern);
        }
        return covered;
    }

    /// <summary>
    /// The patterns one of whose forms occurs in <paramref name="reading"/> as a run of analyses, whether or not the pattern covers the whole word: the words that have
    /// "one form but not the other" (#1462). The same analysis identity as <see cref="Cover"/>, so the two cannot drift apart.
    /// </summary>
    public IReadOnlyList<GdrPattern> Matching(WordReading reading)
    {
        var msas = reading.Morphs.Select(morph => MsaGuid(morph.Msa)).ToArray();
        var found = new List<GdrPattern>();
        for (var at = 0; at < msas.Length; at++)
        {
            if (msas[at] is not { } first || !starts.TryGetValue(first, out var candidates)) continue;
            foreach (var (pattern, form) in candidates)
            {
                if (at + form.Length > msas.Length || found.Contains(pattern)) continue;
                var same = true;
                for (var next = 0; next < form.Length && same; next++) same = msas[at + next] == form[next];
                if (same) found.Add(pattern);
            }
        }
        return found;
    }

    // Null when two readings leave one alternative (they differ below identity): no pattern covers the word.
    private static List<List<ReadingMorph>>? Alternatives(IReadOnlyList<WordReading> readings)
    {
        static string Identity(ReadingMorph morph) => morph.Lexicon?.Kind is null or MorphKinds.Stem ? (morph.EntryId ?? morph.Form) + "/" + morph.Msa : morph.Msa;
        static List<(string Id, int Place)> Placed(WordReading reading)
        {
            var stem = Math.Max(0, reading.Morphs.ToList().FindIndex(morph => morph.Lexicon?.Kind == MorphKinds.Stem));
            return [.. reading.Morphs.Select((morph, at) => (Identity(morph), at - stem))];
        }
        var placed = readings.Select(Placed).ToList();
        var found = new List<List<ReadingMorph>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < readings.Count; i++)
        {
            var left = readings[i].Morphs.Where((_, at) => !placed.Where((_, other) => other != i).All(morphs => morphs.Contains(placed[i][at]))).ToList();
            if (!seen.Add(string.Join(" ", left.Select(Identity)))) return null;
            found.Add(left);
        }
        return found;
    }

    // Narrowing: every reading of the word has a morph whose analysis carries each narrowing object.
    private static bool NarrowingHolds(IReadOnlyList<HashSet<Guid>> carriers, IReadOnlyList<WordReading> readings) =>
        carriers.All(carrier => readings.All(reading => reading.Morphs.Any(morph => MsaGuid(morph.Msa) is { } msa && carrier.Contains(msa))));

    private static string Key(IEnumerable<Guid> sequence) => string.Join("+", sequence.Select(guid => guid.ToString("N")));

    /// <summary>The guid of an analysis id as a read spells it (a guid or a canonical id), or null when it is neither.</summary>
    public static Guid? MsaGuid(string? id) =>
        Guid.TryParse(id, out var guid) ? guid : CanonicalId.TryParse(id, out var canonical) ? canonical.ToGuid() : null;

    // The analyses carrying each category, class and slot, as the morphemes stamp reads them.
    private static Dictionary<Guid, HashSet<Guid>> Carriers(LcmCache cache)
    {
        var carried = new Dictionary<Guid, HashSet<Guid>>();
        void Add(ICmObject? target, IMoMorphSynAnalysis analysis)
        {
            if (target is null) return;
            if (!carried.TryGetValue(target.Guid, out var set)) carried[target.Guid] = set = [];
            set.Add(analysis.Guid);
        }
        foreach (var analysis in cache.ServiceLocator.GetInstance<IMoMorphSynAnalysisRepository>().AllInstances())
            switch (analysis)
            {
                case IMoStemMsa stem: Add(stem.PartOfSpeechRA, stem); Add(stem.InflectionClassRA, stem); break;
                case IMoInflAffMsa inflectional:
                    Add(inflectional.PartOfSpeechRA, inflectional);
                    foreach (var slot in inflectional.SlotsRC) Add(slot, inflectional);
                    break;
                case IMoDerivAffMsa derivational: Add(derivational.FromPartOfSpeechRA, derivational); Add(derivational.FromInflectionClassRA, derivational); break;
                case IMoUnclassifiedAffixMsa unclassified: Add(unclassified.PartOfSpeechRA, unclassified); break;
            }
        return carried;
    }
}
