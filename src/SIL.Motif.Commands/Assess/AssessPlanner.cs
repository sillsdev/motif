using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Worker.Runtime.Review;

namespace SIL.Motif.Commands.Assess;

/// <summary>The execution path an Assess run takes after planning reuse, limits, and word budget.</summary>
internal enum AssessExecutionMode
{
    /// <summary>One stored Assessment serves every requested word exactly; nothing is parsed or saved.</summary>
    FullReuse,

    /// <summary>One or more stored Assessments serve every requested word; nothing is parsed or saved.</summary>
    ServedOnlyReuse,

    /// <summary>A limited run whose selected words are all served free; nothing is parsed, saved, or carried.</summary>
    ServedOnlyLimited,

    /// <summary>Some selected words are served free and only the unserved residual words are dispatched to the parser.</summary>
    PartialReuseAndParse,

    /// <summary>No prior evidence serves any selected word; every active word is dispatched to the parser.</summary>
    FreshParse,
}

/// <summary>Plain header facts for an earlier measurement consulted for wall-clock safety-net adoption.</summary>
internal sealed record SafetyNetCandidate(
    string AssessmentId, bool IsBound, bool SameBaseline, string Assessor, string SavedUtc,
    IReadOnlyList<AssessmentKind> Collect, string? ExecutableBytesSha256,
    ParserWorkLimit? PerWordParserWorkLimit, int? PerWordTimeoutMs, bool IsUnboundedStoppedWordRetry);

/// <summary>Plain inputs for resolving an Assess run's effective parser work limit and wall-clock safety net.</summary>
internal sealed record AssessLimitInput(
    TrialLimits? FrozenLimits, int? ExplicitPerWordLimitMs,
    ParserWorkLimit? RequestParserWorkLimit, ParserWorkLimit? SelectionParserWorkLimit,
    SelectionParsingLimits? DefaultLimits, ParserWorkLimit ConfiguredParserWorkLimit,
    ParserAttemptRate ParseRate, bool HasBaseline, IReadOnlyList<AssessmentKind> Collect,
    string? ExpectedParserHash, string ExpectedAssessor,
    IReadOnlyList<SafetyNetCandidate> SafetyNetCandidates);

/// <summary>Effective limits for an Assess run and where its wall-clock safety net came from.</summary>
internal sealed record AssessLimitPlan(TrialLimits Limits, string? SafetyNetDetail, string Source)
{
    /// <summary>Whether the caller or the saved Selection set the per-word time limit.</summary>
    public bool ExplicitTime { get; init; }
}

/// <summary>Plain outcome of adopting a wall-clock safety net from earlier measurements.</summary>
internal sealed record SafetyNetAdoption(TrialLimits Limits, string? Detail);

/// <summary>Plain outcome of resolving an Assess run's requested and configured Assessment kinds.</summary>
internal sealed record CollectResolution(
    IReadOnlyList<AssessmentKind>? Collect, string? RefusalCode = null,
    string? RefusalMessage = null, string? RefusalKind = null);

/// <summary>Plain tier inputs for <c>--max-words</c> budget planning.</summary>
internal sealed record AssessBudgetInput(
    IReadOnlySet<string>? ExplicitWords = null, IReadOnlySet<string>? ChangedMatch = null,
    WordBudgetChangeBias ChangeBias = WordBudgetChangeBias.None,
    IReadOnlySet<string>? CurrentlyParsed = null, IReadOnlySet<string>? ScreenDiffers = null,
    IReadOnlySet<string>? Ambiguous = null, IReadOnlyDictionary<string, long>? Frequencies = null);

/// <summary>Outcome of planning an Assess run's word budget before parsing.</summary>
internal sealed record AssessBudgetPlan(
    IReadOnlyList<string> ActiveWords, IReadOnlyList<string> NotParsedWords,
    WordBudgetSelection? Selection, bool IsLimited,
    string? RefusalCode = null, string? RefusalMessage = null);

