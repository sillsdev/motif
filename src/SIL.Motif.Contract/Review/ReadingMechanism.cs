using SIL.Motif.Contract.HandAnalysis;

namespace SIL.Motif.Contract.Review;

/// <summary>
/// The mechanism classes a manifest row carries: why a Reading was retired or added, read from the retired and added
/// Readings of one form. FieldWorks names the parts, not the changes: its parser files a Reading as a WfiAnalysis whose
/// ordered morph bundles must match in count and, bundle by bundle, in form, MSA and inflection type
/// (FieldWorks Src/LexText/ParserCore/ParseResult.cs:109-134, ParseFiler.cs:263-300), so the classes here name which of
/// those parts moved.
/// </summary>
public static class ReadingMechanisms
{
    /// <summary>One or more morphemes of the retired Reading are gone from the added one, which keeps the rest unchanged.</summary>
    public const string GhostCollapse = "ghost-collapse";

    /// <summary>Same segmentation and entries, a different MSA on at least one morpheme.</summary>
    public const string MsaRetarget = "msa-retarget";

    /// <summary>The morphemes belong to different entries, or the segmentation changed in a way that is not a collapse.</summary>
    public const string Reanalysis = "reanalysis";

    /// <summary>Same entries and MSAs, a different allomorph (form) on at least one morpheme.</summary>
    public const string AllomorphChange = "allomorph-change";

    /// <summary>Same entries, MSAs and allomorphs, a different inflection type on at least one morpheme.</summary>
    public const string InflectionTypeChange = "inflection-type-change";

    /// <summary>
    /// Once every id the Proposal's entry merges recorded is renamed to its survivor, the retired Reading differs from the
    /// added one only in sense: the merge moved the retired entry's senses onto the survivor's MSA, so the added Reading
    /// lists them beside the survivor's own. Sense resolution really changed, so the row is kept; a difference in
    /// features, MSA or allomorph is not this class.
    /// </summary>
    public const string EntryMerge = "entry-merge";

    /// <summary>The row fits no class above; it is never guessed.</summary>
    public const string Unclassified = "unclassified";

    /// <summary>Every class, in the order a summary lists them.</summary>
    public static readonly IReadOnlyList<string> All =
        [GhostCollapse, MsaRetarget, Reanalysis, AllomorphChange, InflectionTypeChange, EntryMerge, Unclassified];

    /// <summary>
    /// Alert display only, never written to a manifest: the Reading and its counterpart name the same entries, MSAs, allomorphs and
    /// inflection types, and only the senses they resolve to differ.
    /// </summary>
    public const string SenseChange = "sense-change";

    /// <summary>Alert display only: the same entries, MSAs, allomorphs, inflection types and senses; only feature values or a derivation differ.</summary>
    public const string FeaturesChanged = "features-changed";

    /// <summary>
    /// The class an Alert shows for a Reading: <see cref="Classify"/>'s class, except that an <see cref="Unclassified"/> row whose
    /// counterpart differs only in senses or in feature values or derivation reads <see cref="SenseChange"/> or
    /// <see cref="FeaturesChanged"/>. The manifest keeps the plain class, so its bytes and digests do not move.
    /// </summary>
    /// <param name="mechanism">The row's class from <see cref="ClassifyWithChange"/>.</param>
    /// <param name="reading">The Reading the Alert is about.</param>
    /// <param name="other">The other side's Readings of the same form.</param>
    public static string ForAlert(string mechanism, ReadingSignature reading, IReadOnlyList<ReadingSignature> other)
    {
        if (mechanism != Unclassified) return mechanism;
        foreach (var candidate in other)
        {
            if (candidate.Morphemes.Length != reading.Morphemes.Length || candidate.Id == reading.Id) continue;
            if (!reading.Morphemes.Zip(candidate.Morphemes).All(pair => Same(pair.First, pair.Second))) continue;
            return reading.Morphemes.Zip(candidate.Morphemes).Any(pair => pair.First.SenseId != pair.Second.SenseId ||
                pair.First.SenseStatus != pair.Second.SenseStatus || !pair.First.SenseCandidates.SequenceEqual(pair.Second.SenseCandidates))
                ? SenseChange : FeaturesChanged;
        }
        return Unclassified;
    }

