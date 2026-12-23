using SIL.Motif.Host.Baselines;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>A shared Baseline copy outlives a release or a change of file for as long as a read still holds it.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class SharedBaselineReadTests(PristineProjectFixture pristine)
{
    [Fact]
    public void AReadStillHeldKeepsItsCopyThroughAReleaseAndThenFreesIt()
    {
        var path = pristine.CopyProjectFile();
        using var scope = BaselineReadScope.Begin();
        var held = BaselineReadScope.Open(path);
        var cache = held.Cache;

        BaselineReadScope.ReleaseActiveCache();

        Assert.False(cache.IsDisposed);
        using (var next = BaselineReadScope.Open(path))
            Assert.NotSame(cache, next.Cache);
        held.Dispose();
        Assert.True(cache.IsDisposed);
    }

    [Fact]
    public void AReadStillHeldKeepsItsCopyWhileAnotherFileIsRead()
    {
        var first = pristine.CopyProjectFile();
        var second = pristine.CopyProjectFile();
        using var scope = BaselineReadScope.Begin();
        using var held = BaselineReadScope.Open(first);

        using var other = BaselineReadScope.Open(second);

        Assert.False(held.Cache.IsDisposed);
    }

    [Fact]
    public void ReadsOfOneFileShareACopyUntilTheScopeEnds()
    {
        var path = pristine.CopyProjectFile();
        SIL.LCModel.LcmCache cache;
        using (BaselineReadScope.Begin())
        {
            using (var one = BaselineReadScope.Open(path)) cache = one.Cache;
            using (var two = BaselineReadScope.Open(path)) Assert.Same(cache, two.Cache);
            Assert.False(cache.IsDisposed);
        }
        Assert.True(cache.IsDisposed);
    }
}
