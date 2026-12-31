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
        Assert.StartsWith(TestTempDirectory.ScratchBase, TestTempDirectory.RunRoot, StringComparison.Ordinal);
        Assert.True(
            string.Equals(TestTempDirectory.ScratchBase, TestTempDirectory.OriginalTempPath, StringComparison.Ordinal) ||
            string.Equals(TestTempDirectory.ScratchBase, Path.GetFullPath(TestTempDirectory.LinuxTmpfsRoot), StringComparison.Ordinal),
            $"Unexpected ScratchBase: {TestTempDirectory.ScratchBase}");
        Assert.StartsWith("motif-tests-" + Environment.ProcessId + "-", Path.GetFileName(TestTempDirectory.RunRoot), StringComparison.Ordinal);

        var systemTemp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        Assert.Equal(Path.TrimEndingDirectorySeparator(TestTempDirectory.OriginalTempPath), systemTemp);
        Assert.NotEqual(Path.TrimEndingDirectorySeparator(TestTempDirectory.RunRoot), systemTemp);
        foreach (var variable in new[] { "TMPDIR", "TMP", "TEMP" })
            Assert.NotEqual(TestTempDirectory.RunRoot, Environment.GetEnvironmentVariable(variable));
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

    // The start-up sweep of the memory folder runs before this process has a root of its own.
    [Fact]
    public void TheSweepWithNoOwnRootStillRemovesDeadOldRoots()
    {
        using var temp = TestTempDirectory.Create("test-temp-directory-");
        var dead = Directory.CreateDirectory(temp.Combine("motif-tests-7-8de0000000000")).FullName;
        Directory.SetLastWriteTimeUtc(dead, DateTime.UtcNow - Old);
        var young = Directory.CreateDirectory(temp.Combine("motif-tests-8-8de0000000000")).FullName;
        var live = Directory.CreateDirectory(temp.Combine("motif-tests-42-" + Started.ToString("x"))).FullName;
        Directory.SetLastWriteTimeUtc(live, DateTime.UtcNow - Old);

        Assert.Equal(1, TestTempDirectory.SweepDeadRoots(temp.FullName, "", Alive, DateTime.UtcNow));

        Assert.False(Directory.Exists(dead));
        Assert.True(Directory.Exists(young));
        Assert.True(Directory.Exists(live));
    }

    [Fact]
    public void TheSweepUsesACustomMinimumAgeForTmpfsRoots()
    {
        using var temp = TestTempDirectory.Create("test-temp-directory-");
        var now = DateTime.UtcNow;
        var staleTmpfs = Directory.CreateDirectory(temp.Combine("motif-tests-7-8de0000000000")).FullName;
        Directory.SetLastWriteTimeUtc(staleTmpfs, now - TestTempDirectory.TmpfsMinimumAge - TimeSpan.FromMinutes(10));
        var freshTmpfs = Directory.CreateDirectory(temp.Combine("motif-tests-8-8de0000000000")).FullName;
        Directory.SetLastWriteTimeUtc(freshTmpfs, now - TimeSpan.FromMinutes(30));

        Assert.Equal(1, TestTempDirectory.SweepDeadRoots(temp.FullName, "none", Alive, now, TestTempDirectory.TmpfsMinimumAge));

        Assert.False(Directory.Exists(staleTmpfs));
        Assert.True(Directory.Exists(freshTmpfs));
    }

    [Fact]
    public void ChooseScratchBaseRoutesToTmpfsWhenAllGuardrailsPass()
    {
        var original = Path.GetFullPath("/tmp");
        var expectedTmpfs = Path.GetFullPath(TestTempDirectory.LinuxTmpfsRoot);

        Assert.Equal(expectedTmpfs, TestTempDirectory.ChooseScratchBase(
            original, isLinux: true, noTmpfs: null, TestTempDirectory.LinuxTmpfsRoot,
            tmpfsIsWritable: true,
            tmpfsFreeBytes: TestTempDirectory.MinimumTmpfsFreeBytes,
            memAvailableBytes: TestTempDirectory.MinimumMemAvailableBytes));

        Assert.Equal(expectedTmpfs, TestTempDirectory.ChooseScratchBase(
            original, isLinux: true, noTmpfs: "0", TestTempDirectory.LinuxTmpfsRoot,
            tmpfsIsWritable: true,
            tmpfsFreeBytes: 8L << 30,
            memAvailableBytes: 24L << 30));
    }

    [Fact]
    public void ChooseScratchBaseHasNoPlaceWhenTmpfsDoesNotFit()
    {
        var original = Path.GetFullPath("/tmp");
        var shm = TestTempDirectory.LinuxTmpfsRoot;
        var enoughShm = TestTempDirectory.MinimumTmpfsFreeBytes;
        var enoughRam = TestTempDirectory.MinimumMemAvailableBytes;

        Assert.Null(TestTempDirectory.ChooseScratchBase(original, true, null, shm, true, enoughShm, enoughRam - 1));
        Assert.Null(TestTempDirectory.ChooseScratchBase(original, true, null, shm, true, enoughShm, null));
        Assert.Null(TestTempDirectory.ChooseScratchBase(original, true, null, shm, true, enoughShm - 1, enoughRam));
        Assert.Null(TestTempDirectory.ChooseScratchBase(original, true, null, shm, true, null, enoughRam));
        Assert.Null(TestTempDirectory.ChooseScratchBase(original, true, null, shm, false, enoughShm, enoughRam));
    }

    [Fact]
    public void ChooseScratchBaseUsesTheDiskOnlyWhenAskedOrOffLinux()
    {
        var original = Path.GetFullPath("/tmp");
        var shm = TestTempDirectory.LinuxTmpfsRoot;

        Assert.Equal(original, TestTempDirectory.ChooseScratchBase(original, true, "1", shm, false, null, null));
        Assert.Equal(original, TestTempDirectory.ChooseScratchBase(original, false, null, shm, false, null, null));
    }

    [Fact]
    public void WaitingForScratchRoomReturnsThePlaceOnceItFits()
    {
        var slept = TimeSpan.Zero;
        var said = new List<string>();

        var place = TestTempDirectory.WaitForScratchBase(
            () => slept < TimeSpan.FromSeconds(10) ? null : "/dev/shm", () => "figures",
            TimeSpan.FromSeconds(60), () => slept, step => slept += step, said.Add);

        Assert.Equal("/dev/shm", place);
        Assert.Contains("waiting up to 60 s", Assert.Single(said), StringComparison.Ordinal);
    }

    [Fact]
    public void WaitingForScratchRoomFailsWithTheFiguresAtTheLimit()
    {
        var slept = TimeSpan.Zero;

        var refusal = Assert.Throws<InvalidOperationException>(() => TestTempDirectory.WaitForScratchBase(
            () => null, () => "figures", TimeSpan.FromSeconds(60), () => slept, step => slept += step, _ => { }));

        Assert.Equal(TimeSpan.FromSeconds(60), slept);
        Assert.Contains("figures", refusal.Message, StringComparison.Ordinal);
        Assert.Contains(TestTempDirectory.NoTmpfsVariable + "=1", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ChooseScratchBaseKeepsOriginalTempPathWhenAlreadyUnderTmpfs()
    {
        var alreadyInShm = Path.GetFullPath(Path.Combine(TestTempDirectory.LinuxTmpfsRoot, "motif-run-123"));
        Assert.Equal(alreadyInShm, TestTempDirectory.ChooseScratchBase(
            alreadyInShm, isLinux: true, noTmpfs: null, TestTempDirectory.LinuxTmpfsRoot,
            tmpfsIsWritable: true,
            tmpfsFreeBytes: 8L << 30,
            memAvailableBytes: 24L << 30));

        // A sibling path that only shares a string prefix is not under /dev/shm.
        var sibling = Path.GetFullPath("/dev/shm-other");
        Assert.Equal(Path.GetFullPath(TestTempDirectory.LinuxTmpfsRoot), TestTempDirectory.ChooseScratchBase(
            sibling, isLinux: true, noTmpfs: null, TestTempDirectory.LinuxTmpfsRoot,
            tmpfsIsWritable: true,
            tmpfsFreeBytes: 8L << 30,
            memAvailableBytes: 24L << 30));
    }

    [Theory]
    [InlineData("MemTotal:       32866124 kB\nMemAvailable:   16291012 kB\nBuffers:          306780 kB\n", 16291012L * 1024L)]
    [InlineData("MemAvailable: 10485760 kb", 10485760L * 1024L)]
    [InlineData("MemAvailable: 2048", 2048L * 1024L)]
    [InlineData("MemTotal: 100 kB\nMemFree: 50 kB\n", null)]
    [InlineData("MemAvailable: notanumber kB", null)]
    [InlineData("MemAvailable: 1024 MB", null)]
    [InlineData("MemAvailable: 999999999999999999999999 kB", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ParseMemAvailableBytesHandlesLinuxMemInfoFormats(string? content, long? expected) =>
        Assert.Equal(expected, TestTempDirectory.ParseMemAvailableBytes(content));

    [Fact]
    public void ABareTestHostNeedsLittleAndFailsSoon()
    {
        Assert.Equal(512L << 20, TestTempDirectory.MinimumTmpfsFreeBytes);
        Assert.Equal(4L << 30, TestTempDirectory.MinimumMemAvailableBytes);
        Assert.Equal(TimeSpan.FromSeconds(30), TestTempDirectory.ScratchWaitLimit);
    }
}
