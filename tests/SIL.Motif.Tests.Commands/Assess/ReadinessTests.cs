using System.Linq;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Assess;

/// <summary>
/// Covers CONTEXT.md's Readiness rule directly, with hand-built <see cref="CorrectnessAssessment"/> values
/// and no project or database: no candidate; a stale baseline; a regression with the gate on and off; and
/// the all-clear case.
/// </summary>
public sealed class ReadinessTests
{
    private const string GrammarSha = "sha256:" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void AllApprovedMatchesDoNotMakeAnInterruptedWordReady()
    {
        var candidate = Build("candidate", ("alpha", true));
        var word = candidate.Words[0];
        candidate = candidate with { Words = [word with { Morphology = word.Morphology! with { Capped = true } }] };
        var reasons = Readiness.Assess(candidate, null, "old", "new", false);
        Assert.Contains(reasons, reason => reason.Contains("incomplete or unavailable for \"alpha\"") &&
            reason.Contains("work or time limit") && !reason.Contains("spaces"));
        Assert.Contains(reasons, reason => reason.Contains("different project state"));
    }

    [Fact]
    public void AnApprovedAnalysisWithAnEmptyBundleIsNamedPerWordWithTheRetiringRouteAndStillBlocks()
    {
        var candidate = Build("candidate", ("ndíg", false));
        var word = candidate.Words[0];
        var empty = new ApprovedMorphology([new ApprovedMorph(null, null, null, [])]) { SourceAnalysisId = "EWUUXEDASRql38eH5J-VgA" };
        var noMsa = new ApprovedMorphology([new ApprovedMorph("0b1f4a0e-5a8e-4a54-8a3c-5d7a6f3c2e11", null, null, [])]) { SourceAnalysisId = "AAAAAAAAAAAAAAAAAAAAAA" };
        candidate = candidate with { Words = [word with { Correctness = word.Correctness! with { Expectations = [empty, noMsa] } }] };

        var decision = Readiness.Evaluate(candidate, null, null, "same", false);

        Assert.NotEmpty(decision.Reasons);
        Assert.Equal(2, decision.Orphans.Count);
        var named = Assert.Single(decision.Reasons, reason => reason.Contains("EWUUXEDASRql38eH5J-VgA"));
        Assert.Contains("\"ndíg\"", named);
        Assert.Contains("bundle 1 of 1 is empty (no Morph and no MSA)", named);
        Assert.Contains("bundle 1 of 1 has no MSA", named);
        JsonAssert.HasMember(JsonAssert.ParseAfter(Readiness.RetireNext, "compose-edit-analysis-decision "), "decision", "unknown");
        Assert.Contains("person-only", Readiness.RetireNext);
        Assert.EndsWith("the person-only override", Readiness.RetireNext);
    }

    [Fact]
    public void AMemoryStoppedWordNamesTheMemoryLimitInTheReadinessReason()
    {
        var candidate = Build("candidate", ("alpha", true));
        var word = candidate.Words[0];
        candidate = candidate with { Words = [word with { Outcome = "memory-capped", Morphology = word.Morphology! with { Capped = true } }] };
        var reason = Assert.Single(Readiness.Assess(candidate, null, null, "same", false));
        Assert.Contains("parser reached its memory limit for the word", reason);
        Assert.DoesNotContain("raise the limit", reason);
        Assert.DoesNotContain("machine is quieter", reason);
    }

    [Fact]
    public void ACapitalisedWordThatCouldNotBeReadAsWrittenIsCoveredByItsCompleteLowercaseRow()
    {
        var candidate = Build("candidate", ("Alpha", true), ("alpha", true));
        var capital = candidate.Words[0] with { Morphology = candidate.Words[0].Morphology! with { InvalidShape = true, Analyses = [] } };
        var lower = candidate.Words[1];
        System.Func<string, string?> lowercase = word => word.ToLowerInvariant() == word ? null : word.ToLowerInvariant();
        Assert.Empty(Readiness.Assess(candidate with { Words = [capital, lower] }, null, null, "same", false, null, lowercase));

        var brokenLower = lower with { Morphology = lower.Morphology! with { Capped = true } };
        var reasons = Readiness.Assess(candidate with { Words = [capital, brokenLower] }, null, null, "same", false, null, lowercase);
        Assert.Contains(reasons, reason => reason.Contains("\"Alpha\""));
    }

