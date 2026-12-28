using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Scripture;
using SIL.Motif.Tests.Scripture;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// <c>compose-set-source-path</c> through Dry Run and Apply on a scratch project: a replaced or cleared path is gone from
/// the saved project file, and a read of a Source without one says what to do.
/// </summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class SourcePathTests(PristineProjectFixture pristine)
{
    private static readonly string OldPath = MachineScope.Scratch("old-machine-folder", "private-words.tsv");
    private static readonly string OtherPath = MachineScope.Scratch("other-machine-folder", "second-private-words.tsv");

    [Theory]
    [InlineData("stories-moved")]
    [InlineData("")]
    public void ReplacingOrClearingRemovesTheOldPathFromTheProjectFile(string replacement)
    {
        var path = ProjectWithSource();
        Assert.Contains(OldPath, File.ReadAllText(path));

        ComposedSources.Apply(path, Root(path), ("compose-set-source-path", new { source = "lst", path = replacement }));

        var saved = File.ReadAllText(path);
        Assert.DoesNotContain(OldPath, saved);
        Assert.DoesNotContain("private-words", saved);
        Assert.Equal(replacement, Assert.Single(Read(path)).Path);
    }

    [Fact]
    public void ARemovedSourcesPathCanBeCleared()
    {
        var path = ProjectWithSource();
        ComposedSources.Apply(path, Root(path), ("compose-set-source-status", new { source = "LST", status = "Removed" }));
        Assert.Contains(OldPath, File.ReadAllText(path));

        ComposedSources.Apply(path, Root(path), ("compose-set-source-path", new { source = "LST", path = "" }));

        Assert.DoesNotContain("private-words", File.ReadAllText(path));
        var removed = Assert.Single(Read(path));
        Assert.Equal(SourceStatus.Removed, removed.Status);
        Assert.Null(removed.Error);
    }

    [Fact]
    public void APathCanBeSetAgainAfterItWasCleared()
    {
        var path = ProjectWithSource();
        ComposedSources.Apply(path, Root(path), ("compose-set-source-path", new { source = "LST", path = "" }));

        ComposedSources.Apply(path, Root(path), ("compose-set-source-path", new { source = "LST", path = "again.tsv" }));

        var entry = Assert.Single(Read(path));
        Assert.Equal("again.tsv", entry.Path);
        Assert.Null(entry.Error);
    }

    [Fact]
    public void EveryItemThatSharesTheSourceIdLosesItsPath()
    {
        string path;
        using (var cache = pristine.NewScratch())
        {
            SeededSourceList.AddList(cache, Item(OldPath));
            SeededSourceList.AddNamedList(cache, "Motif Sources1", DateTime.Now.AddMinutes(1), Item(OtherPath));
            path = cache.ProjectId.Path;
            new FwDataProjectLoader().Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), Root(path)).Succeeded);
        Assert.Contains("second-private-words", File.ReadAllText(path));

        ComposedSources.Apply(path, Root(path), ("compose-set-source-path", new { source = "LST", path = "" }));

        var saved = File.ReadAllText(path);
        Assert.DoesNotContain("private-words", saved);
    }

    private static SeededSourceList.Item Item(string sourcePath) =>
        new("LST", "List", "", "word-list", null, null, sourcePath);

    [Theory]
    [InlineData(null)]
    [InlineData("source:LST")]
    public void ReadingASourceWhosePathWasClearedNamesTheNextStep(string? corpus)
    {
        var path = ProjectWithSource();
        ComposedSources.Apply(path, Root(path), ("compose-set-source-path", new { source = "LST", path = "" }));

        var refusal = ProjectSources.Resolve(corpus, path).Refusal!;

        Assert.Equal(RefusalCodes.SourcePathMissing, refusal.Code);
        Assert.Equal("LST", refusal.Facts["sourceId"]);
        Assert.Contains("compose-set-source-path", refusal.Message);
        Assert.Contains("compose-set-source-status", refusal.Message);
    }

    [Fact]
    public void AParatextSourceHasNoStoredPathToSet()
    {
        var path = Project();
        ComposedSources.Apply(path, Root(path),
            ("compose-add-source", new { id = "WEB", name = "Bible", versification = "English", context = "MAT" }));

        Assert.Equal(RefusalCodes.SourceKindUnsupported,
            ComposedSources.Refusal(path, "compose-set-source-path", new { source = "WEB", path = "web" }));
    }

    private string ProjectWithSource()
    {
        var path = Project();
        ComposedSources.Apply(path, Root(path),
            ("compose-add-source", new { id = "LST", name = "List", kind = "word-list", path = OldPath }));
        return path;
    }

    private string Project()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().Save(cache);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), Root(path)).Succeeded);
        return path;
    }

    private static IReadOnlyList<SourceListEntry> Read(string path)
    {
        using var cache = new FwDataProjectLoader().LoadCache(path);
        return SourceList.Read(cache);
    }

    private static string Root(string projectPath)
    {
        // A FieldWorks copy must not include its runner's changing artifacts.
        var root = Path.Combine(Directory.GetParent(Path.GetDirectoryName(projectPath)!)!.FullName, "source-path-root");
        Directory.CreateDirectory(root);
        return root;
    }
}