    /// <summary>Classifies a retired Reading against the added Reading it was swapped for.</summary>
    /// <param name="retired">The Reading that stopped parsing.</param>
    /// <param name="added">The Reading that started parsing.</param>
    /// <returns>One of <see cref="All"/>.</returns>
    /// <param name="merges">The entries the Proposal merges away; null for none.</param>
    public static string Classify(ReadingSignature retired, ReadingSignature added, EntryMergeMap? merges = null)
    {
        ArgumentNullException.ThrowIfNull(retired);
        ArgumentNullException.ThrowIfNull(added);
        merges ??= EntryMergeMap.Empty;
        var before = retired.Morphemes;
        var after = added.Morphemes;
        if (before.Length == after.Length)
        {
            if (EntryMergeReadings.ExplainedByMerge(retired, added, merges)) return EntryMerge;
            before = merges.Remap(retired).Morphemes;
            if (before.Zip(after).Any(pair => pair.First.EntryId != pair.Second.EntryId)) return Reanalysis;
            if (before.Zip(after).Any(pair => pair.First.MsaId != pair.Second.MsaId)) return MsaRetarget;
            if (before.Zip(after).Any(pair => pair.First.AllomorphId != pair.Second.AllomorphId)) return AllomorphChange;
            if (before.Zip(after).Any(pair => pair.First.InflectionTypeId != pair.Second.InflectionTypeId)) return InflectionTypeChange;
            return Unclassified;
        }
        if (IsSubsequence(after, before)) return GhostCollapse;
        if (IsSubsequence(before, after)) return Unclassified;
        return Reanalysis;
    }

    /// <summary>Classifies each Reading of one side against the closest Reading of the other side.</summary>
    /// <param name="side">The Readings to classify.</param>
    /// <param name="other">The other side's Readings of the same form.</param>
    /// <param name="sideIsRetired">Whether <paramref name="side"/> is the retired one.</param>
    /// <param name="merges">The entries the Proposal merges away; null for none.</param>
    /// <returns>A class for each Reading of <paramref name="side"/>, in order; unclassified when the other side is empty.</returns>
    public static IReadOnlyList<string> ClassifyAgainst(IReadOnlyList<ReadingSignature> side,
        IReadOnlyList<ReadingSignature> other, bool sideIsRetired, EntryMergeMap? merges = null) =>
        [.. ClassifyWithChange(side, other, sideIsRetired, merges).Select(item => item.Mechanism)];

    /// <summary>
    /// Classifies like <see cref="ClassifyAgainst"/> and, for an <see cref="EntryMerge"/> row, names the senses the added
    /// Reading now lists.
    /// </summary>
    public static IReadOnlyList<(string Mechanism, string? Change)> ClassifyWithChange(IReadOnlyList<ReadingSignature> side,
        IReadOnlyList<ReadingSignature> other, bool sideIsRetired, EntryMergeMap? merges = null)
    {
        merges ??= EntryMergeMap.Empty;
        return [.. side.Select(reading => other
            .Select(candidate => (Mechanism: sideIsRetired ? Classify(reading, candidate, merges) : Classify(candidate, reading, merges),
                Distance: sideIsRetired ? Differences(reading, candidate, merges) : Differences(candidate, reading, merges),
                Change: sideIsRetired ? EntryMergeReadings.SenseChange(reading, candidate)
                    : EntryMergeReadings.SenseChange(candidate, reading)))
            .OrderBy(item => item.Distance).ThenBy(item => item.Mechanism == Unclassified).ThenBy(item => Array.IndexOf([.. All], item.Mechanism))
            .Select(item => (item.Mechanism, item.Mechanism == EntryMerge ? item.Change : null))
            .DefaultIfEmpty((Unclassified, null)).First())];
    }

    private static int Differences(ReadingSignature retired, ReadingSignature added, EntryMergeMap merges)
    {
        var left = merges.Remap(retired);
        return Math.Abs(left.Morphemes.Length - added.Morphemes.Length) * 4 + left.Morphemes.Zip(added.Morphemes)
            .Count(pair => pair.First.EntryId != pair.Second.EntryId || pair.First.MsaId != pair.Second.MsaId ||
                pair.First.AllomorphId != pair.Second.AllomorphId || pair.First.InflectionTypeId != pair.Second.InflectionTypeId);
    }

    // Whether the shorter Reading is the longer one with morphemes removed.
    private static bool IsSubsequence(System.Collections.Immutable.ImmutableArray<ReadingMorpheme> shorter,
        System.Collections.Immutable.ImmutableArray<ReadingMorpheme> longer)
    {
        var next = 0;
        foreach (var morpheme in longer)
            if (next < shorter.Length && Same(shorter[next], morpheme)) next++;
        return next == shorter.Length;
    }

    private static bool Same(ReadingMorpheme left, ReadingMorpheme right) =>
        left.EntryId == right.EntryId && left.MsaId == right.MsaId && left.AllomorphId == right.AllomorphId &&
        left.InflectionTypeId == right.InflectionTypeId;
}
