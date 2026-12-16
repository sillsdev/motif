using System.Text.Json.Nodes;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class ProposalReportTests
{
    private static JsonObject Report(string project, string proposal, int? words = null, string? format = null, bool parsimony = false)
    {
        var outcome = ProposalReport.Read(new ProposalReportRequest(project, proposal, format, words, parsimony));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!.Report;
    }

    [Fact]
    public void AProposalWithNoTrialSaysSoAndStartsNothing()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var report = Report(fixture.Project, fixture.Proposal);
        var latest = ProposalReport.Read(new ProposalReportRequest(fixture.Project, fixture.Proposal)).Value!;

        Assert.Equal(ProposalReport.Schema, (string?)report["schema"]);
        Assert.True((bool)report["noTrialYet"]!);
        Assert.Null(report["trial"]);
        Assert.Null(report["words"]);
        Assert.Contains("no Trial yet", latest.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ATrialReportsWordsGainedLostAndChangedWithTheirCounts()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = TrialReadingDeltaTests.PublishParityTrial(fixture.Project);

        var report = Report(fixture.Project, proposal);

        Assert.False((bool)report["noTrialYet"]!);
        var words = report["words"]!.AsObject();
        Assert.True((long)words["gained"]!["count"]! >= 1);
        Assert.True((long)words["lost"]!["count"]! >= 1);
        Assert.True((long)words["changed"]!["count"]! >= 1);
        Assert.Equal("lost", (string?)words["lost"]!["top"]![0]!["kind"]);
    }

    [Fact]
    public void WordsCapsEveryListButNeverTheCounts()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = TrialReadingDeltaTests.PublishParityTrial(fixture.Project);
        var full = Report(fixture.Project, proposal, 50)["words"]!;

        var capped = Report(fixture.Project, proposal, 1)["words"]!;

        Assert.Equal((long)full["changed"]!["count"]!, (long)capped["changed"]!["count"]!);
        Assert.Single(capped["changed"]!["top"]!.AsArray());
        Assert.Equal((long)full["changed"]!["count"]! - 1, (long)capped["changed"]!["omitted"]!);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public void AWordsCapOutsideOneToFiftyIsRefused(int words)
    {
        using var fixture = new ReviewAcceptanceFixture();

        var outcome = ProposalReport.Read(new ProposalReportRequest(fixture.Project, fixture.Proposal, null, words));

        Assert.Equal(RefusalCodes.ProposalReportInvalid, outcome.Refusal?.Code);
    }

    [Fact]
    public void ParsimonyAppearsOnlyWhenAskedAndSaysNotMeasuredWithoutAReport()
    {
        using var fixture = new ReviewAcceptanceFixture();

        Assert.Null(Report(fixture.Project, fixture.Proposal)["parsimony"]);
        Assert.Equal("not-measured", (string?)Report(fixture.Project, fixture.Proposal, parsimony: true)["parsimony"]!["state"]);
    }
}