/// <summary>Plain invocation header fields checked for Assessment reuse eligibility.</summary>
internal sealed record ReuseInvocationFacts(
    string? ExecutableBytesSha256, string? ExecutableVersion,
    GrammarExportFormat? GrammarExportFormat, string? ApprovedExpectationsSha256,
    ParserWorkLimit? PerWordParserWorkLimit, int? PerWordTimeoutMs,
    bool IsUnboundedStoppedWordRetry, ParserWorkLimit? SecondPassWorkLimit);

/// <summary>Plain candidate Assessment facts evaluated for full-run reuse.</summary>
internal sealed record ReuseCandidate(
    string AssessmentId, string Kind, string Assessor, bool IsBound, bool SameBaseline,
    bool SameGrammarIfOtherSave, ReuseInvocationFacts? Invocation,
    IReadOnlyList<string> SelectionWords, string SelectionSha256, bool SelectionHashMatchesStoredWords,
    IReadOnlyList<string> ScopeWords, IReadOnlyList<AssessmentKind> ScopeCollect,
    bool EvidenceIntact = true, int DetailWordCount = 0, bool DetailAnyIncomplete = false,
    IReadOnlySet<string>? DetailWords = null, bool DetailAnyMissingCorrectness = false,
    bool HasSiblingCorrectness = true, bool SameOpinions = true);

/// <summary>Result of evaluating full-run reuse candidates.</summary>
internal sealed record FullReuseResult(string? AssessmentId, string? Refusal);

/// <summary>One qualified stored run whose served words can satisfy part or all of a requested word list.</summary>
internal sealed record PartialReuseCandidate(
    IReadOnlyList<string> AssessmentIds, IReadOnlySet<string> ServedWords, bool IsBound);

/// <summary>Chosen stored runs and the union of parsed word forms they serve.</summary>
internal sealed record PartialReuseResult(
    IReadOnlyList<string> AssessmentIds, IReadOnlySet<string> ServedWords);

/// <summary>Plain immutable input for planning an Assess run without opening a project or store.</summary>
internal sealed record AssessPlanInput(
    IReadOnlyList<string> Words, IReadOnlyList<AssessmentKind> Collect,
    MaxWordsLimit MaxWords, long Seed, AssessLimitInput Limits, AssessBudgetInput Budget,
    bool IsRepair = false, bool HasReplacementId = false, bool ReuseEnabled = false,
    string ExpectedAssessorName = "", string? ExpectedParserHash = null,
    string? ExpectedParserVersion = null, GrammarExportFormat? ExpectedExportFormat = null,
    string? ExpectedApprovedExpectationsSha256 = null, string? ExpectedSelectionSha256 = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? WordFormsByWord = null,
    IReadOnlyList<ReuseCandidate>? FullReuseCandidates = null, string? FullReuseRefusal = null,
    IReadOnlyList<PartialReuseCandidate>? PartialReuseCandidates = null,
    PartialReuseResult? PrecomputedPartialReuse = null);

/// <summary>Self-contained execution plan for an Assess run.</summary>
internal sealed record AssessPlan(
    AssessExecutionMode Mode, AssessLimitPlan Limits, AssessBudgetPlan Budget,
    IReadOnlyList<AssessmentKind> Collect, IReadOnlyList<string> ActiveWords,
    IReadOnlyList<string> WordsToDispatch, IReadOnlyList<string> NotParsedWords,
    IReadOnlyList<string> ServedAssessmentIds, IReadOnlySet<string> ServedWordForms,
    int ServedRowCount, string? ReusedAssessmentId, string? ReuseRefusal, bool IsLimited,
    bool AllowSaveCoverage, bool AllowUpdateBaselineRows, bool AllowCarryBindings,
    string? RefusalCode = null, string? RefusalMessage = null);

/// <summary>
/// Pure planning rules for Assess: resolves collected kinds, effective limits and safety-net adoption,
/// <c>--max-words</c> budget selection, full/partial reuse selection, and persistence permissions from plain records.
/// </summary>
internal static class AssessPlanner
{
    internal static readonly AssessmentKind[] DefaultWordCollect =
        [AssessmentKind.Coverage, AssessmentKind.Correctness];

