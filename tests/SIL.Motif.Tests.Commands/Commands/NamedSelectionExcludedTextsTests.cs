using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class NamedSelectionExcludedTextsTests : IDisposable
{
    private static readonly SelectionParsingLimits Limits = new(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null);
    private readonly string _root = MachineScope.Scratch("motif-selection-excluded", Guid.NewGuid().ToString("N"));
    private readonly MotifDatabase _database;
    private readonly NamedSelectionRepository _selections;

    public NamedSelectionExcludedTextsTests()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "project.fwdata");
        File.WriteAllText(path, "synthetic project marker");
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"),
            new ProjectLocator(path, "project"), MotifSchema.CurrentSchema, new Version(1, 0));
        _selections = new NamedSelectionRepository(_database);
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void ExcludedTextsAreSavedSortedAndReadBackFromTheDefaultAndByName()
    {
        var first = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
        var second = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");

        _selections.SetDefault("Default", [], [], Limits, null, null, [first, second, first]);

        Assert.Equal([second, first], _selections.GetDefault()!.ExcludedTextIds);
        Assert.Equal([second, first], _selections.Get("Default")!.ExcludedTextIds);
        Assert.Empty(_selections.GetDefault()!.TextIds);
    }

    [Fact]
    public void ASaveWithoutExclusionsClearsThem()
    {
        var text = Guid.NewGuid();
        var saved = _selections.SetDefault("Default", [], [], Limits, null, null, [text]);

        _selections.SetDefault("Default", [], ["kaon"], Limits, saved.Revision.ToString());

        Assert.Empty(_selections.GetDefault()!.ExcludedTextIds);
    }

    [Fact]
    public void ChangingTheExclusionsEndsTheSavedWordList()
    {
        var text = Guid.NewGuid();
        var list = new SelectionWordList("freq.tsv", "sha256:" + new string('c', 64),
            new Dictionary<string, int>(StringComparer.Ordinal) { ["kaon"] = 4 });
        var first = _selections.SetDefault("Default", [text], ["kaon"], Limits, null, list);

        var kept = _selections.SetDefault("Default", [text], ["kaon"], Limits, first.Revision.ToString());
        var dropped = _selections.SetDefault("Default", [text], ["kaon"], Limits, kept.Revision.ToString(), null, [Guid.NewGuid()]);

        Assert.NotNull(kept.WordList);
        Assert.Null(dropped.WordList);
    }

    [Fact]
    public void ASelectionThatExcludesTextsHasNoWordListOfItsOwn()
    {
        var list = new SelectionWordList("freq.tsv", "sha256:" + new string('c', 64),
            new Dictionary<string, int>(StringComparer.Ordinal) { ["kaon"] = 4 });
        _selections.SetDefault("Default", [], ["kaon"], Limits, null, list);
        Assert.NotNull(_selections.GetDefaultWordList());

        var saved = _selections.GetDefault()!;
        _selections.SetDefault("Default", [], ["kaon"], Limits, saved.Revision.ToString(), list, [Guid.NewGuid()]);

        Assert.Null(_selections.GetDefaultWordList());
    }

    [Fact]
    public void NoTextsAndNoExclusionsMeasuresNoTextButExclusionsAloneMeasureTheRest()
    {
        var a = Guid.Parse("00000000-0000-0000-0000-00000000000a");
        var b = Guid.Parse("00000000-0000-0000-0000-00000000000b");
        var c = Guid.Parse("00000000-0000-0000-0000-00000000000c");
        IEnumerable<Guid> All() => [c, a, b];

        Assert.Empty(SelectionTexts.Effective([], [], All));
        Assert.Equal([a, c], SelectionTexts.Effective([], [b], All));
        Assert.Equal([a], SelectionTexts.Effective([a, b], [b], All));
        Assert.Empty(SelectionTexts.Effective([b], [b], All));
        Assert.Equal([b, c], SelectionTexts.Effective([c, b], [], All));
    }
}
