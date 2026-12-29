using System.Collections.Immutable;
using System.Text.Json;
using SIL.Motif.Contract.HandAnalysis;

namespace SIL.Motif.Contract.Review;

/// <summary>The classes of word a Trial's Reading delta names.</summary>
public static class ReadingDeltaClasses
{
    /// <summary>Parsed before the change and has no Reading after it.</summary>
    public const string Lost = "lost";

    /// <summary>Had no Reading before the change and has one after it.</summary>
    public const string Gained = "gained";

    /// <summary>Parsed on both sides and shares no Reading between them.</summary>
    public const string Changed = "changed";

    /// <summary>Parsed before the change and has more Readings after it, whether or not an old Reading was replaced.</summary>
    public const string Doubled = "doubled";

    /// <summary>An approved (gold) word that kept every Reading and gained an unapproved one; see <see cref="CompetingParse"/>.</summary>
    public const string NewCompetingParse = CompetingParse.Name;

    /// <summary>A known non-word that parsed before the change and no longer parses.</summary>
    public const string Rejected = "stopped-negative";

    /// <summary>
    /// Has a retired and an added Reading that differ only in sense resolution. Such a pair is one change, neither a loss
    /// nor a gain: it is in no retired or added list or manifest, and the gate asks no approval for it.
    /// </summary>
    public const string SenseChanged = "sense-changed";

    /// <summary>The classes a read shows by default.</summary>
    public static readonly IReadOnlyList<string> Default = [Lost, Gained, Changed, Doubled, NewCompetingParse, SenseChanged];

    /// <summary>Every class a read can show.</summary>
    public static readonly IReadOnlyList<string> All = [Lost, Gained, Changed, Doubled, NewCompetingParse, SenseChanged, Rejected];
}

/// <summary>One Reading by signature with the number of copies the parser emitted or stopped emitting.</summary>
/// <param name="Id">The signature's canonical identity, the one the Trial export and report rows carry.</param>
/// <param name="Count">The copies that differ between the sides; one Reading may occur more than once.</param>
/// <param name="Signature">The signature as one manifest row writes it, an array of morpheme objects.</param>
public sealed record ReadingDeltaReading(string Id, long Count, JsonElement Signature);

/// <summary>A measured form's Reading change between the Baseline and the Trial copy.</summary>
/// <param name="Word">The measured spelling, in NFC.</param>
/// <param name="CaseKey">The Trial case the spelling belongs to, as report and regression rows name it.</param>
/// <param name="BeforeCount">The lexicon-backed Reading copies before the change.</param>
/// <param name="AfterCount">The lexicon-backed Reading copies after it.</param>
/// <param name="Retired">The Readings before minus after, leaving out those that pair into a sense change.</param>
/// <param name="Added">The Readings after minus before, leaving out those that pair into a sense change.</param>
/// <param name="SenseChanged">How many Reading copies changed only in sense resolution; each is one change, in neither list above.</param>
/// <param name="SenseChanges">Those changes, so a reviewer sees what each sense became.</param>
public sealed record ReadingDeltaWord(string Word, string CaseKey, long BeforeCount, long AfterCount,
    IReadOnlyList<ReadingDeltaReading> Retired, IReadOnlyList<ReadingDeltaReading> Added, long SenseChanged,
    IReadOnlyList<ReadingDeltaSenseChange> SenseChanges);

/// <summary>A Reading that kept its entry, MSA and allomorph and changed only in sense resolution.</summary>
/// <param name="Before">The Reading the Baseline parsed.</param>
/// <param name="After">The Reading the Trial copy parses.</param>
/// <param name="Count">The copies that changed this way.</param>
public sealed record ReadingDeltaSenseChange(ReadingDeltaReading Before, ReadingDeltaReading After, long Count);

/// <summary>The ways a Trial's Reading changes can be grouped by cause.</summary>
public static class ReadingDeltaGroupings
{
    /// <summary>The lexical entry a morpheme belongs to.</summary>
    public const string Entry = "entry";