    private static readonly IReadOnlyList<AssessmentKind> CoverageOnly = [AssessmentKind.Coverage];
    private static readonly HashSet<string> EmptyWordSet = new(StringComparer.Ordinal);

    internal static string PrimaryKind(IReadOnlyList<AssessmentKind> collect) =>
        collect.Count == 0 || collect.Contains(AssessmentKind.Coverage)
            ? AssessmentKind.Coverage.ToStoredKind()
            : collect.Contains(AssessmentKind.Correctness)
                ? AssessmentKind.Correctness.ToStoredKind()
                : collect[0].ToStoredKind();

    internal static bool CollectMatches(IReadOnlyList<AssessmentKind> storedCollect, IReadOnlyList<AssessmentKind> requested)
    {
        var collected = storedCollect.Count == 0 ? DefaultWordCollect : storedCollect;
        var expected = requested.Count == 0 ? DefaultWordCollect : requested;
        return collected.ToHashSet().SetEquals(expected);
    }

    internal static bool CollectMatchesExact(IReadOnlyList<AssessmentKind> storedCollect, IReadOnlyList<AssessmentKind> requested)
    {
        var collected = storedCollect.Count == 0 ? DefaultWordCollect : storedCollect;
        return collected.ToHashSet().SetEquals(requested);
    }

    internal static bool SecondPassAgrees(ParserWorkLimit? storedSecondPass, TrialLimits? requestedSecondPass) =>
        storedSecondPass is not { } stored || requestedSecondPass?.PerWordParserWorkLimit == stored;

    internal static CollectResolution ResolveCollect(
        IReadOnlyList<string>? requestCollect,
        IReadOnlyList<string> configuredCollect,
        IReadOnlyList<AssessmentKind> supportedKinds,
        bool followScopeCollect)
    {
        var collectNames = requestCollect ?? configuredCollect;
        IReadOnlyList<AssessmentKind> collected;
        if (collectNames.Count == 0)
        {
            collected = supportedKinds.Contains(AssessmentKind.Correctness)
                ? [AssessmentKind.Coverage, AssessmentKind.Correctness]
                : CoverageOnly;
        }
        else
        {
            var unknown = collectNames.FirstOrDefault(name =>
                !Enum.TryParse<AssessmentKind>(name, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed));
            if (unknown is not null)
                return new CollectResolution(null, "assess.unsupported-kind",
                    $"Collect names '{unknown}', which is not an Assessment kind.", unknown);
            var parsedKinds = collectNames
                .Select(name => Enum.Parse<AssessmentKind>(name, ignoreCase: true));
            collected = (followScopeCollect ? parsedKinds : parsedKinds.Prepend(AssessmentKind.Coverage))
                .Distinct().ToArray();
        }
        var unsupported = collected.Where(kind => !supportedKinds.Contains(kind)).ToArray();
        if (unsupported.Length > 0)
            return new CollectResolution(null, "assess.unsupported-kind",
                $"The Assessor does not declare required Assessment kind '{unsupported[0]}'.", unsupported[0].ToString());
        return new CollectResolution(collected);
    }

