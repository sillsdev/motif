using System.Diagnostics;
using System.Text.Json;
using System.Security.Cryptography;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Cli.Integration;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class TrialReviewReportAcceptanceTests
{
    [Theory]
    [InlineData(121, 1.21, true)]
    [InlineData(50, 0.5, false)]
    public void TheSummaryComparesTheMeasuredParserWork(long after, double ratio, bool flagged)
    {
        using var fixture = new ReviewAcceptanceFixture();
        var reportId = fixture.CreateWorkOnlyReport(after);
        var result = SIL.Motif.Commands.ProjectStoreCommand.Run<TrialReviewResult>(fixture.Project,
            SIL.Motif.Host.MotifProductVersion.CurrentText, (database, _) =>
                new SIL.Motif.Commands.Review.TrialReviewCommands(database).Read(new ReviewReadRequest(
                    fixture.ProjectKey, fixture.Proposal, ReportId: reportId, Detail: DetailLevel.Failures)));
        Assert.True(result.Succeeded, result.Refusal?.Message);
        var report = Assert.IsType<AvailableTrialResult>(result.Value).Report;
        var work = report.Summary.ParserWork;
        Assert.Equal((1, 100L, after, (double?)ratio, (bool?)false),
            (work.WordsCompared, work.WorkBefore, work.WorkAfter, work.Ratio, work.OverLimit));
        Assert.Equal(flagged, report.Summary.Flags.Any(flag => flag.Id == ReviewFlagId.ParserWorkIncrease));
    }

    [Theory]
    [InlineData("warning: a rule cannot be loaded as an affix rule.", false, 1, 0, 0, true, "; the grammar loaded in part")]
    [InlineData("the parser gave no answer", false, 0, 1, 0, false, "left out: 1 without an answer")]
    [InlineData(null, true, 0, 0, 1, false, "1 finished before and stopped after")]
    public async Task ParserWorkComparesFinishedWordsAndSaysWhatItCouldNot(string? unavailable, bool afterCapped,
        int compared, int noAnswer, int stoppedOnlyAfter, bool inPart, string line)
    {
        using var fixture = new ReviewAcceptanceFixture();
        var reportId = fixture.CreateWorkOnlyReport(50, unavailable, afterCapped);

        var result = SIL.Motif.Commands.ProjectStoreCommand.Run<TrialReviewResult>(fixture.Project,
            SIL.Motif.Host.MotifProductVersion.CurrentText, (database, _) =>
                new SIL.Motif.Commands.Review.TrialReviewCommands(database).Read(new ReviewReadRequest(
                    fixture.ProjectKey, fixture.Proposal, ReportId: reportId, Detail: DetailLevel.Failures)));
        Assert.True(result.Succeeded, result.Refusal?.Message);
        var work = Assert.IsType<AvailableTrialResult>(result.Value).Report.Summary.ParserWork;
        var text = SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Render(result.Value!);

        Assert.Equal((compared, noAnswer, stoppedOnlyAfter, inPart),
            (work.WordsCompared, work.LeftOut.NoAnswer, work.LeftOut.StoppedOnlyAfter, work.GrammarLoadedInPart));
        var said = Assert.Single(text.Split('\n'), item => item.StartsWith("Parser work:", StringComparison.Ordinal));
        Assert.Contains(line, said, StringComparison.Ordinal);
        Assert.DoesNotContain("would not have held", afterCapped ? said : "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTextAnswerIsThePageAndNotTheReport()
    {
        using var fixture = new ReviewAcceptanceFixture();

        var (exit, output, error) = await Run(fixture, json: false);

        Assert.True(exit == 0, error);
        var lines = output.TrimEnd().Split('\n');
        Assert.InRange(lines.Length, 2, 25);
        // This fixture's store holds no Proposal content, so no one can say whether Apply would go through.
        Assert.StartsWith("Not known whether Apply would go through: ", lines[0]);
        Assert.Contains("What this change does:", output);
        Assert.StartsWith("Full report: motif proposal trial", lines[^1]);
    }

    private static async Task<(int Exit, string Output, string Error)> Run(ReviewAcceptanceFixture fixture, bool json, params string[] options)
    {
        var start = CliProcess.NewStart();
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        foreach (var arg in new[] { "proposal", "trial", "--project", fixture.Project, fixture.Proposal, "--report", fixture.Report }
                     .Concat(json ? ["--json"] : Array.Empty<string>()).Concat(options)) start.ArgumentList.Add(arg);
        start.Environment["MOTIF_DEVELOPER_COMMANDS"] = "1";
        return await CliInProcess.RunAsync(start);
    }

    private static Task<JsonElement> Read(ReviewAcceptanceFixture fixture, params string[] options) => ReadFor(fixture, fixture.Report, options);

    private static async Task<JsonElement> ReadFor(ReviewAcceptanceFixture fixture, string reportId, params string[] options)
    {
        var start = CliProcess.NewStart();
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        foreach (var arg in new[] { "proposal", "trial", "--project", fixture.Project, fixture.Proposal, "--report", reportId, "--json" }.Concat(options))
            start.ArgumentList.Add(arg);
        start.Environment["MOTIF_DEVELOPER_COMMANDS"] = "1";
        var run = await CliInProcess.RunAsync(start);
        Assert.True(run.ExitCode == 0, run.Error);
        return JsonDocument.Parse(run.Output).RootElement.GetProperty("report").Clone();
    }
}
