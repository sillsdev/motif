using System.Text.Json.Serialization;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.HandAnalysis;

namespace SIL.Motif.Contract.Review;

/// <summary>One word of one writing system, its spelling normalised and its case kept.</summary>
public readonly record struct TrialWordKey(string WritingSystemId, string Word)
{
    /// <summary>The form two spellings of a word share.</summary>
    public static string Spelling(string word) => word.Normalize(System.Text.NormalizationForm.FormC);

    /// <summary>The key of <paramref name="word"/> as written in <paramref name="writingSystemId"/>.</summary>
    public static TrialWordKey Of(string? writingSystemId, string word) => new(writingSystemId ?? "", Spelling(word));
}

/// <summary>What the Readings a word gained mean for the gate.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<SecondReading>))]
public enum SecondReading
{
    /// <summary>Nothing to hold.</summary>
    [JsonStringEnumMemberName("none")] None,
    /// <summary>An approved or gold word gained a Reading nobody approved.</summary>
    [JsonStringEnumMemberName("held-approved")] HeldApproved,
    /// <summary>Another word that parsed before gained more Readings.</summary>
    [JsonStringEnumMemberName("doubled")] Doubled,
    /// <summary>A Reading without an exact identity leaves the question open.</summary>
    [JsonStringEnumMemberName("undecided")] Undecided,
    /// <summary>A hold that an accepting Guide pattern excuses.</summary>
    [JsonStringEnumMemberName("pattern-excused")] PatternExcused,
    /// <summary>Every new second reading carries the parser's mark that it splits a listed word.</summary>
    [JsonStringEnumMemberName("split-listed")] SplitListed,
}

/// <summary>What one Trial's declarations and change bring to judging a word.</summary>
/// <param name="Merges">The merges the change makes; a Reading carried into a merged entry is not lost.</param>
/// <param name="DeclaredSets">The word sets the gate names.</param>
/// <param name="DeclaredCapped">The words expected to stop on a parser budget, each as <see cref="TrialWordKey.Spelling"/> gives it.</param>
public sealed record WordRules(EntryMergeMap Merges, IReadOnlySet<string>? DeclaredSets, IReadOnlySet<string> DeclaredCapped);

/// <summary>One Reading an approved or gold word had and lost, with the signed Readings of both sides.</summary>
public sealed record LostReading(ReadingSignature Lost, bool Approved, IReadOnlyList<ReadingSignature> Before,
    IReadOnlyList<ReadingSignature> Remaining);

/// <summary>What the gate makes of one judged case.</summary>
/// <param name="Key">The word judged.</param>
/// <param name="SecondReading">What any Reading it gained means.</param>
/// <param name="Pattern">The pattern that excused it, when one did.</param>
/// <param name="LostParse">Whether the word lost its parse.</param>
/// <param name="LostReadings">The Readings it lost while keeping others.</param>
/// <param name="ExpectedCapped">For a declared word stopped after on a parser budget, how it stood before; else null.</param>
/// <param name="BlockingStop">Whether a word that had a Reading or finished before did not finish after, and nothing excuses it.</param>
public sealed record WordVerdict(TrialWordKey Key, SecondReading SecondReading, ReadingPatternCover? Pattern,
    bool LostParse, IReadOnlyList<LostReading> LostReadings, string? ExpectedCapped, bool BlockingStop);

/// <summary>The rules that judge one word of a Trial. They read only what they are given.</summary>
public static class WordTrialVerdict
{
    /// <summary>The stop reason a word that hit the parser work limit carries.</summary>
    public const string WorkLimitReason = "work-limit";

    /// <summary>The stop reason a word that hit the parser memory limit carries.</summary>
    public const string MemoryLimitReason = "memory-limit";

    /// <summary>The stop reason a word stopped at the parser's compound depth carries.</summary>
    public const string CompoundDepthReason = Responses.ParseEnding.Depth;

    /// <summary>An expected-capped word that was also capped before.</summary>
    public const string CappedBeforeToo = "capped before too";

    /// <summary>An expected-capped word that parsed before.</summary>
    public const string ParsedBefore = "parsed before";

    /// <summary>An expected-capped word that had no parse before.</summary>
    public const string NoParseBefore = "no parse before";