    [Fact]
    public void ADerivedLowercaseTwinOfInvalidShapeDoesNotBlockButATypedOneStillCounts()
    {
        System.Func<string, string?> lowercase = word => word.ToLowerInvariant() == word ? null : word.ToLowerInvariant();
        var asked = Build("candidate", ("Cristo", true));
        var twin = SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word("cristo", false);
        twin = twin with { Morphology = twin.Morphology! with { InvalidShape = true, Analyses = [] } };
        var derived = asked with { Words = [asked.Words[0], twin] };
        Assert.Empty(Readiness.Assess(derived, null, null, "same", false, null, lowercase));

        // The same twin, typed by the person: it is in the Selection and counts.
        var typed = derived with { Selection = Selection.Create("test", ["Cristo", "cristo"]) };
        var reasons = Readiness.Assess(typed, null, null, "same", false, null, lowercase);
        Assert.Contains(reasons, reason => reason.Contains("\"cristo\""));

        // A typed word of invalid shape with no typed original still counts.
        var alone = Build("candidate", ("cristo", true));
        alone = alone with { Words = [twin] };
        Assert.Contains(Readiness.Assess(alone, null, null, "same", false, null, lowercase), reason => reason.Contains("\"cristo\""));
    }

    private static CorrectnessAssessment InvalidShapeWord(CorrectnessAssessment assessment, string? reason, bool invalid = true)
    {
        var word = assessment.Words[0];
        var morphology = word.Morphology! with
        {
            InvalidShape = invalid, Analyses = [],
            Refusal = reason is null ? null : new SIL.Motif.Contract.Responses.ParserRefusal("invalidShape", reason),
        };
        return assessment with { Words = [word with { Morphology = morphology }] };
    }

    [Fact]
    public void AWordInvalidShapeForTheSameReasonBeforeAndAfterDoesNotBlock()
    {
        var candidate = InvalidShapeWord(Build("candidate", ("don\u2019t", true)), "bad phoneme");
        var current = InvalidShapeWord(Build("current", ("don\u2019t", true)), "bad phoneme");
        Assert.Empty(Readiness.Assess(candidate, current, "same", "same", false));
    }

    [Fact]
    public void AWordInvalidShapeWithNoRecordedReasonOnEitherSideDoesNotBlock()
    {
        var candidate = InvalidShapeWord(Build("candidate", ("v2", true)), null);
        var current = InvalidShapeWord(Build("current", ("v2", true)), null);
        Assert.Empty(Readiness.Assess(candidate, current, "same", "same", false));
    }

    [Fact]
    public void AWordInvalidShapeOnOneSideOnlyStillBlocks()
    {
        var candidate = InvalidShapeWord(Build("candidate", ("v2", true)), null);
        var current = InvalidShapeWord(Build("current", ("v2", true)), null, invalid: false);
        Assert.Contains(Readiness.Assess(candidate, current, "same", "same", false), reason => reason.Contains("\"v2\""));
        Assert.Contains(Readiness.Assess(candidate, null, "same", "same", false), reason => reason.Contains("\"v2\""));
    }

    [Fact]
    public void AWordInvalidShapeForDifferentReasonsStillBlocks()
    {
        var candidate = InvalidShapeWord(Build("candidate", ("v2", true)), "reason one");
        var current = InvalidShapeWord(Build("current", ("v2", true)), "reason two");
        Assert.Contains(Readiness.Assess(candidate, current, "same", "same", false), reason => reason.Contains("\"v2\""));
    }

    [Fact]
    public void AWordWithAnInvalidShapeIsToldToUseOneWordPerLine()
    {
        var candidate = Build("candidate", ("alpha beta", true));
        var word = candidate.Words[0];
        candidate = candidate with
        {
            Words = [word with { Morphology = word.Morphology! with { InvalidShape = true, Analyses = [] } }],
        };
        var reasons = Readiness.Assess(candidate, null, null, "same", false);
        Assert.Contains(reasons, reason => reason.Contains("\"alpha beta\"") && reason.Contains("one word per line"));
    }

