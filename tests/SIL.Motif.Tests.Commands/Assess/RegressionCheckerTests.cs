using System.Linq;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using Xunit;

namespace SIL.Motif.Tests.Assess;

/// <summary>
/// Covers what counts as a regression (ADR 0020 decision 5): coverage dropping, and an approved analysis no
/// longer being produced. Both signals come from a pair of <c>Correctness</c> Assessments, never from a bare
/// percentage.
/// </summary>
public sealed class RegressionCheckerTests
{
    [Fact]
    public void LosingOneMatchedReadingIsARegressionEvenWhenNeitherWordWasFullyCovered()
    {
        var original = SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word("alpha", true);
        var first = original.Morphology!.Analyses[0];
        var second = first with { Morphs = [first.Morphs[0] with { Form = "33333333-3333-3333-3333-333333333333" }] };
        var third = first with { Morphs = [first.Morphs[0] with { Form = "44444444-4444-4444-4444-444444444444" }] };
        var expected = new[] { first, second, third }.Select(value =>
            new SIL.Motif.Contract.Responses.ApprovedMorphology(value.Morphs.Select(morph =>
                new SIL.Motif.Contract.Responses.ApprovedMorph(morph.Form, morph.Msa, morph.InflType, [])).ToArray())).ToArray();
        var beforeEvidence = original.Morphology with { Analyses = [first, second] };
        var afterEvidence = original.Morphology with { Analyses = [first] };
        var before = original with { Morphology = beforeEvidence, Correctness = MorphologyCorrectness.Compare(beforeEvidence, expected) };
        var after = original with { Morphology = afterEvidence, Correctness = MorphologyCorrectness.Compare(afterEvidence, expected) };
        var previous = Build("previous", ("alpha", true)) with { Words = [before] };
        var candidate = previous with { AssessmentId = "candidate", Words = [after] };
        var finding = RegressionChecker.Check(previous, candidate)!;
        Assert.False(finding.CoverageDropped);
        Assert.Single(finding.LostAnalyses);
        Assert.True(finding.IsRegression);
    }

    private const string GrammarSha = "sha256:" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void NoPreviousAssessment_IsNotARegression()
    {
        var candidate = Build("candidate", ("alpha", true), ("beta", true));

        var finding = RegressionChecker.Check(null, candidate);

        Assert.Null(finding);
    }

    [Fact]
    public void AWordThatLosesItsApprovedAnalysis_IsARegression()
    {
        var previous = Build("previous", ("alpha", true), ("beta", true));
        var candidate = Build("candidate", ("alpha", false), ("beta", true));

        var finding = RegressionChecker.Check(previous, candidate);

        Assert.NotNull(finding);
        Assert.True(finding!.IsRegression);
        Assert.Single(finding.LostAnalyses);
        Assert.Equal("alpha", finding.LostAnalyses[0].Word);
        Assert.Contains("alpha", finding.Describe());
    }

    [Fact]
    public void DifferentWordSetsCheckLostReadingsOnTheSharedWords()
    {
        var previous = Build("previous", ("alpha", true), ("beta", true));
        var candidate = Build("candidate", ("alpha", false), ("gamma", true));

        var finding = RegressionChecker.Check(previous, candidate)!;
        Assert.True(finding.IsRegression);
        Assert.Equal("alpha", Assert.Single(finding.LostAnalyses).Word);
        Assert.True(finding.CoverageDropped);
    }

    [Fact]
    public void CoverageDropping_WithNoWordLevelLoss_IsStillARegression()
    {
        var previous = Build("previous", ("alpha", true), ("beta", true));
        var withoutExpectations = SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word("gamma", false);
        previous = previous with
        {
            Selection = Selection.Create("test", ["alpha", "beta", "gamma"]),
            Words = [.. previous.Words, withoutExpectations with
                { Correctness = MorphologyCorrectness.Compare(withoutExpectations.Morphology!, []) }],
        };
        var candidate = Build("candidate", ("alpha", true), ("beta", true), ("gamma", false));

        var finding = RegressionChecker.Check(previous, candidate)!;

        Assert.True(finding.CoverageDropped);
        Assert.True(finding.IsRegression);
        Assert.Empty(finding.LostAnalyses);
    }

    [Fact]
    public void CoverageOnDifferentWordSetsUsesOnlyTheirSharedWords()
    {
        var previous = Build("previous", ("alpha", true), ("beta", true));
        var candidate = Build("candidate", ("alpha", true), ("gamma", false));

        var finding = RegressionChecker.Check(previous, candidate)!;

        Assert.False(finding.IsRegression);
        Assert.Equal(1, finding.PreviousCoverage.Adjudicated);
        Assert.Equal(1, finding.CandidateCoverage.Adjudicated);
    }

