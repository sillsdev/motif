using SIL.Motif.Commands.Assess;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using Xunit;

namespace SIL.Motif.Tests.Commands.Commands;

public sealed class AssessPlannerTests
{
    private const string Assessor = "pangloss";
    private const string ParserHash = "parser-sha-1";
    private const string ParserVersion = "1.2.3";
    private static readonly GrammarExportFormat ExportFormat = new("fmt", 1);
    private const string ExpectationsHash = "exp-sha-1";
    private static readonly ParserWorkLimit WorkLimit = new(1000);
    private static readonly TrialLimits DefaultLimits = new(TimeSpan.FromSeconds(5), WorkLimit);
    private static readonly AssessmentKind[] CoverageAndCorrectness = [AssessmentKind.Coverage, AssessmentKind.Correctness];
    private static readonly AssessmentKind[] CoverageOnly = [AssessmentKind.Coverage];
    private static readonly AssessmentKind[] CorrectnessOnly = [AssessmentKind.Correctness];

    private static ReuseInvocationFacts MatchingInvocation(
        string? parserHash = ParserHash,
        string? parserVersion = ParserVersion,
        GrammarExportFormat? exportFormat = null,
        string? expectationsHash = ExpectationsHash,
        ParserWorkLimit? workLimit = null,
        int? timeoutMs = 5000,
        bool isUnboundedRetry = false,
        ParserWorkLimit? secondPass = null) =>
        new(parserHash, parserVersion, exportFormat ?? ExportFormat, expectationsHash,
            workLimit ?? WorkLimit, timeoutMs, isUnboundedRetry, secondPass);

    private static ReuseCandidate MatchingCandidate(
        string id,
        string kind,
        IReadOnlyList<string> words,
        IReadOnlyList<AssessmentKind> collect,
        bool isBound = false,
        bool sameBaseline = true,
        bool sameGrammarIfOtherSave = false,
        ReuseInvocationFacts? invocation = null,
        bool evidenceIntact = true,
        bool anyIncomplete = false,
        bool anyMissingCorrectness = false,
        bool hasSiblingCorrectness = true,
        bool sameOpinions = true,
        string selectionSha = "sel-sha") =>
        new(id, kind, Assessor, isBound, sameBaseline, sameGrammarIfOtherSave,
            invocation ?? MatchingInvocation(),
            words, selectionSha, SelectionHashMatchesStoredWords: true,
            words, collect,
            EvidenceIntact: evidenceIntact,
            DetailWordCount: words.Count,
            DetailAnyIncomplete: anyIncomplete,
            DetailWords: words.ToHashSet(StringComparer.Ordinal),
            DetailAnyMissingCorrectness: anyMissingCorrectness,
            HasSiblingCorrectness: hasSiblingCorrectness,
            SameOpinions: sameOpinions);

    private static AssessLimitInput PolicyLimitInput(
        TrialLimits? frozen = null,
        int? explicitMs = null,
        SelectionParsingLimits? defaultLimits = null,
        bool hasBaseline = true,
        IReadOnlyList<AssessmentKind>? collect = null,
        IReadOnlyList<SafetyNetCandidate>? candidates = null) =>
        new(frozen, explicitMs, RequestParserWorkLimit: null, SelectionParserWorkLimit: null,
            defaultLimits, WorkLimit, ParserWorkLimitEstimator.TypicalMachineRate,
            hasBaseline, collect ?? CoverageAndCorrectness, ParserHash, Assessor,
            candidates ?? []);