    /// <summary>Judges one case.</summary>
    /// <param name="item">The case.</param>
    /// <param name="rules">What the Trial declares and changes.</param>
    /// <param name="lost">What each side gives to judge lost Readings by; null judges the case's own Readings.</param>
    /// <param name="pattern">Asked only about a word that would be held; an accepting pattern excuses it.</param>
    /// <param name="beforeRejected">Whether the phoneme inventory rejected the word as written before the change; a full loss is then named by its lowercase form.</param>
    public static WordVerdict Decide(ReviewCaseDelta item, WordRules rules,
        (IReadOnlyList<ReadingRow>? Before, IReadOnlyList<ReadingRow>? After)? lost = null,
        Func<ReadingPatternCover?>? pattern = null, bool beforeRejected = false)
    {
        var second = (Result: SecondReading.None, Pattern: (ReadingPatternCover?)null);
        if (item.Before.Completion == Completion.Complete && item.After.Completion == Completion.Complete &&
            item.Readings is { } readings)
            second = JudgeSecondReading(item, readings, rules.DeclaredSets, pattern);
        if (lost is null && item.Before.Completion == Completion.Complete && item.After.Completion == Completion.Complete &&
            item.Readings is { } rows)
        {
            var now = rows.Where(row => row.Side == Side.After).ToArray();
            lost = (rows.Where(row => row.Side == Side.Before).ToArray(), now.Length > 0 ? now : null);
        }
        var lostParse = item.NewNoParse;
        IReadOnlyList<LostReading> lostReadings = [];
        if (lost is ({ Count: > 0 } before, { } after))
        {
            var approved = ApprovedIds(item);
            // A lost Reading holds for every approved or gold word, whether or not the gate names its set.
            if (approved.Count > 0 || item.Memberships.Any(member => CompetingParse.IsGoldRole(member.Role)))
            {
                // No Reading left is a lost word; a rejected word is named by its lowercase form.
                if (after.Count > 0) lostReadings = LostFrom([.. before], [.. after], approved, rules.Merges);
                else if (!beforeRejected && item.Before.Completion == Completion.Complete) lostParse = true;
            }
        }
        var key = TrialWordKey.Of(item.WritingSystemId, item.Word);
        // A lowercase form that gave Readings is a finished parse of a word rejected as written.
        var finishedBefore = item.Before.Parsed == true || item.Before.Completion == Completion.Complete ||
            lost is ({ Count: > 0 }, _);
        // Inventory rejection sets Parsed == false with Stopped or Unavailable, not an unfinished search.
        var stoppedAfter = item.After.Completion is Completion.Stopped or Completion.Unavailable && item.After.Parsed != false;
        var expected = ExpectsCapped(item, rules.DeclaredCapped)
            ? CappedOnly(item.Before) ? CappedBeforeToo : item.Before.Parsed == true ? ParsedBefore : NoParseBefore
            : null;
        return new(key, second.Result, second.Pattern, lostParse, lostReadings, expected,
            expected is null && finishedBefore && !item.NewNoParse && !item.NewlyRejectedNegative && stoppedAfter);
    }

    /// <summary>Whether the word was declared expected-capped and its After parse stopped on a parser budget alone.</summary>
    public static bool ExpectsCapped(ReviewCaseDelta item, IReadOnlySet<string> declaredCapped) =>
        declaredCapped.Contains(TrialWordKey.Spelling(item.Word)) && CappedOnly(item.After);

    /// <summary>Whether the word was declared expected-capped and every unmeasured side stopped on a parser budget alone.</summary>
    public static bool ExcusesIncomplete(ReviewCaseDelta item, IReadOnlySet<string> declaredCapped, bool beforeRejected) =>
        declaredCapped.Contains(TrialWordKey.Spelling(item.Word)) &&
        (beforeRejected || Finished(item.Before)) && Finished(item.After);

    /// <summary>Whether an approval or a gold set says the word should parse.</summary>
    public static bool MeantToParse(ReviewCaseDelta item) => MeantToParse(item.Memberships, item.Assertions);

    /// <inheritdoc cref="MeantToParse(ReviewCaseDelta)"/>
    public static bool MeantToParse(IReadOnlyList<ReviewMembership> memberships,
        IReadOnlyList<ReviewAssertion> assertions) => memberships.All(member => member.Role != "negative") &&
        (assertions.Any(assertion => assertion.Approved && !assertion.WholeWordNegative) ||
         memberships.Any(member => CompetingParse.IsGoldRole(member.Role)));

