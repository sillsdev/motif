using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Platform;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A read of the saved project uses the Baseline only while the two have the same bytes.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class SavedProjectReaderTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.SavedProjectReaderTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SavedProjectReader.BetweenCheckAndRead.Value = null;
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void AnUnchangedProjectIsReadThroughItsBaselineAndIsNeverLinked()
    {
        var (path, baseline) = Captured();

        var (opened, _, baselineLinks, liveLinks) = Read(path, baseline);

        Assert.Equal(FileIdentity.Read(baseline)!.Value.Index, opened);
        Assert.Equal(2u, baselineLinks);
        Assert.Equal(1u, liveLinks);
    }

    [Fact]
    public void AProjectSavedSinceTheCaptureIsReadAsSaved()
    {
        var (path, baseline) = Captured();
        var before = Read(path, baseline).Entries;
        AddEntry(path);

        var (opened, entries, baselineLinks, _) = Read(path, baseline);

        Assert.NotEqual(FileIdentity.Read(baseline)!.Value.Index, opened);
        Assert.Equal(before + 1, entries);
        Assert.Equal(1u, baselineLinks);
    }

    [Fact]
    public void AProjectSavedBetweenTheCheckAndTheReadIsReadAsSaved()
    {
        var (path, baseline) = Captured();
        var before = Read(path, baseline).Entries;
        var saves = 0;
        SavedProjectReader.BetweenCheckAndRead.Value = () => { saves++; AddEntry(path); };

        var (opened, entries, baselineLinks, _) = Read(path, baseline);

        Assert.Equal(1, saves);
        Assert.NotEqual(FileIdentity.Read(baseline)!.Value.Index, opened);
        Assert.Equal(before + 1, entries);
        Assert.Equal(1u, baselineLinks);
    }

    [Fact]
    public void SharedReadsOfAnUnchangedProjectUseOneLoadAndOfASavedOneReadItAsSaved()
    {
        var (path, _) = Captured();
        using var database = ProjectMotifDatabase.Open(path);
        using var scope = BaselineReadScope.Begin();
        LcmCache Shared()
        {
            using var lease = SavedProjectReader.OpenShared(database, database.Project, CancellationToken.None);
            return lease.Cache;
        }
        var first = Shared();

        Assert.Same(first, Shared());
        var before = first.ServiceLocator.GetInstance<ILexEntryRepository>().Count;
        AddEntry(path);
        using var saved = SavedProjectReader.OpenShared(database, database.Project, CancellationToken.None);
        Assert.Equal(before + 1, saved.Cache.ServiceLocator.GetInstance<ILexEntryRepository>().Count);
        Assert.True(first.IsDisposed);
    }

    private (string Path, string BaselineFwData) Captured()
    {
        Directory.CreateDirectory(_root);
        var path = pristine.CopyProjectFile();
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        return (path, captured.Value!.FwDataPath);
    }

    private static (ulong Opened, int Entries, uint BaselineLinks, uint LiveLinks) Read(string path, string baseline)
    {
        using var database = ProjectMotifDatabase.Open(path);
        using var reader = SavedProjectReader.Open(database, database.Project, CancellationToken.None);
        return (FileIdentity.Read(reader.Cache.ProjectId.Path)!.Value.Index,
            reader.Cache.ServiceLocator.GetInstance<ILexEntryRepository>().Count,
            FileIdentity.Read(baseline)!.Value.LinkCount, FileIdentity.Read(path)!.Value.LinkCount);
    }

    private static void AddEntry(string path)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(path)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(path, cacheLease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
            () => cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create());
        new FwDataProjectLoader().Save(cache);
    }
}
