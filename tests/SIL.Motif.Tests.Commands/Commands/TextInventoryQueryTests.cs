using System.Security.Cryptography;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Texts;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Pins <see cref="TextInventoryQuery"/> over a real, file-backed seeded project: the empty inventory
/// before any Baseline exists, the seeded Text's identity and title once one has been captured, and that
/// a later change to the live project never leaks into an already-captured Baseline's inventory.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class TextInventoryQueryTests : IDisposable
{
    private readonly PristineProjectFixture _pristine;
    private readonly string _managedRootsParent =
        Path.Combine(Path.GetTempPath(), "SIL.Motif.TextInventoryQueryTests", Guid.NewGuid().ToString("N"));

    public TextInventoryQueryTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
        Directory.CreateDirectory(_managedRootsParent);
    }

    public void Dispose()
    {
        try { Directory.Delete(_managedRootsParent, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void BeforeAnyCaptureTheInventoryRefusesAndNamesTheCaptureCommand()
    {
        var fwDataPath = _pristine.CopyProjectFile();

        var outcome = TextInventoryQuery.Query(new TextInventoryRequest(fwDataPath));

        Assert.False(outcome.Succeeded);
        Assert.Equal("baseline.missing", outcome.Refusal!.Code);
        Assert.Contains("baseline capture", outcome.Refusal.Message);
    }

    [Fact]
    public void MissingCurrentBaselineSummaryIsReturnedAsStoreInconsistentRefusal()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), NewManagedRoot());
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var removed = ProjectStoreCommand.Run(fwDataPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM BaselineSummaries WHERE ProjectKey = $project;";
            command.Parameters.AddWithValue("$project",
                SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(project));
            command.ExecuteNonQuery();
            return CommandOutcome<string>.Success("removed summary");
        });
        Assert.True(removed.Succeeded, removed.Refusal?.Message);

        var outcome = TextInventoryQuery.Query(new TextInventoryRequest(fwDataPath));

        Assert.False(outcome.Succeeded);
        Assert.Equal("store.inconsistent", outcome.Refusal!.Code);
        Assert.Equal(FailureReason.StoreInconsistent, outcome.Refusal.Reason);
    }

    [Fact]
    public void AfterACaptureListsTheSeededTextByGuidAndTitle()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var seededText = WriteTextOnto(fwDataPath);
        var managedRoot = NewManagedRoot();
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(captured.Succeeded);
        var baselineDirectory = Path.GetDirectoryName(captured.Value!.FwDataPath)!;
        var before = ManifestOf(baselineDirectory);

        var outcome = TextInventoryQuery.Query(new TextInventoryRequest(fwDataPath));

        Assert.True(outcome.Succeeded);
        var choice = Assert.Single(outcome.Value!.Texts);
        Assert.Equal(seededText.TextId, choice.Id);
        Assert.Equal(SeededProject.TextTitle, choice.Title);
        using (var cache = new FwDataProjectLoader().LoadScratchCache(fwDataPath))
        {
            var expected = TextOccurrenceReader.Read(cache, [seededText.TextId]);
            Assert.Equal(expected.OccurrencesByWord.Count, choice.WordCount);
            Assert.Equal(expected.InterlinearizedOccurrencesByWord.Count, choice.InterlinearizedWordCount);
            Assert.Equal(expected.TotalOccurrences, choice.OccurrenceCount);
            Assert.Equal(expected.InterlinearizedOccurrences, choice.InterlinearizedOccurrenceCount);
        }
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(choice));
        Assert.True(json.RootElement.TryGetProperty("InterlinearizationPercent", out var share));
        Assert.Equal(50d, share.GetDouble());
        Assert.Equal(before, ManifestOf(baselineDirectory));
    }

    [Fact]
    public void CapturedInventoryDoesNotOpenTheBaselineProjectCopy()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var seededText = WriteTextOnto(fwDataPath);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), NewManagedRoot());
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var baselinePath = captured.Value!.FwDataPath;
        var hidden = baselinePath + ".inventory-hidden";
        File.Move(baselinePath, hidden);
        try
        {
            using var reads = ScaleCountHarness.ObserveRepositoryReads();
            var outcome = TextInventoryQuery.Query(new TextInventoryRequest(fwDataPath));
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            var choice = Assert.Single(outcome.Value!.Texts);
            Assert.Equal(seededText.TextId, choice.Id);
            Assert.Equal(50d, choice.InterlinearizationPercent);
            Assert.InRange(reads.Snapshot().BaselineJsonPayloadBytes, 1, 1048576);
            Assert.Equal(0, reads.Snapshot().BaselineOccurrenceTuples);
        }
        finally { File.Move(hidden, baselinePath); }
    }

    [Fact]
    public void ATextWithNoNameGetsTheSameUntitledLabelInBothTextLists()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var seededText = WriteTextOnto(fwDataPath, clearName: true);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), NewManagedRoot());
        Assert.True(captured.Succeeded);

        var inventory = TextInventoryQuery.Query(new TextInventoryRequest(fwDataPath));
        var textWords = TextWordsQuery.Query(new TextWordsRequest(fwDataPath, [seededText.TextId]));

        Assert.True(inventory.Succeeded, inventory.Refusal?.Message);
        Assert.True(textWords.Succeeded, textWords.Refusal?.Message);
        Assert.Equal("(Untitled Text)", Assert.Single(inventory.Value!.Texts).Title);
        var projectedText = Assert.Single(textWords.Value!.Texts);
        Assert.Equal("(Untitled Text)", projectedText.Title);
        Assert.Null(projectedText.TitleWritingSystem);
        Assert.All(textWords.Value.Words.SelectMany(word => word.Occurrences), occurrence =>
        {
            Assert.Equal(projectedText.Title, occurrence.TextTitle);
            Assert.Null(occurrence.TextTitleWritingSystem);
        });
    }

    [Fact]
    public void ATextAddedToTheLiveProjectAfterCaptureDoesNotAppearInTheInventory()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), NewManagedRoot());
        Assert.True(captured.Succeeded);

        // Written to the live project only after the Baseline above was already captured from it.
        WriteTextOnto(fwDataPath);

        var outcome = TextInventoryQuery.Query(new TextInventoryRequest(fwDataPath));

        Assert.True(outcome.Succeeded);
        Assert.Empty(outcome.Value!.Texts);
    }

    private SeededText WriteTextOnto(string fwDataPath, bool clearName = false)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCache(fwDataPath);
        var seededText = SeededProject.SeedText(cache, _pristine.Seed);
        if (clearName)
        {
            var text = cache.ServiceLocator.GetInstance<ITextRepository>()
                .GetObject(seededText.TextId);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                foreach (var writingSystem in text.Name.AvailableWritingSystemIds.ToArray())
                    text.Name.set_String(writingSystem, string.Empty);
            });
        }
        new FwDataProjectLoader().SavePrivate(cache);
        return seededText;
    }

    private string NewManagedRoot()
    {
        var root = Path.Combine(_managedRootsParent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static string[] ManifestOf(string root)
    {
        var directories = Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'));
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/') + ":" +
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
        return directories.Concat(files).OrderBy(line => line, StringComparer.Ordinal).ToArray();
    }
}