    [Fact]
    public void FullReuseHit_CoverageOnlyAndCorrectnessOnly_ReuseWithoutParsingOrSaving()
    {
        var words = new[] { "alpha", "beta" };

        var coveragePlan = AssessPlanner.Plan(new AssessPlanInput(
            words, CoverageOnly, MaxWordsLimit.All, Seed: 0,
            PolicyLimitInput(frozen: DefaultLimits, collect: CoverageOnly), new AssessBudgetInput(),
            ReuseEnabled: true, ExpectedAssessorName: Assessor,
            ExpectedParserHash: ParserHash, ExpectedParserVersion: ParserVersion,
            ExpectedExportFormat: ExportFormat, ExpectedApprovedExpectationsSha256: ExpectationsHash,
            ExpectedSelectionSha256: "sel-sha",
            FullReuseCandidates: [MatchingCandidate("a-cov", AssessmentKinds.Coverage, words, CoverageOnly)]));

        Assert.Equal(AssessExecutionMode.FullReuse, coveragePlan.Mode);
        Assert.Equal("a-cov", coveragePlan.ReusedAssessmentId);
        Assert.Empty(coveragePlan.WordsToDispatch);
        Assert.Equal(["a-cov"], coveragePlan.ServedAssessmentIds);
        Assert.Equal(2, coveragePlan.ServedRowCount);
        Assert.False(coveragePlan.AllowSaveCoverage);
        Assert.False(coveragePlan.AllowUpdateBaselineRows);
        Assert.True(coveragePlan.AllowCarryBindings);

        Assert.Equal(AssessmentKinds.Correctness, AssessPlanner.PrimaryKind(CorrectnessOnly));
        var correctnessPlan = AssessPlanner.Plan(new AssessPlanInput(
            words, CorrectnessOnly, MaxWordsLimit.All, Seed: 0,
            PolicyLimitInput(frozen: DefaultLimits, collect: CorrectnessOnly), new AssessBudgetInput(),
            ReuseEnabled: true, ExpectedAssessorName: Assessor,
            ExpectedParserHash: ParserHash, ExpectedParserVersion: ParserVersion,
            ExpectedExportFormat: ExportFormat, ExpectedApprovedExpectationsSha256: ExpectationsHash,
            ExpectedSelectionSha256: "sel-sha",
            FullReuseCandidates: [MatchingCandidate("a-cor", AssessmentKinds.Correctness, words, CorrectnessOnly)]));

        Assert.Equal(AssessExecutionMode.FullReuse, correctnessPlan.Mode);
        Assert.Equal("a-cor", correctnessPlan.ReusedAssessmentId);
        Assert.Empty(correctnessPlan.WordsToDispatch);
        Assert.True(correctnessPlan.AllowCarryBindings);
        Assert.False(correctnessPlan.AllowSaveCoverage);
    }

    [Fact]
    public void FullReuse_StrictlyRejectsCollectSetMismatch_AndPreservesDefaultEmptyCollect()
    {
        var words = new[] { "alpha" };

        var mismatched = AssessPlanner.SelectFullReuse(
            words, words, CorrectnessOnly, DefaultLimits,
            Assessor, ParserHash, ParserVersion, ExportFormat, ExpectationsHash, "sel-sha",
            [
                MatchingCandidate("a-both-empty", AssessmentKinds.Coverage, words, []),
                MatchingCandidate("a-cov-only", AssessmentKinds.Coverage, words, CoverageOnly),
            ]);

        Assert.Null(mismatched.AssessmentId);
        Assert.Equal("the stored scope differs", mismatched.Refusal);

        var defaultMatchesBoth = AssessPlanner.SelectFullReuse(
            words, words, CoverageAndCorrectness, DefaultLimits,
            Assessor, ParserHash, ParserVersion, ExportFormat, ExpectationsHash, "sel-sha",
            [MatchingCandidate("a-default", AssessmentKinds.Coverage, words, [])]);

        Assert.Equal("a-default", defaultMatchesBoth.AssessmentId);
        Assert.Null(defaultMatchesBoth.Refusal);
    }