    [Fact]
    public void AnUnprojectableExtraReadingDoesNotNegateEveryApprovedMatch()
    {
        var candidate = Build("candidate", ("alpha", true));
        var word = candidate.Words[0];
        candidate = candidate with
        {
            Words = [word with { Morphology = word.Morphology! with { Unavailable = ["runtime root identity missing"] } }],
        };
        Assert.Empty(Readiness.Assess(candidate, null, null, "same", false));
    }

    [Fact]
    public void NoCandidate_GivesTheSingleReasonAndStops()
    {
        var reasons = Readiness.Assess(
            candidate: null, current: null, currentBaselineToken: null,
            candidateBaselineToken: "baseline-1", gateOnRegression: true);

        var reason = Assert.Single(reasons);
        Assert.Contains("no Assessment covers its current content", reason);
    }

    [Fact]
    public void DifferentBaselineTokens_AreStale()
    {
        var current = Build("current", ("alpha", true));
        var candidate = Build("candidate", ("alpha", true));

        var reasons = Readiness.Assess(
            candidate, current, currentBaselineToken: "baseline-old",
            candidateBaselineToken: "baseline-new", gateOnRegression: true);

        Assert.Contains(reasons, reason => reason.Contains("not been re-run since the project moved"));
    }

    [Fact]
    public void RegressionWithGateOn_IsAReason()
    {
        var current = Build("current", ("alpha", true), ("beta", true));
        var candidate = Build("candidate", ("alpha", false), ("beta", true));

        var reasons = Readiness.Assess(
            candidate, current, currentBaselineToken: "baseline-1",
            candidateBaselineToken: "baseline-1", gateOnRegression: true);

        Assert.Contains(reasons, reason => reason.Contains("would be a regression"));
    }

    [Fact]
    public void RegressionWithGateOff_IsNotAReason()
    {
        var current = Build("current", ("alpha", true), ("beta", true));
        var candidate = Build("candidate", ("alpha", false), ("beta", true));

        var reasons = Readiness.Assess(
            candidate, current, currentBaselineToken: "baseline-1",
            candidateBaselineToken: "baseline-1", gateOnRegression: false);

        Assert.Empty(reasons);
    }

    [Fact]
    public void SameBaseline_NoRegression_IsAllClear()
    {
        var current = Build("current", ("alpha", true), ("beta", true));
        var candidate = Build("candidate", ("alpha", true), ("beta", true));

        var reasons = Readiness.Assess(
            candidate, current, currentBaselineToken: "baseline-1",
            candidateBaselineToken: "baseline-1", gateOnRegression: true);

        Assert.Empty(reasons);
    }

    [Fact]
    public void IntroducedDroppedGrammarRefusesAndNamesTheObject()
    {
        var candidate = Build("candidate", ("alpha", true));
        var dropped = new DroppedGrammar([new("grammar.environment.invalid",
            [new DroppedGrammarObject("id/1", "PhEnvironment", "env", null)], "dropped")], 0);

        var decision = Readiness.Evaluate(candidate, null, null, "same", false, droppedGrammar: dropped);

        Assert.True(decision.HasDroppedGrammar);
        Assert.False(decision.IsRegression);
        var reason = Assert.Single(decision.Reasons);
        Assert.Contains("grammar.environment.invalid on PhEnvironment env (id/1)", reason);
    }

    [Fact]
    public void OmittedFindingsAreCountedInTheReason()
    {
        var candidate = Build("candidate", ("alpha", true));
        var dropped = new DroppedGrammar([new("grammar.environment.invalid", [], "dropped")], 0)
        {
            OmittedFindings = 7,
        };

        var decision = Readiness.Evaluate(candidate, null, null, "same", false, droppedGrammar: dropped);

        Assert.Contains("and 7 more", Assert.Single(decision.Reasons));
    }