    /// <summary>The inflectional affix slot of an affix morpheme's morphosyntactic analysis.</summary>
    public const string Slot = "slot";

    /// <summary>A phonological or compound rule; a Reading's identity does not carry one, so it cannot be grouped by.</summary>
    public const string Rule = "rule";

    /// <summary>The key of an inflectional affix whose analysis names no slot.</summary>
    public const string NoSlot = "(no slot)";

    /// <summary>The key of a derivational affix, which has no slot.</summary>
    public const string Derivational = "(derivational)";

    /// <summary>The key of an affix allomorph restricted to no inflection class.</summary>
    public const string NoFormClass = "(no class)";

    /// <summary>The key of an allomorph the Baseline copy does not hold.</summary>
    public const string UnknownForm = "(unknown form)";

    /// <summary>The key of an analysis the Baseline copy does not hold.</summary>
    public const string UnknownMsa = "(unknown msa)";

    /// <summary>The groupings a read can produce.</summary>
    public static readonly IReadOnlyList<string> Supported = [Entry, Slot];
}

/// <summary>The Reading changes that share one cause.</summary>
/// <param name="Key">The cause: an entry's canonical id, a slot's canonical id, <c>(no slot)</c>, <c>(derivational)</c> or <c>(unknown msa)</c>.</param>
/// <param name="Label">The entry's headword or the slot's name, or null when the Baseline could not name it.</param>
/// <param name="Retired">Reading copies retired that name this cause.</param>
/// <param name="Added">Reading copies added that name this cause.</param>
/// <param name="SenseChanged">Reading copies that changed only in sense resolution and name this cause.</param>
/// <param name="Words">The distinct words those copies belong to.</param>
/// <param name="Tokens">The Baseline's occurrences of those words; zero when the Baseline holds none.</param>
/// <param name="SampleWords">Up to five of the words, the most frequent first.</param>
public sealed record ReadingDeltaGroup(string Key, string? Label, long Retired, long Added, long SenseChanged, long Words, long Tokens,
    IReadOnlyList<string> SampleWords);

/// <summary>A page of cause groups, ordered by tokens then key.</summary>
/// <param name="By">entry or slot.</param>
/// <param name="Total">Every group, however many rows the page holds.</param>
/// <param name="Rows">The page.</param>
/// <param name="NextCursor">The cursor for the next page of groups, or null at the end.</param>
public sealed record ReadingDeltaGroups(string By, long Total, IReadOnlyList<ReadingDeltaGroup> Rows,
    string? NextCursor = null);

/// <summary>One class of word: how many, and the page of rows the read asked for.</summary>
/// <param name="Class">One of <see cref="ReadingDeltaClasses"/>.</param>
/// <param name="Total">Every word of the class, however many rows the page holds.</param>
/// <param name="Rows">The page, ordered by spelling.</param>
/// <param name="NextCursor">The cursor for the next page of this class, or null at the end.</param>
public sealed record ReadingDeltaClass(string Class, long Total, IReadOnlyList<ReadingDeltaWord> Rows,
    string? NextCursor = null);

