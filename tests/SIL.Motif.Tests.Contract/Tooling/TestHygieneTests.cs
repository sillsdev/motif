using Xunit;

namespace SIL.Motif.Tests.Contract.Tooling;

/// <summary>Pins the test gate that <c>build.ps1</c> runs: each rule fires on its shape, passes the sound forms, and an allowlist entry excuses only what it names.</summary>
public sealed class TestHygieneTests
{
    private const string Path = "tests/SIL.Motif.Tests.Sample/SampleTests.cs";

    private static string[] Rules(string line, params TestAllowance[] allowlist) =>
        TestHygiene.Check([new(Path, line)], allowlist).Where(v => !IsPlatformBan(v)).Select(v => v.Rule).ToArray();

    // The OS-check and native-import bans fire on sample lines that other rules are testing.
    private static bool IsPlatformBan(TestViolation violation) =>
        violation.Rule == "banned-symbol" && (violation.Detail.Contains("OperatingSystem.Is") || violation.Detail.Contains("RuntimeInformation.IsOSPlatform") ||
            violation.Detail.Contains("[DllImport(") || violation.Detail.Contains("[LibraryImport("));

    [Theory]
    [InlineData("await task.WaitAsync(TimeSpan.FromSeconds(5));")]
    [InlineData("await task.WaitAsync(TimeSpan.FromSeconds(2.5));")]
    [InlineData("await task.WaitAsync(TimeSpan.FromMilliseconds(300));")]
    [InlineData("Assert.True(signal.Wait(TimeSpan.FromSeconds(3)));")]
    [InlineData("var exited = process.WaitForExit(5000);")]
    public void AShortRawWaitFails(string line) => Assert.Equal(["test-raw-wait"], Rules(line));

    [Theory]
    [InlineData("await task.WaitAsync(TimeSpan.FromSeconds(10));")]
    [InlineData("await Wait.Bound(task, \"it finished\", TimeSpan.FromSeconds(5));")]
    [InlineData("failed.Wait(Wait.Scaled(TimeSpan.FromSeconds(3)));")]
    [InlineData("var exited = process.WaitForExit(30_000);")]
    public void ALongOrBoundedWaitPasses(string line) => Assert.Empty(Rules(line));

    [Fact]
    public void AHexOnlyAbsenceNeedleFails() =>
        Assert.Equal(["test-hex-needle"], Rules("Assert.DoesNotContain(\"c11\", text);"));

    [Fact]
    public void AShortWordAbsenceNeedleFails() =>
        Assert.Equal(["test-short-needle"], Rules("Assert.DoesNotContain(\"ku\", text);"));

    [Theory]
    [InlineData("Assert.DoesNotContain(\"ku\", names.Select(n => n.Label));")]
    [InlineData("Assert.DoesNotContain(\"ku\", refusal.Facts.Values);")]
    [InlineData("Assert.DoesNotContain(\"allomorph-label\", text);")]
    [InlineData("Assert.DoesNotContain(\"%\", text);")]
    [InlineData("Assert.Contains(\"ku\", text);")]
    public void ACollectionALongNeedleOrAPresenceCheckPasses(string line) => Assert.Empty(Rules(line));

    [Theory]
    [InlineData("if (OperatingSystem.IsWindows()) return;")]
    [InlineData("if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;")]
    public void ASilentOsGuardFails(string line) => Assert.Equal(["test-silent-os-guard"], Rules(line));

    [Theory]
    [InlineData("if (OperatingSystem.IsWindows() && exitCode > 0) return;")]
    [InlineData("if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();")]
    public void AGuardThatDoesMoreThanReturnPasses(string line) => Assert.Empty(Rules(line));

    [Theory]
    [InlineData("[Trait(\"Quarantine\", \"flaky\")]")]
    [InlineData("[Trait(\"QuarantineOffLinux\", \"\")]")]
    public void AQuarantineWithoutAnIssueNumberFails(string line) => Assert.Equal(["quarantine-needs-issue"], Rules(line));

    [Theory]
    [InlineData("Assert.True(watch.ElapsedMilliseconds < 1000, \"slow\");")]
    [InlineData("Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));")]
    [InlineData("Assert.InRange(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 0, 300);")]
    public void AnAssertionOnElapsedTimeFails(string line) => Assert.Equal(["test-wall-clock-bound"], Rules(line));

    [Theory]
    [InlineData("var watch = Stopwatch.StartNew();")]
    [InlineData("output.WriteLine($\"took {watch.ElapsedMilliseconds} ms\");")]
    [InlineData("WorkBudget.AssertLinear(allocated, items, 64, \"the query\");")]
    public void ATimerThatOnlyReportsPasses(string line) => Assert.Empty(Rules(line));

    [Fact]
    public void AQuarantineWithAnIssueNumberPasses() => Assert.Empty(Rules("[Trait(\"Quarantine\", \"#123\")]"));