    [Fact]
    public void PreExistingDroppedGrammarDoesNotRefuse()
    {
        var candidate = Build("candidate", ("alpha", true));

        var decision = Readiness.Evaluate(candidate, null, null, "same", false, droppedGrammar: new DroppedGrammar([], 3));

        Assert.Empty(decision.Reasons);
        Assert.False(decision.HasDroppedGrammar);
    }

    [Fact]
    public void AnUncheckedDroppedGrammarResultRefusesOnlyWhenNothingElseDoes()
    {
        var candidate = Build("candidate", ("alpha", true));
        var unchecked_ = DroppedGrammar.NotChecked("no parser");

        var alone = Readiness.Evaluate(candidate, null, null, "same", false, droppedGrammar: unchecked_);
        var withStale = Readiness.Evaluate(candidate, null, "old", "new", false, droppedGrammar: unchecked_);

        Assert.Equal("dropped grammar was not checked (no parser); run a new Trial", Assert.Single(alone.Reasons));
        Assert.False(alone.HasDroppedGrammar);
        Assert.DoesNotContain(withStale.Reasons, reason => reason.Contains("not checked"));
    }

    [Fact]
    public void NoDroppedGrammarJudgmentLeavesReadinessAsItWas()
    {
        var candidate = Build("candidate", ("alpha", true));

        Assert.Empty(Readiness.Evaluate(candidate, null, null, "same", false).Reasons);
    }

    [Theory]
    [InlineData("memory-capped", true)]
    [InlineData("capped", true)]
    [InlineData("memory-capped", false)]
    [InlineData("", true)]
    public void AnExpectedCappedWordStoppedOnMemoryOrWorkLimitIsExcused(string outcome, bool capped)
    {
        var candidate = Build("candidate", ("alpha", true), ("beta", false));
        var word = candidate.Words[1];
        candidate = candidate with
        {
            Words = [candidate.Words[0], word with { Outcome = outcome, Morphology = word.Morphology! with { Capped = capped, Analyses = [] } }],
        };
        var excused = new HashSet<string>(StringComparer.Ordinal) { "beta" };

        Assert.Empty(Readiness.Evaluate(candidate, null, "same", "same", true, expectedCappedWords: excused).Reasons);
    }

    [Fact]
    public void AnExpectedCappedWordMatchesAcrossNfcAndNfd()
    {
        var nfd = "cafe\u0301";
        var nfc = "caf\u00e9";
        var candidate = Build("candidate", (nfd, false));
        var word = candidate.Words[0];
        candidate = candidate with
        {
            Words = [word with { Outcome = "memory-capped", Morphology = word.Morphology! with { Capped = true, Analyses = [] } }],
        };
        var excused = new HashSet<string>(StringComparer.Ordinal) { nfc };

        Assert.Empty(Readiness.Evaluate(candidate, null, "same", "same", true, expectedCappedWords: excused).Reasons);
    }

    [Fact]
    public void AnUnexcusedCappedWordStillBlocksReadiness()
    {
        var candidate = Build("candidate", ("alpha", true), ("beta", false));
        var word = candidate.Words[1];
        candidate = candidate with
        {
            Words = [candidate.Words[0], word with { Outcome = "memory-capped", Morphology = word.Morphology! with { Capped = true, Analyses = [] } }],
        };

        var decision = Readiness.Evaluate(candidate, null, "same", "same", true,
            expectedCappedWords: new HashSet<string>(StringComparer.Ordinal) { "alpha" });

        Assert.Contains(decision.Reasons, reason => reason.Contains("\"beta\"") && reason.Contains("memory limit"));
    }