/// <summary>The counts over every measured form of a Trial.</summary>
/// <param name="Measured">Forms measured on both sides with every Reading identified.</param>
/// <param name="ParsedBefore">Measured forms that had a Reading before the change.</param>
/// <param name="Lost">Forms of the lost class.</param>
/// <param name="Gained">Forms of the gained class.</param>
/// <param name="Changed">Forms of the changed class.</param>
/// <param name="Doubled">Forms of the doubled class.</param>
/// <param name="RejectedNegatives">Known non-words that stopped parsing, an improvement that needs no manifest row.</param>
/// <param name="RetiredReadings">Reading copies retired across every measured form, not counting those of a sense change.</param>
/// <param name="AddedReadings">Reading copies added across every measured form, not counting those of a sense change.</param>
/// <param name="Unmeasured">Forms left out because a side did not finish or a Reading has no complete identity.</param>
/// <param name="SenseChanged">Reading pairs that share entry, MSA and allomorph and differ only in sense resolution,
/// as when a form that resolved to one sense now lists it among several candidates. A swap or narrowing that loses the
/// before sense is not paired. Each pair is one change, not a loss and a gain,
/// and is counted in neither the retired and added counts nor the manifests.</param>
public sealed record ReadingDeltaCounts(long Measured, long ParsedBefore, long Lost, long Gained, long Changed,
    long Doubled, long RejectedNegatives, long RetiredReadings, long AddedReadings, long Unmeasured, long SenseChanged)
{
    /// <summary>The Reading changes: retired, added and sense-resolution pairs, each counted once.</summary>
    public long ReadingChanges => RetiredReadings + AddedReadings + SenseChanged;

    /// <summary>Approved (gold) words of the new-competing-parse class.</summary>
    public long NewCompetingParse { get; init; }

    /// <summary>
    /// Reading copies the Proposal's entry merges only renamed: the retired Reading equals an added one once the retired
    /// entry, and the MSA and allomorph the merge absorbed, name the survivor's. Each is no change, in none of the counts
    /// above and in no manifest.
    /// </summary>
    public long EntryMerged { get; init; }
}

/// <summary>Reading copies grouped by one object a manifest row names.</summary>
/// <param name="Id">The entry, morphosyntactic analysis or allomorph.</param>
/// <param name="Readings">The Reading copies that name it.</param>
/// <param name="Words">The distinct words those copies belong to.</param>
public sealed record ReadingDeltaObject(string Id, long Readings, long Words);

/// <summary>What one manifest file holds.</summary>
/// <param name="Kind">retired or added.</param>
/// <param name="Path">The file, or null when the read wrote none.</param>
/// <param name="Rows">Manifest rows.</param>
/// <param name="Readings">Reading copies across the rows.</param>
/// <param name="ByObject">Reading and word counts per entry, MSA and allomorph, keyed by level.</param>
/// <param name="ByMechanism">Rows and Reading copies per <see cref="ReadingMechanisms"/> class, every class listed, in that order.</param>
/// <param name="EntryMergeGroups">The <see cref="ReadingMechanisms.EntryMerge"/> rows grouped by the senses the added Reading now lists, largest first; empty when there are none.</param>
public sealed record ReadingManifestSummary(string Kind, string? Path, long Rows, long Readings,
    IReadOnlyDictionary<string, IReadOnlyList<ReadingDeltaObject>> ByObject,
    IReadOnlyList<ReadingMechanismCount> ByMechanism, IReadOnlyList<EntryMergeGroup> EntryMergeGroups);

/// <summary>The entry-merge manifest rows that share one sense change the merge caused.</summary>
/// <param name="Change">For example <c>sense now ambiguous between S_A and S_B</c>.</param>
/// <param name="Rows">Manifest rows of the group.</param>
/// <param name="Readings">Reading copies across those rows.</param>
/// <param name="Words">Distinct words the rows belong to.</param>
public sealed record EntryMergeGroup(string Change, long Rows, long Readings, long Words);

/// <summary>The manifest rows of one mechanism class.</summary>
/// <param name="Mechanism">One of <see cref="ReadingMechanisms.All"/>.</param>
/// <param name="Rows">Manifest rows of the class.</param>
/// <param name="Readings">Reading copies across those rows.</param>
public sealed record ReadingMechanismCount(string Mechanism, long Rows, long Readings);

