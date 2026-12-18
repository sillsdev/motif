using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// A default Selection that keeps a Text out leaves that Text's words and places out of every number a reader gives
/// (#1332). The store holds two Texts: A is chosen, B is excluded and holds a word and digit-only places of its own.
/// </summary>
public sealed class ExcludedTextsConsumerTests : IDisposable
{
    private static readonly SelectionParsingLimits Limits = new(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null);
    private readonly string _root = MachineScope.Scratch("motif-excluded-consumers", Guid.NewGuid().ToString("N"));
    private readonly Guid _kept = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private readonly Guid _excluded = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000000b");
    private readonly MotifDatabase _database;
    private readonly ProjectLocator _project;
    private readonly ProjectSummarySnapshot _summary;

    public ExcludedTextsConsumerTests()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "project.fwdata");
        File.WriteAllText(path, "synthetic project marker");
        _project = new ProjectLocator(path, "project");
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"), _project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var keptPlaces = new Dictionary<string, int> { ["alpha"] = 2, ["beta"] = 1 };
        var excludedPlaces = new Dictionary<string, int> { ["gamma"] = 4 };
        _summary = new ProjectSummarySnapshot(3, 7, 3, 0, ["alpha", "beta", "gamma"],
        [
            new ProjectTextSummary(_kept, "Kept", 2, 3, keptPlaces),
            new ProjectTextSummary(_excluded, "Excluded", 1, 4, excludedPlaces) { DigitOccurrenceCount = 7 },
        ])
        { StemsWithoutInflectionClass = UntaggedStems.None };
        var token = new BaselineToken("project-id", "sha256:" + new string('1', 64), "projection-v1",
            "2026-09-24T10:00:00Z", "sha256:" + new string('a', 64));
        var baselineRoot = Path.Combine(_root, "baseline");
        new BaselineRepository(_database).Record(ProjectWorkspaceKey.Compute(_project),
            new BaselinePublication(baselineRoot, Path.Combine(baselineRoot, "project.fwdata"), token),
            DateTimeOffset.Parse("2026-09-24T10:30:00Z"), DateTimeOffset.Parse(token.CapturedUtc),
            TestTextWords.Empty, _summary);
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private NamedSelectionRecord SetDefault(params Guid[] excluded) =>
        new NamedSelectionRepository(_database).SetDefault("Default", excluded.Length == 0 ? [_kept, _excluded] : [],
            [], Limits, null, null, excluded);

    [Fact]
    public void TheResolverKeepsTheExcludedTextsWordsAndPlacesOutOfTheSelection()
    {
        var saved = SetDefault(_excluded);

        var resolved = CurrentEvidenceQuery.ResolveSelection(_summary, saved);

        Assert.True(resolved.Succeeded, resolved.Refusal?.Message);
        Assert.Equal([_kept], resolved.Value!.ChosenTextIds);
        Assert.Equal(1, resolved.Value.TextCount);
        Assert.Equal(["alpha", "beta"], resolved.Value.Selection.Words);
        Assert.DoesNotContain("gamma", resolved.Value.OccurrencesByWord.Keys);
        Assert.Equal(3, resolved.Value.TotalOccurrences);
    }

    [Fact]
    public void WithoutAnExclusionTheSameResolverMeasuresBothTexts()
    {
        var resolved = CurrentEvidenceQuery.ResolveSelection(_summary, SetDefault());

        Assert.Equal([_kept, _excluded], resolved.Value!.ChosenTextIds.Order());
        Assert.Contains("gamma", resolved.Value.Selection.Words);
    }

    [Fact]
    public void TheOverviewCountsOnlyTheTextsThatAreNotExcluded()
    {
        SetDefault(_excluded);

        var response = OverviewCommand.Overview(new OverviewRequest(_project.FullFwDataPath)).Value!;

        Assert.Equal(1, response.SelectionTextCount);
        Assert.Equal(2, response.SelectionWordCount);
        Assert.Equal(0, response.TextCoverage.DigitOnlyOccurrences);
    }

    [Fact]
    public void TheOverviewCountsTheDigitOnlyPlacesOfAnExcludedTextWhenNothingIsExcluded()
    {
        SetDefault();

        var response = OverviewCommand.Overview(new OverviewRequest(_project.FullFwDataPath)).Value!;

        Assert.Equal(2, response.SelectionTextCount);
        Assert.Equal(7, response.TextCoverage.DigitOnlyOccurrences);
    }
}