    [Theory]
    [InlineData("timed-out-and-capped")]
    [InlineData("invalid-shape")]
    [InlineData("unavailable")]
    [InlineData("refusal")]
    [InlineData("orphan")]
    [InlineData("outcome-timed-out")]
    [InlineData("outcome-killed")]
    [InlineData("outcome-skipped")]
    [InlineData("outcome-stopped")]
    [InlineData("outcome-unknown")]
    public void AnExpectedCappedWordThatAlsoTimedOutOrFailedChecksStillBlocks(string defect)
    {
        var candidate = Build("candidate", ("beta", false));
        var word = candidate.Words[0];
        var morphology = word.Morphology! with { Capped = true, Analyses = [] };
        var outcome = "memory-capped";
        var correctness = word.Correctness!;
        switch (defect)
        {
            case "timed-out-and-capped": morphology = morphology with { TimedOut = true }; break;
            case "invalid-shape": morphology = morphology with { InvalidShape = true }; break;
            case "unavailable": morphology = morphology with { Unavailable = ["missing root identity"] }; break;
            case "refusal": morphology = morphology with { Refusal = new ParserRefusal("err", "parser refused") }; break;
            case "orphan":
                correctness = correctness with
                {
                    Expectations = [new ApprovedMorphology([new ApprovedMorph(null, null, null, [])])],
                };
                break;
            case "outcome-timed-out": outcome = "timed-out"; break;
            case "outcome-killed": outcome = "killed"; break;
            case "outcome-skipped": outcome = "skipped"; break;
            case "outcome-stopped": outcome = "stopped"; break;
            case "outcome-unknown": outcome = "future-stop"; break;
        }
        candidate = candidate with { Words = [word with { Outcome = outcome, Morphology = morphology, Correctness = correctness }] };

        var decision = Readiness.Evaluate(candidate, null, "same", "same", true,
            expectedCappedWords: new HashSet<string>(StringComparer.Ordinal) { "beta" });

        Assert.NotEmpty(decision.Reasons);
    }

    [Fact]
    public void AnExpectedCappedWordDoesNotCauseAFalseCoverageDropInRegressionCheck()
    {
        var current = Build("current", ("alpha", false), ("beta", true));
        var candidate = Build("candidate", ("alpha", false), ("beta", false));
        var capped = candidate.Words[1] with
        {
            Outcome = "memory-capped",
            Morphology = candidate.Words[1].Morphology! with { Capped = true, Analyses = [] },
        };
        candidate = candidate with { Words = [candidate.Words[0], capped] };

        var decision = Readiness.Evaluate(candidate, current, "same", "same", true,
            expectedCappedWords: new HashSet<string>(StringComparer.Ordinal) { "beta" });

        Assert.False(decision.IsRegression);
        Assert.Empty(decision.Reasons);
    }

    [Fact]
    public void AnExpectedCappedWordThatActuallyFinishedIsStillRegressionChecked()
    {
        var current = Build("current", ("alpha", true));
        var candidate = Build("candidate", ("alpha", false));

        var decision = Readiness.Evaluate(candidate, current, "same", "same", true,
            expectedCappedWords: new HashSet<string>(StringComparer.Ordinal) { "alpha" });

        Assert.True(decision.IsRegression);
    }

    [Fact]
    public void AnUnexcusedWordStillTriggersRegressionAlongsideAnExpectedCappedWord()
    {
        var current = Build("current", ("alpha", true), ("beta", true));
        var candidate = Build("candidate", ("alpha", false), ("beta", false));
        var capped = candidate.Words[1] with
        {
            Outcome = "memory-capped",
            Morphology = candidate.Words[1].Morphology! with { Capped = true, Analyses = [] },
        };
        candidate = candidate with { Words = [candidate.Words[0], capped] };

        var decision = Readiness.Evaluate(candidate, current, "same", "same", true,
            expectedCappedWords: new HashSet<string>(StringComparer.Ordinal) { "beta" });

        Assert.True(decision.IsRegression);
        Assert.Contains(decision.Reasons, reason => reason.Contains("would be a regression") && reason.Contains("alpha"));
    }