    [Theory]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "SqliteConnection.ClearAllPools();")]
    [InlineData("src/SIL.Motif.Host/Store/Sample.cs", "Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();")]
    public void ABannedSymbolFailsInSrcAndInTests(string path, string line) =>
        Assert.Equal(["banned-symbol"], TestHygiene.Check([new(path, line)], []).Select(v => v.Rule).ToArray());

    [Fact]
    public void AnEnvironmentReadFailsInSrcAndPassesInTests()
    {
        const string read = "var root = Environment.GetEnvironmentVariable(\"MOTIF_WORKER_ROOT\");";
        Assert.Equal(["banned-symbol"],
            TestHygiene.Check([new("src/SIL.Motif.Host/Sample.cs", read)], []).Select(v => v.Rule).ToArray());
        Assert.Empty(TestHygiene.Check([new("tests/SIL.Motif.Tests.Sample/SampleTests.cs", read)], []));
    }

    [Theory]
    [InlineData("var done = process.WaitForExit(5000);")]
    [InlineData("process.Kill(entireProcessTree: true);")]
    [InlineData("process.Kill();")]
    [InlineData("using var child = Process.Start(start);")]
    public void AnUnconfirmedProcessCallFailsInSrc(string line) =>
        Assert.Equal(["banned-symbol"], TestHygiene.Check([new("src/SIL.Motif.Host/Sample.cs", line)], []).Select(v => v.Rule).ToArray());

    [Fact]
    public void AnUnconfirmedProcessCallIsNotYetBannedInTests() =>
        Assert.Empty(TestHygiene.Check([new("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "process.Kill(entireProcessTree: true);")], []));

    [Theory]
    [InlineData("src/SIL.Motif.Host/Processes/Sample.cs", "linked.CancelAfter(bound);")]
    [InlineData("src/SIL.Motif.Host/PanGloss/Sample.cs", "_ = task.ContinueWith(_ => Done(), TaskScheduler.Default);")]
    [InlineData("src/SIL.Motif.Worker.Runtime/Jobs/Sample.cs", "using var timeout = new CancellationTokenSource(limit);")]
    [InlineData("src/SIL.Motif.Host/Processes/Sample.cs", "await Task.Delay(50, token);")]
    [InlineData("src/SIL.Motif.Host/Processes/Sample.cs", "Thread.Sleep(10);")]
    [InlineData("src/SIL.Motif.Host/PanGloss/Sample.cs", "using var stop = new CancellationTokenSource(limit);")]
    [InlineData("src/SIL.Motif.Host/PanGloss/Sample.cs", "using CancellationTokenSource stop = new(limit);")]
    [InlineData("src/SIL.Motif.Host/PanGloss/Sample.cs", "await exited.WaitAsync(TimeSpan.FromSeconds(5));")]
    [InlineData("src/SIL.Motif.Host/PanGloss/Sample.cs", "await exited.WaitAsync(grace, token);")]
    [InlineData("src/SIL.Motif.Host/PanGloss/Sample.cs", "_sweeper = new Timer(_ => Sweep(), null, period, period);")]
    public void APoolTimerFailsInTheTimedFolders(string path, string line) =>
        Assert.Equal(["banned-symbol"], TestHygiene.Check([new(path, line)], []).Select(v => v.Rule).ToArray());

    [Theory]
    [InlineData("src/SIL.Motif.Host/Timing/Sample.cs", "linked.CancelAfter(bound);")]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "linked.CancelAfter(bound);")]
    [InlineData("src/SIL.Motif.Host/PanGloss/Sample.cs", "using var stop = new CancellationTokenSource();")]
    [InlineData("src/SIL.Motif.Host/PanGloss/Sample.cs", "await Task.Delay(50, token);")]
    [InlineData("src/SIL.Motif.Host/PanGloss/Sample.cs", "await exited.WaitAsync(deadline.Token);")]
    [InlineData("src/SIL.Motif.Host/PanGloss/Sample.cs", "await exited.WaitAsync(timeout);")]
    [InlineData("src/SIL.Motif.Host/PanGloss/Sample.cs", "await exited.WaitAsync(budget);")]
    [InlineData("src/SIL.Motif.Host/PanGloss/Sample.cs", "using CancellationTokenSource stop = new();")]
    public void APoolTimerOutsideTheTimedFoldersOrAParameterlessSourcePasses(string path, string line) =>
        Assert.Empty(TestHygiene.Check([new(path, line)], []));

    [Theory]
    [InlineData("// SqliteConnection.ClearAllPools();")]
    [InlineData("Run(); // SqliteConnection.ClearAllPools();")]
    [InlineData("var text = \"SqliteConnection.ClearAllPools\";")]
    public void ABannedSymbolInACommentOrAStringPasses(string line) => Assert.Empty(Rules(line));

    [Theory]
    [InlineData("var c = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;")]
    [InlineData("var c = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;")]
    [InlineData("var c = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;")]
    [InlineData("if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) path = path.ToUpperInvariant();")]
    [InlineData("bool IgnoreCase = OperatingSystem.IsWindows();")]
    [InlineData("var foldCase = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);")]
    public void APathCaseRulePickedPerOsFailsInSrcAndInTests(string line)
    {
        Assert.Equal(["path-case-policy"], CaseRuleHits("src/SIL.Motif.Host/Sample.cs", line));
        Assert.Equal(["path-case-policy"], CaseRuleHits("tests/SIL.Motif.Tests.Sample/SampleTests.cs", line));
    }

    private static string[] CaseRuleHits(string path, string line) =>
        TestHygiene.Check([new(path, line)], []).Where(v => !IsPlatformBan(v)).Select(v => v.Rule).ToArray();

    [Theory]
    [InlineData("var windows = OperatingSystem.IsWindows();")]
    [InlineData("var mac = OperatingSystem.IsMacOS();")]
    [InlineData("var any = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);")]
    public void ADirectOsCheckFailsOutsideTheHostPlatformSeam(string line)
    {
        Assert.Contains("banned-symbol", TestHygiene.Check([new("src/SIL.Motif.Commands/Sample.cs", line)], []).Select(v => v.Rule));
        Assert.DoesNotContain("banned-symbol", TestHygiene.Check([new("src/SIL.Motif.Host/Platform/HostPlatform.cs", line)], []).Select(v => v.Rule));
    }

    [Theory]
    [InlineData("[DllImport(\"libc\")]")]
    [InlineData("[LibraryImport(\"libc\")]")]
    public void ANativeImportFailsOutsideTheInteropSeam(string line)
    {
        Assert.Contains("banned-symbol", TestHygiene.Check([new("src/SIL.Motif.Commands/Sample.cs", line)], []).Select(v => v.Rule));
        Assert.DoesNotContain("banned-symbol", TestHygiene.Check([new("src/SIL.Motif.Host/Platform/NativeFiles.cs", line)], []).Select(v => v.Rule));
    }

    [Fact]
    public void ACaseRuleSplitAcrossLinesFails() =>
        Assert.Equal(["path-case-policy"], CaseRuleHits(
            "src/SIL.Motif.Host/Sample.cs", "var c = OperatingSystem.IsWindows()\n    ? StringComparison.OrdinalIgnoreCase\n    : StringComparison.Ordinal;"));

    [Theory]
    [InlineData("if (OperatingSystem.IsWindows()) return Path.Combine(a, \"x.exe\");")]
    [InlineData("var c = HostPaths.Comparison;")]
    [InlineData("if (OperatingSystem.IsWindows())\n    Assert.StartsWith(\"Local\", name, StringComparison.Ordinal);")]
    public void AnOsTestThatDoesNotPickACaseRulePasses(string line) =>
        Assert.Empty(CaseRuleHits("src/SIL.Motif.Host/Sample.cs", line));

    [Theory]
    [InlineData("[DllImport(\"libc\", EntryPoint = \"statx\", SetLastError = true)]")]
    [InlineData("[DllImport(\"libc\", EntryPoint = \"stat$INODE64\")]")]
    [InlineData("[LibraryImport(\"kernel32.dll\", EntryPoint = \"GetFileInformationByHandle\")]")]
    [InlineData("[LibraryImport(\"System.Native\", EntryPoint = \"SystemNative_Stat\")]")]
    [InlineData("[DllImport(\"libc\")] private static extern int lstat64(string path, out Buf buffer);")]
    [InlineData("private static extern int fstatat(int dir, string path, out Buf buffer, int flags);")]
    public void ANativeFileIdentityImportFailsOutsideTheModule(string line)
    {
        Assert.Equal(["file-identity-import"], CaseRuleHits("src/SIL.Motif.Commands/Sample.cs", line));
        Assert.Empty(TestHygiene.Check([new("src/SIL.Motif.Host/Platform/FileIdentity.cs", line)], []));
    }

    [Fact]
    public void ASrcFileIsNotHeldToTheTestWaitRules() =>
        Assert.Empty(TestHygiene.Check([new("src/SIL.Motif.Host/Sample.cs", "await task.WaitAsync(TimeSpan.FromSeconds(1));")], []));

    [Fact]
    public void AnAllowlistEntryExcusesOnlyTheLineItNames()
    {
        var entry = new TestAllowance(Path, "IsWindows()", "the lines above run everywhere");
        Assert.Empty(Rules("if (OperatingSystem.IsWindows()) return;", entry));
        Assert.Equal(["test-silent-os-guard", "stale-allowlist"], Rules("if (OperatingSystem.IsLinux()) return;", entry));
    }

    [Fact]
    public void AnAllowlistEntryThatMatchesNothingFails() =>
        Assert.Equal(["stale-allowlist"], Rules("var ok = true;", new TestAllowance(Path, "IsWindows()", "reason")));

    [Fact]
    public void AnAllowlistEntryWithoutAReasonFails() =>
        Assert.Contains("allowlist-needs-reason", Rules("if (OperatingSystem.IsWindows()) return;", new TestAllowance(Path, "IsWindows()", " ")));

    [Fact]
    public void TheAppTestsAreExcludedForOneNamedReason()
    {
        var excluded = Assert.Single(TestHygiene.ExcludedRoots);
        Assert.Equal("tests/SIL.Motif.Tests.App/", excluded.Path);
        Assert.Contains("GUI is paused", excluded.Reason, StringComparison.Ordinal);
    }
}
