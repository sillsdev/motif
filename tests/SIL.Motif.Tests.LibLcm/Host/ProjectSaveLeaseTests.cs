using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Host;

[Collection(LcmCacheParallelCollections.Group0)]
public sealed class ProjectSaveLeaseTests(PristineProjectFixture pristine)
{
    [Fact]
    public void ASaveOfALiveProjectOpenedWithoutALeaseIsRefused()
    {
        var path = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var cache = loader.LoadCache(path);

        var refused = Assert.Throws<InvalidOperationException>(() => loader.Save(cache));
        Assert.Contains("without a held project lease", refused.Message);
        Assert.Throws<InvalidOperationException>(() => loader.Save(cache, path));
    }

    [Fact]
    public void ASaveOfAReadOpenedCacheIsRefusedEvenWhileAnotherCallerHoldsTheLease()
    {
        var path = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(path)!;
        using var cache = loader.LoadCache(path);

        Assert.Throws<InvalidOperationException>(() => loader.Save(cache));
    }

    [Fact]
    public void ASaveOfAScratchOpenOfALiveProjectIsRefused()
    {
        var path = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var cache = loader.LoadScratchCache(path);

        Assert.Throws<InvalidOperationException>(() => loader.Save(cache));
    }

    [Fact]
    public void ASaveUnderTheLeaseTakenBeforeTheLoadSucceeds()
    {
        var path = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(path)!;
        using var cache = loader.LoadCacheForWrite(path, lease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.Description.set_String(cache.DefaultAnalWs,
                TsStringUtils.MakeString("Edited under the lease", cache.DefaultAnalWs)));

        loader.Save(cache, path);

        Assert.Contains("Edited under the lease", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReadOpenOfAnOlderModelIsRefusedByNameAndLeavesTheFileByteIdentical(bool liveRead)
    {
        var path = pristine.CopyProjectFile();
        var before = OlderModelProject.Downgrade(path);
        var loader = new FwDataProjectLoader();

        var refused = Assert.Throws<ProjectModelOlderException>(() => liveRead ? loader.LoadLiveReadCache(path) : loader.LoadCache(path));

        Assert.Contains("Open it once in FieldWorks", refused.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void AScratchOpenOfACopyStillUpgradesAnOlderModel()
    {
        var path = pristine.CopyProjectFile();
        var before = OlderModelProject.Downgrade(path);

        using var cache = new FwDataProjectLoader().LoadScratchCache(path);

        Assert.NotEqual(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void ADefaultWriteOpenUpgradesAnOlderModelButAnExportOpenRefusesIt()
    {
        var path = pristine.CopyProjectFile();
        var before = OlderModelProject.Downgrade(path);
        using var lease = ProjectApplyLease.TryAcquire(path)!;

        Assert.Throws<ProjectModelOlderException>(() => new FwDataProjectLoader { RefuseOlderModel = true }.LoadCacheForWrite(path, lease));
        Assert.Equal(before, File.ReadAllBytes(path));
        using var upgraded = new FwDataProjectLoader().LoadCacheForWrite(path, lease);
        Assert.NotEqual(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("live-read")]
    [InlineData("scratch")]
    [InlineData("write")]
    public void EveryOpenStopsLibLcmsOwnSaveTimer(string how)
    {
        var path = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var lease = how == "write" ? ProjectApplyLease.TryAcquire(path) : null;
        using var cache = how switch
        {
            "read" => loader.LoadCache(path),
            "live-read" => loader.LoadLiveReadCache(path),
            "scratch" => loader.LoadScratchCache(path),
            _ => loader.LoadCacheForWrite(path, lease!),
        };

        var manager = cache.ServiceLocator.GetInstance<IUndoStackManager>();
        var timer = (System.Timers.Timer)manager.GetType()
            .GetField("m_saveTimer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(manager)!;
        Assert.False(timer.Enabled);
    }

    [Fact]
    public void ASaveAfterTheLeaseIsReleasedIsRefused()
    {
        var path = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        var lease = ProjectApplyLease.TryAcquire(path)!;
        using var cache = loader.LoadCacheForWrite(path, lease);
        lease.Dispose();

        var refused = Assert.Throws<InvalidOperationException>(() => loader.Save(cache));
        Assert.Contains("released", refused.Message);
    }

    [Fact]
    public void ALeaseForAnotherProjectOrAReleasedLeaseCannotOpenForWrite()
    {
        var path = pristine.CopyProjectFile();
        var other = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using (var wrong = ProjectApplyLease.TryAcquire(other)!)
            Assert.Throws<InvalidOperationException>(() => loader.LoadCacheForWrite(path, wrong));
        var released = ProjectApplyLease.TryAcquire(path)!;
        released.Dispose();
        Assert.Throws<InvalidOperationException>(() => loader.LoadCacheForWrite(path, released));
    }

    [Fact]
    public void ASecondWriterIsRefusedItsLeaseWhileTheFirstHoldsOne()
    {
        var path = pristine.CopyProjectFile();
        using var first = ProjectApplyLease.TryAcquire(path)!;

        Assert.Null(ProjectApplyLease.TryAcquire(path));
    }

    [Fact]
    public void APrivateCopyMadeByTheScratchFactorySavesWithoutALease()
    {
        var path = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        var root = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path))!, "private-" + Guid.NewGuid().ToString("N"));
        using var copy = new ScratchCacheFactory(loader).CreateFromFileCopy(path, root);

        loader.Save(copy);
    }

    [Fact]
    public void ACopyMadeWhileTheLeaseIsHeldDoesNotCarryTheLeaseFile()
    {
        var path = pristine.CopyProjectFile();
        var root = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path))!, "held-" + Guid.NewGuid().ToString("N"));
        using var lease = ProjectApplyLease.TryAcquire(path)!;

        using var copy = new ScratchCacheFactory(new FwDataProjectLoader()).CreateFromFileCopy(path, root);

        Assert.DoesNotContain(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories), ProjectApplyLease.IsLeaseFile);
    }

    [Fact]
    public void AScratchOpenOfAProjectUnderALeaseIsStoppedAndTheOlderModelFileStaysByteIdentical()
    {
        var path = pristine.CopyProjectFile();
        var before = OlderModelProject.Downgrade(path);
        using var lease = ProjectApplyLease.TryAcquire(path)!;

        Assert.Throws<InvalidOperationException>(() => new FwDataProjectLoader().LoadScratchCache(path));

        Assert.Equal(before, File.ReadAllBytes(path));
    }
}