    [Fact]
    public void NoSharedWordsCannotBeCompared()
    {
        var previous = Build("previous", ("alpha", true));
        var candidate = Build("candidate", ("beta", true));

        var finding = RegressionChecker.Check(previous, candidate)!;

        Assert.False(finding.CanCompare);
        Assert.False(finding.IsRegression);
        Assert.Contains("could not compare", finding.Describe());
    }

    [Fact]
    public void NothingWorse_IsNotARegression()
    {
        var previous = Build("previous", ("alpha", true), ("beta", false));
        var candidate = Build("candidate", ("alpha", true), ("beta", true));

        var finding = RegressionChecker.Check(previous, candidate);

        Assert.NotNull(finding);
        Assert.False(finding!.IsRegression);
    }

    [Fact]
    public void DifferentAssessors_AreNotComparable_AndYieldNoFinding()
    {
        var previous = Build("previous", assessor: "pangloss", words: [("alpha", true)]);
        var candidate = Build("candidate", assessor: "hermit-crab", words: [("alpha", false)]);

        var finding = RegressionChecker.Check(previous, candidate);

        Assert.Null(finding);
    }

    [Fact]
    public void AWordStoredComposedInOneAssessmentAndDecomposedInTheOtherIsStillCheckedForALostReading()
    {
        const string composed = "\u0BAA\u0BCA\u0BA9\u0BCD";
        const string decomposed = "\u0BAA\u0BC6\u0BBE\u0BA9\u0BCD";
        var previous = Build("previous", (composed, true), ("beta", true));
        var candidate = Build("candidate", (decomposed, false), ("beta", true));

        var finding = RegressionChecker.Check(previous, candidate)!;

        Assert.True(finding.CanCompare);
        Assert.True(finding.IsRegression);
        Assert.Equal(decomposed.Normalize(System.Text.NormalizationForm.FormD),
            Assert.Single(finding.LostAnalyses).Word.Normalize(System.Text.NormalizationForm.FormD));
        Assert.Equal(2, finding.PreviousCoverage.Adjudicated);
    }

    [Fact]
    public void AnAssessmentHoldingBothSpellingsOfOneWordCannotBeCheckedAndSaysSo()
    {
        const string composed = "\u0BAA\u0BCA\u0BA9\u0BCD";
        var decomposed = composed.Normalize(System.Text.NormalizationForm.FormD);
        var previous = Build("previous", (decomposed, true));
        var candidate = Build("candidate", (composed, true), (decomposed, true));

        var refusal = Assert.Throws<AmbiguousWordCasesException>(() => RegressionChecker.Check(previous, candidate));

        Assert.Contains("Run the Trial again", refusal.Message);
    }

    [Fact]
    public void ACheckThatCouldNotRunBecauseOfBothSpellingsMakesAProposalNotReady()
    {
        const string composed = "\u0BAA\u0BCA\u0BA9\u0BCD";
        var decomposed = composed.Normalize(System.Text.NormalizationForm.FormD);
        var current = Build("current", (decomposed, true));
        var candidate = Build("candidate", (composed, true), (decomposed, true));

        var decision = Readiness.Evaluate(candidate, current, "token", "token", gateOnRegression: true);

        var reason = Assert.Single(decision.Reasons);
        Assert.StartsWith("its regression check could not run", reason);
        Assert.Contains("Run the Trial again", reason);
        Assert.False(decision.IsRegression);
    }

    [Fact]
    public void AGatedCheckThatCouldNotRunStillMakesAProposalNotReady()
    {
        const string composed = "\u0BAA\u0BCA\u0BA9\u0BCD";
        var decomposed = composed.Normalize(System.Text.NormalizationForm.FormD);
        var current = Build("current", (decomposed, true));
        var candidate = Build("candidate", (composed, true), (decomposed, true));

        var decision = Readiness.Evaluate(candidate, current, "token", "token", gateOnRegression: true,
            gateJudgesWords: true);

        Assert.StartsWith("its regression check could not run", Assert.Single(decision.Reasons));
    }

    private static CorrectnessAssessment Build(
        string assessmentId, params (string Word, bool Analysed)[] words) =>
        Build(assessmentId, "pangloss", words);

    private static CorrectnessAssessment Build(
        string assessmentId, string assessor, (string Word, bool Analysed)[] words)
    {
        var selection = Selection.Create("test", words.Select(w => w.Word));
        var assessedWords = words
            .Select(w => SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word(w.Word, w.Analysed))
            .ToArray();
        return new CorrectnessAssessment(
            assessmentId, assessor, "none", "1",
            new StoredScope.Trial("all", Array.Empty<string>(), Array.Empty<AssessmentKind>(),
                TimeSpan.FromSeconds(1), SIL.Motif.Contract.Assess.ParserWorkLimit.Default),
            selection, GrammarSha, assessedWords);
    }
}