    internal static AssessLimitPlan PlanLimits(AssessLimitInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var parserWorkLimit = input.RequestParserWorkLimit ?? input.SelectionParserWorkLimit ??
            input.DefaultLimits?.PerWordParserWorkLimit ?? input.ConfiguredParserWorkLimit;
        if (input.FrozenLimits is { } frozen)
            return new AssessLimitPlan(frozen, null, "frozen");
        if (input.ExplicitPerWordLimitMs is { } ms)
            return new AssessLimitPlan(new TrialLimits(TimeSpan.FromMilliseconds(ms), parserWorkLimit), null, "explicit-ms")
            { ExplicitTime = true };

        var policy = input.DefaultLimits is null
            ? SelectionLimitPolicy.Estimated(parserWorkLimit)
            : SelectionLimitPolicy.WithWorkLimit(input.DefaultLimits, parserWorkLimit);
        var resolved = ParseRunLimits.Resolve(policy, input.ParseRate);
        if (policy.TimeMode == SelectionTimeLimitMode.Explicit || !input.HasBaseline)
            return new AssessLimitPlan(resolved, null, "policy")
                { ExplicitTime = policy.TimeMode == SelectionTimeLimitMode.Explicit };

        var adopted = AdoptSafetyNet(resolved, input.SafetyNetCandidates, input.ExpectedParserHash,
            input.Collect, input.ExpectedAssessor);
        return new AssessLimitPlan(adopted.Limits, adopted.Detail,
            adopted.Detail is null ? "policy" : "adopted-safety-net");
    }

    internal static SafetyNetAdoption AdoptSafetyNet(
        TrialLimits limits,
        IReadOnlyList<SafetyNetCandidate> candidates,
        string? expectedParserHash,
        IReadOnlyList<AssessmentKind>? collect,
        string expectedAssessor)
    {
        var kept = new SafetyNetAdoption(limits, null);
        if (limits.PerWordLimit is not { } current || expectedParserHash is null) return kept;
        foreach (var candidate in candidates)
        {
            if (MatchesSafetyNet(candidate, current.TotalMilliseconds, limits.PerWordParserWorkLimit,
                    expectedParserHash, collect, expectedAssessor))
            {
                return new SafetyNetAdoption(
                    limits with { PerWordLimit = TimeSpan.FromMilliseconds(candidate.PerWordTimeoutMs!.Value) },
                    SafetyNetDetail(candidate));
            }
        }
        return kept;
    }

    internal static bool MatchesSafetyNet(
        SafetyNetCandidate candidate,
        double currentTimeoutMs,
        ParserWorkLimit expectedWorkLimit,
        string expectedParserHash,
        IReadOnlyList<AssessmentKind>? collect,
        string expectedAssessor)
    {
        if (candidate.Assessor != expectedAssessor) return false;
        if (!candidate.IsBound && !candidate.SameBaseline) return false;
        if (collect is not null && !CollectMatches(candidate.Collect, collect)) return false;
        if (candidate.IsUnboundedStoppedWordRetry ||
            candidate.ExecutableBytesSha256 != expectedParserHash ||
            candidate.PerWordParserWorkLimit != expectedWorkLimit ||
            candidate.PerWordTimeoutMs is not { } milliseconds) return false;
        return milliseconds >= currentTimeoutMs;
    }

