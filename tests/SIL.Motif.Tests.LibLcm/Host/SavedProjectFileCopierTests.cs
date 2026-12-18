using SIL.Motif.Projection;
using SIL.Motif.Host;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Host;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class SavedProjectFileCopierTests : IDisposable
{
    private readonly string _root =
        MachineScope.Scratch("SIL.Motif.SavedProjectFileCopierTests", Guid.NewGuid().ToString("N"));
    private readonly string _fwDataPath;

    public SavedProjectFileCopierTests(PristineProjectFixture pristine)
    {
        Directory.CreateDirectory(_root);
        _fwDataPath = pristine.CopyProjectFile();
    }

    public void Dispose()
    {
        Directory.Delete(_root, true);
    }

    [Fact]
    public async Task CopyAsync_SucceedsWhileFwDataLockFileIsHeldExclusively()
    {
        var fwDataPath = _fwDataPath;
        using var lockHandle = new FileStream(
            fwDataPath + ".lock", FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        var destination = Path.Combine(_root, "captured");
        var copy = await new SavedProjectFileCopier().CopyAsync(fwDataPath, destination, CancellationToken.None);

        Assert.True(File.Exists(copy.FwDataPath));
        Assert.Equal(File.ReadAllBytes(fwDataPath), File.ReadAllBytes(copy.FwDataPath));
        Assert.NotEmpty(copy.WritingSystemPaths);
        Assert.All(copy.WritingSystemPaths, path => Assert.True(File.Exists(path)));
        foreach (var sourceSettings in WritingSystemSettingsFiles.Find(Path.GetDirectoryName(fwDataPath)!))
            Assert.Equal(File.ReadAllBytes(sourceSettings), File.ReadAllBytes(Path.Combine(destination,
                "SharedSettings", Path.GetFileName(sourceSettings))));
    }

    [Fact]
    public async Task CopyAsync_NamesTheMissingWritingSystemStore_WhenOnlyTheFwDataWasCopied()
    {
        var lonely = Path.Combine(_root, "lonely", Path.GetFileName(_fwDataPath));
        Directory.CreateDirectory(Path.GetDirectoryName(lonely)!);
        File.Copy(_fwDataPath, lonely);

        var failure = await Assert.ThrowsAsync<SIL.Motif.Projection.ProjectWritingSystemsUnavailableException>(
            () => new SavedProjectFileCopier().CopyAsync(lonely, Path.Combine(_root, "captured"), CancellationToken.None));

        Assert.Contains("WritingSystemStore", failure.Message, StringComparison.Ordinal);
        Assert.Contains("copy its WritingSystemStore folder along with", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CopyAsync_ReadsTheCompleteOldFileWhileFieldWorksRenamesConcurrently()
    {
        var projectFolder = Path.GetDirectoryName(_fwDataPath)!;
        var liveFwDataPath = _fwDataPath;
        var originalBytes = File.ReadAllBytes(liveFwDataPath);
        var originalLastWriteUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(liveFwDataPath, originalLastWriteUtc);

        var replacementPath = Path.Combine(_root, "replacement.fwdata");
        File.WriteAllText(replacementPath, "<languageproject><replacement/></languageproject>");
        var replacementLastWriteUtc = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(replacementPath, replacementLastWriteUtc);

        var bakPath = Path.Combine(projectFolder, NewLangProjFixture.ProjectName + ".bak");
        var pausedAfterOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeCopy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copier = new SavedProjectFileCopier
        {
            AfterFwDataHandleOpened = async () =>
            {
                pausedAfterOpen.SetResult();
                await Wait.Bound(resumeCopy.Task, "the copier test to resume copy", TimeSpan.FromSeconds(10));
            },
        };

        var destination = Path.Combine(_root, "captured");
        var copyTask = copier.CopyAsync(liveFwDataPath, destination, CancellationToken.None);
        await Wait.Bound(pausedAfterOpen.Task, "the copier to pause after opening source", TimeSpan.FromSeconds(10));

        // Stands in for FieldWorks' own save: rename the currently open file away, then the replacement into place.
        File.Move(liveFwDataPath, bakPath, overwrite: true);
        File.Move(replacementPath, liveFwDataPath, overwrite: true);
        resumeCopy.SetResult();

        var copy = await Wait.Bound(copyTask, "the project file copy to finish", TimeSpan.FromSeconds(10));

        Assert.Equal(originalBytes, File.ReadAllBytes(copy.FwDataPath));
        Assert.Equal(originalLastWriteUtc, copy.SourceLastWriteUtc.UtcDateTime);
        Assert.NotEqual(replacementLastWriteUtc, copy.SourceLastWriteUtc.UtcDateTime);
    }

    [Fact]
    public async Task CopyAsync_ThrowsSavedProjectChangedException_WhenSourceIsTruncatedBeforeItsClosingElement()
    {
        var content = File.ReadAllText(_fwDataPath);
        var closingIndex = content.LastIndexOf("</languageproject>", StringComparison.Ordinal);
        Assert.True(closingIndex > 0);

        var truncatedPath = Path.Combine(_root, "truncated.fwdata");
        File.WriteAllText(truncatedPath, content[..closingIndex]);

        var destination = Path.Combine(_root, "captured");
        await Assert.ThrowsAsync<SavedProjectChangedException>(
            () => new SavedProjectFileCopier().CopyAsync(truncatedPath, destination, CancellationToken.None));
    }
}
