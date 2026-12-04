using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace SIL.Motif.Tests.Contract;

/// <summary>ADR 0037 (grounding): a refusal grounded in FieldWorks or engine behaviour cites an fpc case that exists.</summary>
public sealed class RefusalGroundingTests
{
    private static readonly Regex EngineWords = new(@"Hermit\s?Crab|HCLoader|hc\.dll", RegexOptions.IgnoreCase);

    [Fact]
    public void EveryGroundedRefusalCitesAnFpcCaseInThePinnedList()
    {
        var root = FindRepositoryRoot();
        var problems = Check(
            File.ReadAllText(Path.Combine(root, "src", "SIL.Motif.Help", "Content", "en", "refusals.json")),
            File.ReadAllText(Path.Combine(root, "evals", "fpc-cases.lock.json")));

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void ACitedCaseMissingFromTheListFails()
    {
        var problems = Check(Refusals("""{"fpc": "edge-cases/not-there", "definition": "Black ch. 3", "verdict": "intended"}"""), Lock);

        Assert.Contains(problems, problem => problem.Contains("edge-cases/not-there", StringComparison.Ordinal));
    }

    [Fact]
    public void ACitedCaseInTheListPasses()
    {
        var problems = Check(Refusals("""{"fpc": "edge-cases/real", "definition": "Black ch. 3", "verdict": "intended"}"""), Lock);

        Assert.Empty(problems);
    }

    [Fact]
    public void AWhyThatNamesTheEngineWithoutGroundingFails()
    {
        var problems = Check("""{"x.y": {"why": "HermitCrab drops it.", "source": "s"}}""", Lock);

        Assert.Contains(problems, problem => problem.Contains("x.y", StringComparison.Ordinal));
    }

    [Fact]
    public void GroundingNeedsADefinitionAndAnIntendedVerdict()
    {
        var problems = Check(Refusals("""{"fpc": "edge-cases/real", "verdict": "machine-defect"}"""), Lock);

        Assert.Equal(2, problems.Count);
    }

    [Fact]
    public void APendingCaseNamesItsPullRequest()
    {
        Assert.Empty(Check(Refusals("""{"pending": "sillsdev/fieldworks-parser-conformance#126", "definition": "d", "verdict": "intended"}"""), Lock));
        Assert.NotEmpty(Check(Refusals("""{"pending": "soon", "definition": "d", "verdict": "intended"}"""), Lock));
    }

    private const string Lock = """{"commit": "abc", "cases": ["edge-cases/real"]}""";

    private static string Refusals(string grounding) =>
        "{\"x.y\": {\"why\": \"Say why.\", \"source\": \"s\", \"grounding\": " + grounding + "}}";

    private static List<string> Check(string refusalsJson, string lockJson)
    {
        using var lockDocument = JsonDocument.Parse(lockJson);
        var cases = lockDocument.RootElement.GetProperty("cases").EnumerateArray()
            .Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal);
        var problems = new List<string>();
        using var document = JsonDocument.Parse(refusalsJson);
        foreach (var entry in document.RootElement.EnumerateObject())
        {
            var why = entry.Value.TryGetProperty("why", out var whyElement) ? whyElement.GetString() ?? "" : "";
            if (!entry.Value.TryGetProperty("grounding", out var grounding))
            {
                if (EngineWords.IsMatch(why))
                    problems.Add($"{entry.Name}: the why names the engine but the entry has no grounding.");
                continue;
            }

            var hasFpc = grounding.TryGetProperty("fpc", out var fpc);
            var hasPending = grounding.TryGetProperty("pending", out var pending);
            if (hasFpc == hasPending)
                problems.Add($"{entry.Name}: grounding names exactly one of fpc or pending.");
            else if (hasFpc && !cases.Contains(fpc.GetString() ?? ""))
                problems.Add($"{entry.Name}: fpc case '{fpc.GetString()}' is not in evals/fpc-cases.lock.json.");
            else if (hasPending && !Regex.IsMatch(pending.GetString() ?? "", @"^[\w.-]+/[\w.-]+#\d+$"))
                problems.Add($"{entry.Name}: pending is owner/repo#number of the fixture's pull request.");

            if (!grounding.TryGetProperty("definition", out var definition) || string.IsNullOrWhiteSpace(definition.GetString()))
                problems.Add($"{entry.Name}: grounding.definition names the data-model, Black, FLEx or LT- source of the intent.");
            if (!grounding.TryGetProperty("verdict", out var verdict) || verdict.GetString() != "intended")
                problems.Add($"{entry.Name}: grounding.verdict must be 'intended'; a defect is fixed where it is, not refused.");
        }

        return problems;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Motif.sln")))
            directory = directory.Parent;

        return directory?.FullName
            ?? throw new InvalidOperationException("Could not locate the Motif repository root.");
    }
}
