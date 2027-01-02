using SIL.Motif.Host.Baselines;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using SIL.Motif.Host;

namespace SIL.Motif.Tests.Worker;

/// <summary>Pins that reads of one command share a single Baseline copy and that nothing outside a scope does.</summary>
[Collection(LcmCacheTestCollection.Name)]
public sealed class BaselineReadScopeTests(PristineProjectFixture pristine)
{
    [Fact]
    public void WithoutAScopeEveryReadOpensItsOwnCopy()
    {
        var missing = MachineScope.Scratch(Guid.NewGuid().ToString("N"), "none.fwdata");
        Assert.ThrowsAny<Exception>(() => BaselineReadScope.Open(missing));
    }

    [Fact]
    public void ScopesNestAndTheOuterOneOwnsTheCopy()
    {
        using var outer = BaselineReadScope.Begin();
        using (BaselineReadScope.Begin()) { }
        var missing = MachineScope.Scratch(Guid.NewGuid().ToString("N"), "none.fwdata");
        Assert.ThrowsAny<Exception>(() => BaselineReadScope.Open(missing));
    }

    [Fact]
    public void TryReopenReleasedReturnsNullWhenSourceVerificationFails()
    {
        var fwDataPath = pristine.CopyProjectFile();
        var loads = 0;
        var previous = BaselineReadCache.LoadedForTests.Value;
        BaselineReadCache.LoadedForTests.Value = () => loads++;
        try
        {
            using var scope = BaselineReadScope.Begin();
            using (var first = BaselineReadScope.Open(fwDataPath))
                Assert.NotNull(first.Cache);
            Assert.Equal(1, loads);

            BaselineReadScope.ReleaseActiveCache();
            Assert.Null(BaselineReadScope.TryBorrowActive(fwDataPath));

            var verified = false;
            var reopened = BaselineReadScope.TryReopenReleased(fwDataPath, path =>
            {
                verified = string.Equals(path, fwDataPath, StringComparison.Ordinal);
                return false;
            });

            Assert.True(verified);
            Assert.Null(reopened);
            Assert.Equal(1, loads);
            Assert.Null(BaselineReadScope.TryBorrowActive(fwDataPath));
        }
        finally
        {
            BaselineReadCache.LoadedForTests.Value = previous;
        }
    }
}
