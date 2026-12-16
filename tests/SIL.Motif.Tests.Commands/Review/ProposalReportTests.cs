using System.Text.Json.Nodes;
using SIL.Motif.Commands.Review;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class ProposalReportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SIL.Motif.ProposalReportTests", Guid.NewGuid().ToString("N"));

    public ProposalReportTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private string ProjectWithParityTrial(out string proposal)
    {
        using (var cache = NewLangProjFixture.CreateCache(_root)) new FwDataProjectLoader().Save(cache);
        var project = NewLangProjFixture.FwDataPath(_root);
        proposal = TrialReadingDeltaTests.PublishParityTrial(project);
        return project;
    }

    private JsonObject ReportOfSaved(int? words = null, bool parsimony = false) => ReportOfSaved(out _, words, parsimony);

    private JsonObject ReportOfSaved(out ProposalReportResponse response, int? words = null, bool parsimony = false)
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var outcome = ProposalReport.Read(fixture.Database, fixture.Project,
            new ProposalReportRequest("", proposal.Id.Value, null, words, parsimony));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        response = outcome.Value!;
        return response.Report;
    }

    private static JsonObject Report(string project, string proposal, int? words = null, string? format = null, bool parsimony = false)
    {
        var outcome = ProposalReport.Read(new ProposalReportRequest(project, proposal, format, words, parsimony));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message + " " + string.Join(";", outcome.Refusal?.Facts ?? new Dictionary<string, string>()));
        return outcome.Value!.Report;
    }

    [Fact]
    public void AProposalWithNoTrialSaysSoAndStartsNothing()
    {
        var report = ReportOfSaved(out var response);

        Assert.Equal(ProposalReport.Schema, (string?)report["schema"]);
        Assert.True((bool)report["noTrialYet"]!);
        Assert.Null(report["trial"]);
        Assert.Null(report["words"]);
        Assert.Contains("no Trial yet", response.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ATrialReportsWordsGainedLostAndChangedWithTheirCounts()
    {
        var project = ProjectWithParityTrial(out var proposal);

        var report = Report(project, proposal, 50);

        Assert.True(report.ToJsonString().Length <= 8192);
        Assert.False((bool)report["noTrialYet"]!);
        var words = report["words"]!.AsObject();
        Assert.True(words["unavailable"] is null, words.ToJsonString());
        Assert.True((int)words["gained"]!["count"]! >= 1);
        Assert.True((int)words["lost"]!["count"]! >= 1);
        Assert.True((int)words["changed"]!["count"]! >= 1);
        Assert.Equal("lost", (string?)words["lost"]!["top"]![0]!["kind"]);
    }

    [Fact]
    public void WordsCapsEveryListButNeverTheCounts()
    {
        var project = ProjectWithParityTrial(out var proposal);
        var full = Report(project, proposal, 50)["words"]!;

        var capped = Report(project, proposal, 1)["words"]!;

        Assert.Equal((int)full["changed"]!["count"]!, (int)capped["changed"]!["count"]!);
        Assert.Single(capped["changed"]!["top"]!.AsArray());
        Assert.Equal((int)full["changed"]!["count"]! - 1, (int)capped["changed"]!["omitted"]!);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public void AWordsCapOutsideOneToFiftyIsRefused(int words)
    {
        var outcome = ProposalReport.Read(new ProposalReportRequest("unused.fwdata", "proposal/x", null, words));

        Assert.Equal(RefusalCodes.ProposalReportInvalid, outcome.Refusal?.Code);
    }

    [Fact]
    public void ParsimonyAppearsOnlyWhenAskedAndSaysNotMeasuredWithoutAReport()
    {
        Assert.Null(ReportOfSaved()["parsimony"]);
        Assert.Equal("not-measured", (string?)ReportOfSaved(parsimony: true)["parsimony"]!["state"]);
    }
}
