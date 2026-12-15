using System.Runtime.InteropServices;
using SIL.Motif.Host.Platform;
using SIL.Motif.Worker.Baselines;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class BaselineOwnerNameTests
{
    [Theory]
    [InlineData("osx", true)]
    [InlineData("windows", true)]
    [InlineData("linux", false)]
    public void TwoSpellingsOfOneBaselineRootShareAPublicationLockOnlyWhereCaseIsIgnored(string platform, bool shared)
    {
        using var _ = HostPaths.Pretend(OSPlatform.Create(platform.ToUpperInvariant()));
        Assert.Equal(shared, BaselineBundleReceiver.PublicationOwnerName("/Data/Baselines") ==
            BaselineBundleReceiver.PublicationOwnerName("/data/BASELINES"));
    }
}
