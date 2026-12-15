using System.Runtime.InteropServices;
using SIL.Motif.Host.Platform;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class HostPathsTests
{
    [Theory]
    [InlineData("windows", true)]
    [InlineData("osx", true)]
    [InlineData("linux", false)]
    public void PathsIgnoreCaseOnWindowsAndMacOSOnly(string platform, bool ignoreCase) =>
        Assert.Equal(ignoreCase, HostPaths.IgnoresCase(OSPlatform.Create(platform.ToUpperInvariant())));

    // Five sites used to fold case on Windows alone, so on macOS they told two spellings of one path apart.
    [Fact]
    public void ThePolicyForMacOSMatchesWindowsWhereTheOldWindowsOnlySitesDiffered() =>
        Assert.Equal(HostPaths.IgnoresCase(OSPlatform.Windows), HostPaths.IgnoresCase(OSPlatform.OSX));

    [Fact]
    public void TheCurrentPolicyDrivesEveryHelper()
    {
        var ignore = HostPaths.IgnoreCase;
        Assert.Equal(ignore, HostPaths.Same("/Projects/Koro.fwdata", "/projects/KORO.fwdata"));
        Assert.Equal(ignore, HostPaths.StartsWith("/Projects/Koro/a", "/projects/koro/"));
        Assert.Equal(ignore, HostPaths.Comparer.Equals("/Projects/Koro", "/projects/KORO"));
        Assert.Equal(ignore, HostPaths.Key("/Projects/Koro") == HostPaths.Key("/projects/KORO"));
        Assert.True(HostPaths.Same("/Projects/Koro", "/Projects/Koro"));
    }

    [Fact]
    public void ASetKeyedByThePolicyHoldsOneSpellingOfACaseInsensitivePath()
    {
        var set = new HashSet<string>(HostPaths.Comparer) { "/A/b", "/a/B" };
        Assert.Equal(HostPaths.IgnoreCase ? 1 : 2, set.Count);
    }
}