/// <summary>
/// The Reading changes of one Trial, computed from the evidence its first pass retained: no second measurement.
/// </summary>
/// <param name="SchemaVersion">The version of this shape.</param>
/// <param name="JobId">The Trial job the evidence belongs to.</param>
/// <param name="ProposalRevision">The Proposal revision the Trial measured.</param>
/// <param name="Counts">Counts over every measured form.</param>
/// <param name="Classes">The requested classes, each with a page of rows.</param>
/// <param name="Manifests">The retired and added manifests, in that order, or empty when none was requested.</param>
/// <param name="Limitations">Why some forms are not in the delta, by code.</param>
/// <param name="Expectations">The delta held to manifests and doubled caps, present only when the read was given any.</param>
/// <param name="Receipt">The receipt written for a green Trial, present only when the read was asked to write one and it earned one.</param>
/// <param name="Groups">The changed Readings grouped by cause, present only when the read asked for a grouping; the class rows are then left out.</param>
/// <param name="Remapped">The file listing the Readings an entry merge only renamed, present only when manifests were written.</param>
/// <param name="GainTargets">The words the Trial declared with <c>--expect-gain</c>, each as gained, not gained or already parsed; present only when it declared any.</param>
public sealed record ReadingDelta(int SchemaVersion, string JobId, string ProposalRevision, ReadingDeltaCounts Counts,
    IReadOnlyList<ReadingDeltaClass> Classes, IReadOnlyList<ReadingManifestSummary> Manifests,
    IReadOnlyList<string> Limitations,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ReadingExpectationResult? Expectations = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    TrialReceiptSummary? Receipt = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ReadingDeltaGroups? Groups = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ReadingRemappedManifest? Remapped = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<GainTarget>? GainTargets = null)
{
    /// <summary>The current version of this shape.</summary>
    public const int Version = 1;
}

/// <summary>The manifest of Readings an entry merge only renamed, so a gate can account for every dropped Reading.</summary>
/// <param name="Path">The file.</param>
/// <param name="Rows">Rows: one per retired Reading and the added Reading it equals.</param>
/// <param name="Readings">Reading copies across the rows; equals <see cref="ReadingDeltaCounts.EntryMerged"/>.</param>
/// <param name="Digest">The sha256 of the rows, as the receipt records it.</param>
public sealed record ReadingRemappedManifest(string Path, long Rows, long Readings, string Digest);

/// <summary>A Reading copy on one side of a measured form, ready for comparison.</summary>
/// <param name="Id">The signature's canonical identity.</param>
/// <param name="Signature">The signature itself.</param>
/// <param name="Repeats">Its morph lists as entry ids, when one holds a repeated ending; else null.</param>
public sealed record ReadingCopy(string Id, ReadingSignature Signature, IReadOnlyList<string>? Repeats = null);

/// <summary>One measured form with the lexicon-backed Readings of both sides.</summary>
/// <param name="Word">The measured spelling.</param>
/// <param name="CaseKey">The Trial case the spelling belongs to.</param>
/// <param name="Negative">Whether the form belongs to a set of known non-words.</param>
/// <param name="Before">The Baseline's Readings, one entry per copy.</param>
/// <param name="After">The Trial copy's Readings, one entry per copy.</param>
public sealed record ReadingDeltaInput(string Word, string CaseKey, bool Negative,
    IReadOnlyList<ReadingCopy> Before, IReadOnlyList<ReadingCopy> After);

