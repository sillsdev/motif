using System.Runtime.InteropServices;
using SIL.Motif.Commands;
using SIL.Motif.Host.Platform;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class PathCaseRuleTests
{
    [Theory]
    [InlineData("osx", true)]
    [InlineData("linux", false)]
    public void TheOutFileGuardTreatsARootsOtherSpellingAsInsideOnlyWhereCaseIsIgnored(string platform, bool inside) =>
        Assert.Equal(inside, OutFileGuard.Inside("/Home/Ann/Out/a.json", "/home/ann/out",
            HostPaths.IgnoresCase(OSPlatform.Create(platform.ToUpperInvariant())), '/'));

    [Theory]
    [InlineData("osx", true)]
    [InlineData("linux", false)]
    public void TheStoreBackupGuardTreatsAnOwnedFoldersOtherSpellingAsInsideOnlyWhereCaseIsIgnored(string platform, bool inside) =>
        Assert.Equal(inside, StoreBackupCommand.IsInside("/Home/Ann/Proj/x", "/home/ann/proj", false,
            HostPaths.IgnoresCase(OSPlatform.Create(platform.ToUpperInvariant()))));

    [Theory]
    [InlineData("osx", true)]
    [InlineData("linux", false)]
    public void RecordImportReadsAFileUnderTheProjectFolderSpelledInAnotherCaseOnlyWhereCaseIsIgnored(string platform, bool allowed)
    {
        var root = Path.Combine(Path.GetTempPath(), "motif-case-" + Guid.NewGuid().ToString("N"));
        using var _ = HostPaths.Pretend(OSPlatform.Create(platform.ToUpperInvariant()));
        var refusal = SIL.Motif.Commands.Records.RecordImportCommand.RefuseOutsideAgentRoots(
            Path.Combine(root, "Proj", "p.fwdata"), Path.Combine(root, "PROJ", "f.json"), Path.Combine(root, "elsewhere"));
        Assert.Equal(allowed, refusal is null);
    }
}
