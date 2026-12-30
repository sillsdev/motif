using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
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
[Collection(LcmCacheParallelCollections.Group2)]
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

        ComposedSources.Apply(path, Root(path), replacement.Length > 0
            ? [("compose-set-source-path", new { source = "lst", path = replacement })]
            : [("compose-set-source-path", new { source = "lst", path = replacement }), Status("Removed")]);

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
    public void APathCanBeSetAgainOnASourceThatLostItsPath()
    {
        var path = ProjectWithSeededSource(sourcePath: null);

        ComposedSources.Apply(path, Root(path), ("compose-set-source-path", new { source = "LST", path = "again.tsv" }));

        var entry = Assert.Single(Read(path));
        Assert.Equal("again.tsv", entry.Path);
        Assert.Null(entry.Error);
    }

    [Fact]
    public void ClearingAnActiveSourcesPathIsRefusedAtFinalizeAndTheComposeResultSaysWhatIsNeeded()
    {
        var path = ProjectWithSource();

        var (finalized, advisories) = ComposedSources.Finalize(path, Clear);

        var advisory = Assert.Single(Assert.Single(advisories));
        Assert.Equal(ComposeAdvisoryCodes.SourcePathNeeded, advisory.Code);
        AssertNamesTheWaysOut(advisory.Message);
        Assert.Equal(RefusalCodes.SourcePathMissing, finalized.Refusal?.Code);
        Assert.Equal("LST", finalized.Refusal!.Facts["sourceId"]);
        AssertNamesTheWaysOut(finalized.Refusal.Message);
    }

    [Fact]
    public void ASourceAddedAndClearedInOneDraftIsRefused()
    {
        var path = Project();

        var (finalized, _) = ComposedSources.Finalize(path,
            ("compose-add-source", new { id = "LST", name = "List", kind = "word-list", path = OldPath }), Clear);

        Assert.Equal(RefusalCodes.SourcePathMissing, finalized.Refusal?.Code);
    }

    [Fact]
    public void AnActiveSourceCannotBeAddedWithoutAPath() =>
        Assert.Equal(RefusalCodes.SourcePathMissing,
            ComposedSources.Refusal(Project(), "compose-add-source", new { id = "LST", name = "List", kind = "non-word" }));

    [Theory]
    [InlineData("clear,remove")]
    [InlineData("remove,clear")]
    [InlineData("clear,set")]
    public void TheWholeDraftDecides(string order)
    {
        var path = ProjectWithSource();
        var steps = order.Split(',').Select(step => step switch
        {
            "clear" => Clear,
            "remove" => Status("Removed"),
            _ => ("compose-set-source-path", new { source = "LST", path = "new.tsv" }),
        }).ToArray();

        var (finalized, advisories) = ComposedSources.Finalize(path, steps);

        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        // Nothing is still needed when the Source was already Removed as the path was cleared.
        if (order == "remove,clear") Assert.All(advisories, Assert.Empty);
    }

    [Fact]
    public void RestoringASourceThatHasNoPathIsRefused()
    {
        var path = ProjectWithSeededSource(sourcePath: null, status: "Removed");

        var (finalized, _) = ComposedSources.Finalize(path, Status("Active"));

        Assert.Equal(RefusalCodes.SourcePathMissing, finalized.Refusal?.Code);
    }

    [Theory]
    [InlineData("untouched")]
    [InlineData("renamed")]
    [InlineData("repaired")]
    [InlineData("removed")]
    public void ASourceThatAlreadyLackedItsPathIsNotHeldAgainstAProposal(string change)
    {
        var path = ProjectWithSeededSource(sourcePath: null);
        var step = change switch
        {
            "untouched" => ("compose-add-source", (object)new { id = "OTHER", name = "Other", kind = "corpus", path = "other" }),
            "renamed" => ("compose-set-source-name", new { source = "LST", name = "Renamed" }),
            "repaired" => ("compose-set-source-path", new { source = "LST", path = "again.tsv" }),
            _ => Status("Removed"),
        };

        var (finalized, _) = ComposedSources.Finalize(path, step);

        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
    }

    private static (string, object) Clear => ("compose-set-source-path", new { source = "LST", path = "" });

    private static (string, object) Status(string status) =>
        ("compose-set-source-status", new { source = "LST", status });

    private static void AssertNamesTheWaysOut(string message)
    {
        Assert.Contains("'LST'", message);
        Assert.Contains("compose-set-source-status", message);
        Assert.Contains("Removed", message);
        Assert.Contains("compose-set-source-path", message);
    }

    private string ProjectWithSeededSource(string? sourcePath, string? status = null)
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, new SeededSourceList.Item("LST", "List", "", "word-list", null, status, sourcePath));
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().Save(cache);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), Root(path)).Succeeded);
        return path;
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

        ComposedSources.Apply(path, Root(path), Clear);

        var saved = File.ReadAllText(path);
        Assert.DoesNotContain("private-words", saved);
    }

    [Fact]
    public void RemovingASourceRemovesEveryItemThatSharesItsId()
    {
        string path;
        using (var cache = pristine.NewScratch())
        {
            SeededSourceList.AddList(cache, Item(OldPath, status: null));
            SeededSourceList.AddNamedList(cache, "Motif Sources1", DateTime.Now.AddMinutes(1), Item(OtherPath, status: null));
            path = cache.ProjectId.Path;
            new FwDataProjectLoader().Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), Root(path)).Succeeded);

        ComposedSources.Apply(path, Root(path), Clear, Status("Removed"));

        Assert.All(Read(path), entry => Assert.Equal((SourceStatus.Removed, ""), (entry.Status, entry.Path)));
        Assert.Equal(2, Read(path).Count);
    }

    [Fact]
    public void ASaveInProgressAtFinalizeIsRetryableRatherThanAnInvalidDraft()
    {
        var path = ProjectWithSource();
        var version = MotifProductVersion.CurrentText;
        Assert.True(ProposalCommands.New(new(path, version, "saving", "Sources"), TestActors.Person).Succeeded);
        var composed = ProposalCommands.Compose(new ComposeRequest(path, version, "saving",
            [new ComposeStepRequest(Clear.Item1, JsonSerializer.SerializeToElement(Clear.Item2))]), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        Assert.True(DraftRationale.Write(path, version, "saving", "Clear the path.").Succeeded);
        var whole = File.ReadAllBytes(path);
        File.WriteAllBytes(path, whole[..(whole.Length / 2)]);

        var refusal = DraftRationale.Finalize(new FinalizeRequest(path, version, "saving")).Refusal!;

        Assert.Equal(RefusalCodes.ChangeProjectSaving, refusal.Code);
        Assert.Equal(FailureReason.Busy, refusal.Reason);
    }

    private static SeededSourceList.Item Item(string sourcePath, string? status = "Removed") =>
        new("LST", "List", "", "word-list", null, status, sourcePath);

    [Theory]
    [InlineData(null)]
    [InlineData("source:LST")]
    public void ReadingASourceWhosePathWasClearedNamesTheNextStep(string? corpus)
    {
        var path = ProjectWithSeededSource(sourcePath: null);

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