/// <summary>A form's Reading delta with the signatures kept, so a manifest can be written from it.</summary>
/// <param name="Word">The measured spelling.</param>
/// <param name="CaseKey">The Trial case.</param>
/// <param name="BeforeCount">Reading copies before.</param>
/// <param name="AfterCount">Reading copies after.</param>
/// <param name="Retired">Signature and copies before minus after, ordered as a manifest orders its rows; sense changes are not here.</param>
/// <param name="Added">Signature and copies after minus before, ordered as a manifest orders its rows; sense changes are not here.</param>
/// <param name="Classes">The classes the form belongs to.</param>
/// <param name="SenseChanges">Readings that differ before and after only in sense resolution, with their copies.</param>
public sealed record ReadingDeltaForm(string Word, string CaseKey, long BeforeCount, long AfterCount,
    IReadOnlyList<(ReadingSignature Signature, long Count)> Retired, IReadOnlyList<(ReadingSignature Signature, long Count)> Added,
    IReadOnlySet<string> Classes,
    IReadOnlyList<(ReadingSignature Before, ReadingSignature After, long Count)>? SenseChanges = null)
{
    /// <summary>By signature id, the morph lists of each Baseline Reading with a repeated ending, as entry ids.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> BeforeRepeats { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>();

    /// <summary><see cref="BeforeRepeats"/> for the Trial copy's Readings.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> AfterRepeats { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>The entries the Proposal merges away, so a manifest classifies a row against them; null when it merges none.</summary>
    public EntryMergeMap? EntryMerges { get; init; }

    /// <summary>Reading copies dropped from this form because the entry merge only renamed them.</summary>
    public long EntryMerged { get; init; }

    /// <summary>The retired Reading, the added Reading it equals once recorded ids are renamed, and the copies dropped.</summary>
    public IReadOnlyList<(ReadingSignature Retired, ReadingSignature Added, long Count)> EntryMergedPairs { get; init; } = [];

    /// <summary>The distinct Readings the Baseline parsed, before an entry merge renamed any.</summary>
    public IReadOnlyList<ReadingSignature> BeforeReadings { get; init; } = [];

    /// <summary>The distinct Readings the Trial copy parsed.</summary>
    public IReadOnlyList<ReadingSignature> AfterReadings { get; init; } = [];

    /// <summary>The approved ambiguity pattern this doubled word fits exactly, or null when it fits none (#1456).</summary>
    public ReadingPatternCover? Pattern { get; init; }

    /// <summary>The id of the approved ambiguity pattern the Baseline's readings of this word already fit, or null; it tells which covered words are new to a pattern.</summary>
    public string? PatternBefore { get; init; }

    /// <summary>The Reading copies that changed only in sense resolution.</summary>
    public long SenseChanged => SenseChanges?.Sum(item => item.Count) ?? 0;
}

/// <summary>The approved ambiguity pattern a doubled word's readings reduce to.</summary>
/// <param name="PatternId">The pattern item's id.</param>
/// <param name="Name">The pattern's name, <c>Ambiguity: A | B</c>.</param>
/// <param name="Section">The Guide section that owns it, the place that says why the ambiguity is real.</param>
/// <param name="Disapproved">Whether a person disapproved, or the assistant objected to a reading no person approved, in this word: the word is taken out of the pattern, which stays.</param>
public sealed record ReadingPatternCover(string PatternId, string Name, string Section, bool Disapproved = false)
{
    /// <summary>Whether the pattern excuses the word: it fits and no person has disapproved a reading of the word and the assistant has not objected to one no person approved.</summary>
    public bool Accepts => !Disapproved;
}

