using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class RegressionSelectionShowTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-regression-show", Guid.NewGuid().ToString("N"));
    private readonly string _project;

    public RegressionSelectionShowTests()
    {
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "project.fwdata");
        File.WriteAllText(_project, "placeholder");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private void Seed(int? limit, params (string Word, string State)[] words)
    {
        var outcome = ProjectStoreCommand.Run(_project, "1.0", (database, _) =>
        {
            var repository = new RegressionSelectionRepository(database);
            if (limit is { } value) repository.Create(value); else repository.Create();
            foreach (var (word, state) in words)
                repository.Add(new RegressionWordRecord(word, state, "lane", "swh", "2026-01-02T00:00:00Z", "kept",
                    state == "Dormant" ? "2026-02-01T00:00:00Z" : null, state == "Dormant" ? "rare" : null, [], null));
            return CommandOutcome<string>.Success("ok");
        });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
    }

    private CommandOutcome<SIL.Motif.Contract.Responses.RegressionSelectionResponse> Show(string? state = null) =>
        SelectionCommands.ReadRegression(new ReadRegressionSelectionRequest(_project, state));

    [Fact]
    public void ShowListsWordsStateCountsLimitAndHeadroomInStableOrder()
    {
        Seed(10, ("zebra", "Active"), ("apple", "Dormant"), ("mango", "Active"));

        var shown = Show().Value!;

        Assert.True(shown.Exists);
        Assert.Equal(["apple", "mango", "zebra"], shown.Words.Select(word => word.Word));
        Assert.Equal(["Dormant", "Active", "Active"], shown.Words.Select(word => word.State));
        Assert.Equal(2, shown.ActiveCount);
        Assert.Equal(1, shown.DormantCount);
        Assert.Equal(10, shown.Limit);
        Assert.Equal(8, shown.Headroom);
        Assert.Equal(shown.Words, Show().Value!.Words);
    }

    [Theory]
    [InlineData("active", new[] { "mango", "zebra" })]
    [InlineData("dormant", new[] { "apple" })]
    public void TheStateFilterNarrowsTheWordsButNotTheCounts(string state, string[] expected)
    {
        Seed(null, ("zebra", "Active"), ("apple", "Dormant"), ("mango", "Active"));

        var shown = Show(state).Value!;

        Assert.Equal(expected, shown.Words.Select(word => word.Word));
        Assert.Equal(2, shown.ActiveCount);
        Assert.Equal(1, shown.DormantCount);
        Assert.Equal(5000, shown.Limit);
        Assert.Equal(4998, shown.Headroom);
    }

    [Fact]
    public void ABadStateIsRefused()
    {
        var shown = Show("archived");
        Assert.False(shown.Succeeded);
        Assert.Equal("selection.invalid", shown.Refusal!.Code);
    }

    [Fact]
    public void AProjectWithNoRegressionSelectionSaysSoNamesTheCommandAndInventsNoWord()
    {
        var shown = Show().Value!;

        Assert.False(shown.Exists);
        Assert.Empty(shown.Words);
        Assert.Equal(0, shown.ActiveCount);
        Assert.Equal(0, shown.DormantCount);
        Assert.Equal(5000, shown.Limit);
        Assert.Contains("no Regression Selection", shown.Note, StringComparison.Ordinal);
        Assert.Contains("selection regression add", shown.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void ANamedSelectionCannotTakeTheRegressionName()
    {
        var outcome = SelectionCommands.SetParsimony(new SetParsimonySelectionRequest(_project, "regression", [Guid.NewGuid()]));
        Assert.False(outcome.Succeeded);
        Assert.Equal("selection.invalid", outcome.Refusal!.Code);
    }
}