    [Fact]
    public void FullReuse_HonorsBoundRefusalPrecedence_AndRejectsChangedOpinionsOrIncompleteRows()
    {
        var words = new[] { "alpha", "beta" };
        var result = AssessPlanner.SelectFullReuse(
            words, words, CoverageAndCorrectness, DefaultLimits,
            Assessor, ParserHash, ParserVersion, ExportFormat, ExpectationsHash, "sel-sha",
            [
                MatchingCandidate("a-other-opinions", AssessmentKinds.Coverage, words, CoverageAndCorrectness,
                    isBound: false, sameBaseline: false, sameGrammarIfOtherSave: true, sameOpinions: false),
                MatchingCandidate("a-bound-bad-limit", AssessmentKinds.Coverage, words, CoverageAndCorrectness,
                    isBound: true, invocation: MatchingInvocation(workLimit: new ParserWorkLimit(500))),
            ]);

        Assert.Null(result.AssessmentId);
        Assert.Equal("bound before-evidence used a different parser work limit", result.Refusal);

        var retryRejected = AssessPlanner.SelectFullReuse(
            words, words, CoverageAndCorrectness, DefaultLimits,
            Assessor, ParserHash, ParserVersion, ExportFormat, ExpectationsHash, "sel-sha",
            [MatchingCandidate("a-retry", AssessmentKinds.Coverage, words, CoverageAndCorrectness,
                invocation: MatchingInvocation(isUnboundedRetry: true))]);

        Assert.Null(retryRejected.AssessmentId);
        Assert.Equal("a stored word timed out or was capped and was retried", retryRejected.Refusal);

        var incompleteRejected = AssessPlanner.SelectFullReuse(
            words, words, CoverageAndCorrectness, DefaultLimits,
            Assessor, ParserHash, ParserVersion, ExportFormat, ExpectationsHash, "sel-sha",
            [MatchingCandidate("a-incomplete", AssessmentKinds.Coverage, words, CoverageAndCorrectness,
                anyIncomplete: true)]);

        Assert.Null(incompleteRejected.AssessmentId);
        Assert.Equal("a stored word timed out, was capped or is missing", incompleteRejected.Refusal);
    }

    [Fact]
    public void PartialReuse_ApplyBoundTakesPrecedence_AndGrownWordListDispatchesOnlyResidualWords()
    {
        var words = new[] { "alpha", "beta", "gamma", "delta" };
        var candidates = new[]
        {
            new PartialReuseCandidate(["newer-full"], new HashSet<string>(words, StringComparer.Ordinal), IsBound: false),
            new PartialReuseCandidate(["bound-partial"], new HashSet<string>(["alpha", "beta"], StringComparer.Ordinal), IsBound: true),
            new PartialReuseCandidate(["other-partial"], new HashSet<string>(["gamma"], StringComparer.Ordinal), IsBound: false),
        };

        var plan = AssessPlanner.Plan(new AssessPlanInput(
            words, CoverageAndCorrectness, MaxWordsLimit.All, Seed: 0,
            PolicyLimitInput(frozen: DefaultLimits), new AssessBudgetInput(),
            ReuseEnabled: true, ExpectedAssessorName: Assessor,
            PartialReuseCandidates: candidates));

        Assert.Equal(AssessExecutionMode.ServedOnlyReuse, plan.Mode);
        Assert.Equal(["bound-partial", "newer-full"], plan.ServedAssessmentIds);
        Assert.Empty(plan.WordsToDispatch);
        Assert.False(plan.AllowSaveCoverage);
        Assert.False(plan.AllowUpdateBaselineRows);
        Assert.True(plan.AllowCarryBindings);

        // Now verify residual parsing when candidates cover only a subset.
        var grown = AssessPlanner.Plan(new AssessPlanInput(
            words, CoverageAndCorrectness, MaxWordsLimit.All, Seed: 0,
            PolicyLimitInput(frozen: DefaultLimits), new AssessBudgetInput(),
            ReuseEnabled: true, ExpectedAssessorName: Assessor,
            PartialReuseCandidates:
            [
                new PartialReuseCandidate(["bound-ab"], new HashSet<string>(["alpha", "beta"], StringComparer.Ordinal), IsBound: true),
                new PartialReuseCandidate(["run-g"], new HashSet<string>(["gamma"], StringComparer.Ordinal), IsBound: false),
            ]));

        Assert.Equal(AssessExecutionMode.PartialReuseAndParse, grown.Mode);
        Assert.Equal(["bound-ab", "run-g"], grown.ServedAssessmentIds);
        Assert.Equal(["delta"], grown.WordsToDispatch);
        Assert.Equal(3, grown.ServedRowCount);
        Assert.True(grown.AllowSaveCoverage);
        Assert.True(grown.AllowUpdateBaselineRows);
        Assert.True(grown.AllowCarryBindings);
    }

