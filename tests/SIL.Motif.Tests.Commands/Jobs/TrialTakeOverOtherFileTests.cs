using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using SIL.Motif.Commands.Assess;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>A Trial takes Before rows from another file only once a sample of them agrees.</summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class TrialTakeOverOtherFileTests(TrialTakeOverProject shared)
    : TrialTakeOverTestBase(shared), IClassFixture<TrialTakeOverProject>
{
    private static readonly string[] Many = Enumerable.Range(0, 450).Select(index => $"word{index:000}").ToArray();

    [Fact]
    public async Task FewerBeforeWordsFromAnotherFileThanASampleIsWorthAreAllParsed()
    {
        Prepare(keepsGrammar: true);
        await FirstTrialAsync(Words);
        SaveAWordformAndCaptureAgain();
        NewProposal("take-over-after-save");
        var parsed = Batches().Count;

        var second = await TrialAsync(Words);

        // The Before side is the earlier save's, so its rows need a sample, and three are too few to be worth one.
        Assert.True(Names(Assert.Single(Batches().Skip(parsed)), Words));
        Assert.Null(second.TakenOver);
    }

    [Fact]
    public async Task ABeforeSideFromAnotherFileGivesItsWordsOnceASampleAgrees()
    {
        Prepare(keepsGrammar: true);
        await FirstTrialAsync(Many);
        SaveAWordformAndCaptureAgain();
        NewProposal("take-over-sampled");
        var parsed = Batches().Count;

        var second = await TrialAsync(Many);

        Assert.Equal(StoredParses.OtherFileSampleSize, Assert.Single(Batches().Skip(parsed)).Split(',').Length);
        Assert.Equal(Many.Length - StoredParses.OtherFileSampleSize, second.TakenOver!.Words);
        Assert.Equal(second.TakenOver.Words, second.TakenOver.WordsFromBefore);
        Assert.Equal(StoredParses.OtherFileSampleSize, second.TakenOver.SampledWords);
        Assert.Null(second.TakenOver.Warning);
        Assert.Equal("200 parsed, 200 of them sampled; 250 taken, 250 from before",
            Phase(second.Result, TrialPhaseNames.ParseAfter).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task AWrongBoundRowIsWarnedAboutOnceAndTheNextTrialParsesItsRunsWordsAgain()
    {
        Prepare(keepsGrammar: true);
        var first = await FirstTrialAsync(Many);
        SaveWordformsAndCaptureAgain(Many);
        Bind(BeforeAssessmentsOf(first.JobId));
        NewProposal("take-over-wrong-row");
        var parsed = Batches().Count;
        var odd = "";

        // Every word is a gain target, so whichever the sample hits is a word the gate judges.
        var second = await TrialAsync(Many, gain: Many, onQueued: jobId =>
        {
            odd = SampleOf(jobId)[0];
            Behave(new { words = new[] { Analysed(odd) } });
        });

        Assert.Equal(0, second.TakenOver!.Words);
        Assert.Equal([odd], second.TakenOver.WrongBaselineWords!);
        Assert.StartsWith("1 stored Baseline result(s) disagree with a fresh parse: " + odd + ".",
            second.TakenOver.Warning, StringComparison.Ordinal);
        Assert.Contains("--all-wordforms", second.TakenOver.Warning, StringComparison.Ordinal);
        // The sample's fresh answers stand, so no word is parsed twice.
        Assert.Equal(Many.Length, Batches().Skip(parsed).Sum(batch => batch.Split(',').Length));
        var report = ReportOf(second.JobId);
        Assert.Contains(report.Limitations, item => item.Code == TrialGateEvaluation.BaselineRowsDisagree);
        Assert.Contains(report.Gate!.Holds!, hold => hold.Kind == TrialHoldKind.NotMeasuredCases);
        parsed = Batches().Count;

        // The same Proposal again, with no command in between: the Before side parses the Baseline afresh.
        var third = await TrialAsync(Many, gain: Many);

        Assert.Equal(Many.Length, Batches().Skip(parsed).First().Split(',').Length);
        Assert.Null(third.TakenOver!.Warning);
        var rerun = ReportOf(third.JobId);
        Assert.DoesNotContain(rerun.Limitations, item => item.Code == TrialGateEvaluation.BaselineRowsDisagree);
        Assert.DoesNotContain(rerun.Gate!.Holds ?? [], hold => hold.Kind == TrialHoldKind.NotMeasuredCases);
        parsed = Batches().Count;

        var fourth = await TrialAsync(Many, gain: Many);

        // The fresh Before rows serve and every After word is taken, so nothing is parsed.
        Assert.Empty(Batches().Skip(parsed));
        Assert.Equal((Many.Length, null), (fourth.TakenOver!.Words, fourth.TakenOver.Warning));
    }

    [Fact]
    public async Task AMeasurementOfThisBaselineServesItsWordsAheadOfBoundRows()
    {
        Prepare(keepsGrammar: true);
        var first = await FirstTrialAsync(Many);
        SaveWordformsAndCaptureAgain(Many);
        Bind(BeforeAssessmentsOf(first.JobId));
        // One word stops in the measurement, so its bound row is the only finished one.
        Behave(new { words = new[] { new { word = "word007", outcome = "capped" } } });
        var assessed = AssessCommand.Assess(
            new AssessRequest(_project.FwDataPath, new SelectionRequest(true, [], [], false, null)),
            _project.ManagedRoot, Parser, null, CancellationToken.None);
        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        Behave(new { });
        NewProposal("take-over-after-assess");
        var parsed = Batches().Count;

        var second = await TrialAsync(Many);

        // The Before side parses nothing, and only the word that still rests on a bound row is parsed After.
        var after = Assert.Single(Batches().Skip(parsed)).Split(',');
        Assert.Contains("word007", after);
        Assert.Equal(StoredParses.SampleSize + 1, after.Length);
        Assert.Null(second.TakenOver!.Warning);
    }

    [Fact]
    public async Task AWrongRowOfALowercaseFormLeavesTheCapitalisedWordUnmeasured()
    {
        Prepare(keepsGrammar: true);
        var capitalised = Enumerable.Range(0, 250).Select(index => $"Word{index:000}").ToArray();
        var first = await FirstTrialAsync(capitalised);
        SaveWordformsAndCaptureAgain(capitalised);
        Bind(BeforeAssessmentsOf(first.JobId));
        NewProposal("take-over-wrong-lowercase");
        var parsed = capitalised.Concat(capitalised.Select(word => word.ToLowerInvariant())).ToArray();
        var odd = "";

        var second = await TrialAsync(capitalised, gain: capitalised, onQueued: jobId =>
        {
            var sample = SampleOf(jobId, parsed);
            odd = sample.First(word => word[0] == 'w' && !sample.Contains("W" + word[1..]));
            Behave(new { words = new[] { Analysed(odd) } });
        });

        Assert.Equal([odd], second.TakenOver!.WrongBaselineWords!);
        Assert.Contains(ReportOf(second.JobId).Gate!.Holds!, hold => hold.Kind == TrialHoldKind.NotMeasuredCases);
    }

    [Fact]
    public async Task EachRunGivesItsWordsOnlyOnItsOwnSample()
    {
        Prepare(keepsGrammar: true);
        var larger = Many[..400];
        var smaller = Enumerable.Range(0, 60).Select(index => $"other{index:00}").ToArray();
        var first = await FirstTrialAsync(larger);
        NewProposal("take-over-second-run");
        var other = await TrialAsync(smaller);
        SaveWordformsAndCaptureAgain([.. larger, .. smaller]);
        Bind([.. BeforeAssessmentsOf(first.JobId), .. BeforeAssessmentsOf(other.JobId)]);
        NewProposal("take-over-two-runs");
        var parsed = Batches().Count;
        string[] drawn = [];

        // The smaller run draws its floor, and half of that stops.
        var third = await TrialAsync([.. larger, .. smaller], onQueued: jobId =>
        {
            drawn = SampleOf(jobId, smaller, StoredParses.RunSampleFloor);
            Behave(new { words = drawn.Take(15).Select(word => new { word, outcome = "memory-capped" }).ToArray() });
        });

        var batches = Batches().Skip(parsed).SelectMany(batch => batch.Split(',')).ToArray();
        Assert.All(smaller, word => Assert.Contains(word, batches));
        Assert.Equal((400 - 174, 0), (third.TakenOver!.Words, third.TakenOver.SampleDifferences));
        Assert.Equal(174 + 60, batches.Distinct().Count());
    }

    [Fact]
    public async Task ASampleThatComparesTooFewWordsParsesEveryWord()
    {
        Prepare(keepsGrammar: true);
        await FirstTrialAsync(Many);
        SaveAWordformAndCaptureAgain();
        NewProposal("take-over-stopped-sample");
        var parsed = Batches().Count;

        var second = await TrialAsync(Many, onQueued: jobId => Behave(new
        {
            words = SampleOf(jobId).Take(60).Select(word => new { word, outcome = "memory-capped" }).ToArray(),
        }));

        Assert.Equal(0, second.TakenOver!.Words);
        Assert.Contains("only 140 sampled word(s)", second.TakenOver.NotTakenReason, StringComparison.Ordinal);
        // A second batch takes the sample's fresh answers from the first, so count the words across them.
        Assert.Equal(Many.Length, Batches().Skip(parsed).SelectMany(batch => batch.Split(',')).Distinct().Count());
    }

    [Fact]
    public async Task AChangedGrammarParsesEveryWordOfABeforeSideFromAnotherFile()
    {
        Prepare();
        await FirstTrialAsync(Many);
        SaveAWordformAndCaptureAgain();
        NewProposal("take-over-changed-grammar");
        var parsed = Batches().Count;

        var second = await TrialAsync(Many);

        Assert.Null(second.TakenOver);
        Assert.Equal(Many.Length, Assert.Single(Batches().Skip(parsed)).Split(',').Length);
    }

    // The Trial's own choice of the rows it checks, by its job id.
    private static string[] SampleOf(string jobId, string[]? words = null, int count = StoredParses.OtherFileSampleSize) =>
        (words ?? Many)
            .OrderBy(word => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(jobId + "\n" + word))),
                StringComparer.Ordinal)
            .Take(count).ToArray();

    private static object Analysed(string word) => new
    {
        word,
        outcome = "complete",
        analyses = new[]
        {
            new
            {
                morphs = new[]
                {
                    new
                    {
                        form = Guid.NewGuid().ToString("D"), msa = Guid.NewGuid().ToString("D"),
                        inflType = (string?)null, guessedString = (string?)null,
                    },
                },
            },
        },
    };

    private void Bind(IReadOnlyList<string> assessmentIds)
    {
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var project = new ProjectLocator(Path.GetFullPath(_project.FwDataPath),
            Path.GetFileNameWithoutExtension(_project.FwDataPath));
        var current = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!.Token;
        new BeforeAssessmentBindingRepository(database).BindAll([.. assessmentIds], current.SemanticIdentity);
    }

    private ReportView ReportOf(string jobId)
    {
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var reports = new ReviewReportRepository(database);
        return reports.ReadManifest(new ReviewReportId(reports.ReadLatestForTrial(jobId)!.Value.ReportId))!.Summary;
    }
}