/// <summary>Computes the Reading delta of measured forms; the one definition of lost, gained, changed and doubled.</summary>
public static class ReadingDeltaBuilder
{
    /// <summary>
    /// Subtracts each form's Reading multisets both ways and classifies the form. Lost, gained, changed and doubled
    /// follow the grammar lanes' gate: changed means the sides share no Reading, doubled means it parsed before and
    /// has more copies after. A known non-word that stopped parsing is rejected, never lost.
    /// </summary>
    /// <param name="forms">The measured forms; a spelling that appears twice keeps its first row.</param>
    /// <returns>One delta per spelling, ordered by spelling.</returns>
    /// <param name="merges">The entries the Proposal merges away; a retired Reading that equals an added one once they are renamed is no change.</param>
    public static IReadOnlyList<ReadingDeltaForm> Compute(IEnumerable<ReadingDeltaInput> forms, EntryMergeMap? merges = null)
    {
        ArgumentNullException.ThrowIfNull(forms);
        merges = merges is { IsEmpty: false } ? merges : null;
        var result = new List<ReadingDeltaForm>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var measured = forms.Where(item => seen.Add(item.Word)).OrderBy(item => item.Word, StringComparer.Ordinal).ToArray();
        foreach (var form in measured)
        {
            var before = Tally(form.Before);
            var after = Tally(form.After);
            var beforeReadings = before.Values.Select(item => item.Signature).ToArray();
            var retired = Minus(before, after);
            var added = Minus(after, before);
            var pairs = merges is null ? [] : RemapRenamed(before, retired, added, merges);
            var remapped = pairs.Sum(pair => pair.Count);
            if (remapped > 0)
            {
                retired = Minus(before, after);
                added = Minus(after, before);
            }
            var senseChanges = PairSenseChanges(retired, added);
            var beforeCount = before.Values.Sum(item => item.Count);
            var afterCount = after.Values.Sum(item => item.Count);
            var classes = new HashSet<string>(StringComparer.Ordinal);
            if (beforeCount > 0 && afterCount == 0) classes.Add(form.Negative ? ReadingDeltaClasses.Rejected : ReadingDeltaClasses.Lost);
            if (beforeCount == 0 && afterCount > 0) classes.Add(ReadingDeltaClasses.Gained);
            if (beforeCount > 0 && afterCount > 0 && senseChanges.Count == 0 &&
                !before.Keys.Any(after.ContainsKey)) classes.Add(ReadingDeltaClasses.Changed);
            if (beforeCount > 0 && afterCount > beforeCount) classes.Add(ReadingDeltaClasses.Doubled);
            if (senseChanges.Count > 0) classes.Add(ReadingDeltaClasses.SenseChanged);
            result.Add(new ReadingDeltaForm(form.Word, form.CaseKey, beforeCount, afterCount, Ordered(retired), Ordered(added), classes,
                senseChanges)
            {
                EntryMerges = merges, EntryMerged = remapped, EntryMergedPairs = pairs, BeforeReadings = beforeReadings,
                AfterReadings = [.. after.Values.Select(item => item.Signature)],
                BeforeRepeats = RepeatsOf(form.Before), AfterRepeats = RepeatsOf(form.After),
            });
        }
        return result;
    }

    // Cancels each retired copy that the recorded ids rename into an added copy; returns the pairs.
    private static List<(ReadingSignature Retired, ReadingSignature Added, long Count)> RemapRenamed(
        Dictionary<string, (ReadingSignature Signature, long Count)> before,
        Dictionary<string, (ReadingSignature Signature, long Count)> retired,
        Dictionary<string, (ReadingSignature Signature, long Count)> added, EntryMergeMap merges)
    {
        var pairs = new List<(ReadingSignature, ReadingSignature, long)>();
        foreach (var old in retired.Values.OrderBy(item => item.Signature.Id, StringComparer.Ordinal).ToArray())
        {
            var renamed = merges.Remap(old.Signature);
            if (ReferenceEquals(renamed, old.Signature) || !added.TryGetValue(renamed.Id, out var target)) continue;
            var take = Math.Min(old.Count, target.Count);
            Take(before, old.Signature.Id, take);
            before[renamed.Id] = (target.Signature, (before.TryGetValue(renamed.Id, out var present) ? present.Count : 0) + take);
            Take(added, renamed.Id, take);
            pairs.Add((old.Signature, target.Signature, take));
        }
        return pairs;
    }

    /// <summary>Adds the new-competing-parse class to each approved word that gained an unapproved Reading.</summary>
    /// <param name="forms">The computed deltas.</param>
    /// <param name="goldWords">The approved (gold) words.</param>
    /// <param name="comparer">How a word is matched against <paramref name="goldWords"/>.</param>
    public static IReadOnlyList<ReadingDeltaForm> MarkCompetingParses(IReadOnlyList<ReadingDeltaForm> forms,
        IReadOnlyCollection<string> goldWords, StringComparer comparer)
    {
        ArgumentNullException.ThrowIfNull(forms);
        ArgumentNullException.ThrowIfNull(goldWords);
        var folded = goldWords.Select(word => Dispositions.WordTypeKey.Of(word)).ToHashSet(comparer);
        return [.. forms.Select(form => folded.Contains(Dispositions.WordTypeKey.Of(form.Word)) &&
            CompetingParse.Gains(form)
            ? form with { Classes = new HashSet<string>(form.Classes, StringComparer.Ordinal) { ReadingDeltaClasses.NewCompetingParse } }
            : form)];
    }