    [Fact]
    public void PartialReuse_ServedOnlyNonLimited_UsesServedOnlyReuseMode()
    {
        var words = new[] { "alpha", "beta", "gamma" };
        var plan = AssessPlanner.Plan(new AssessPlanInput(
            words, CoverageOnly, MaxWordsLimit.All, Seed: 0,
            PolicyLimitInput(frozen: DefaultLimits, collect: CoverageOnly), new AssessBudgetInput(),
            ReuseEnabled: true, ExpectedAssessorName: Assessor,
            PartialReuseCandidates:
            [
                new PartialReuseCandidate(["a-1"], new HashSet<string>(["alpha", "beta"], StringComparer.Ordinal), IsBound: false),
                new PartialReuseCandidate(["a-2"], new HashSet<string>(["beta", "gamma"], StringComparer.Ordinal), IsBound: false),
            ]));

        Assert.Equal(AssessExecutionMode.ServedOnlyReuse, plan.Mode);
        Assert.Equal(["a-1", "a-2"], plan.ServedAssessmentIds);
        Assert.Empty(plan.WordsToDispatch);
        Assert.False(plan.AllowSaveCoverage);
        Assert.False(plan.AllowUpdateBaselineRows);
        Assert.True(plan.AllowCarryBindings);
    }

    [Fact]
    public void PartialReuse_FiltersUnfilteredServedWordsAgainstWanted_AndAvoidsFalseFullCover()
    {
        var wanted = new HashSet<string>(["alpha", "beta"], StringComparer.Ordinal);

        // Same count as wanted, but misses "beta" and carries an extra unrelated word.
        var newerBoundHoldsOne = AssessPlanner.SelectPartialReuse(wanted,
            [new(["newer"], new HashSet<string>([wanted.First()], StringComparer.Ordinal), true),
                new(["older"], new HashSet<string>(wanted, StringComparer.Ordinal), true)]);
        Assert.Equal(["newer", "older"], newerBoundHoldsOne!.AssessmentIds);

        var sameCountMismatch = AssessPlanner.SelectPartialReuse(wanted,
        [
            new PartialReuseCandidate(["a-1"], new HashSet<string>(["alpha", "extra"], StringComparer.Ordinal), IsBound: false),
            new PartialReuseCandidate(["a-2"], new HashSet<string>(["beta", "other"], StringComparer.Ordinal), IsBound: false),
        ]);

        Assert.NotNull(sameCountMismatch);
        Assert.Equal(["a-1", "a-2"], sameCountMismatch.AssessmentIds);
        Assert.Equal(["alpha", "beta"], sameCountMismatch.ServedWords.Order(StringComparer.Ordinal));

        // Superset covers all of wanted, but extra words must not leak out.
        var superset = AssessPlanner.SelectPartialReuse(wanted,
        [
            new PartialReuseCandidate(["a-sup"], new HashSet<string>(["alpha", "beta", "extra"], StringComparer.Ordinal), IsBound: false),
        ]);

        Assert.NotNull(superset);
        Assert.Equal(["a-sup"], superset.AssessmentIds);
        Assert.Equal(["alpha", "beta"], superset.ServedWords.Order(StringComparer.Ordinal));

        // Single partial run with extra word returns only the wanted intersection.
        var singlePartial = AssessPlanner.SelectPartialReuse(wanted,
        [
            new PartialReuseCandidate(["a-part"], new HashSet<string>(["alpha", "extra"], StringComparer.Ordinal), IsBound: false),
        ]);

        Assert.NotNull(singlePartial);
        Assert.Equal(["a-part"], singlePartial.AssessmentIds);
        Assert.Equal(["alpha"], singlePartial.ServedWords.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void SafetyNetAdoption_PrefersLongerMatchingNet_AndSkipsForExplicitOrFrozenLimits()
    {
        var policy = new SelectionParsingLimits(WorkLimit, SelectionTimeLimitMode.Estimated, null);
        var estimated = ParseRunLimits.Resolve(policy, ParserWorkLimitEstimator.TypicalMachineRate);
        var shorterMs = Math.Max(1, (int)estimated.PerWordLimit!.Value.TotalMilliseconds - 10);
        var longerMs = (int)estimated.PerWordLimit!.Value.TotalMilliseconds + 5000;

        var candidates = new[]
        {
            new SafetyNetCandidate("wrong-hash", true, true, Assessor, "2026-01-01T00:00:00Z",
                CoverageAndCorrectness, "other-sha", WorkLimit, longerMs + 1000, false),
            new SafetyNetCandidate("wrong-collect", true, true, Assessor, "2026-01-02T00:00:00Z",
                CoverageOnly, ParserHash, WorkLimit, longerMs + 1000, false),
            new SafetyNetCandidate("shorter", true, true, Assessor, "2026-01-03T00:00:00Z",
                CoverageAndCorrectness, ParserHash, WorkLimit, shorterMs, false),
            new SafetyNetCandidate("bound-longer", true, false, Assessor, "2026-01-04T00:00:00Z",
                CoverageAndCorrectness, ParserHash, WorkLimit, longerMs, false),
        };

        var adopted = AssessPlanner.PlanLimits(PolicyLimitInput(defaultLimits: policy, candidates: candidates));
        Assert.Equal("adopted-safety-net", adopted.Source);
        Assert.Equal(TimeSpan.FromMilliseconds(longerMs), adopted.Limits.PerWordLimit);
        Assert.Contains("Apply-bound assessment bound-longer", adopted.SafetyNetDetail);

        var frozen = new TrialLimits(TimeSpan.FromSeconds(12), WorkLimit);
        var frozenPlan = AssessPlanner.PlanLimits(PolicyLimitInput(frozen: frozen, candidates: candidates));
        Assert.Equal("frozen", frozenPlan.Source);
        Assert.Equal(frozen, frozenPlan.Limits);
        Assert.Null(frozenPlan.SafetyNetDetail);

        var explicitMsPlan = AssessPlanner.PlanLimits(PolicyLimitInput(explicitMs: 2500, candidates: candidates));
        Assert.Equal("explicit-ms", explicitMsPlan.Source);
        Assert.Equal(TimeSpan.FromMilliseconds(2500), explicitMsPlan.Limits.PerWordLimit);
        Assert.Null(explicitMsPlan.SafetyNetDetail);

        var explicitPolicy = new SelectionParsingLimits(WorkLimit, SelectionTimeLimitMode.Explicit, 3000);
        var explicitPolicyPlan = AssessPlanner.PlanLimits(PolicyLimitInput(defaultLimits: explicitPolicy, candidates: candidates));
        Assert.Equal("policy", explicitPolicyPlan.Source);
        Assert.Equal(TimeSpan.FromMilliseconds(3000), explicitPolicyPlan.Limits.PerWordLimit);
        Assert.Null(explicitPolicyPlan.SafetyNetDetail);
    }

    [Fact]
    public void MaxWords_ServedOnlyLimitedShortCircuits_AndFreeWordsDoNotConsumeBudget()
    {
        var words = new[] { "alpha", "beta", "gamma" };
        var limitPlan = AssessPlanner.PlanLimits(PolicyLimitInput(frozen: DefaultLimits, collect: CoverageOnly));
        var budgetPlan = AssessPlanner.PlanBudget(
            words, new MaxWordsLimit(1), seed: 7,
            new AssessBudgetInput(ExplicitWords: new HashSet<string>(["alpha"], StringComparer.Ordinal)),
            partialReuse: null, wordFormsByWord: null, isRepair: false, hasReplacementId: false);
        var servedOnly = AssessPlanner.BuildExecutionPlan(
            limitPlan, budgetPlan, CoverageOnly, reuseEnabled: true, isRepair: false, wordFormsByWord: null,
            fullReuse: null,
            partialReuse: new PartialReuseResult(["a-1"], new HashSet<string>(["alpha"], StringComparer.Ordinal)));

        Assert.Equal(AssessExecutionMode.ServedOnlyLimited, servedOnly.Mode);
        Assert.True(servedOnly.IsLimited);
        Assert.Empty(servedOnly.WordsToDispatch);
        Assert.Equal(["beta", "gamma"], servedOnly.NotParsedWords);
        Assert.Equal(["a-1"], servedOnly.ServedAssessmentIds);
        Assert.Equal(1, servedOnly.ServedRowCount);
        Assert.False(servedOnly.AllowSaveCoverage);
        Assert.False(servedOnly.AllowUpdateBaselineRows);
        Assert.False(servedOnly.AllowCarryBindings);

        // When served words are known during budget selection, they cost nothing so the remaining budget parses gamma.
        var freeBudgetPlan = AssessPlanner.Plan(new AssessPlanInput(
            words, CoverageOnly, new MaxWordsLimit(1), Seed: 7,
            PolicyLimitInput(frozen: DefaultLimits, collect: CoverageOnly),
            new AssessBudgetInput(ExplicitWords: new HashSet<string>(["alpha"], StringComparer.Ordinal)),
            ReuseEnabled: true, ExpectedAssessorName: Assessor,
            PartialReuseCandidates:
            [
                new PartialReuseCandidate(["a-1"], new HashSet<string>(["alpha", "beta"], StringComparer.Ordinal), IsBound: false),
            ]));

        Assert.Equal(AssessExecutionMode.PartialReuseAndParse, freeBudgetPlan.Mode);
        Assert.False(freeBudgetPlan.IsLimited);
        Assert.Equal(["gamma"], freeBudgetPlan.WordsToDispatch);
        Assert.Empty(freeBudgetPlan.NotParsedWords);
        Assert.Equal(2, freeBudgetPlan.ServedRowCount);
        Assert.True(freeBudgetPlan.AllowSaveCoverage);
        Assert.True(freeBudgetPlan.AllowUpdateBaselineRows);
        Assert.True(freeBudgetPlan.AllowCarryBindings);
    }

    [Fact]
    public void MaxWords_PartialCasingUnservedPair_ExcludedFromServedRowsOnLimitedRun()
    {
        var words = new[] { "FormA", "FormB", "FormC" };
        var casingMap = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["FormA"] = ["FormA", "forma"],
            ["FormB"] = ["FormB", "formb"],
            ["FormC"] = ["FormC", "formc"],
        };
        // FormA has only its lowercase row served; FormB is wholly served; FormC is not parsed.
        var served = new HashSet<string>(["forma", "FormB", "formb"], StringComparer.Ordinal);
        var plan = AssessPlanner.Plan(new AssessPlanInput(
            words, CoverageOnly, new MaxWordsLimit(1), Seed: 3,
            PolicyLimitInput(frozen: DefaultLimits, collect: CoverageOnly),
            new AssessBudgetInput(ExplicitWords: new HashSet<string>(["FormA"], StringComparer.Ordinal)),
            ReuseEnabled: true, ExpectedAssessorName: Assessor,
            WordFormsByWord: casingMap,
            PartialReuseCandidates: [new PartialReuseCandidate(["a-part"], served, IsBound: false)]));

        Assert.Equal(AssessExecutionMode.PartialReuseAndParse, plan.Mode);
        Assert.True(plan.IsLimited);
        Assert.Equal(["FormA"], plan.WordsToDispatch);
        Assert.Equal(["FormC"], plan.NotParsedWords);
        // "forma" belongs to unserved "FormA", so it must not be counted or read as served on a limited run.
        Assert.DoesNotContain("forma", plan.ServedWordForms);
        Assert.Equal(["FormB", "formb"], plan.ServedWordForms.Order(StringComparer.Ordinal));
        Assert.Equal(2, plan.ServedRowCount);
        Assert.False(plan.AllowSaveCoverage);
        Assert.False(plan.AllowUpdateBaselineRows);
        Assert.False(plan.AllowCarryBindings);

        // On an unlimited run, all three served rows count while FormA is still dispatched.
        var unlimited = AssessPlanner.Plan(new AssessPlanInput(
            words, CoverageOnly, MaxWordsLimit.All, Seed: 3,
            PolicyLimitInput(frozen: DefaultLimits, collect: CoverageOnly),
            new AssessBudgetInput(),
            ReuseEnabled: true, ExpectedAssessorName: Assessor,
            WordFormsByWord: casingMap,
            PartialReuseCandidates: [new PartialReuseCandidate(["a-part"], served, IsBound: false)]));

        Assert.Equal(AssessExecutionMode.PartialReuseAndParse, unlimited.Mode);
        Assert.False(unlimited.IsLimited);
        Assert.Contains("forma", unlimited.ServedWordForms);
        Assert.Equal(3, unlimited.ServedRowCount);
        Assert.Equal(["FormA", "FormC"], unlimited.WordsToDispatch);
    }

    [Fact]
    public void MaxWords_OrdersTiersABCDAndE_AndRefusesLimitedReplacement()
    {
        var words = new[] { "named", "changedUnparsed", "changedParsed", "screenDiff", "ambig", "freqTop", "other1", "other2" };
        var budget = new AssessBudgetInput(
            ExplicitWords: new HashSet<string>(["named"], StringComparer.Ordinal),
            ChangedMatch: new HashSet<string>(["changedUnparsed", "changedParsed"], StringComparer.Ordinal),
            ChangeBias: WordBudgetChangeBias.UnparsedFirst,
            CurrentlyParsed: new HashSet<string>(["changedParsed"], StringComparer.Ordinal),
            ScreenDiffers: new HashSet<string>(["screenDiff"], StringComparer.Ordinal),
            Ambiguous: new HashSet<string>(["ambig"], StringComparer.Ordinal),
            Frequencies: new Dictionary<string, long>(StringComparer.Ordinal)
            {
                ["freqTop"] = 100,
                ["other1"] = 10,
                ["other2"] = 1,
                ["changedParsed"] = 50,
            });

        var plan = AssessPlanner.Plan(new AssessPlanInput(
            words, CoverageOnly, new MaxWordsLimit(6), Seed: 42,
            PolicyLimitInput(frozen: DefaultLimits, collect: CoverageOnly), budget));

        Assert.Equal(AssessExecutionMode.FreshParse, plan.Mode);
        Assert.True(plan.IsLimited);
        Assert.Equal(
            ["named", "changedUnparsed", "changedParsed", "screenDiff", "ambig", "freqTop"],
            plan.ActiveWords);
        Assert.Equal(["other1", "other2"], plan.NotParsedWords);
        Assert.False(plan.AllowSaveCoverage);
        Assert.False(plan.AllowUpdateBaselineRows);

        var refused = AssessPlanner.Plan(new AssessPlanInput(
            words, CoverageOnly, new MaxWordsLimit(2), Seed: 42,
            PolicyLimitInput(frozen: DefaultLimits, collect: CoverageOnly), budget,
            HasReplacementId: true));

        Assert.Equal("assess.invalid-replacement", refused.RefusalCode);
        Assert.False(refused.AllowSaveCoverage);
        Assert.False(refused.AllowUpdateBaselineRows);

        var repair = AssessPlanner.Plan(new AssessPlanInput(
            words, CoverageOnly, new MaxWordsLimit(1), Seed: 42,
            PolicyLimitInput(frozen: DefaultLimits, collect: CoverageOnly), budget,
            IsRepair: true));

        Assert.Equal(AssessExecutionMode.FreshParse, repair.Mode);
        Assert.False(repair.IsLimited);
        Assert.Equal(words, repair.WordsToDispatch);
        Assert.False(repair.AllowSaveCoverage);
        Assert.True(repair.AllowUpdateBaselineRows);
        Assert.False(repair.AllowCarryBindings);
    }

    [Fact]
    public void ResolveCollect_CoversDefaultsFollowScopeAndRefusals()
    {
        var supported = new[] { AssessmentKind.Coverage, AssessmentKind.Correctness };

        var defaults = AssessPlanner.ResolveCollect(null, [], supported, followScopeCollect: false);
        Assert.Equal(CoverageAndCorrectness, defaults.Collect);

        var prependsCoverage = AssessPlanner.ResolveCollect(["correctness"], [], supported, followScopeCollect: false);
        Assert.Equal(CoverageAndCorrectness, prependsCoverage.Collect);

        var followsScope = AssessPlanner.ResolveCollect(["correctness"], [], supported, followScopeCollect: true);
        Assert.Equal(CorrectnessOnly, followsScope.Collect);

        var unknown = AssessPlanner.ResolveCollect(["bogus"], [], supported, followScopeCollect: false);
        Assert.Null(unknown.Collect);
        Assert.Equal("assess.unsupported-kind", unknown.RefusalCode);
        Assert.Equal("bogus", unknown.RefusalKind);

        var unsupportedKind = AssessPlanner.ResolveCollect(["correctness"], [], CoverageOnly, followScopeCollect: true);
        Assert.Null(unsupportedKind.Collect);
        Assert.Equal("assess.unsupported-kind", unsupportedKind.RefusalCode);
    }
}
