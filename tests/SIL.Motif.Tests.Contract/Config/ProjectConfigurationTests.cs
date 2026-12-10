using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Host.Config;
using Xunit;

namespace SIL.Motif.Tests.Config;

/// <summary>
/// Covers <c>&lt;project&gt;.motif.toml</c>'s resolution: the documented defaults when it is absent, its
/// refusal to guess at a malformed or unrecognised declaration, and that a declared scope survives being
/// written back out (ADR 0020 decisions 3 and 5).
/// </summary>
public sealed class ProjectConfigurationTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "motif-config-" + Guid.NewGuid().ToString("N"));

    public ProjectConfigurationTests() => Directory.CreateDirectory(_root);

    private ProjectLocator Project(string projectFileName = "Project.fwdata")
    {
        var fwDataPath = Path.Combine(_root, projectFileName);
        File.WriteAllText(fwDataPath, string.Empty);
        return new ProjectLocator(fwDataPath, Path.GetFileNameWithoutExtension(fwDataPath));
    }

    [Fact]
    public void TheAffectedBudgetIsUnsetByDefaultRoundTripsAndRefusesNonsense()
    {
        Assert.Null(ProjectConfiguration.Defaults().AffectedBudgetMs);
        var set = ProjectConfigurationFile.Parse("[parser]\naffected-budget-ms = 600000\n", "p.motif.toml");
        Assert.Equal(600000, set.AffectedBudgetMs);
        Assert.Equal(600000, ProjectConfigurationFile.Parse(ProjectConfigurationFile.Render(set), "p.motif.toml").AffectedBudgetMs);
        Assert.Throws<ProjectConfigurationException>(() => ProjectConfigurationFile.Parse("[parser]\naffected-budget-ms = 0\n", "p.motif.toml"));
        Assert.Throws<ProjectConfigurationException>(() => ProjectConfigurationFile.Parse("[parser]\naffected-budget-ms = unbounded\n", "p.motif.toml"));
        Assert.Equal(86400000, ProjectConfigurationFile.Parse("[parser]\naffected-budget-ms = 86400000\n", "p.motif.toml").AffectedBudgetMs);
        Assert.Contains("at most 86400000", Assert.Throws<ProjectConfigurationException>(() =>
            ProjectConfigurationFile.Parse("[parser]\naffected-budget-ms = 86400001\n", "p.motif.toml")).Message);
        Assert.Throws<ProjectConfigurationException>(() =>
            ProjectConfigurationFile.Parse("[parser]\naffected-budget-ms = 5\naffected-budget-ms = 6\n", "p.motif.toml"));
    }

    [Fact]
    public void MayRemoveUnknownAuthorIsOffByDefaultAndRoundTripsWhenSet()
    {
        Assert.False(ProjectConfiguration.Defaults().MayRemoveUnknownAuthor);
        Assert.False(ProjectConfigurationFile.Parse("[agents]\nmay-remove-unknown-author = false\n", "p.motif.toml").MayRemoveUnknownAuthor);

        var on = ProjectConfigurationFile.Parse("[agents]\nmay-remove-unknown-author = true\n", "p.motif.toml");
        Assert.True(on.MayRemoveUnknownAuthor);
        Assert.True(ProjectConfigurationFile.Parse(ProjectConfigurationFile.Render(on), "p.motif.toml").MayRemoveUnknownAuthor);
        Assert.DoesNotContain("[agents]", ProjectConfigurationFile.Render(ProjectConfiguration.Defaults()));
    }

    [Fact]
    public void AnUnknownAgentsKeyOrANonBooleanValueIsRefused()
    {
        Assert.Contains("unknown key 'nope' in [agents]",
            Assert.Throws<ProjectConfigurationException>(() => ProjectConfigurationFile.Parse("[agents]\nnope = true\n", "p.motif.toml")).Message);
        Assert.Contains("must be 'true' or 'false'",
            Assert.Throws<ProjectConfigurationException>(() => ProjectConfigurationFile.Parse("[agents]\nmay-remove-unknown-author = 1\n", "p.motif.toml")).Message);
    }

    [Fact]
    public void AnAbsentFileYieldsTheDocumentedDefaults()
    {
        var configuration = new ProjectConfigurationReader().Read(Project());

        Assert.True(configuration.GateOnRegression);
        Assert.True(configuration.PurgeOnApply);
        Assert.Equal(20, configuration.StandaloneAssessmentCount);
        var scope = Assert.Single(configuration.Scopes);
        Assert.Equal(AssessmentScopeConfiguration.DefaultName, scope.Name);
        Assert.Equal(AssessmentScopeConfiguration.DefaultQueryText, scope.Query);
        Assert.Equal(AssessmentScopeConfiguration.DefaultAssessorName, scope.Assessor);
        Assert.Equal(ParserWorkLimit.Default, scope.PerWordParserWorkLimit);
        Assert.Equal(2000, scope.TimingDetailWords);
        Assert.Empty(scope.Collect);
        Assert.Equal(TimeSpan.FromSeconds(1), scope.PerWordLimit);
    }

    [Fact]
    public void RetentionCountRoundTripsAndRejectsNonpositiveValues()
    {
        var configuration = ProjectConfigurationFile.Parse("[retention]\nstandalone-assessments-per-kind = 7\n", "project.toml");
        Assert.Equal(7, ProjectConfigurationFile.Parse(ProjectConfigurationFile.Render(configuration), "project.toml").StandaloneAssessmentCount);
        Assert.Throws<ProjectConfigurationException>(() =>
            ProjectConfigurationFile.Parse("[retention]\nstandalone-assessments-per-kind = 0\n", "project.toml"));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10001)]
    public void TimingDetailWordCountIsBounded(int count)
    {
        var text = $"[[scope]]\nname = \"default\"\ntiming-detail-words = {count}\n";
        Assert.Throws<ProjectConfigurationException>(() => ProjectConfigurationFile.Parse(text, "project.toml"));
    }

    [Fact]
    public void AMalformedFileRefusesNamingTheLine()
    {
        const string text = "[regression]\ngate = maybe\n";

        var exception = Assert.Throws<ProjectConfigurationException>(
            () => ProjectConfigurationFile.Parse(text, "Project.motif.toml"));

        Assert.Contains("line 2", exception.Message, StringComparison.Ordinal);
        Assert.Contains("gate", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnrecognisedTableAlsoRefusesNamingTheLine()
    {
        const string text = "[regresion]\ngate = true\n";

        var exception = Assert.Throws<ProjectConfigurationException>(
            () => ProjectConfigurationFile.Parse(text, "Project.motif.toml"));

        Assert.Contains("line 1", exception.Message, StringComparison.Ordinal);
        Assert.Contains("regresion", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownKeyRefusesRatherThanBeingIgnored()
    {
        const string text = "[regression]\ngate = true\ntolerate-regressions = true\n";

        var exception = Assert.Throws<ProjectConfigurationException>(
            () => ProjectConfigurationFile.Parse(text, "Project.motif.toml"));

        Assert.Contains("line 3", exception.Message, StringComparison.Ordinal);
        Assert.Contains("unknown key", exception.Message, StringComparison.Ordinal);
        Assert.Contains("tolerate-regressions", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownKeyInsideADeclaredScopeAlsoRefuses()
    {
        const string text = "[[scope]]\nname = \"tight\"\nbudget = \"tiny\"\n";

        var exception = Assert.Throws<ProjectConfigurationException>(
            () => ProjectConfigurationFile.Parse(text, "Project.motif.toml"));

        Assert.Contains("line 3", exception.Message, StringComparison.Ordinal);
        Assert.Contains("budget", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TwoScopesUnderOneNameRefuseRatherThanOneWinningSilently()
    {
        // Whichever won would be arbitrary, and the loser would read as though it had applied.
        const string text =
            """
            [[scope]]
            name = "quick"

            [[scope]]
            name = "quick"
            """;

        var exception = Assert.Throws<ProjectConfigurationException>(
            () => ProjectConfigurationFile.Parse(text, "Project.motif.toml"));

        Assert.Contains("quick", exception.Message, StringComparison.Ordinal);
        Assert.Contains("more than once", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADeclaredScopeRoundTripsThroughParseAndRender()
    {
        var declared = new ProjectConfiguration(
            new[]
            {
                new AssessmentScopeConfiguration(
                    name: "tight-loop",
                    query: "all words in text #7",
                    assessor: "pangloss",
                    collect: new[] { "coverage", "timing" },
                    perWordLimit: TimeSpan.FromMilliseconds(2500), perWordParserWorkLimit: 12345),
            },
            gateOnRegression: true,
            purgeOnApply: false);

        var rendered = ProjectConfigurationFile.Render(declared);
        var reparsed = ProjectConfigurationFile.Parse(rendered, "Project.motif.toml");

        Assert.Equal(declared.GateOnRegression, reparsed.GateOnRegression);
        Assert.Equal(declared.PurgeOnApply, reparsed.PurgeOnApply);
        var originalScope = Assert.Single(declared.Scopes);
        var reparsedScope = Assert.Single(reparsed.Scopes);
        Assert.Equal(originalScope.Name, reparsedScope.Name);
        Assert.Equal(originalScope.Query, reparsedScope.Query);
        Assert.Equal(originalScope.Assessor, reparsedScope.Assessor);
        Assert.Equal(originalScope.PerWordParserWorkLimit, reparsedScope.PerWordParserWorkLimit);
        Assert.Equal(originalScope.Collect, reparsedScope.Collect);
        Assert.Equal(originalScope.PerWordLimit, reparsedScope.PerWordLimit);
    }

    [Fact]
    public void APresentFileFillsOnlyWhatItDeclaresAndDefaultsTheRest()
    {
        var configPath = Path.Combine(_root, "Only.motif.toml");
        File.WriteAllText(configPath, "[apply]\npurge-on-apply = false\n");

        var configuration = new ProjectConfigurationReader().Read(Project("Only.fwdata"));

        Assert.True(configuration.GateOnRegression);
        Assert.False(configuration.PurgeOnApply);
        var scope = Assert.Single(configuration.Scopes);
        Assert.Equal(AssessmentScopeConfiguration.DefaultName, scope.Name);
    }

    [Fact]
    public void AnObsoleteEngineKeyRefusesWithActionableGuidance()
    {
        var exception = Assert.Throws<ProjectConfigurationException>(() =>
            ProjectConfigurationFile.Parse("[[scope]]\nname = \"default\"\nengine = \"fast\"\n", "Project.motif.toml"));
        Assert.Contains("engine", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Project.motif.toml", exception.Message, StringComparison.Ordinal);
        Assert.Contains("remove", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("200000", 20_000_000L)]
    [InlineData("3", 300L)]
    [InlineData("92233720368547759", long.MaxValue)]
    [InlineData("9223372036854775807", long.MaxValue)]
    public void AnOldPerWordStepLimitKeyReadsAsOneHundredTimesItsValueAndIsWrittenUnderTheNewKey(string old, long work)
    {
        var parsed = ProjectConfigurationFile.Parse(
            $"[[scope]]\nname = \"limited\"\nper-word-step-limit = {old}\n", "Project.motif.toml");
        Assert.Equal(new ParserWorkLimit(work), Assert.Single(parsed.Scopes).PerWordParserWorkLimit);
        var rendered = ProjectConfigurationFile.Render(parsed);
        Assert.Contains($"per-word-parser-work-limit = {work}", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("per-word-step-limit", rendered, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(12345)]
    public void DeclaredParserWorkLimitsRoundTripIndependentlyOfTime(int steps)
    {
        var parsed = ProjectConfigurationFile.Parse(
            $"[[scope]]\nname = \"limited\"\nper-word-parser-work-limit = {steps}\nper-word-limit-ms = 750\n", "Project.motif.toml");
        var scope = Assert.Single(ProjectConfigurationFile.Parse(
            ProjectConfigurationFile.Render(parsed), "Project.motif.toml").Scopes);
        Assert.Equal(new ParserWorkLimit(steps), scope.PerWordParserWorkLimit);
        Assert.Equal(TimeSpan.FromMilliseconds(750), scope.PerWordLimit);
        Assert.DoesNotContain("engine", ProjectConfigurationFile.Render(parsed), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("0")]
    [InlineData("1.5")]
    [InlineData("many")]
    public void InvalidParserWorkLimitsRefuse(string steps)
    {
        var exception = Assert.Throws<ProjectConfigurationException>(() => ProjectConfigurationFile.Parse(
            $"[[scope]]\nname = \"limited\"\nper-word-parser-work-limit = {steps}\n", "Project.motif.toml"));
        Assert.Contains("positive whole number", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnboundedParserWorkLimitRoundTrips()
    {
        var parsed = ProjectConfigurationFile.Parse(
            "[[scope]]\nname = \"limited\"\nper-word-parser-work-limit = unbounded\n", "Project.motif.toml");

        Assert.Equal(ParserWorkLimit.Unbounded, Assert.Single(parsed.Scopes).PerWordParserWorkLimit);
        Assert.Contains("per-word-parser-work-limit = unbounded", ProjectConfigurationFile.Render(parsed), StringComparison.Ordinal);
    }

    [Fact]
    public void ProjectParserWorkLimitReachesScopesThatNameNone()
    {
        var parsed = ProjectConfigurationFile.Parse(
            "[[scope]]\nname = \"a\"\n\n[[scope]]\nname = \"b\"\nper-word-parser-work-limit = 5\n\n[parser]\nwork-limit = 60000000\n",
            "Project.motif.toml");

        Assert.Equal(new ParserWorkLimit(60_000_000), parsed.ParserWorkLimit);
        Assert.Equal(new ParserWorkLimit(60_000_000), parsed.Scopes[0].PerWordParserWorkLimit);
        Assert.Equal(new ParserWorkLimit(5), parsed.Scopes[1].PerWordParserWorkLimit);
        Assert.Equal(new ParserWorkLimit(60_000_000), ProjectConfigurationFile.Parse(
            ProjectConfigurationFile.Render(parsed), "Project.motif.toml").ParserWorkLimit);
    }

    [Fact]
    public void AnAbsentParserTableLeavesTheLimitUndeclared()
    {
        var parsed = ProjectConfigurationFile.Parse("[[scope]]\nname = \"a\"\n", "Project.motif.toml");

        Assert.Null(parsed.ParserWorkLimit);
        Assert.False(parsed.Scopes[0].DeclaresParserWorkLimit);
        Assert.Equal(ParserWorkLimit.Default, parsed.Scopes[0].PerWordParserWorkLimit);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("lots")]
    [InlineData("1.5")]
    public void InvalidProjectParserWorkLimitsRefuseNamingTheLine(string value)
    {
        var exception = Assert.Throws<ProjectConfigurationException>(() => ProjectConfigurationFile.Parse(
            $"[parser]\nwork-limit = {value}\n", "Project.motif.toml"));
        Assert.Contains("line 2", exception.Message, StringComparison.Ordinal);
        Assert.Contains("positive whole number", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownParserKeysRefuse()
    {
        Assert.Throws<ProjectConfigurationException>(() => ProjectConfigurationFile.Parse(
            "[parser]\nwork_limit = 5\n", "Project.motif.toml"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }
}
