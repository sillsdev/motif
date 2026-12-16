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

    [Theory]
    [InlineData("osx", true)]
    [InlineData("windows", true)]
    [InlineData("linux", false)]
    public void EachPlatformsRuleDrivesEveryHelperOnAnyHost(string platform, bool ignoreCase)
    {
        using var _ = HostPaths.Pretend(OSPlatform.Create(platform.ToUpperInvariant()));
        Assert.Equal(ignoreCase, HostPaths.IgnoreCase);
        Assert.Equal(ignoreCase, HostPaths.Same("/Projects/Koro.fwdata", "/projects/KORO.fwdata"));
        Assert.Equal(ignoreCase, HostPaths.StartsWith("/Projects/Koro/a", "/projects/koro/"));
        Assert.Equal(ignoreCase, HostPaths.Comparer.Equals("/Projects/Koro", "/projects/KORO"));
        Assert.Equal(ignoreCase, HostPaths.Key("/Projects/Koro") == HostPaths.Key("/projects/KORO"));
        Assert.Equal(ignoreCase ? 1 : 2, new HashSet<string>(HostPaths.Comparer) { "/A/b", "/a/B" }.Count);
    }

    [Theory]
    [InlineData("windows", "/MIXED/CASE/KORO.FWDATA")]
    [InlineData("osx", "/Mixed/Case/Koro.fwdata")]
    [InlineData("linux", "/Mixed/Case/Koro.fwdata")]
    public void APersistedKeyFoldsCaseOnWindowsOnlySoNamesAlreadyOnDiskStillResolve(string platform, string expected)
    {
        using var _ = HostPaths.Pretend(OSPlatform.Create(platform.ToUpperInvariant()));
        Assert.Equal(expected, HostPaths.PersistedKey("/Mixed/Case/Koro.fwdata"));
    }

    [Theory]
    [InlineData("windows", true)]
    [InlineData("osx", false)]
    [InlineData("linux", false)]
    public void TheRecoveryCopyNameHashesThePersistedKeyOfTheProjectPath(string platform, bool folded)
    {
        using var _ = HostPaths.Pretend(OSPlatform.Create(platform.ToUpperInvariant()));
        // The name hashes the full path, which gains a drive letter on Windows.
        var project = Path.GetFullPath("/Mixed/Case/Koro.fwdata");
        var hashed = folded ? project.ToUpperInvariant() : project;
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(hashed))).ToLowerInvariant();
        var path = SIL.Motif.LiveHost.HumanJudgments.ProjectInitializationRecovery.GetRecoveryCopyPath(project, "/worker");
        Assert.Equal(digest + ".fwdata", System.IO.Path.GetFileName(path));
    }
}