    private static bool CappedOnly(ReviewCaseSideFacts facts) =>
        facts.Completion == Completion.Stopped && facts.StopReasons.Count > 0 &&
        facts.StopReasons.All(reason => reason is WorkLimitReason or MemoryLimitReason or CompoundDepthReason);

    private static bool Finished(ReviewCaseSideFacts side) => side.Completion == Completion.Complete || CappedOnly(side);

    private static HashSet<string> ApprovedIds(ReviewCaseDelta item) =>
        item.Assertions.Where(assertion => assertion.Eligible && assertion.Approved && !assertion.WholeWordNegative)
            .Select(assertion => assertion.Id).ToHashSet(StringComparer.Ordinal);

    private static (SecondReading Result, ReadingPatternCover? Pattern) JudgeSecondReading(ReviewCaseDelta item,
        IReadOnlyList<ReadingRow> readings, IReadOnlySet<string>? declaredSets, Func<ReadingPatternCover?>? pattern)
    {
        var approved = ApprovedIds(item);
        // An approved word, or one of a declared gold set, is judged as approved; any other only for a doubled reading.
        var outside = approved.Count == 0 &&
            !item.Memberships.Any(member => declaredSets?.Contains(member.SetId) == true && CompetingParse.IsGoldRole(member.Role));
        bool Unapproved(ReadingRow reading) => !reading.ExpectationIds.Any(approved.Contains);
        var before = readings.Where(reading => reading.Side == Side.Before).ToArray();
        var after = readings.Where(reading => reading.Side == Side.After).ToArray();

        var exactBefore = before.Where(HasExactIdentity).DistinctBy(reading => reading.IdentityDigest).ToArray();
        var exactAfter = after.Where(HasExactIdentity).DistinctBy(reading => reading.IdentityDigest).ToArray();
        // Same ordered morphology as a signed observation: a duplicate.
        var novelUnsignedBefore = DistinctMorphology(before.Where(reading => !HasExactIdentity(reading) &&
            !exactBefore.Any(exact => SameMorphology(exact, reading))));
        var novelUnsignedAfter = DistinctMorphology(after.Where(reading => !HasExactIdentity(reading) &&
            !exactAfter.Any(exact => SameMorphology(exact, reading))));
        bool AllAddedSplit()
        {
            var beforeIds = exactBefore.Select(old => old.IdentityDigest).ToHashSet(StringComparer.Ordinal);
            var addedExact = exactAfter.Where(now => !beforeIds.Contains(now.IdentityDigest)).ToArray();
            var addedTotal = addedExact.Length + novelUnsignedAfter.Length;
            return addedTotal > 0 &&
                addedExact.All(reading => !string.IsNullOrWhiteSpace(reading.SplitOfListedEntry)) &&
                novelUnsignedAfter.All(reading => !string.IsNullOrWhiteSpace(reading.SplitOfListedEntry));
        }
        (SecondReading, ReadingPatternCover?) Hold(SecondReading held) =>
            pattern?.Invoke() is { Accepts: true } found ? (SecondReading.PatternExcused, (ReadingPatternCover?)found)
            : AllAddedSplit() ? (SecondReading.SplitListed, null)
            : (held, null);
        var unapprovedBefore = exactBefore.Count(Unapproved);
        var unapprovedAfter = exactAfter.Count(Unapproved);
        // An unsigned Reading may or may not be a new identity, so it widens the count it sits in.
        var mostBefore = unapprovedBefore + novelUnsignedBefore.Count(Unapproved);
        var mostAfter = unapprovedAfter + novelUnsignedAfter.Count(Unapproved);
        var morePossible = exactAfter.Length + novelUnsignedAfter.Length > exactBefore.Length + novelUnsignedBefore.Length;
        // Doubled: parsed before and keeps every Reading (including pure sense-only widenings).
        var keepsAll = before.Length > 0 && novelUnsignedBefore.Length == 0 &&
            exactBefore.All(old => exactAfter.Any(now => ReadingKept(old, now)));
        if (outside)
        {
            if (keepsAll && morePossible && CompetingParse.Gains(mostBefore, mostAfter)) return Hold(SecondReading.Doubled);
            if (before.Length > 0 && novelUnsignedBefore.Length == 0 && novelUnsignedAfter.Length == 0 &&
                morePossible && CompetingParse.Gains(mostBefore, mostAfter)) return Hold(SecondReading.Doubled);
            if (before.Length > 0 && novelUnsignedBefore.Length > 0 && morePossible && CompetingParse.Gains(unapprovedBefore, mostAfter))
                return (SecondReading.Undecided, null);
        }
        else if (keepsAll && CompetingParse.Gains(mostBefore, unapprovedAfter) && exactAfter.Length > exactBefore.Length)
            return Hold(SecondReading.HeldApproved);
        else if (before.Length > 0 && morePossible && CompetingParse.Gains(unapprovedBefore, mostAfter))
            return novelUnsignedBefore.Length == 0 && novelUnsignedAfter.Length == 0
                ? Hold(SecondReading.HeldApproved) : (SecondReading.Undecided, null);
        return (SecondReading.None, null);
    }

