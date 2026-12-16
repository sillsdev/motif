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
    [Fact]
    public void WorkFailuresSectionIncludesTheMeasuredWordPercentage()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var reportId = fixture.CreateWorkOnlyReport(121);
        var result = SIL.Motif.Commands.ProjectStoreCommand.Run<SIL.Motif.Contract.Review.TrialReviewResult>(
            fixture.Project, SIL.Motif.Host.MotifProductVersion.CurrentText, (database, project) =>
                new SIL.Motif.Commands.Review.TrialReviewCommands(database).Read(new ReviewReadRequest(
                    fixture.ProjectKey, fixture.Proposal, ReportId: reportId, Section: "parser-work")));
        Assert.True(result.Succeeded, result.Refusal?.Message);
        var report = Assert.IsType<AvailableTrialResult>(result.Value).Report;
        Assert.Equal(21, report.Summary.ParserWork.PercentChange);
        var section = Assert.Single(report.Sections);
        var word = Assert.IsType<WordRow>(Assert.Single(Assert.Single(section.Groups).Samples));
        Assert.Equal("work", word.Word);
        Assert.Equal(21, word.Work.PercentChange);
        Assert.NotEmpty(section.Links);
        var defaults = SIL.Motif.Commands.ProjectStoreCommand.Run<SIL.Motif.Contract.Review.TrialReviewResult>(
            fixture.Project, SIL.Motif.Host.MotifProductVersion.CurrentText, (database, project) =>
                new SIL.Motif.Commands.Review.TrialReviewCommands(database).Read(new ReviewReadRequest(
                    fixture.ProjectKey, fixture.Proposal, ReportId: reportId, Detail: DetailLevel.Failures)));
        var defaultReport = Assert.IsType<AvailableTrialResult>(defaults.Value).Report;
        var workSection = Assert.Single(defaultReport.Sections, item => item.Id == "parser-work");
        var group = Assert.Single(workSection.Groups);
        Assert.Equal("work-increase", group.Cause);
        Assert.Equal("motif_proposal_trial", group.Link.Tool);
        var witness = Assert.IsType<WordRow>(Assert.Single(group.Samples));
        Assert.Equal("motif_proposal_trial", Assert.Single(witness.Links).Tool);
    }

    [Fact]
    public void DecreasedParserWorkIsNeverLabelledAsAnIncrease()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var reportId = fixture.CreateWorkOnlyReport(50);
        var result = SIL.Motif.Commands.ProjectStoreCommand.Run<TrialReviewResult>(fixture.Project,
            SIL.Motif.Host.MotifProductVersion.CurrentText, (database, _) =>
                new SIL.Motif.Commands.Review.TrialReviewCommands(database).Read(new ReviewReadRequest(
                    fixture.ProjectKey, fixture.Proposal, ReportId: reportId, Section: "parser-work")));
        var report = Assert.IsType<AvailableTrialResult>(result.Value).Report;
        var group = Assert.Single(Assert.Single(report.Sections).Groups);
        Assert.Equal("work-decrease", group.Cause);
        Assert.Equal(-50, Assert.IsType<WordRow>(Assert.Single(group.Samples)).Work.PercentChange);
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
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(output, error, process.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(60));
        return (process.ExitCode, await output, await error);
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
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(output, error, process.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(process.ExitCode == 0, await error);
        return JsonDocument.Parse(await output).RootElement.GetProperty("report").Clone();
    }
}