    [Theory]
    [InlineData("timed-out")]
    [InlineData("killed")]
    [InlineData("unavailable")]
    [InlineData("refusal")]
    public void AWordWhoseBeforeRowDidNotCompleteOrCapIsNotExcusedAsExpectedCapped(string beforeDefect)
    {
        var current = Build("current", ("beta", false));
        var beforeWord = current.Words[0];
        var beforeMorph = beforeWord.Morphology!;
        var beforeOutcome = "analysed";
        switch (beforeDefect)
        {
            case "timed-out":
                beforeMorph = beforeMorph with { TimedOut = true };
                beforeOutcome = "timed-out";
                break;
            case "killed": beforeOutcome = "killed"; break;
            case "unavailable": beforeMorph = beforeMorph with { Unavailable = ["missing root identity"] }; break;
            case "refusal": beforeMorph = beforeMorph with { Refusal = new ParserRefusal("err", "parser refused") }; break;
        }
        current = current with { Words = [beforeWord with { Outcome = beforeOutcome, Morphology = beforeMorph }] };
        var candidate = Build("candidate", ("beta", false));
        candidate = candidate with
        {
            Words = [candidate.Words[0] with
            {
                Outcome = "memory-capped",
                Morphology = candidate.Words[0].Morphology! with { Capped = true, Analyses = [] },
            }],
        };

        var decision = Readiness.Evaluate(candidate, current, "same", "same", true,
            expectedCappedWords: new HashSet<string>(StringComparer.Ordinal) { "beta" });

        Assert.Contains(decision.Reasons, reason => reason.Contains("\"beta\"") && reason.Contains("memory limit"));
    }

    [Fact]
    public void GateJudgesWordsStillRefusesDuplicateNfdJoinKeysWithWordsOnly()
    {
        var candidate = Build("candidate", ("alpha", true));
        var duplicateBefore = new[] { "caf\u00e9", "cafe\u0301" };

        var refused = Readiness.Evaluate(candidate, null, "same", "same", gateOnRegression: true,
            gateJudgesWords: true, currentJoinCheckOnly: ("pangloss", duplicateBefore));
        var distinct = Readiness.Evaluate(candidate, null, "same", "same", gateOnRegression: true,
            gateJudgesWords: true, currentJoinCheckOnly: ("pangloss", ["alpha", "beta"]));
        var otherAssessor = Readiness.Evaluate(candidate, null, "same", "same", gateOnRegression: true,
            gateJudgesWords: true, currentJoinCheckOnly: ("other-assessor", duplicateBefore));

        Assert.Contains(refused.Reasons, reason => reason.Contains("regression check could not run"));
        Assert.Empty(distinct.Reasons);
        Assert.Empty(otherAssessor.Reasons);
    }

    [Fact]
    public void GateJudgesWordsStillRefusesDuplicateNfdJoinKeysAndSkipsRegressionFinding()
    {
        var candidate = Build("candidate", ("alpha", false));
        var duplicateCurrent = Build("current", ("caf\u00e9", true), ("cafe\u0301", true));
        var regressedCurrent = Build("current-regressed", ("alpha", true));

        var ambiguous = Readiness.Evaluate(candidate, duplicateCurrent, "same", "same", gateOnRegression: true,
            gateJudgesWords: true);
        var gateSkipsRegression = Readiness.Evaluate(candidate, regressedCurrent, "same", "same", gateOnRegression: true,
            gateJudgesWords: true);
        var nonGateReportsRegression = Readiness.Evaluate(candidate, regressedCurrent, "same", "same", gateOnRegression: true,
            gateJudgesWords: false);

        Assert.Contains(ambiguous.Reasons, reason => reason.Contains("regression check could not run"));
        Assert.Empty(gateSkipsRegression.Reasons);
        Assert.True(nonGateReportsRegression.IsRegression);
    }

    private static CorrectnessAssessment Build(string assessmentId, params (string Word, bool Analysed)[] words)
    {
        var selection = Selection.Create("test", words.Select(w => w.Word));
        var assessedWords = words
            .Select(w => SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word(w.Word, w.Analysed))
            .ToArray();
        return new CorrectnessAssessment(
            assessmentId, "pangloss", "none", "1",
            new StoredScope.Trial("all", Array.Empty<string>(), Array.Empty<AssessmentKind>(),
                TimeSpan.FromSeconds(1), SIL.Motif.Contract.Assess.ParserWorkLimit.Default),
            selection, GrammarSha, assessedWords);
    }
}
