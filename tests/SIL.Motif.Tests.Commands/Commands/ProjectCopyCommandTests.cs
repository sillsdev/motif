using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// <c>project copy</c> makes a scratch copy that reads at once, has its own store, and runs beside its source.
/// </summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class ProjectCopyCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-project-copy-" + Guid.NewGuid().ToString("N"));
    private readonly string _managedRoot;
    private readonly string _source;

    public ProjectCopyCommandTests(PristineProjectFixture pristine)
    {
        _managedRoot = Path.Combine(_root, "managed");
        Directory.CreateDirectory(_managedRoot);
        using var cache = pristine.NewScratch();
        new FwDataProjectLoader().Save(cache);
        _source = cache.ProjectId.Path;
    }

    private string Destination => Path.Combine(_root, "scratch", "copy", "copy.fwdata");

    [Fact]
    public void ACopyHasItsFilesItsOwnStoreAndABaselineAtOnce()
    {
        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(_source, Destination), _managedRoot);

        Assert.True(copied.Succeeded, copied.Refusal?.Message);
        Assert.Equal(Path.GetFullPath(Destination), copied.Value!.FwDataPath);
        Assert.True(File.Exists(Destination));
        Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(Path.GetDirectoryName(Destination)!, "WritingSystemStore"), "*.ldml"));
        var store = Path.Combine(Path.GetDirectoryName(Destination)!, "copy.motif.db");
        Assert.True(File.Exists(store));
        Assert.Equal(1L, Scalar(store, "SELECT COUNT(*) FROM Baselines;"));
        Assert.Equal(Path.GetFullPath(Destination), Scalar(store, "SELECT FullFwDataPath FROM MotifMetadata;"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(Destination)!, ".motif-copy-*"));
    }

    [Fact]
    public void TheCopyOpensAndTakesAnEditWithNoExtraSteps()
    {
        Assert.True(ProjectCopyCommand.Copy(new ProjectCopyRequest(_source, Destination), _managedRoot).Succeeded);

        var draft = ProposalCommands.New(new(Destination, "1.0", "on-the-copy", null));

        Assert.True(draft.Succeeded, draft.Refusal?.Message);
    }

    [Fact]
    public async Task TheSourceAndItsCopyAreDifferentProjectsThatRunJobsAtTheSameTime()
    {
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_source), _managedRoot).Succeeded);
        Assert.True(ProjectCopyCommand.Copy(new ProjectCopyRequest(_source, Destination), _managedRoot).Succeeded);

        var onSource = Task.Run(() => ProposalCommands.New(new(_source, "1.0", "source-draft", null)));
        var onCopy = Task.Run(() => ProposalCommands.New(new(Destination, "1.0", "copy-draft", null)));
        var (sourceResult, copyResult) = (await onSource, await onCopy);

        Assert.True(sourceResult.Succeeded, sourceResult.Refusal?.Message);
        Assert.True(copyResult.Succeeded, copyResult.Refusal?.Message);
        Assert.Equal(Path.GetFullPath(_source), Scalar(ProjectDatabaseCatalog.DatabasePathFor(
            new(Path.GetFullPath(_source), Path.GetFileNameWithoutExtension(_source))), "SELECT FullFwDataPath FROM MotifMetadata;"));
        Assert.Equal(1L, Scalar(Path.Combine(Path.GetDirectoryName(Destination)!, "copy.motif.db"), "SELECT COUNT(*) FROM Proposals;"));
    }

    [Fact]
    public void ADestinationThatExistsIsRefusedAndNothingIsWritten()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Destination)!);
        File.WriteAllText(Destination, "mine");

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(_source, Destination), _managedRoot);

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.ProjectCopyDestinationExists, refused.Refusal!.Code);
        Assert.Equal("mine", File.ReadAllText(Destination));
        Assert.Single(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(Destination)!));
    }

    [Fact]
    public void ADestinationInTheSourcesOwnFolderIsRefused()
    {
        var beside = Path.Combine(Path.GetDirectoryName(_source)!, "beside.fwdata");

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(_source, beside), _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopySameProject, refused.Refusal!.Code);
        Assert.False(File.Exists(beside));
    }

    [Fact]
    public void ASourceWithNoWritingSystemStoreIsRefusedAndTheCopyLeavesNothing()
    {
        Directory.Delete(Path.Combine(Path.GetDirectoryName(_source)!, "WritingSystemStore"), recursive: true);

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(_source, Destination), _managedRoot);

        Assert.Equal(RefusalCodes.ProjectWritingSystemMissing, refused.Refusal!.Code);
        Assert.False(File.Exists(Destination));
    }

    [Fact]
    public void TheCopyHasItsOwnTagAndKeyAndTheSourceStoreIsNotTouched()
    {
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_source), _managedRoot).Succeeded);
        var sourceStore = ProjectDatabaseCatalog.DatabasePathFor(Locator(_source));
        var before = File.ReadAllBytes(sourceStore);

        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(_source, Destination), _managedRoot);

        Assert.True(copied.Succeeded, copied.Refusal?.Message);
        Assert.Equal(before, File.ReadAllBytes(sourceStore));
        var copyStore = Path.Combine(Path.GetDirectoryName(Destination)!, "copy.motif.db");
        var sourceTag = KnownProjectRecorder.ReadTag(_managedRoot, Locator(_source));
        var copyTag = KnownProjectRecorder.ReadTag(_managedRoot, Locator(Destination));
        Assert.NotNull(sourceTag);
        Assert.NotNull(copyTag);
        Assert.NotEqual(sourceTag, copyTag);
        Assert.NotEqual(Scalar(sourceStore, "SELECT ProjectKey FROM Baselines;"), Scalar(copyStore, "SELECT ProjectKey FROM Baselines;"));
        Assert.Equal(1L, Scalar(sourceStore, "SELECT COUNT(*) FROM Baselines;"));
    }

    [Fact]
    public void ACopyThatGetsNoTagIsKeptAndTheRefusalNamesItsBaseline()
    {
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_source), _managedRoot).Succeeded);
        var other = Path.Combine(_root, "other.fwdata");
        File.WriteAllText(other, "held");
        Assert.NotNull(KnownProjectRecorder.SetTag(_managedRoot, Locator(other), "taken"));
        var destination = Path.Combine(_root, "scratch", "taken", "copy.fwdata");

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(_source, destination), _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopyNotRegistered, refused.Refusal!.Code);
        Assert.StartsWith("sha256:", refused.Refusal.Facts["baselineBundleDigest"], StringComparison.Ordinal);
        Assert.True(File.Exists(destination));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(destination)!, "copy.motif.db")));
    }

    [Fact]
    public void ATornSourceIsRefusedAndTheCopyLeavesNothing()
    {
        var bytes = File.ReadAllBytes(_source);
        File.WriteAllBytes(_source, bytes[..(bytes.Length / 2)]);

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(_source, Destination), _managedRoot);

        Assert.Equal("baseline.source-incomplete", refused.Refusal!.Code);
        Assert.Empty(Entries(Path.GetDirectoryName(Destination)!));
    }

    [Fact]
    public void AFailedCaptureRemovesWhatTheCopyCreatedSoItCanBeRunAgain()
    {
        var good = File.ReadAllBytes(_source);
        File.WriteAllText(_source, "<?xml version=\"1.0\"?><" + "language" + "project></" + "language" + "project>");

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(_source, Destination), _managedRoot);

        Assert.False(refused.Succeeded);
        Assert.StartsWith("baseline.", refused.Refusal!.Code, StringComparison.Ordinal);
        Assert.Empty(Entries(Path.GetDirectoryName(Destination)!));
        File.WriteAllBytes(_source, good);
        Assert.True(ProjectCopyCommand.Copy(new ProjectCopyRequest(_source, Destination), _managedRoot).Succeeded);
    }

    [Theory]
    [InlineData("SharedSettings")]
    [InlineData("copy.motif.toml")]
    public void AnExistingSettingsFolderOrConfigAtTheDestinationIsRefusedBeforeAnythingIsWritten(string inTheWay)
    {
        var folder = Path.GetDirectoryName(Destination)!;
        Directory.CreateDirectory(folder);
        if (inTheWay == "SharedSettings")
        {
            Directory.CreateDirectory(Path.Combine(folder, inTheWay));
            File.WriteAllText(Path.Combine(folder, inTheWay, "LexiconSettings.plsx"), "mine");
        }
        else File.WriteAllText(Path.Combine(folder, inTheWay), "mine");

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(_source, Destination), _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopyDestinationExists, refused.Refusal!.Code);
        Assert.False(File.Exists(Destination));
        Assert.False(Directory.Exists(Path.Combine(folder, "WritingSystemStore")));
    }

    private static ProjectLocator Locator(string fwData) => new(Path.GetFullPath(fwData), Path.GetFileNameWithoutExtension(fwData));

    private static string[] Entries(string folder) =>
        Directory.Exists(folder) ? Directory.EnumerateFileSystemEntries(folder).ToArray() : [];

    private static object? Scalar(string store, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = store, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