    internal static string SafetyNetDetail(SafetyNetCandidate candidate) =>
        $"time limit {candidate.PerWordTimeoutMs} ms kept from {(candidate.IsBound ? "Apply-bound " : string.Empty)}assessment {candidate.AssessmentId} saved {candidate.SavedUtc}";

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
        string? expectedSelectionSha256 = null)
    {
        if (invocation is null) return "has no recorded invocation";
        if (invocation.ExecutableBytesSha256 != expectedParserHash || invocation.ExecutableVersion != expectedParserVersion)
            return "was parsed by a different parser";
        if (invocation.GrammarExportFormat is null || invocation.GrammarExportFormat != expectedExportFormat)
            return "used a different grammar export format";
        if (invocation.PerWordParserWorkLimit != limits.PerWordParserWorkLimit)
            return "used a different parser work limit";
        if (!ParserTimeLimitRule.StoredServes(invocation.PerWordTimeoutMs,
                limits.PerWordLimit is { } wordLimit ? (int)wordLimit.TotalMilliseconds : null, []))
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

    internal static FullReuseResult SelectFullReuse(
        IReadOnlyList<string> scopeWords,
        IReadOnlyList<string> parsedWords,
        IReadOnlyList<AssessmentKind> collect,
        TrialLimits limits,
        string expectedAssessor,
        string expectedParserHash,
        string expectedParserVersion,
        GrammarExportFormat? expectedExportFormat,
        string? expectedApprovedExpectationsSha256,
        string? expectedSelectionSha256,
        IReadOnlyList<ReuseCandidate> candidates)
    {
        string? closest = null;
        var any = false;
        string? retried = null;
        var parsedSet = parsedWords.ToHashSet(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (candidate.Assessor != expectedAssessor) continue;
            var otherSave = !candidate.IsBound && !candidate.SameBaseline;
            if (otherSave && !candidate.SameGrammarIfOtherSave) continue;
            any = true;
            if (candidate.Invocation?.IsUnboundedStoppedWordRetry == true)
            {
                retried = "a stored word timed out or was capped and was retried";
                continue;
            }
            if (!SecondPassAgrees(candidate.Invocation?.SecondPassWorkLimit, limits.SecondPass))
            {
                retried = "a stored word was measured again under a different second-pass work limit";
                continue;
            }
            var why = HeaderRefusal(candidate.Invocation, expectedParserHash, expectedParserVersion,
                expectedExportFormat, collect, limits, expectedApprovedExpectationsSha256,
                candidate.SelectionWords, candidate.SelectionSha256, candidate.SelectionHashMatchesStoredWords,
                scopeWords, expectedSelectionSha256);
            if (why is not null)
            {
                if (candidate.IsBound || closest is null)
                    closest = (candidate.IsBound ? "bound before-evidence " : "newest evidence ") + why;
                continue;
            }
            if (!candidate.ScopeWords.SequenceEqual(scopeWords, StringComparer.Ordinal) ||
                !CollectMatchesExact(candidate.ScopeCollect, collect))
            {
                closest ??= "the stored scope differs";
                continue;
            }
            if (!candidate.EvidenceIntact)
            {
                if (candidate.IsBound || closest is null)
                    closest = "a stored evidence file is missing or changed";
                continue;
            }
            if (candidate.DetailWords is null || candidate.DetailWordCount != parsedWords.Count ||
                candidate.DetailAnyIncomplete || !candidate.DetailWords.SetEquals(parsedSet))
            {
                if (candidate.IsBound || closest is null)
                    closest = "a stored word timed out, was capped or is missing";
                continue;
            }
            if (collect.Contains(AssessmentKind.Correctness))
            {
                if (candidate.Kind == AssessmentKinds.Correctness)
                {
                    if (candidate.DetailAnyMissingCorrectness) continue;
                }
                else if (!candidate.HasSiblingCorrectness)
                {
                    continue;
                }
            }
            if (otherSave && !candidate.SameOpinions)
            {
                closest ??= "the opinions on some of its words have changed since";
                continue;
            }
            return new FullReuseResult(candidate.AssessmentId, null);
        }
        if (!any) closest = "no earlier before-evidence for this grammar";
        else closest ??= retried;
        return new FullReuseResult(null, closest ?? "no earlier evidence matched");
    }

    internal static PartialReuseResult? SelectPartialReuse(
        IReadOnlySet<string> wanted,
        IReadOnlyList<PartialReuseCandidate> candidates)
    {
        if (wanted.Count == 0 || candidates.Count == 0) return null;
        var hasBound = candidates.Any(item => item.IsBound);
        foreach (var candidate in candidates)
        {
            if (candidate.ServedWords.Count >= wanted.Count && (candidate.IsBound || !hasBound) &&
                wanted.All(candidate.ServedWords.Contains))
            {
                var matched = candidate.ServedWords.Count == wanted.Count
                    ? candidate.ServedWords
                    : new HashSet<string>(wanted, StringComparer.Ordinal);
                return new PartialReuseResult(candidate.AssessmentIds, matched);
            }
            // Bound runs lead, newest first, so only the newest of them may stand alone.
            if (candidate.IsBound) break;
        }
        var uncovered = new HashSet<string>(wanted, StringComparer.Ordinal);
        var unionServed = new HashSet<string>(StringComparer.Ordinal);
        var chosenIds = new List<string>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var used = new bool[candidates.Count];
        // Apply-bound rows take precedence over any older run for the words they cover.
        for (var i = 0; i < candidates.Count && uncovered.Count > 0; i++)
        {
            if (!candidates[i].IsBound) continue;
            used[i] = true;
            var picked = candidates[i];
            var gained = false;
            foreach (var word in picked.ServedWords)
            {
                if (uncovered.Remove(word))
                {
                    unionServed.Add(word);
                    gained = true;
                }
            }
            if (gained)
                foreach (var id in picked.AssessmentIds)
                    if (seenIds.Add(id)) chosenIds.Add(id);
        }
        while (uncovered.Count > 0)
        {
            var bestIndex = -1;
            var bestGain = 0;
            for (var i = 0; i < candidates.Count; i++)
            {
                if (used[i]) continue;
                var gain = 0;
                foreach (var word in candidates[i].ServedWords)
                    if (uncovered.Contains(word)) gain++;
                if (gain > bestGain)
                {
                    bestGain = gain;
                    bestIndex = i;
                }
            }
            if (bestIndex < 0) break;
            used[bestIndex] = true;
            var picked = candidates[bestIndex];
            foreach (var word in picked.ServedWords)
            {
                if (uncovered.Remove(word))
                    unionServed.Add(word);
            }
            foreach (var id in picked.AssessmentIds)
                if (seenIds.Add(id)) chosenIds.Add(id);
        }
        return unionServed.Count == 0 ? null : new PartialReuseResult(chosenIds, unionServed);
    }

    internal static HashSet<string> ExpandExplicitWords(
        IReadOnlyList<string> selectionWords,
        IEnumerable<string>? rawExplicitWords)
    {
        var explicitWords = new HashSet<string>(StringComparer.Ordinal);
        if (rawExplicitWords is null) return explicitWords;
        foreach (var word in rawExplicitWords)
            explicitWords.Add(word);
        if (explicitWords.Count == 0) return explicitWords;
        var byKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var word in selectionWords)
            byKey.TryAdd(WordTypeKey.Of(word), word);
        var expanded = new HashSet<string>(explicitWords, StringComparer.Ordinal);
        foreach (var item in explicitWords)
            if (byKey.TryGetValue(WordTypeKey.Of(item), out var canonical))
                expanded.Add(canonical);
        return expanded;
    }

    internal static AssessBudgetPlan PlanBudget(
        IReadOnlyList<string> words,
        MaxWordsLimit maxWords,
        long seed,
        AssessBudgetInput budget,
        PartialReuseResult? partialReuse,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? wordFormsByWord,
        bool isRepair,
        bool hasReplacementId)
    {
        if (isRepair || maxWords.IsAll)
            return new AssessBudgetPlan(words, [], null, IsLimited: false);

        HashSet<string>? freeWords = null;
        if (partialReuse is not null && words.Count > maxWords.Count!.Value)
        {
            freeWords = words
                .Where(word => ExpandWord(word, wordFormsByWord).All(partialReuse.ServedWords.Contains))
                .ToHashSet(StringComparer.Ordinal);
            if (freeWords.Count == 0) freeWords = null;
        }
        var explicitWords = ExpandExplicitWords(words, budget.ExplicitWords);
        var candidates = words
            .Select(w => (w, budget.Frequencies is not null && budget.Frequencies.TryGetValue(w, out var count) ? count : 0L))
            .ToArray();
        var selection = WordBudgetSelector.Select(
            candidates,
            maxWords,
            explicitWords: explicitWords,
            changedMatch: budget.ChangedMatch,
            changeBias: budget.ChangeBias,
            currentlyParsed: budget.CurrentlyParsed,
            screenDiffers: budget.ScreenDiffers,
            ambiguous: budget.Ambiguous,
            freeWords: freeWords,
            seed: seed);
        if (selection.IsLimited && hasReplacementId)
            return new AssessBudgetPlan(words, selection.NotParsed, selection, IsLimited: true,
                "assess.invalid-replacement",
                "A limited --max-words run cannot replace a full Assessment; pass --max-words all.");
        return new AssessBudgetPlan(
            selection.IsLimited ? selection.Selected : words,
            selection.NotParsed,
            selection,
            selection.IsLimited);
    }

    internal static AssessPlan Plan(AssessPlanInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var limitPlan = PlanLimits(input.Limits);
        var fullExpanded = ExpandAll(input.Words, input.WordFormsByWord);
        var partial = input.PrecomputedPartialReuse;
        if (partial is null && input.ReuseEnabled && !input.IsRepair && !input.MaxWords.IsAll &&
            input.Words.Count > input.MaxWords.Count!.Value && input.PartialReuseCandidates is not null)
        {
            partial = SelectPartialReuse(fullExpanded.ToHashSet(StringComparer.Ordinal), input.PartialReuseCandidates);
        }

        var budgetPlan = PlanBudget(input.Words, input.MaxWords, input.Seed, input.Budget, partial,
            input.WordFormsByWord, input.IsRepair, input.HasReplacementId);
        if (budgetPlan.RefusalCode is not null)
        {
            return new AssessPlan(
                AssessExecutionMode.FreshParse, limitPlan, budgetPlan, input.Collect,
                budgetPlan.ActiveWords, [], budgetPlan.NotParsedWords, [], EmptyWordSet, 0,
                null, null, budgetPlan.IsLimited,
                AllowSaveCoverage: false, AllowUpdateBaselineRows: false, AllowCarryBindings: false,
                budgetPlan.RefusalCode, budgetPlan.RefusalMessage);
        }

        var activeExpanded = budgetPlan.IsLimited
            ? ExpandAll(budgetPlan.ActiveWords, input.WordFormsByWord)
            : fullExpanded;

        FullReuseResult? fullReuse = null;
        if (input.ReuseEnabled && !budgetPlan.IsLimited)
        {
            fullReuse = input.FullReuseCandidates is not null
                && input.ExpectedParserHash is not null
                && input.ExpectedParserVersion is not null
                && input.ExpectedExportFormat is not null
                ? SelectFullReuse(
                    budgetPlan.ActiveWords, activeExpanded, input.Collect, limitPlan.Limits,
                    input.ExpectedAssessorName, input.ExpectedParserHash, input.ExpectedParserVersion,
                    input.ExpectedExportFormat, input.ExpectedApprovedExpectationsSha256,
                    input.ExpectedSelectionSha256, input.FullReuseCandidates)
                : new FullReuseResult(null, input.FullReuseRefusal);
        }

        if (input.ReuseEnabled && fullReuse?.AssessmentId is null && partial is null &&
            input.PartialReuseCandidates is not null)
        {
            partial = SelectPartialReuse(activeExpanded.ToHashSet(StringComparer.Ordinal), input.PartialReuseCandidates);
        }

        return BuildExecutionPlan(limitPlan, budgetPlan, input.Collect, input.ReuseEnabled,
            input.IsRepair, input.WordFormsByWord, fullReuse, partial);
    }

    internal static AssessPlan BuildExecutionPlan(
        AssessLimitPlan limitPlan,
        AssessBudgetPlan budgetPlan,
        IReadOnlyList<AssessmentKind> collect,
        bool reuseEnabled,
        bool isRepair,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? wordFormsByWord,
        FullReuseResult? fullReuse,
        PartialReuseResult? partialReuse)
    {
        var activeWords = budgetPlan.ActiveWords;
        var isLimited = budgetPlan.IsLimited;

        if (reuseEnabled && !isLimited && fullReuse?.AssessmentId is { } reusedId)
        {
            var servedList = ExpandAll(activeWords, wordFormsByWord);
            var servedForms = servedList.ToHashSet(StringComparer.Ordinal);
            return new AssessPlan(
                AssessExecutionMode.FullReuse, limitPlan, budgetPlan, collect,
                activeWords, [], budgetPlan.NotParsedWords, [reusedId], servedForms, servedList.Count,
                reusedId, null, IsLimited: false,
                AllowSaveCoverage: false, AllowUpdateBaselineRows: false, AllowCarryBindings: true);
        }

        if (reuseEnabled && partialReuse is not null)
        {
            var unserved = activeWords
                .Where(word => !ExpandWord(word, wordFormsByWord).All(partialReuse.ServedWords.Contains))
                .ToArray();
            if (unserved.Length < activeWords.Count)
            {
                HashSet<string> servedWordForms;
                int servedRowCount;
                if (isLimited)
                {
                    // Restrict served rows to words wholly served (never partial-casing pairs also in unserved).
                    var unservedSet = unserved.ToHashSet(StringComparer.Ordinal);
                    var servedSelectionWords = activeWords.Where(word => !unservedSet.Contains(word)).ToArray();
                    servedWordForms = ExpandAll(servedSelectionWords, wordFormsByWord).ToHashSet(StringComparer.Ordinal);
                    servedRowCount = servedWordForms.Count;
                }
                else
                {
                    var activeExpanded = ExpandAll(activeWords, wordFormsByWord);
                    servedWordForms = activeExpanded.Where(partialReuse.ServedWords.Contains).ToHashSet(StringComparer.Ordinal);
                    servedRowCount = activeExpanded.Count(partialReuse.ServedWords.Contains);
                }

                if (unserved.Length == 0)
                {
                    return isLimited
                        ? new AssessPlan(
                            AssessExecutionMode.ServedOnlyLimited, limitPlan, budgetPlan, collect,
                            activeWords, [], budgetPlan.NotParsedWords, partialReuse.AssessmentIds, servedWordForms, servedRowCount,
                            null, null, IsLimited: true,
                            AllowSaveCoverage: false, AllowUpdateBaselineRows: false, AllowCarryBindings: false)
                        : new AssessPlan(
                            AssessExecutionMode.ServedOnlyReuse, limitPlan, budgetPlan, collect,
                            activeWords, [], budgetPlan.NotParsedWords, partialReuse.AssessmentIds, servedWordForms, servedRowCount,
                            null, null, IsLimited: false,
                            AllowSaveCoverage: false, AllowUpdateBaselineRows: false, AllowCarryBindings: true);
                }

                return new AssessPlan(
                    AssessExecutionMode.PartialReuseAndParse, limitPlan, budgetPlan, collect,
                    activeWords, unserved, budgetPlan.NotParsedWords, partialReuse.AssessmentIds, servedWordForms, servedRowCount,
                    null, null, isLimited,
                    AllowSaveCoverage: !isLimited && !isRepair,
                    AllowUpdateBaselineRows: !isLimited,
                    AllowCarryBindings: !isLimited);
            }
        }

        return new AssessPlan(
            AssessExecutionMode.FreshParse, limitPlan, budgetPlan, collect,
            activeWords, activeWords, budgetPlan.NotParsedWords, [], EmptyWordSet, 0,
            null, fullReuse?.Refusal, isLimited,
            AllowSaveCoverage: !isLimited && !isRepair,
            AllowUpdateBaselineRows: !isLimited,
            AllowCarryBindings: false);
    }

    internal static IReadOnlyList<string> ExpandWord(
        string word,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? wordFormsByWord) =>
        wordFormsByWord is not null && wordFormsByWord.TryGetValue(word, out var forms) ? forms : [word];

    private static List<string> ExpandAll(
        IReadOnlyList<string> words,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? wordFormsByWord)
    {
        if (wordFormsByWord is null) return [.. words];
        var seen = new HashSet<string>(words, StringComparer.Ordinal);
        var expanded = new List<string>(words);
        foreach (var word in words)
        {
            foreach (var form in ExpandWord(word, wordFormsByWord))
                if (seen.Add(form)) expanded.Add(form);
        }
        return expanded;
    }
}
