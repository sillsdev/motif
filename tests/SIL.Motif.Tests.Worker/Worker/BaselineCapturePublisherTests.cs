using System.Diagnostics;
using System.Text.Json;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class BaselineCapturePublisherTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch(nameof(BaselineCapturePublisherTests), Guid.NewGuid().ToString("N"));
    private readonly string _managed;
    private readonly ProjectLocator _project;
    private readonly MotifDatabase _database;

    public BaselineCapturePublisherTests()
    {
        _managed = Path.Combine(_root, "managed");
        var projectPath = Path.Combine(_root, "project", "sample.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
        File.WriteAllText(projectPath, "model");
        _project = new ProjectLocator(projectPath, "sample");
        _database = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, new Version(1, 0)).OpenOwned(_project);
    }

    [Fact]
    public void APublishedCopyIsRenamedIntoPlaceWithOnlyItsBaselineFiles()
    {
        using var staging = Stage("model", out var fwData);
        File.WriteAllText(fwData + ".lock", "left by the load");
        File.WriteAllText(Path.Combine(staging.Path, "sample.bak"), "left by the load");
        File.WriteAllText(Path.Combine(staging.Path, "WritingSystemStore", "idchangelog.xml"), "not a writing system");

        var publication = Publish(fwData);

        Assert.False(publication.ReusedExistingBytes);
        Assert.False(Directory.Exists(staging.Path));
        var folder = Path.GetDirectoryName(publication.FwDataPath)!;
        Assert.Equal(publication.Token.BundleDigest["sha256:".Length..], Path.GetFileName(folder));
        Assert.Equal(["SharedSettings", "WritingSystemStore", "WritingSystemStore/en.ldml", "baseline-layout.json", "sample.fwdata"],
            Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(folder, path).Replace('\\', '/'))
                .Order(StringComparer.Ordinal));
        using var layout = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, BaselineCapturePublisher.LayoutFileName)));
        Assert.Equal(BaselineCapturePublisher.CurrentLayoutVersion, layout.RootElement.GetProperty("layoutVersion").GetInt32());
    }

    [Fact]
    public void TheSameFilesReuseOnePublicationAndAnyChangedFileMakesAnother()
    {
        var first = PublishStaged("model", "<ldml/>");

        var again = PublishStaged("model", "<ldml/>");
        var changed = PublishStaged("model", "<ldml changed=''/>");

        Assert.True(again.ReusedExistingBytes);
        Assert.Equal(first.FwDataPath, again.FwDataPath);
        Assert.NotEqual(first.Token.BundleDigest, changed.Token.BundleDigest);
        Assert.False(Directory.Exists(StagingRoot()));
    }

    [Fact]
    public void ACaptureThatLosesTheRenameReusesTheWinnersPublication()
    {
        using var staging = Stage("model", out var fwData);
        var publisher = new BaselineCapturePublisher(_database, _managed, null, destination =>
        {
            Directory.CreateDirectory(Path.Combine(destination, "WritingSystemStore"));
            File.WriteAllText(Path.Combine(destination, "sample.fwdata"), "model");
            File.WriteAllText(Path.Combine(destination, "WritingSystemStore", "en.ldml"), "<ldml/>");
        });

        var publication = Publish(fwData, publisher);

        Assert.True(publication.ReusedExistingBytes);
        Assert.True(File.Exists(publication.FwDataPath));
    }

    [Fact]
    public void AFailedRenameLeavesNoBaselineAndNoRecord()
    {
        const int sharingViolation = unchecked((int)0x80070020);
        var expected = new IOException("controlled publication failure", sharingViolation);
        using (var staging = Stage("model", out var fwData))
        {
            var publisher = new BaselineCapturePublisher(_database, _managed, null, _ => throw expected);

            var actual = Assert.Throws<IOException>(() => Publish(fwData, publisher));

            Assert.Same(expected, actual);
            Assert.Equal("publication-move", actual.Data["baselinePublicationPhase"]);
        }

        Assert.Empty(Directory.GetDirectories(Baselines()));
        Assert.Null(new BaselineRepository(_database).GetCurrent(ProjectWorkspaceKey.Compute(_project)));
    }

    [Fact]
    public void ACopyADeadProcessLeftIsRemovedByTheNextCapture()
    {
        var leftover = Path.Combine(StagingRoot(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(leftover);
        File.WriteAllText(Path.Combine(leftover, "sample.fwdata"), "partial");
        File.WriteAllText(leftover + ".owner",
            "motif-scratch-owner 1\n" + Environment.MachineName + "\n2147483646\n1\nbaseline-capture\nend\n");

        using var staging = BaselineCapturePublisher.LendStaging(_managed);

        Assert.False(Directory.Exists(leftover));
        Assert.False(File.Exists(leftover + ".owner"));
    }

    [Fact]
    public void AnExistingPublicationIsReusedWhileLibLcmHoldsItsLockMarkerButNotWithAStrayFile()
    {
        var first = PublishStaged("model", "<ldml/>");
        using (var process = Process.GetCurrentProcess())
        {
            File.WriteAllText(first.FwDataPath + ".lock", JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["__type"] = "FileLockContent:#Palaso.IO.FileLock",
                ["PID"] = process.Id,
                ["ProcessName"] = process.ProcessName,
                ["Timestamp"] = DateTime.Now.Ticks,
            }));
        }

        Assert.True(PublishStaged("model", "<ldml/>").ReusedExistingBytes);

        File.WriteAllText(Path.Combine(Path.GetDirectoryName(first.FwDataPath)!, "stray.txt"), "stray");
        Assert.Throws<InvalidDataException>(() => PublishStaged("model", "<ldml/>"));
    }

    [Fact]
    public void ANewerLayoutVersionIsRefusedWithoutCallingItDamaged()
    {
        var first = PublishStaged("model", "<ldml/>");
        var folder = Path.GetDirectoryName(first.FwDataPath)!;
        File.WriteAllText(Path.Combine(folder, BaselineCapturePublisher.LayoutFileName), "{\"layoutVersion\":2}");
        var futureFile = Path.Combine(folder, "future-file.json");
        File.WriteAllText(futureFile, "{}");

        var error = Assert.Throws<NewerBaselineLayoutException>(() => PublishStaged("model", "<ldml/>"));
        Assert.Contains("made by a newer Motif; use that version or later", error.Message);
        Assert.DoesNotContain("damaged", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, error.LayoutVersion);
        Assert.Equal(BaselineCapturePublisher.CurrentLayoutVersion, error.SupportedVersion);
        Assert.True(File.Exists(futureFile));
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("{}")]
    [InlineData("{\"layoutVersion\":0}")]
    [InlineData("{\"layoutVersion\":\"1\"}")]
    public void AnInvalidLayoutFileIsRefusedAsInvalid(string contents)
    {
        var first = PublishStaged("model", "<ldml/>");
        var folder = Path.GetDirectoryName(first.FwDataPath)!;
        File.WriteAllText(Path.Combine(folder, BaselineCapturePublisher.LayoutFileName), contents);

        Assert.Throws<InvalidDataException>(() => PublishStaged("model", "<ldml/>"));
    }

    [Theory]
    [InlineData("sample.fwdata", "model")]
    [InlineData("WritingSystemStore/en.ldml", "<ldml/>")]
    public void APublicationCutShortIsReplacedNotReused(string file, string whole)
    {
        var first = PublishStaged("model", "<ldml/>");
        var damaged = Path.Combine(Path.GetDirectoryName(first.FwDataPath)!, file);
        File.WriteAllText(damaged, "");

        var again = PublishStaged("model", "<ldml/>");

        Assert.False(again.ReusedExistingBytes);
        Assert.Equal(first.FwDataPath, again.FwDataPath);
        Assert.Equal(whole, File.ReadAllText(damaged));
        Assert.False(Directory.Exists(StagingRoot()));
    }

    [RequiresSymbolicLinkFact]
    public void ALinkedBaselineRootIsRefused()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        Directory.CreateDirectory(_managed);
        Directory.CreateSymbolicLink(Baselines(), elsewhere);

        Assert.Throws<InvalidDataException>(() => BaselineCapturePublisher.LendStaging(_managed));
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    [RequiresSymbolicLinkFact]
    public void AnExistingPublicationHoldingALinkIsRefused()
    {
        var first = PublishStaged("model", "<ldml/>");
        var writingSystem = Path.Combine(Path.GetDirectoryName(first.FwDataPath)!, "WritingSystemStore", "en.ldml");
        var outside = Path.Combine(_root, "outside.ldml");
        File.WriteAllText(outside, "<ldml/>");
        File.Delete(writingSystem);
        File.CreateSymbolicLink(writingSystem, outside);

        Assert.Throws<InvalidDataException>(() => PublishStaged("model", "<ldml/>"));
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string Baselines() => MotifDataPaths.Baselines(_managed);

    private string StagingRoot() => BaselineCapturePublisher.StagingRootIn(Baselines());

    private ScratchFolder Stage(string model, out string fwData, string writingSystem = "<ldml/>")
    {
        var staging = BaselineCapturePublisher.LendStaging(_managed);
        fwData = Path.Combine(staging.Path, "sample.fwdata");
        File.WriteAllText(fwData, model);
        Directory.CreateDirectory(Path.Combine(staging.Path, "WritingSystemStore"));
        File.WriteAllText(Path.Combine(staging.Path, "WritingSystemStore", "en.ldml"), writingSystem);
        return staging;
    }

    private BaselineCapturePublication PublishStaged(string model, string writingSystem)
    {
        using var staging = Stage(model, out var fwData, writingSystem);
        return Publish(fwData);
    }

    private BaselineCapturePublication Publish(string fwData, BaselineCapturePublisher? publisher = null) =>
        (publisher ?? new BaselineCapturePublisher(_database, _managed)).Publish(
            _project, fwData, "project-id", "sha256:" + new string('1', 64), "2026-08-23T00:00:00Z",
            DateTimeOffset.UnixEpoch, new TextWordsProjection([], []), CancellationToken.None);
}
