using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.TestInfrastructure;

public sealed class TestTempDirectoryTests
{
    [Fact]
    public void TheProcessTemporaryDirectoryIsTheOneRunRoot()
    {
        Assert.Equal(Path.TrimEndingDirectorySeparator(TestTempDirectory.RunRoot),
            Path.TrimEndingDirectorySeparator(MachineScope.TempRoot));
        Assert.Equal(TestTempDirectory.RunRoot, Environment.GetEnvironmentVariable(MotifSettings.TempRoot));
        Assert.StartsWith(TestTempDirectory.OriginalTempPath, TestTempDirectory.RunRoot, StringComparison.Ordinal);
        Assert.StartsWith("motif-tests-" + Environment.ProcessId + "-", Path.GetFileName(TestTempDirectory.RunRoot), StringComparison.Ordinal);

        var systemTemp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ShardedTestFramework.CoverageMapVariable)))
        {
            Assert.Equal(Path.TrimEndingDirectorySeparator(TestTempDirectory.OriginalTempPath), systemTemp);
            Assert.NotEqual(Path.TrimEndingDirectorySeparator(TestTempDirectory.RunRoot), systemTemp);
            foreach (var variable in new[] { "TMPDIR", "TMP", "TEMP" })
                Assert.NotEqual(TestTempDirectory.RunRoot, Environment.GetEnvironmentVariable(variable));
        }
        else
        {
            Assert.Equal(Path.TrimEndingDirectorySeparator(TestTempDirectory.RunRoot), systemTemp);
        }
    }

    [Fact]
    public void ANestedTestHostDropsTheParentsMotifTempRoot()
    {
        var start = TestChildren.DotnetTestStartInfo("sample.csproj", "Sample");
        Assert.False(start.Environment.ContainsKey(MotifSettings.TempRoot));
    }

    [Fact]
    public void DisposeDeletesTheDirectoryWithItsContents()
    {
        string path;
        using (var directory = TestTempDirectory.Create("test-temp-directory-"))
        {
            path = directory.FullName;
            Assert.Equal(TestTempDirectory.RunRoot, Path.GetDirectoryName(path));
            Directory.CreateDirectory(directory.Combine("nested"));
            File.WriteAllText(directory.Combine(Path.Combine("nested", "file.txt")), "x");
        }

        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void ADirectoryThatIsNotDisposedIsReportedAsALeak()
    {
        var undisposed = TestTempDirectory.Create("source-approval-");
        try
        {
            Assert.Contains(TestTempDirectory.FindLeaks(), leak => leak.Contains(undisposed.FullName, StringComparison.Ordinal));
        }
        finally { undisposed.Dispose(); }

        Assert.DoesNotContain(TestTempDirectory.FindLeaks(), leak => leak.Contains(undisposed.FullName, StringComparison.Ordinal));
    }

    [Fact]
    public void AGuardedFolderMadeWithoutTheHelperIsReportedAndNothingOutsideTheRunRootIsDeleted()
    {
        var stray = Directory.CreateDirectory(Path.Combine(TestTempDirectory.RunRoot, "motif-baseline-capture-argv-stray")).FullName;
        try
        {
            Assert.Contains(TestTempDirectory.FindLeaks(), leak => leak.Contains(stray, StringComparison.Ordinal));
        }
        finally { Directory.Delete(stray, recursive: true); }
    }

    private static readonly TimeSpan Old = TestTempDirectory.MinimumAge + TimeSpan.FromHours(1);
    private const long Started = 0x8DE0000000000L;
    private static long? Alive(int pid) => pid == 42 ? Started : null;

    [Fact]
    public void ARootWhoseProcessIsGoneIsDeleted() =>
        Assert.True(TestTempDirectory.ShouldDeleteRoot("motif-tests-7-8de0000000000", Old, Alive));

    [Fact]
    public void ARootWhoseProcessIsAliveIsKeptEvenWithRoundingInTheStartTime()
    {
        Assert.False(TestTempDirectory.ShouldDeleteRoot("motif-tests-42-" + Started.ToString("x"), Old, Alive));
        var drift = TestTempDirectory.StartTimeTolerance.Ticks - 1;
        Assert.False(TestTempDirectory.ShouldDeleteRoot("motif-tests-42-" + (Started + drift).ToString("x"), Old, Alive));
        Assert.False(TestTempDirectory.ShouldDeleteRoot("motif-tests-42-" + (Started - drift).ToString("x"), Old, Alive));
        Assert.False(TestTempDirectory.ShouldDeleteRoot("motif-tests-42-" + (Started + TimeSpan.TicksPerHour).ToString("x"), Old, Alive));
    }

    [Fact]
    public void ARootWhosePidWasReusedByAnotherProcessIsDeleted() =>
        Assert.True(TestTempDirectory.ShouldDeleteRoot(
            "motif-tests-42-" + (Started + TimeSpan.FromMinutes(3).Ticks).ToString("x"), Old, Alive));

    [Fact]
    public void ADeadButRecentRootIsKeptAndALiveOneWithAnOffStartTimeAndARecentFolderIsKept()
    {
        var recent = TestTempDirectory.MinimumAge - TimeSpan.FromMinutes(1);
        Assert.False(TestTempDirectory.ShouldDeleteRoot("motif-tests-7-8de0000000000", recent, Alive));
        Assert.False(TestTempDirectory.ShouldDeleteRoot(
            "motif-tests-42-" + (Started + TimeSpan.FromMinutes(10).Ticks).ToString("x"), recent, Alive));
    }

    [Theory]
    [InlineData("motif-tests-42")]
    [InlineData("motif-tests-42-")]
    [InlineData("motif-tests-x-8de0000000000")]
    [InlineData("motif-tests-7-8de0000000000-extra")]
    [InlineData("xmotif-tests-7-8de0000000000")]
    [InlineData("motif-tests-7-8DE0000000000")]
    [InlineData("motif-tests-7-fffffffffffffffff")]
    public void AFolderWithASimilarNameIsKept(string name) =>
        Assert.False(TestTempDirectory.ShouldDeleteRoot(name, Old, _ => null));

    [Fact]
    public void ARootWhoseOwnerCannotBeReadIsKept() =>
        Assert.False(TestTempDirectory.ShouldDeleteRoot("motif-tests-7-8de0000000000", Old,
            _ => throw new UnauthorizedAccessException()));

    [Fact]
    public void TheSweepRemovesOnlyDeadRootsInItsOwnFolderAndNeverThrows()
    {
        using var temp = TestTempDirectory.Create("test-temp-directory-");
        var dead = Directory.CreateDirectory(temp.Combine("motif-tests-7-8de0000000000")).FullName;
        File.WriteAllText(Path.Combine(dead, "f.txt"), "x");
        var recentDead = Directory.CreateDirectory(temp.Combine("motif-tests-8-8de0000000000")).FullName;
        Directory.SetLastWriteTimeUtc(dead, DateTime.UtcNow - Old);
        var live = Directory.CreateDirectory(temp.Combine("motif-tests-42-" + Started.ToString("x"))).FullName;
        var similar = Directory.CreateDirectory(temp.Combine("motif-tests-notes")).FullName;
        var outside = Directory.CreateDirectory(temp.Combine("outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "x");
        var link = temp.Combine("motif-tests-9-8de0000000000");
        try { Directory.CreateSymbolicLink(link, outside); } catch (Exception) { }

        Assert.Equal(1, TestTempDirectory.SweepDeadRoots(temp.FullName, live, Alive, DateTime.UtcNow));

        Assert.False(Directory.Exists(dead));
        Assert.True(Directory.Exists(recentDead));
        Assert.True(Directory.Exists(live));
        Assert.True(Directory.Exists(similar));
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
        Assert.Equal(0, TestTempDirectory.SweepDeadRoots(Path.Combine(temp.FullName, "missing"), live, Alive, DateTime.UtcNow));
    }
}