    // Pairs a retired copy with an added one that keeps every sense it had, one to one, removing them from both.
    private static List<(ReadingSignature Before, ReadingSignature After, long Count)> PairSenseChanges(
        Dictionary<string, (ReadingSignature Signature, long Count)> retired,
        Dictionary<string, (ReadingSignature Signature, long Count)> added)
    {
        var pairs = new List<(ReadingSignature, ReadingSignature, long)>();
        foreach (var old in retired.Values.OrderBy(item => item.Signature.Id, StringComparer.Ordinal).ToArray())
        {
            var left = old.Count;
            var key = old.Signature.SenseFree().Id;
            foreach (var candidate in added.Values.Where(item => item.Signature.SenseFree().Id == key &&
                    SensesKept(old.Signature, item.Signature))
                .OrderBy(item => item.Signature.Id, StringComparer.Ordinal).ToArray())
            {
                if (left == 0) break;
                var take = Math.Min(left, candidate.Count);
                left -= take;
                pairs.Add((old.Signature, candidate.Signature, take));
                Take(added, candidate.Signature.Id, take);
            }
            Take(retired, old.Signature.Id, old.Count - left);
        }
        return pairs;
    }

    // Each sense the before side resolves or lists is still resolved or listed after.
    internal static bool SensesKept(ReadingSignature before, ReadingSignature after)
    {
        if (before.SenseFree() != after.SenseFree()) return false;
        for (var index = 0; index < before.Morphemes.Length; index++)
        {
            var kept = after.Morphemes[index];
            var listed = before.Morphemes[index].SenseId is { } sense ? [sense] : before.Morphemes[index].SenseCandidates;
            if (listed.Any(item => kept.SenseId != item && !kept.SenseCandidates.Contains(item, StringComparer.Ordinal))) return false;
        }
        return true;
    }

    private static void Take(Dictionary<string, (ReadingSignature Signature, long Count)> readings, string id, long count)
    {
        if (count == 0) return;
        var remaining = readings[id].Count - count;
        if (remaining > 0) readings[id] = (readings[id].Signature, remaining);
        else readings.Remove(id);
    }

    private static Dictionary<string, IReadOnlyList<string>> RepeatsOf(IEnumerable<ReadingCopy> readings) => readings
        .Where(reading => reading.Repeats is not null).GroupBy(reading => reading.Id, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => (IReadOnlyList<string>)[.. group.SelectMany(reading => reading.Repeats!)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)], StringComparer.Ordinal);

    private static Dictionary<string, (ReadingSignature Signature, long Count)> Tally(IEnumerable<ReadingCopy> readings)
    {
        var tally = new Dictionary<string, (ReadingSignature Signature, long Count)>(StringComparer.Ordinal);
        foreach (var reading in readings)
            tally[reading.Id] = (reading.Signature, tally.TryGetValue(reading.Id, out var found) ? found.Count + 1 : 1);
        return tally;
    }

    private static Dictionary<string, (ReadingSignature Signature, long Count)> Minus(
        Dictionary<string, (ReadingSignature Signature, long Count)> left,
        Dictionary<string, (ReadingSignature Signature, long Count)> right)
    {
        var result = new Dictionary<string, (ReadingSignature Signature, long Count)>(StringComparer.Ordinal);
        foreach (var (id, item) in left)
        {
            var remaining = item.Count - (right.TryGetValue(id, out var other) ? other.Count : 0);
            if (remaining > 0) result[id] = (item.Signature, remaining);
        }
        return result;
    }

    private static IReadOnlyList<(ReadingSignature Signature, long Count)> Ordered(
        Dictionary<string, (ReadingSignature Signature, long Count)> readings) =>
        [.. readings.Values.OrderBy(item => ReadingManifestFormat.Key(item.Signature), StringComparer.Ordinal)];
}
