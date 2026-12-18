using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Workset;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Pins <c>hypothesis test --non-words</c> over a real, file-backed project whose words are known.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class HypothesisNonWordsTests(PristineProjectFixture pristine)
{
    // The Texts hold kaonan, baha, bahaan and lisan, so a swapped final n is not a word there.
    private static string AddHypothesis(string project, params string[] predictions)
    {
        var added = HypothesisCommands.Add(new AddHypothesisRequest(project, "1.0",
            new HypothesisDraft("m becomes n.", "environment", "m>n", "none-found", Predictions: predictions)));
        Assert.True(added.Succeeded, added.Refusal?.Message);
        return added.Value!.Hypothesis.HypothesisId;
    }

    private static CommandOutcome<SIL.Motif.Contract.Responses.HypothesisResponse> Test(string project, string id, string? nonWords,
        HypothesisTestResult? result = null) =>
        HypothesisCommands.RecordTest(new RecordHypothesisTestRequest(project, "1.0", id, result ?? new HypothesisTestResult(), nonWords), TestActors.Person);

    [Fact]
    public void TheRatesAndTheRecordedTestComeFromTheWordsOfTheProject()
    {
        var project = GroupCorpusFixture.Create(pristine);
        var id = AddHypothesis(project, "kaonan", "bahaan", "kaoman");
        var outcome = Test(project, id, "letter-swap:2");
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var nonWords = outcome.Value!.NonWords!;
        Assert.Equal("letter-swap", nonWords.Kind);
        Assert.Equal(2, nonWords.Requested);
        Assert.Equal(2, nonWords.Forms);
        Assert.InRange(nonWords.RealHits, 0, 2);
        Assert.Equal(Math.Round(nonWords.RealHits / 2.0, 4), nonWords.RealRate);
        Assert.Equal(WorksetPlanner.DefaultSeed(id), nonWords.Seed);
        var test = Assert.Single(outcome.Value.Hypothesis.Tests);
        Assert.Equal(2, test.PredictedForms);
        Assert.Equal(nonWords.RealHits, test.RuleHits);
        Assert.Equal(nonWords.NonWordHits, test.Controls["letter-swap"]);
        Assert.Equal("UNDECIDED", test.Verdict);
        var again = Test(project, id, "letter-swap:2").Value!.NonWords!;
        Assert.Equal(nonWords.Letters, again.Letters);
        Assert.Equal((nonWords.RealHits, nonWords.NonWordHits, nonWords.Seed), (again.RealHits, again.NonWordHits, again.Seed));
    }

    [Fact]
    public void ARealWordPredictionScoresAboveTheNonWordsMadeFromIt()
    {
        var project = GroupCorpusFixture.Create(pristine);
        var id = AddHypothesis(project, "kaonan", "bahaan");
        var nonWords = Test(project, id, "letter-swap").Value!.NonWords!;
        Assert.Equal(2, nonWords.Forms);
        Assert.Equal(2, nonWords.RealHits);
        Assert.Equal(1.0, nonWords.RealRate);
        Assert.Equal(0, nonWords.NonWordHits);
        Assert.Equal(0.0, nonWords.NonWordRate);
    }

    [Theory]
    [InlineData("letter-swap:0")]
    [InlineData("letter-swap:1001")]
    [InlineData("letter-swap:x")]
    [InlineData("shuffle")]
    public void ASpecThatIsNotLetterSwapWithACountIsRefused(string spec)
    {
        var project = GroupCorpusFixture.Create(pristine);
        var id = AddHypothesis(project, "kaonan");
        Assert.Equal(RefusalCodes.HypothesisInvalid, Test(project, id, spec).Refusal?.Code);
    }

    [Fact]
    public void HandFilledCountsAndNonWordsTogetherAreRefused()
    {
        var project = GroupCorpusFixture.Create(pristine);
        var id = AddHypothesis(project, "kaonan");
        var outcome = Test(project, id, "letter-swap", new HypothesisTestResult("PASS", 25, 60));
        Assert.Equal(RefusalCodes.HypothesisInvalid, outcome.Refusal?.Code);
    }

    [Fact]
    public void AChangeWithNoFormToSwapIsRefusedAndRecordsNothing()
    {
        var project = GroupCorpusFixture.Create(pristine);
        var id = AddHypothesis(project, "kaoma");
        var outcome = Test(project, id, "letter-swap");
        Assert.Equal(RefusalCodes.HypothesisInvalid, outcome.Refusal?.Code);
    }
}