    private static List<LostReading> LostFrom(ReadingRow[] before, ReadingRow[] after, IReadOnlySet<string> approved,
        EntryMergeMap merges)
    {
        static ReadingSignature[] Signed(ReadingRow[] rows) =>
            [.. rows.Where(reading => HasExactIdentity(reading) && reading.Signature is not null).Select(reading => reading.Signature!)];
        var old = Signed(before);
        var remaining = Signed(after);
        var result = new List<LostReading>();
        foreach (var lost in LostReadingPairing.Unpaired(old, remaining, merges))
        {
            var rows = before.Where(reading => reading.Signature?.Id == lost.Id).ToArray();
            // The same morphemes under new feature values are the same reading.
            if (after.Any(now => now.Signature is { } signature && before.All(row => row.Signature?.Id != signature.Id) &&
                    rows.Any(row => SameMorphemesIgnoringFeatures(row, now))))
                continue;
            // An unsigned reading with the same morphology may be this one; the report says identity is incomplete.
            if (!after.Any(now => !HasExactIdentity(now) && rows.Any(row => SameMorphology(row, now))))
                result.Add(new(lost, rows.Any(row => row.ExpectationIds.Any(approved.Contains)), old, remaining));
        }
        return result;
    }

    private static ReadingRow[] DistinctMorphology(IEnumerable<ReadingRow> readings)
    {
        var result = new List<ReadingRow>();
        foreach (var reading in readings)
            if (!result.Any(kept => SameMorphology(kept, reading))) result.Add(reading);
        return [.. result];
    }

    private static bool HasExactIdentity(ReadingRow reading) => reading.IdentityState == IdentityState.Exact;

    // Authoritative morph IDs can rule out equality when a Reading lacks a signature.
    private static bool SameMorphology(ReadingRow left, ReadingRow right) =>
        left.Morphs.Count == right.Morphs.Count && left.Morphs.Zip(right.Morphs).All(pair =>
            pair.First.Form == pair.Second.Form &&
            Guid.Parse(pair.First.FormId!) == Guid.Parse(pair.Second.FormId!) &&
            Guid.Parse(pair.First.MsaId!) == Guid.Parse(pair.Second.MsaId!) &&
            pair.First.InflTypeIds.Select(Guid.Parse).SequenceEqual(pair.Second.InflTypeIds.Select(Guid.Parse)));

    private static bool ReadingKept(ReadingRow old, ReadingRow now) =>
        now.IdentityDigest == old.IdentityDigest ||
        (old.Signature is { } before && now.Signature is { } after &&
            ReadingDeltaBuilder.SensesKept(before, after));

    private static bool MorphemeSensesKept(ReadingMorpheme before, ReadingMorpheme after)
    {
        var listed = before.SenseId is { } sense ? [sense] : before.SenseCandidates;
        return listed.All(item => after.SenseId == item || after.SenseCandidates.Contains(item, StringComparer.Ordinal));
    }

    private static bool SameMorphemesIgnoringFeatures(ReadingRow left, ReadingRow right)
    {
        if (left.Signature is not { } a || right.Signature is not { } b) return false;
        if (a.Morphemes.Length != b.Morphemes.Length) return false;
        for (var i = 0; i < a.Morphemes.Length; i++)
        {
            var lm = a.Morphemes[i];
            var rm = b.Morphemes[i];
            if (lm.EntryId != rm.EntryId || !MorphemeSensesKept(lm, rm) ||
                lm.MsaId != rm.MsaId || lm.AllomorphId != rm.AllomorphId ||
                lm.InflectionTypeId != rm.InflectionTypeId || lm.IsStem != rm.IsStem ||
                lm.Derivation != rm.Derivation)
                return false;
        }
        return true;
    }
}
