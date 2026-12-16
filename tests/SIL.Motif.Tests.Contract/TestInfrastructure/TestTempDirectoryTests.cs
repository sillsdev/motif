using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.TestInfrastructure;

public sealed class TestTempDirectoryTests
{
    [Fact]
    public void TheProcessTemporaryDirectoryIsTheOneRunRoot()
    {
        Assert.Equal(Path.TrimEndingDirectorySeparator(TestTempDirectory.RunRoot),
            Path.TrimEndingDirectorySeparator(Path.GetTempPath()));
        Assert.StartsWith(TestTempDirectory.OriginalTempPath, TestTempDirectory.RunRoot, StringComparison.Ordinal);
        Assert.StartsWith("motif-tests-" + Environment.ProcessId + "-", Path.GetFileName(TestTempDirectory.RunRoot), StringComparison.Ordinal);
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
        var stray = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "motif-baseline-capture-argv-stray")).FullName;
        try
        {
            Assert.Contains(TestTempDirectory.FindLeaks(), leak => leak.Contains(stray, StringComparison.Ordinal));
        }
        finally { Directory.Delete(stray, recursive: true); }
    }

    private const long Started = 0x8DE0000000000L;
    private static long? Alive(int pid) => pid == 42 ? Started : null;

    [Fact]
    public void ARootWhoseProcessIsGoneIsDeleted() =>
        Assert.True(TestTempDirectory.ShouldDeleteRoot("motif-tests-7-8de0000000000", Alive));

    [Fact]
    public void ARootWhoseProcessIsAliveIsKeptEvenWithRoundingInTheStartTime()
    {
        Assert.False(TestTempDirectory.ShouldDeleteRoot("motif-tests-42-" + Started.ToString("x"), Alive));
        var drift = TestTempDirectory.StartTimeTolerance.Ticks - 1;
        Assert.False(TestTempDirectory.ShouldDeleteRoot("motif-tests-42-" + (Started + drift).ToString("x"), Alive));
        Assert.False(TestTempDirectory.ShouldDeleteRoot("motif-tests-42-" + (Started - drift).ToString("x"), Alive));
        Assert.False(TestTempDirectory.ShouldDeleteRoot("motif-tests-42-" + (Started + TimeSpan.TicksPerHour).ToString("x"), Alive));
    }

    [Fact]
    public void ARootWhosePidWasReusedByAnotherProcessIsDeleted() =>
        Assert.True(TestTempDirectory.ShouldDeleteRoot(
            "motif-tests-42-" + (Started + TimeSpan.FromMinutes(3).Ticks).ToString("x"), Alive));

    [Theory]
    [InlineData("motif-tests-42")]
    [InlineData("motif-tests-42-")]
    [InlineData("motif-tests-x-8de0000000000")]
    [InlineData("motif-tests-7-8de0000000000-extra")]
    [InlineData("xmotif-tests-7-8de0000000000")]
    [InlineData("motif-tests-7-8DE0000000000")]
    [InlineData("motif-tests-7-fffffffffffffffff")]
    public void AFolderWithASimilarNameIsKept(string name) =>
        Assert.False(TestTempDirectory.ShouldDeleteRoot(name, _ => null));

    [Fact]
    public void ARootWhoseOwnerCannotBeReadIsKept() =>
        Assert.False(TestTempDirectory.ShouldDeleteRoot("motif-tests-7-8de0000000000",
            _ => throw new UnauthorizedAccessException()));

    [Fact]
    public void TheSweepRemovesOnlyDeadRootsInItsOwnFolderAndNeverThrows()
    {
        using var temp = TestTempDirectory.Create("test-temp-directory-");
        var dead = Directory.CreateDirectory(temp.Combine("motif-tests-7-8de0000000000")).FullName;
        File.WriteAllText(Path.Combine(dead, "f.txt"), "x");
        var live = Directory.CreateDirectory(temp.Combine("motif-tests-42-" + Started.ToString("x"))).FullName;
        var similar = Directory.CreateDirectory(temp.Combine("motif-tests-notes")).FullName;
        var outside = Directory.CreateDirectory(temp.Combine("outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "x");
        var link = temp.Combine("motif-tests-9-8de0000000000");
        try { Directory.CreateSymbolicLink(link, outside); } catch (Exception) { }

        Assert.True(TestTempDirectory.SweepDeadRoots(temp.FullName, live, Alive) >= 1);

        Assert.False(Directory.Exists(dead));
        Assert.True(Directory.Exists(live));
        Assert.True(Directory.Exists(similar));
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
        Assert.Equal(0, TestTempDirectory.SweepDeadRoots(Path.Combine(temp.FullName, "missing"), live, Alive));
    }
}
