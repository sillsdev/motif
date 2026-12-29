using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;
using Cases = SIL.Motif.Tests.Commands.Review.AmbiguityPatternGateTests;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>The report's gate, which Apply reads, accepts the doubles an approved ambiguity pattern accepts.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class AmbiguityPatternReportGateTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();

    public void Dispose()
    {
        AmbiguityPatternRule.PatternsForTests.Value = null;
        _parser?.Dispose();
    }

    private static readonly GuidePatternMatcher Matcher =
        GuidePatternMatcher.Of([Cases.Pattern(7, forms: [[10], [20, 30]])]);

    private static ProposalCompareExports.FormSpec Word(string form, ReadingSignature[] before, ReadingSignature[] after) =>
        new(form, [], []) { BeforeSignatures = before, AfterSignatures = after };

    private static ProposalCompareExports.FormSpec Fits(string form) =>
        Word(form, [Cases.Reading(10)], [Cases.Reading(10), Cases.Reading(20, 30)]);

    private static Func<FrozenReviewInputs, FrozenReviewInputs> Gold(params string[] words) => inputs => inputs with
    {
        Cases = [.. inputs.Cases.Select(planned => words.Contains(planned.Word)
            ? planned with { Memberships = [new ReviewMembership("gold", planned.Word, "regression", 1, null, null, [])] }
            : planned)],
    };

    [Fact]
    public void ADoubleAPatternAcceptsIsNotHeldAndTheReportNamesThePattern()
    {
        AmbiguityPatternRule.PatternsForTests.Value = Matcher;

        var report = ReportOf([Fits("fits"), Word("other", [Cases.Reading(10)], [Cases.Reading(10), Cases.Reading(50)])]);

        Assert.Equal("other", Assert.Single(report.Report.DoubledWords!));
        var excused = Assert.Single(report.Report.PatternExcused!);
        Assert.Equal(Cases.Id(7), excused.PatternId);
        Assert.Equal(1, excused.WordCount);
        Assert.Equal("fits", Assert.Single(excused.Words));
    }

    [Fact]
    public void WithoutAPatternTheSameDoubleIsHeld()
    {
        AmbiguityPatternRule.PatternsForTests.Value = GuidePatternMatcher.Of([]);

        var report = ReportOf([Fits("fits")]);

        Assert.NotEqual(TrialGateState.Green, report.Gate!.State);
        Assert.Equal("fits", Assert.Single(report.Report.DoubledWords!));
        Assert.Null(report.Report.PatternExcused);
    }

    [Fact]
    public void AGoldWordGainingAPatternedReadingIsNotHeld()
    {
        AmbiguityPatternRule.PatternsForTests.Value = Matcher;

        var report = ReportOf([Fits("gold")], Gold("gold"));

        Assert.Empty(report.Report.HeldWords!);
        Assert.Equal("gold", Assert.Single(Assert.Single(report.Report.PatternExcused!).Words));
        Assert.Equal(TrialGateState.Green, report.Gate!.State);
    }

    [Fact]
    public void APatternNeverExcusesTheOldReadingAGoldWordLost()
    {
        AmbiguityPatternRule.PatternsForTests.Value = Matcher;

        var report = ReportOf([Word("gold", [Cases.Reading(50)], [Cases.Reading(10), Cases.Reading(20, 30)])], Gold("gold"));

        Assert.NotEqual(TrialGateState.Green, report.Gate!.State);
        var hold = Assert.Single(report.Gate.Holds!, item => item.Kind == TrialHoldKind.LostGoldReadings);
        Assert.Equal("gold", Assert.Single(hold.Words));
    }

    [Fact]
    public void TheReportCountsEveryExcusedWordAndNamesTheFirstTwenty()
    {
        AmbiguityPatternRule.PatternsForTests.Value = Matcher;

        var report = ReportOf([.. Enumerable.Range(10, 21).Select(number => Fits("w" + number))]);

        var excused = Assert.Single(report.Report.PatternExcused!);
        Assert.Equal(21, excused.WordCount);
        Assert.Equal(Enumerable.Range(10, 20).Select(number => "w" + number), excused.Words);
        Assert.Null(report.Report.DoubledWords);
    }

    [Fact]
    public void AWordAPersonDisapprovedAnAnalysisOfStaysHeld()
    {
        AmbiguityPatternRule.PatternsForTests.Value = Matcher;
        var project = pristine.CopyProjectFile();
        var proposal = Publish(project, [Fits("kitu")]);
        var signature = System.Text.Json.JsonSerializer.Serialize(Cases.Reading(20, 30));
        Change(project, (database, _) => new CorpusWordOpinionRepository(database).Record(
            [new CorpusWordOpinion("kitu", "kitu", signature, CorpusWordOpinionAgents.Person, "disapprove", null, "p1", null)],
            DateTime.UtcNow));
        Refresh(project, proposal);

        var report = Read(project, proposal);

        Assert.Equal("kitu", Assert.Single(report.Report.DoubledWords!));
        Assert.Null(report.Report.PatternExcused);
    }

    [Fact]
    public void RefreshingTheReportAppliesThePatternsThenInForceWithoutParsingAgain()
    {
        AmbiguityPatternRule.PatternsForTests.Value = GuidePatternMatcher.Of([]);
        var project = pristine.CopyProjectFile();
        var proposal = Publish(project, [Fits("fits")]);
        Assert.Equal("fits", Assert.Single(Read(project, proposal).Report.DoubledWords!));

        AmbiguityPatternRule.PatternsForTests.Value = Matcher;
        Refresh(project, proposal);
        Assert.Null(Read(project, proposal).Report.DoubledWords);

        AmbiguityPatternRule.PatternsForTests.Value = GuidePatternMatcher.Of([]);
        Refresh(project, proposal);
        Assert.Equal("fits", Assert.Single(Read(project, proposal).Report.DoubledWords!));
    }

    private static void Refresh(string project, string proposal)
    {
        var answer = ProposalTrialReads.Run(new ProposalTrialRequest(project, proposal, RefreshReport: true), TestActors.Person);
        Assert.True(answer.Succeeded, answer.Refusal?.Message);
    }

    private AvailableTrialResult ReportOf(ProposalCompareExports.FormSpec[] forms,
        Func<FrozenReviewInputs, FrozenReviewInputs>? memberships = null)
    {
        var project = pristine.CopyProjectFile();
        return Read(project, Publish(project, forms, memberships));
    }

    private static void Change(string project, Action<SIL.Motif.Host.Store.MotifDatabase, SIL.Motif.Contract.Projects.ProjectLocator> action)
    {
        var result = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, located) =>
        {
            action(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
    }

    private static string Publish(string project, ProposalCompareExports.FormSpec[] forms,
        Func<FrozenReviewInputs, FrozenReviewInputs>? memberships = null)
    {
        var proposal = "";
        Change(project, (database, located) =>
        {
            proposal = ProposalCompareExports.AddTrial(database, located, forms, jobId: "job/patterned", freeze: memberships);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
        });
        return proposal;
    }

    private static AvailableTrialResult Read(string project, string proposal)
    {
        var read = TrialReviewReads.ReadJobAfterWait(project, MotifProductVersion.CurrentText, proposal, "job/patterned",
            TimeSpan.FromMinutes(1));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        return Assert.IsType<AvailableTrialResult>(read.Value);
    }
}
