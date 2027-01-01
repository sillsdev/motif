using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>Plain invocation header fields checked for Assessment reuse eligibility.</summary>
internal sealed record ReuseInvocationFacts(
    string? ExecutableBytesSha256, string? ExecutableVersion,
    GrammarExportFormat? GrammarExportFormat, string? ApprovedExpectationsSha256,
    ParserWorkLimit? PerWordParserWorkLimit, int? PerWordTimeoutMs,
    bool IsUnboundedStoppedWordRetry, ParserWorkLimit? SecondPassWorkLimit)
{
    internal static ReuseInvocationFacts Of(BatchInvocationEvidence invocation) => new(
        invocation.ExecutableBytesSha256,
        invocation.ExecutableVersion,
        invocation.GrammarExportFormat,
        invocation.ApprovedExpectationsSha256,
        invocation.PerWordParserWorkLimit,
        invocation.PerWordTimeoutMs,
        invocation.StoppedWordRetry is { SecondPassWorkLimit: null },
        invocation.SecondPassWorkLimit);
}

/// <summary>
/// Whether stored parses stand in for parsing again. Before-side reuse and a repeated Trial's After side share these
/// rules, so one side never takes a word the other would refuse.
/// </summary>
internal static class StoredParseRules
{
    internal static bool SecondPassAgrees(ParserWorkLimit? storedSecondPass, TrialLimits? requestedSecondPass) =>
        storedSecondPass is not { } stored || requestedSecondPass?.PerWordParserWorkLimit == stored;

    internal static string? HeaderRefusal(
        ReuseInvocationFacts? invocation,
        string expectedParserHash,
        string expectedParserVersion,
        GrammarExportFormat? expectedExportFormat,
        IReadOnlyList<AssessmentKind> collect,
        TrialLimits limits,
        string? expectedApprovedExpectationsSha256,
        IReadOnlyList<string>? selectionWords = null,
        string? selectionSha256 = null,
        bool selectionHashMatchesStoredWords = true,
        IReadOnlyList<string>? expectedSelectionWords = null,
        string? expectedSelectionSha256 = null,
        bool wordByWord = false)
    {
        if (invocation is null) return "has no recorded invocation";
        if (invocation.ExecutableBytesSha256 != expectedParserHash || invocation.ExecutableVersion != expectedParserVersion)
            return EffectiveParserKey.FromDigest(expectedParserHash, false).Compare(invocation.ExecutableBytesSha256).Kind ==
                ParserFreshnessKind.SettingOnlyChanged
                ? "was made before " + ListedStemGuesses.ChangedReason
                : "was parsed by a different parser";
        if (invocation.GrammarExportFormat is null || invocation.GrammarExportFormat != expectedExportFormat)
            return "used a different grammar export format";
        if (invocation.PerWordParserWorkLimit != limits.PerWordParserWorkLimit)
            return "used a different parser work limit";
        var current = Milliseconds(limits.PerWordLimit);
        // A caller that asks WordServes about each word takes a longer-limit run's quick words.
        if (!ParserTimeLimitRule.StoredServes(invocation.PerWordTimeoutMs, current, []) &&
            !(wordByWord && ParserTimeLimitRule.Shortens(invocation.PerWordTimeoutMs, current)))
            return $"used a per-word time limit of {invocation.PerWordTimeoutMs?.ToString() ?? "none"} ms, which is not " +
                $"within the current {(limits.PerWordLimit is { } limit ? (int)limit.TotalMilliseconds + " ms" : "none")}";
        // A limit keeps out every word while another list can serve in part; another list has its own approvals digest.
        if (expectedSelectionWords is not null && (!selectionHashMatchesStoredWords ||
            selectionSha256 != expectedSelectionSha256 ||
            selectionWords is null ||
            !selectionWords.SequenceEqual(expectedSelectionWords, StringComparer.Ordinal)))
            return "covers a different word list";
        if (expectedApprovedExpectationsSha256 is not null && collect.Contains(AssessmentKind.Correctness) &&
            invocation.ApprovedExpectationsSha256 != expectedApprovedExpectationsSha256)
            return "used different approved expectations";
        return null;
    }

    private static int? Milliseconds(TimeSpan? limit) => limit is { } value ? (int)value.TotalMilliseconds : null;

    /// <summary>Whether one settled word of a stored run answers under these limits, whatever the run's other words did.</summary>
    internal static bool WordServes(BatchInvocationEvidence run, TrialLimits limits, int? elapsedMs, long? parserWork)
    {
        if (!ParserTimeLimitRule.WordFits(run.PerWordTimeoutMs, Milliseconds(limits.PerWordLimit), elapsedMs))
            return false;
        // A word the first pass settled owes nothing to the second pass's limits.
        if (run.SettledByFirstPass(elapsedMs, parserWork)) return true;
        // Any other may owe its answer to the second pass's work limit, its longer time limit, or both.
        if (run.SecondPassWorkLimit is not null)
            return SecondPassAgrees(run.SecondPassWorkLimit, limits.SecondPass) &&
                (run.SecondPassTimeLimitMs is not { } time || ParserTimeLimitRule.StoredServes(time == 0 ? null : time,
                    limits.SecondPass?.PerWordLimit is { } second ? (int)second.TotalMilliseconds : null, []));
        // A time retry allowed some words longer than the limit, so only words inside it are known to settle again.
        return run.StoppedWordRetry is not { SecondPassWorkLimit: null } ||
            elapsedMs is { } elapsed && elapsed <= run.PerWordTimeoutMs;
    }
}
