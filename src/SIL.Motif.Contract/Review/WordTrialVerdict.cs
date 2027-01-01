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
        Func<ReadingPatternCover?>? pattern = null, bool beforeRejected = false) =>
        WordComparisonEngine.CompareCase(new WordComparisonInput(item, rules, lost, pattern, beforeRejected)).Verdict;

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
}
