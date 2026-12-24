using System.Diagnostics;
using System.Text.Json;
using System.Security.Cryptography;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Cli.Integration;

[Collection(LcmCacheParallelCollections.Group1)]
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

    private static async Task<(int Exit, string Output, string Error)> Run(ReviewAcceptanceFixture fixture, bool json, params string[] options)
    {
        var start = CliProcess.NewStart();
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        foreach (var arg in new[] { "proposal", "trial", "--project", fixture.Project, fixture.Proposal, "--report", fixture.Report }
                     .Concat(json ? ["--json"] : Array.Empty<string>()).Concat(options)) start.ArgumentList.Add(arg);
        start.Environment["MOTIF_DEVELOPER_COMMANDS"] = "1";
        return await CliProcess.RunAsync(start, TimeSpan.FromSeconds(60));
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
        var run = await CliProcess.RunAsync(start, TimeSpan.FromSeconds(60));
        Assert.True(run.ExitCode == 0, run.Error);
        return JsonDocument.Parse(run.Output).RootElement.GetProperty("report").Clone();
    }
}
