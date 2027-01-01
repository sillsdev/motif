using SIL.Motif.Host;
using System.Collections.Generic;
using System.Diagnostics;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Host.Preferences;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class GrammarCheckArgvTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _managedRoot = MachineScope.UniqueScratch("motif-grammar-check-argv-");

    [Fact]
    public void GrammarCheckWritesTheFindingsReadByWarnings()
    {
        var project = pristine.CopyProjectFile();
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project), _managedRoot);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);

        var checkedGrammar = Run("grammar", "check", "--project", project, "--limit", "200", "--json");

        Assert.True(checkedGrammar.ExitCode == 0, checkedGrammar.Error);
        var check = ProjectionJson.Deserialize<GrammarCheckResponse>(checkedGrammar.Output)!;
        Assert.True(check.HasBaseline);
        Assert.NotEmpty(check.Findings);
        Assert.Equal(2, check.CheckedLexemeCount);
        Assert.Equal(0, check.CheckedRuleCount);
        Assert.Empty(check.Advisories);

        var human = Run("grammar", "check", "--project", project);

        Assert.Equal(0, human.ExitCode);
        Assert.Contains($"Grammar findings: {check.Findings.Count}", human.Output, StringComparison.Ordinal);
        Assert.Contains("Checked 2 lexemes and 0 rules", human.Output, StringComparison.Ordinal);
        Assert.Empty(human.Error);

        var warnings = Run("warnings", "--project", project, "--limit", "200", "--json");

        Assert.Equal(0, warnings.ExitCode);
        var response = ProjectionJson.Deserialize<WarningsResponse>(warnings.Output)!;
        Assert.True(response.HasCheck);
        Assert.Equal(check.Findings.Count, response.TotalCount);
        Assert.Equal(check.CheckedLexemeCount, response.CheckedLexemeCount);
        Assert.Equal(check.CheckedRuleCount, response.CheckedRuleCount);
    }

    [Fact]
    public void GrammarCheckCountsTheAssessedWordTypesWithMoreThanOneReadingOnlyOnceAWordListWasAssessed()
    {
        var project = pristine.CopyProjectFile();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project), _managedRoot).Succeeded);
        var before = ProjectionJson.Deserialize<GrammarCheckResponse>(
            Run("grammar", "check", "--project", project, "--limit", "200", "--json").Output)!;
        var assessed = Run("selection", "set-default", "--project", project, "--name", "Default",
            "--add-words", SeededProject.FirstForm, "--json");
        Assert.True(assessed.ExitCode == 0, assessed.Error);
        var assess = Run("assess", project, "--json");
        Assert.True(assess.ExitCode == 0, assess.Error);

        var json = Run("grammar", "check", "--project", project, "--limit", "200", "--json");
        var human = Run("grammar", "check", "--project", project);

        Assert.Null(before.MultiReadingTypes);
        Assert.Null(before.UnreachedMeanings);
        Assert.Equal(0, json.ExitCode);
        var after = ProjectionJson.Deserialize<GrammarCheckResponse>(json.Output)!;
        Assert.Equal(1, after.MultiReadingTypes!.MeasuredTypes);
        Assert.Equal(0, after.MultiReadingTypes.Types);
        Assert.NotNull(after.UnreachedMeanings);
        Assert.Empty(after.UnreachedMeanings.Entries);
        JsonAssert.HasKey(json.Output, "multiReadingTypes");
        JsonAssert.HasKey(json.Output, "unreachedMeanings");
        Assert.Contains("Word types with more than one reading: 0 of 1", human.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderGrammarCheckPrintsAdvisoryUnreachedMeaningsWithoutChangingFindings()
    {
        var response = new GrammarCheckResponse([], HasBaseline: true)
        {
            UnreachedMeanings = new UnreachedMeaningsReport(
            [
                new UnreachedMeaningEntry(
                    "entry-1", "uganda", 11_635, ["Uganda"],
                    new UnreachedMeaningAnalysis("msa-1", "n:Country", ["Uganda"]),
                    new UnreachedMeaningAnalysis("msa-2", "n:People", ["Ugandan"]),
                    ["uganda"]),
            ]),
        };

        var text = SIL.Motif.Cli.Rendering.DiagnosticsTextRenderer.RenderGrammarCheck(response);

        Assert.Contains("Grammar findings: 0", text, StringComparison.Ordinal);
        Assert.Contains("Unreached meanings (advisory): 1 entry (11,635 running words)", text, StringComparison.Ordinal);
        Assert.Contains("uganda: \"Uganda\" on n:Country (0 words) unreached; 11,635 running words read through n:People (\"Ugandan\")",
            text, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOrphanEnvironmentAdvisoryChangesNeitherTheFindingsNorTheExitCode()
    {
        Directory.CreateDirectory(_managedRoot);
        var clean = pristine.CopyProjectFile();
        var orphaned = pristine.CopyProjectFile();
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(orphaned))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
                cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
                environment.StringRepresentation = SIL.LCModel.Core.Text.TsStringUtils.MakeString("/ a _", cache.DefaultVernWs);
            });
            new FwDataProjectLoader().SavePrivate(cache);
        }
        foreach (var project in new[] { clean, orphaned })
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project), _managedRoot).Succeeded);

        var plain = Run("grammar", "check", "--project", clean, "--limit", "200", "--json");
        var advised = Run("grammar", "check", "--project", orphaned, "--limit", "200", "--json");

        Assert.Equal(0, plain.ExitCode);
        Assert.Equal(plain.ExitCode, advised.ExitCode);
        var before = ProjectionJson.Deserialize<GrammarCheckResponse>(plain.Output)!;
        var after = ProjectionJson.Deserialize<GrammarCheckResponse>(advised.Output)!;
        Assert.Empty(before.Advisories);
        var advisory = Assert.Single(after.Advisories);
        Assert.Equal(GrammarCheckAdvisoryCodes.OrphanEnvironment, advisory.Code);
        Assert.Equal("/ a _", Assert.Single(advisory.Objects!).Text);
        Assert.Equal(before.Findings.Count, after.Findings.Count);
        Assert.Equal(before.Summary.Select(row => (row.Code, row.Count)), after.Summary.Select(row => (row.Code, row.Count)));
    }

    [Fact]
    public void GrammarCheckWithoutBaselineExplainsHowToCaptureOneInTextAndJson()
    {
        Directory.CreateDirectory(_managedRoot);
        var project = pristine.CopyProjectFile();

        var json = Run("grammar", "check", "--project", project, "--limit", "200", "--json");
        var text = Run("grammar", "check", "--project", project);

        Assert.Equal(2, json.ExitCode);
        Assert.Empty(json.Output);
        var refusal = ProjectionJson.Deserialize<FailureEnvelope>(json.Error)!;
        Assert.Equal("baseline.missing", refusal.Code);
        Assert.Contains("motif baseline capture --project <fwdata>", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(2, text.ExitCode);
        Assert.Empty(text.Output);
        Assert.Contains("A Baseline is required", text.Error, StringComparison.Ordinal);
        Assert.Contains("motif baseline capture --project <fwdata>", text.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, null, "bounded")]
    [InlineData("all", null, "all")]
    [InlineData("off", null, "off")]
    [InlineData(null, "all", "all")]
    [InlineData(null, "off", "off")]
    [InlineData("budget", "off", "bounded")]
    [InlineData("off", "all", "off")]
    [InlineData("all", "budget", "all")]
    public void TheFlagOverridesTheSavedChoiceAndTheSavedChoiceOverridesTheDefault(
        string? flag, string? saved, string expectedForPanGloss)
    {
        var project = pristine.CopyProjectFile();
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project), _managedRoot);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_managedRoot, "recording-parser"));
        var userDataHome = Path.Combine(_managedRoot, "user-data");
        var preference = MotifDataPaths.DefaultProposalChecksIn(userDataHome);
        if (saved is not null) new FileDefaultProposalChecksStore(preference).SetStoredAnalyses(saved switch
        {
            "all" => StoredAnalysisComparison.All,
            "off" => StoredAnalysisComparison.Off,
            _ => StoredAnalysisComparison.Budget,
        });
        var arguments = new List<string> { "grammar", "check", "--project", project, "--limit", "200", "--json" };
        if (flag is not null) arguments.AddRange(["--stored-analyses", flag]);

        var result = RunWith(parser, userDataHome, arguments.ToArray());

        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Equal([expectedForPanGloss], FakeParser.StoredAnalysesRequested(parser));
    }

    [Theory]
    [InlineData("bounded")]
    [InlineData("everything")]
    [InlineData("")]
    public void AnUnknownStoredAnalysesWordPrintsTheUsageLineAndNeverStartsPanGloss(string word)
    {
        var project = pristine.CopyProjectFile();
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_managedRoot, "recording-parser"));

        var result = RunWith(parser, null, "grammar", "check", "--project", project, "--stored-analyses", word);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("[--stored-analyses budget|all|off]", result.Output + result.Error, StringComparison.Ordinal);
        Assert.Empty(FakeParser.Invocations(parser));
    }

    [Theory]
    [InlineData("grammar", null, null)]
    [InlineData("grammar", "foo", "unused.fwdata")]
    [InlineData("grammar", "check", null)]
    public void InvalidGrammarArgumentsPrintTheUsageLineAndExitOne(
        string command, string? subcommand, string? project)
    {
        var arguments = new List<string> { command };
        if (subcommand is not null) arguments.Add(subcommand);
        if (project is not null)
        {
            arguments.Add("--project");
            arguments.Add(project);
        }

        var result = Run(arguments.ToArray());

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("grammar check --project <fwdata>", result.Output + result.Error, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        try { Directory.Delete(_managedRoot, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private CliProcessResult Run(params string[] arguments) => RunWith(FakeParser.ExecutablePath, null, arguments);

    private CliProcessResult RunWith(string parserPath, string? userDataHome, params string[] arguments)
    {
        var start = CliProcess.NewStart();
        start.Environment[MotifSettings.WorkerRoot] = _managedRoot;
        start.Environment[PanGlossExecutable.PathVariable] = parserPath;
        if (userDataHome is not null)
            start.Environment[MotifSettings.UserDataHome] = userDataHome;
        var result = CliInProcess.Run(start, arguments);
        return new CliProcessResult(result.ExitCode, result.Output, result.Error);
    }
}
