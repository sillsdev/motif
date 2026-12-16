using SIL.LCModel;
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

        loader.Save(cache, path);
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
}
