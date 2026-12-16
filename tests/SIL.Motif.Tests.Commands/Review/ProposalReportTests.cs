using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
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

    private static ReportData Worst(int operations, int warnings, bool stale)
    {
        string Long(string seed, int n) => string.Concat(Enumerable.Repeat(seed, n));
        IReadOnlyList<ReportWord> Words(string kind) => [.. Enumerable.Range(0, 80).Select(i =>
            new ReportWord(Long("\u0e01\u0e32\u0e23\u0e4c", 40) + i, 1000 - i, kind, 3, 5))];
        var work = Enumerable.Range(0, 80).Select(i => new ReportWork(Long("\u0628\u0627", 40) + i, 90_000 - i)).ToArray();
        var gate = stale ? new ReportGate("not-current", "green", "x", 0, 4) : new ReportGate("green", null, null, 0, 0);
        var trial = new ReportTrial("job-1", "affected", "2026-12-16T00:00:00.0000000+00:00", !stale, gate,
            new ReportWords(Words("gained"), Words("lost"), Words("readings-changed"),
                new Dictionary<string, int> { ["readings-changed"] = 80 }, 12, 3),
            new ReportParserWork(7_000_000, 8_000_000, work, work),
            new ReportWarnings(warnings, [.. Enumerable.Range(0, warnings).Select(i => Long("warning text ", 30) + i)],
                [.. Enumerable.Range(0, warnings).Select(i => Long("gone text ", 30) + i)]),
            new Dictionary<string, string>());
        return new ReportData("proposal/p-1", Long("label ", 50), "pending",
            [.. Enumerable.Range(0, operations).Select(i => ("RenameAllomorph", Long("target-", 20) + i, Long("summary text ", 30) + i))],
            ["proposal/p-0"], trial, stale ? "The latest Trial is not current (proposal-changed)." : null, null, "motif proposal trial proposal/p-1");
    }

    [Theory]
    [InlineData("json")]
    [InlineData("md")]
    public void TheWorstCaseWritesAtMostEightKilobytesWithExactCountsAndNamesWhatItCut(string format)
    {
        var (report, text) = ProposalReportDocument.Render(Worst(600, 300, stale: false), format, 50);

        Assert.True(System.Text.Encoding.UTF8.GetByteCount(text) <= 8192, System.Text.Encoding.UTF8.GetByteCount(text) + " bytes");
        Assert.Equal(600, (int)report["grammarChange"]!["operationCount"]!);
        Assert.Equal(80, (int)report["words"]!["gained"]!["count"]!);
        Assert.Equal(80 * 1000 - 80 * 79 / 2, (long)report["words"]!["gained"]!["tokens"]!);
        Assert.Equal(300, (int)report["warnings"]!["addedCount"]!);
        Assert.Equal(7_000_000, (long)report["parserWork"]!["before"]!["total"]!);
        var cut = report["truncated"]!["lists"]!.AsArray().Select(item => (string?)item!["list"]).ToArray();
        Assert.Contains("words.gained", cut);
        Assert.Contains("parserWork.after", cut);
        Assert.Contains("motif proposal trial", (string?)report["truncated"]!["see"]);
        if (format == "md") Assert.Contains("Cut for size", text);
    }

    [Fact]
    public void WordListsGoBeforeWarningsAndWarningsBeforeOperations()
    {
        var (report, _) = ProposalReportDocument.Render(Worst(5, 5, stale: false), "json", 50);

        var cut = report["truncated"]!["lists"]!.AsArray().Select(item => (string?)item!["list"]).ToArray();
        Assert.Contains("words.gained", cut);
        Assert.DoesNotContain("grammarChange.operations", cut);
        Assert.DoesNotContain("warnings.added", cut);
    }

    [Fact]
    public void AReportThatFitsNamesNoCut()
    {
        var (report, _) = ProposalReportDocument.Render(Worst(2, 2, stale: false), "json", 1);

        Assert.Null(report["truncated"]);
        Assert.Single(report["words"]!["gained"]!["top"]!.AsArray());
    }

    [Theory]
    [InlineData("json")]
    [InlineData("md")]
    public void AStaleTrialStatesItsReasonFirstAndIsNotShownAsGreen(string format)
    {
        var (report, text) = ProposalReportDocument.Render(Worst(2, 2, stale: true), format, 3);

        Assert.Equal("notice", report.First().Key == "schema" ? report.Skip(1).First().Key : report.First().Key);
        Assert.Equal("not-current", (string?)report["trial"]!["gate"]!["state"]);
        Assert.Equal("green", (string?)report["trial"]!["gate"]!["wasState"]);
        Assert.False((bool)report["trial"]!["current"]!);
        if (format == "md") Assert.True(text.IndexOf("not current", StringComparison.Ordinal) < text.IndexOf("## Grammar change", StringComparison.Ordinal));
    }

    [Fact]
    public void TheReportCarriesTokensOrderedByTokensThenFormAndNamesAnyMemberItCannotFill()
    {
        var project = ProjectWithParityTrial(out var proposal);

        var report = Report(project, proposal, 50);

        foreach (var name in new[] { "gained", "lost", "changed" })
        {
            var top = report["words"]![name]!["top"]!.AsArray();
            Assert.True(report["words"]![name]!["tokens"] is not null);
            var keys = top.Select(word => (-(long)word!["tokens"]!, (string)word["form"]!)).ToArray();
            Assert.Equal(keys.OrderBy(key => key.Item1).ThenBy(key => key.Item2, StringComparer.Ordinal), keys);
        }
        Assert.NotNull(report["grammarChange"]!["prerequisites"]);
        Assert.Contains((string?)report["trial"]!["gate"]!["state"], new[] { "green", "loss", "unmeasured", "not-current" });
        foreach (var member in new[] { "parserWork", "warnings" })
            Assert.True(report[member] is not null || !string.IsNullOrWhiteSpace((string?)report["unavailable"]?[member]), member);
        if (!(bool)report["trial"]!["current"]!)
        {
            Assert.NotNull(report["notice"]);
            Assert.Equal("not-current", (string?)report["trial"]!["gate"]!["state"]);
        }
    }

    [Fact]
    public void EveryWordIsJudgedWithTheKindQueryWordsVsBaselineGives()
    {
        var project = ProjectWithParityTrial(out var proposal);
        var report = Report(project, proposal, 50)["words"]!;

        var expected = ProjectStoreCommand.ReadExisting(project, CommandOutcome<Dictionary<string, string>>.Success([]),
            (database, _) =>
            {
                var forms = TrialReadingDelta.FormsOfJob(database, TrialReadingDeltaTests.ParityJob)!;
                return CommandOutcome<Dictionary<string, string>>.Success(forms.ToDictionary(form => form.Word,
                    form => BaselineSet.Compare(ProposalReport.Readings(form.BeforeReadings), ProposalReport.Readings(form.AfterReadings)).ChangeKind,
                    StringComparer.Ordinal));
            }).Value!;

        var shown = new[] { "gained", "lost", "changed" }.SelectMany(name => report[name]!["top"]!.AsArray())
            .ToDictionary(word => (string)word!["form"]!, word => (string)word!["kind"]!, StringComparer.Ordinal);
        Assert.NotEmpty(shown);
        foreach (var (form, kind) in shown) Assert.Equal(expected[form], kind);
        Assert.Equal(expected.Count(pair => pair.Value is "gained"), (int)report["gained"]!["count"]!);
        Assert.Equal(expected.Count(pair => pair.Value is "lost"), (int)report["lost"]!["count"]!);
    }
}
