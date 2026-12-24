using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>One reader session reuses one open Baseline and replaces or releases it safely.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class BaselineReadCacheTests : IDisposable
{
    private readonly PristineProjectFixture _pristine;
    private readonly string _temporaryRoot = MachineScope.Scratch(
        "SIL.Motif.Tests.BaselineCache", Guid.NewGuid().ToString("N"));
    private readonly BaselineReadSession _readers;

    public BaselineReadCacheTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
        _readers = new BaselineReadSession(path =>
        {
            using var temp = MachineScope.UseTempRoot(_temporaryRoot);
            return BaselineReadCache.Open(path);
        });
    }

    [Fact]
    public void ReadsOfTheSameBaselineShareOneOpenCopy()
    {
        using var project = new WalkthroughProject(_pristine);
        Capture(project);

        var first = Probe(project.FwDataPath);
        var second = Probe(project.FwDataPath);
        var root = CopyRoot(first);

        Assert.Same(first, second);
        Assert.False(first.IsDisposed);
        Assert.EndsWith(BaselineScratchFactory.StagingSuffix, Path.GetDirectoryName(root));
        Assert.True(File.Exists(root + ".owner"));
    }

    [Fact]
    public void AReplacementBaselineDisposesTheOldCopyBeforeOpeningTheNewOne()
    {
        using var project = new WalkthroughProject(_pristine,
            sourceLastWriteUtc: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Capture(project);
        var before = Probe(project.FwDataPath);
        var oldRoot = CopyRoot(before);
        var beforeEntryCount = EntryCount(before);

        var loader = new FwDataProjectLoader();
        using (var cacheLease = ProjectApplyLease.TryAcquire(project.FwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(project.FwDataPath, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(project.Seed.SecondEntryId).Delete());
            loader.Save(cache);
        }
        File.SetLastWriteTimeUtc(project.FwDataPath, new DateTime(2026, 1, 1, 0, 5, 0, DateTimeKind.Utc));
        Capture(project);

        var after = Probe(project.FwDataPath);

        Assert.NotSame(before, after);
        Assert.Equal(beforeEntryCount - 1, EntryCount(after));
        Assert.True(before.IsDisposed);
        Assert.False(Directory.Exists(oldRoot));
        Assert.False(File.Exists(oldRoot + ".owner"));
    }

    [Fact]
    public void SwitchingProjectsDisposesThePreviousProjectCopy()
    {
        using var left = new WalkthroughProject(_pristine);
        using var right = new WalkthroughProject(_pristine);
        Capture(left);
        Capture(right);

        var leftCache = Probe(left.FwDataPath);
        var leftRoot = CopyRoot(leftCache);
        var rightCache = Probe(right.FwDataPath);
        var rightRoot = CopyRoot(rightCache);

        Assert.NotSame(leftCache, rightCache);
        Assert.True(leftCache.IsDisposed);
        Assert.False(rightCache.IsDisposed);
        Assert.False(Directory.Exists(leftRoot));
        Assert.True(Directory.Exists(rightRoot));
    }

    [Fact]
    public void ExplicitReleaseDisposesTheCopyAndTheNextReadOpensAFreshOne()
    {
        using var project = new WalkthroughProject(_pristine);
        Capture(project);
        var first = Probe(project.FwDataPath);
        var root = CopyRoot(first);

        _readers.Release();

        Assert.True(first.IsDisposed);
        Assert.False(Directory.Exists(root));
        Assert.False(File.Exists(root + ".owner"));

        var second = Probe(project.FwDataPath);

        Assert.NotSame(first, second);
        Assert.False(second.IsDisposed);
    }

    [Fact]
    public void FailedOpenDoesNotLeaveADisposedReaderAvailableAndTheSessionRecovers()
    {
        var source = _pristine.CopyProjectFile();
        var first = _readers.Read("project-key", Token('a', 'b'), source, cache => cache);
        var missing = Path.Combine(Path.GetDirectoryName(source)!, "missing-project.fwdata");

        Assert.ThrowsAny<Exception>(() => _readers.Read(
            "project-key", Token('c', 'd'), missing, cache => cache));
        Assert.True(first.IsDisposed);

        var recovered = _readers.Read("project-key", Token('a', 'b'), source, cache => cache);

        Assert.NotSame(first, recovered);
        Assert.False(recovered.IsDisposed);
        Assert.Single(Directory.GetDirectories(CopiesRoot));
        Assert.Single(Directory.GetFiles(CopiesRoot, "*.owner"));
    }

    private LcmCache Probe(string projectPath)
    {
        LcmCache? seen = null;
        var outcome = BaselineReads.Read(projectPath, cache =>
        {
            seen = cache;
            return new JsonObject();
        }, _readers);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return seen!;
    }

    private static void Capture(WalkthroughProject project)
    {
        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project.FwDataPath));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
    }

    private static BaselineToken Token(char semanticDigest, char bundleDigest) =>
        new("project-identity", "sha256:" + new string(semanticDigest, 64), "projection-1",
            "2026-01-01T00:00:00Z", "sha256:" + new string(bundleDigest, 64));

    private static int EntryCount(LcmCache cache) =>
        cache.ServiceLocator.GetInstance<ILexEntryRepository>().Count;

    // A published Baseline is opened through a link that sits directly in its staging folder.
    private static string CopyRoot(LcmCache cache) => Path.GetDirectoryName(cache.ProjectId.Path)!;

    private string CopiesRoot => ScratchCopies.TempScratchRoot(_temporaryRoot);

    public void Dispose()
    {
        _readers.Dispose();
        try { Directory.Delete(_temporaryRoot, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
