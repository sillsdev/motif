using SIL.Motif.Contract.Settings;
using Xunit;

namespace SIL.Motif.Tests.Contract.Tooling;

/// <summary>Pins the test gate that <c>build.ps1</c> runs: each rule fires on its shape, passes the sound forms, and an allowlist entry excuses only what it names.</summary>
public sealed class TestHygieneTests
{
    // Paths the platform bans leave out of scope, so the other rules are tested on their own lines.
    private const string Path = "tests/FakePanGloss/Program.cs";
    private const string SrcPath = "src/SIL.Motif.Generator/Sample.cs";

    private static string[] Rules(string line, params TestAllowance[] allowlist) =>
        TestHygiene.Check([new(Path, line)], allowlist).Select(v => v.Rule).ToArray();

    private static string[] RulesAt(string path, string line) =>
        TestHygiene.Check([new(path, line)], []).Select(v => v.Rule).ToArray();

    [Theory]
    [InlineData("await task.WaitAsync(TimeSpan.FromSeconds(5));")]
    [InlineData("await task.WaitAsync(TimeSpan.FromSeconds(10));")]
    [InlineData("await task.WaitAsync(TimeSpan.FromSeconds(2.5));")]
    [InlineData("await task.WaitAsync(TimeSpan.FromMilliseconds(300));")]
    [InlineData("Assert.True(signal.Wait(TimeSpan.FromSeconds(3)));")]
    [InlineData("failed.Wait(Wait.Scaled(TimeSpan.FromSeconds(3)));")]
    [InlineData("await task.WaitAsync(timeout);")]
    [InlineData("await task.WaitAsync(bound);")]
    [InlineData("Assert.True(signal.Wait(TimeSpan.FromMinutes(2), ct));")]
    public void ARawTimeoutWaitFails(string line) => Assert.Equal(["test-raw-wait"], Rules(line));

    [Theory]
    [InlineData("await Wait.Bound(task, \"it finished\", TimeSpan.FromSeconds(5));")]
    [InlineData("signal.Wait();")]
    [InlineData("await task.WaitAsync(ct);")]
    [InlineData("await task.WaitAsync(deadline.Token);")]
    [InlineData("await task.WaitAsync(CancellationToken.None);")]
    [InlineData("await JobWait.WaitAsync(path, jobId, null, CancellationToken.None, TimeSpan.FromSeconds(10), \"1.0\");")]
    [InlineData("var waited = ParsimonyCommands.Wait(request);")]
    [InlineData("await semaphore.WaitAsync(stopping);")]
    [InlineData("semaphore.Wait();")]
    public void ABoundedParameterlessOrTokenOnlyWaitPasses(string line) => Assert.Empty(Rules(line));

    [Theory]
    [InlineData("await Wait.Bound(task, \"why\", Wait.Scaled(TimeSpan.FromSeconds(5)));")]
    [InlineData("await Wait.Bound(\n    task,\n    \"why\",\n    Wait.Scaled(Wait.Default));")]
    public void ADoubleScaledWaitBoundFails(string line) => Assert.Equal(["test-double-scaled-wait"], Rules(line));

    [Theory]
    [InlineData("tests/SIL.Motif.Tests.Commands/SampleTests.cs", "Thread.Sleep(20);")]
    [InlineData("tests/SIL.Motif.Tests.Commands/SampleTests.cs", "await Task.Delay(50, ct);")]
    [InlineData("tests/SIL.Motif.Tests.Support/TestFixtures/SampleHelper.cs", "Thread.Sleep(10);")]
    public void ATestSleepOrDelayFails(string path, string line) =>
        Assert.Equal(["test-sleep"], RulesAt(path, line));

    [Theory]
    [InlineData("tests/SIL.Motif.Tests.Commands/SampleTests.cs", "await Task.Delay(Timeout.Infinite, token);")]
    [InlineData("tests/SIL.Motif.Tests.Commands/SampleTests.cs", "await Task.Delay(Timeout.InfiniteTimeSpan, token);")]
    [InlineData("tests/SIL.Motif.Tests.Commands/SampleTests.cs", "Thread.Sleep(Timeout.Infinite);")]
    [InlineData("tests/FakePanGloss/Program.cs", "Thread.Sleep(20);")]
    [InlineData("tests/TestHelper/Program.cs", "Thread.Sleep(20);")]
    [InlineData("tests/SIL.Motif.Tests.Support/TestFixtures/Wait.cs", "Thread.Sleep(PollInterval);")]
    [InlineData("tests/SIL.Motif.Tests.Support/TestFixtures/Wait.cs", "await Task.Delay(PollInterval);")]
    [InlineData("tests/SIL.Motif.Tests.Support/TestFixtures/Wait.cs", "await task.WaitAsync(Scaled(timeout ?? Default));")]
    public void AnInfiniteBlockFakeExecutableOrWaitFixturePasses(string path, string line) =>
        Assert.Empty(RulesAt(path, line));

    [Fact]
    public void AnAllowlistedTestSleepPassesWhenExcused()
    {
        const string path = "tests/SIL.Motif.Tests.Worker/Store/MachineStoreTests.cs";
        const string line = "Thread.Sleep(700);";
        Assert.Empty(TestHygiene.Check([new(path, line)],
            TestHygiene.Allowlist.Where(a => a.File == path && line.Contains(a.Snippet, StringComparison.Ordinal)).ToArray()));
    }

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
    [InlineData("Assert.Contains(\"\\\"decision\\\":\\\"unknown\\\"\", output);")]
    [InlineData("Assert.StartsWith(\"{\\\"word\\\": \\\"kata\\\"\", line);")]
    [InlineData("Assert.DoesNotContain($\"\\\"scope\\\": \\\"{scope}\\\"\", json);")]
    [InlineData("var found = json.Contains(\"\\\"kind\\\":\", StringComparison.Ordinal);")]
    [InlineData("Assert.Contains(@\"\"\"decision\"\":\"\"unknown\"\"\", output);")]
    [InlineData("Assert.StartsWith(\"\"\"{\"word\": \"kata\"\"\"\", line);")]
    public void AJsonKeyNeedleFails(string line) => Assert.Equal(["test-json-key-needle"], Rules(line));

    [Theory]
    [InlineData("Assert.Contains(\"lacks the key \\\"over\\\"\", Parse(\"{\\\"section\\\":\\\"a\\\"}\").Message);")]
    [InlineData("Assert.Contains(\"unknown\", output);")]
    [InlineData("Assert.Contains(\"\\\"quoted word\\\"\", output);")]
    [InlineData("Assert.Contains(@\"\"\"quoted word\"\"\", output);")]
    public void AWordOrQuotedPhraseNeedlePasses(string line) => Assert.Empty(Rules(line));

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
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "using static System.Environment;")]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "global using static System.Environment;")]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "using Env = System.Environment;")]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "using static Environment;")]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "using E = global::System.Environment;")]
    public void AnImportOrAliasOfEnvironmentFailsInSrcAndInTests(string path, string line) =>
        Assert.Equal(["banned-symbol"], TestHygiene.Check([new(path, line)], []).Select(v => v.Rule).ToArray());

    [Theory]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "var here = Directory.GetCurrentDirectory();")]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "var here = Environment.CurrentDirectory;")]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "Directory.SetCurrentDirectory(root);")]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "Directory.SetCurrentDirectory(root);")]
    public void ACurrentDirectoryReadOrMoveFailsWhereItIsBanned(string path, string line) =>
        Assert.Equal(["banned-symbol"], TestHygiene.Check([new(path, line)], []).Select(v => v.Rule).ToArray());

    [Theory]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "var here = Directory.GetCurrentDirectory();")]
    [InlineData("src/SIL.Motif.Host/MachineScope.cs", "Directory.GetCurrentDirectory()")]
    public void ACurrentDirectoryReadPassesInTestsAndInMachineScope(string path, string line) =>
        Assert.Empty(TestHygiene.Check([new(path, line)], TestHygiene.Allowlist.Where(a => a.File == path && line.Contains(a.Snippet, StringComparison.Ordinal)).ToArray()));

    [Theory]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "var root = Path.GetTempPath();", true)]
    [InlineData("src/SIL.Motif.Cli/Sample.cs", "var root = System.IO.Path.GetTempPath();", true)]
    [InlineData("tests/SIL.Motif.Tests.Commands/SampleTests.cs", "var root = Path.GetTempPath();", true)]
    [InlineData("tests/SIL.Motif.Tests.Contract/SampleTests.cs", "var root = Path.GetTempPath();", true)]
    [InlineData("tests/SIL.Motif.Tests.Scripture/SampleTests.cs", "var root = Path.GetTempPath();", true)]
    [InlineData("tests/SIL.Motif.Tests.RecordStore/SampleTests.cs", "var root = Path.GetTempPath();", true)]
    [InlineData("tests/SIL.Motif.Tests.Mcp/SampleTests.cs", "var root = Path.GetTempPath();", true)]
    [InlineData("tests/SIL.Motif.Tests.LibLcm/SampleTests.cs", "var root = Path.GetTempPath();", true)]
    [InlineData("tests/SIL.Motif.Tests.Cli/SampleTests.cs", "var root = Path.GetTempPath();", true)]
    [InlineData("tests/SIL.Motif.Tests.Support/SampleFixture.cs", "var root = Path.GetTempPath();", true)]
    [InlineData("tests/SIL.Motif.Tests.Worker/SampleTests.cs", "var root = Path.GetTempPath();", true)]
    [InlineData("tests/SIL.Motif.Tests.ListCrdt/SampleTests.cs", "var root = Path.GetTempPath();", true)]
    [InlineData("tests/Shared/Sample.cs", "var root = Path.GetTempPath();", true)]
    [InlineData("tests/FaultHost/Program.cs", "var root = Path.GetTempPath();", true)]
    [InlineData("tests/FakePanGloss/Program.cs", "var root = Path.GetTempPath();", true)]
    [InlineData("tools/Sample/sample.cs", "var root = Path.GetTempPath();", false)]
    [InlineData("tests/SIL.Motif.Tests.Scripture/SampleTests.cs", "var root = MachineScope.TempRoot;", false)]
    public void ARawTempPathFailsWhereBannedAndPassesElsewhere(string path, string line, bool refused) =>
        Assert.Equal(refused ? ["banned-symbol"] : [], TestHygiene.Check([new(path, line)], []).Select(v => v.Rule).ToArray());

    [Theory]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "var file = Path.GetTempFileName();", true)]
    [InlineData("src/SIL.Motif.Scripture/Sample.cs", "var file = System.IO.Path.GetTempFileName();", true)]
    [InlineData("tests/SIL.Motif.Tests.Commands/SampleTests.cs", "var file = Path.GetTempFileName();", true)]
    [InlineData("tests/SIL.Motif.Tests.Cli/SampleTests.cs", "var file = Path.GetTempFileName();", true)]
    [InlineData("tests/SIL.Motif.Tests.LibLcm/SampleTests.cs", "var file = Path.GetTempFileName();", true)]
    [InlineData("tools/Sample/sample.cs", "var file = Path.GetTempFileName();", false)]
    [InlineData("src/SIL.Motif.Scripture/Sample.cs", "var file = MachineScope.UniqueScratch(\"motif-sample-\");", false)]
    [InlineData("tests/SIL.Motif.Tests.Commands/SampleTests.cs", "using var temp = TestTempDirectory.Create(\"motif-sample-\");", false)]
    public void ARawTempFileNameFailsInSrcAndTestsAndPassesElsewhere(string path, string line, bool refused) =>
        Assert.Equal(refused ? ["banned-symbol"] : [], TestHygiene.Check([new(path, line)], []).Select(v => v.Rule).ToArray());

    [Theory]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "var dir = Directory.CreateTempSubdirectory(\"motif-sample-\");", true)]
    [InlineData("src/SIL.Motif.RecordStore/Sample.cs", "var dir = System.IO.Directory.CreateTempSubdirectory(\"motif-sample-\");", true)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "using var dir = ScratchCopies.Lend(\"sample\");", false)]
    [InlineData("tests/SIL.Motif.Tests.Commands/SampleTests.cs", "var dir = Directory.CreateTempSubdirectory(\"motif-sample-\");", false)]
    public void ACreateTempSubdirectoryFailsInSrcAndPassesInTests(string path, string line, bool refused) =>
        Assert.Equal(refused ? ["banned-symbol"] : [], TestHygiene.Check([new(path, line)], []).Select(v => v.Rule).ToArray());

    [Theory]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "using var scope = MachineScope.UseTempRoot(root);", true)]
    [InlineData("src/SIL.Motif.Host/MachineScope.cs", "internal static IDisposable UseTempRoot(string directory)", false)]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "using var scope = MachineScope.UseTempRoot(root);", false)]
    public void UseTempRootIsBannedInSrcOutsideMachineScope(string path, string line, bool refused) =>
        Assert.Equal(refused ? ["banned-symbol"] : [], TestHygiene.Check([new(path, line)], []).Select(v => v.Rule).ToArray());

    [Theory]
    [InlineData("src/SIL.Motif.Cli/Sample.cs", "var full = Path.GetFullPath(path);", true)]
    [InlineData("src/SIL.Motif.Mcp/Sample.cs", "var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;", true)]
    [InlineData("src/SIL.Motif.Mcp/Sample.cs", "var full = System.IO.Path.GetFullPath(Path.Combine(root, name));", true)]
    [InlineData("src/SIL.Motif.Generator/Sample.cs", "var full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, \"..\"));", true)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "var full = Path.GetFullPath(path);", true)]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "var full = Path.GetFullPath(path);", true)]
    [InlineData("src/SIL.Motif.Worker.Runtime/Sample.cs", "var full = Path.GetFullPath(path);", true)]
    [InlineData("src/SIL.Motif.LiveHost/Sample.cs", "var full = Path.GetFullPath(path);", true)]
    [InlineData("src/SIL.Motif.RecordStore/Sample.cs", "var full = Path.GetFullPath(path);", true)]
    [InlineData("src/SIL.Motif.Scripture/Sample.cs", "var full = Path.GetFullPath(path);", true)]
    [InlineData("src/SIL.Motif.Runner/Sample.cs", "var full = Path.GetFullPath(path);", true)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "var full = Path.GetFullPath(path, baseDirectory);", false)]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "var full = Path.GetFullPath(path, baseDirectory);", false)]
    [InlineData("src/SIL.Motif.Mcp/Sample.cs", "var full = Path.GetFullPath(path, baseDirectory);", false)]
    [InlineData("src/SIL.Motif.Contract/Sample.cs", "var full = Path.GetFullPath(Path.Combine(root, name), baseDirectory);", false)]
    [InlineData("src/SIL.Motif.Cli/Sample.cs", "var full = MachineScope.FullPath(path);", false)]
    [InlineData("src/SIL.Motif.Host/MachineScope.cs", "var full = Path.GetFullPath(path);", false)]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "var full = Path.GetFullPath(path);", false)]
    public void ARawSingleArgFullPathFailsInSrcOutsideMachineScopeAndPassesElsewhere(string path, string line, bool refused) =>
        Assert.Equal(refused ? ["banned-symbol"] : [], TestHygiene.Check([new(path, line)], []).Select(v => v.Rule).ToArray());

    [Theory]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "using var scope = MachineScope.UseCurrentDirectory(root);", true)]
    [InlineData("src/SIL.Motif.Host/MachineScope.cs", "internal static IDisposable UseCurrentDirectory(string directory)", false)]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "using var scope = MachineScope.UseCurrentDirectory(root);", false)]
    public void UseCurrentDirectoryIsBannedInSrcOutsideMachineScope(string path, string line, bool refused) =>
        Assert.Equal(refused ? ["banned-symbol"] : [], TestHygiene.Check([new(path, line)], []).Select(v => v.Rule).ToArray());

    [Theory]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "using var scope = MotifSettings.Push((MotifSettings.WorkerRoot, root));", true)]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "using var scope = MotifSettings.Push((MotifSettings.WorkerRoot, root));", false)]
    public void PushIsBannedInSrcAndFreeInTests(string path, string line, bool refused) =>
        Assert.Equal(refused ? ["banned-symbol"] : [], TestHygiene.Check([new(path, line)], []).Select(v => v.Rule).ToArray());

    [Theory]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var guid = Guid.NewGuid();", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "list = factory.CreateUnowned(\"Guide Sources\", analysis);", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var line = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "list = factory.CreateUnowned(CreateIdentity.StagedListGuid(cache, after, Kind, \"x\"), name, ws);", false)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var line = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create(lineGuid);", false)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var stem = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var segment = services.GetInstance<ISegmentFactory>().Create(created, offset, cache);", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "    .Create(TsStringUtils.MakeString(marker, ws));", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var stems = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>();", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "private static void Make(IMoStemMsaFactory stems, Guid guid) { }", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var stem = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create(CreateIdentity.Derived(guid, \"left\"));", false)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var segment = services.GetInstance<ISegmentFactory>().Create(created, offset, cache, segmentGuid);", false)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "static string Digest(ITsString? contents, ILgWritingSystemFactory factory)", false)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var stem = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create(guideList);", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var stem = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create().Guid;", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var stem = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create(owner, name, Guid);", false)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var stem = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create(entityId.ToGuid());", false)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var stem = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>()?.Create();", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "    ?.Create(TsStringUtils.MakeString(marker, ws));", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var stem = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>()?.Create(entityId.ToGuid());", false)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "list = factory?.CreateUnowned(\"Guide Sources\", analysis);", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "Func<IMoStemMsa> make = factory.Create;", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "Use(cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create);", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "IMoStemMsaFactory? stems = null;", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "private static void Make(IMoStemMsaFactory? stems, Guid guid) { }", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "Helper(cache.ServiceLocator.GetInstance<IMoStemMsaFactory>(), guid);", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "Helper(cache.ServiceLocator.GetInstance<IMoStemMsaFactory>());", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var stem = cache.ServiceLocator.GetService<IMoStemMsaFactory>().Create();", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var stem = services.GetRequiredService<IMoStemMsaFactory>().Create(guid);", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var factory = services.GetInstance(typeof(IMoStemMsaFactory));", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var factory = services.GetService(factoryType);", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var factory = services.GetRequiredService(factoryType);", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var options = services.GetRequiredService<JsonSerializerOptions>();", false)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var hvo = data.MakeNewObject(StTextTags.kClassId, owner.Hvo, flid, -2);", true)]
    [InlineData("src/SIL.Motif.Commands/Helper.cs", "var hvo = data.MakeNewObject(StTextTags.kClassId, owner.Hvo, flid, -2);", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "Helper(services.GetInstance<IMoStemMsaFactory>()\n);", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var factory = services.GetInstance<IMoStemMsaFactory>()\n;", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "Use<object>(services.GetInstance<IMoStemMsaFactory>()\n    );", true)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var word = services.GetInstance<IWfiWordformFactory>()\n    .Create(guid);", false)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var list = services.GetInstance<ICmPossibilityListFactory>()\n    .CreateUnowned(listGuid, name, ws);", false)]
    [InlineData("src/SIL.Motif.Runner/Operations/Sample.cs", "var factory = cache.ServiceLocator.MoStemMsaFactory;", true)]
    [InlineData("src/SIL.Motif.Runner/Execution/Helper.cs", "var stem = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();", true)]
    [InlineData("src/SIL.Motif.Commands/Helper.cs", "var stem = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();", true)]
    [InlineData("src/SIL.Motif.Runner/Execution/Helper.cs", "var stem = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create(entityId.ToGuid());", false)]
    [InlineData("src/SIL.Motif.Commands/Helper.cs", "var stem = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create(entityId.ToGuid());", false)]
    [InlineData("src/SIL.Motif.Runner/Execution/Helper.cs", "var id = Guid.NewGuid();", true)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "var id = Guid.NewGuid();", false)]
    [InlineData("tests/SIL.Motif.Tests.Commands/SampleTests.cs", "var list = factory.CreateUnowned(\"Guide Sources\", analysis);", false)]
    public void AnOperationMakesNoObjectWithARandomGuid(string path, string line, bool refused) =>
        Assert.Equal(refused ? ["banned-symbol"] : [], TestHygiene.Check([new(path, line)], []).Select(v => v.Rule).ToArray());

    [Theory]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "Environment.SetEnvironmentVariable(\"MOTIF_WORKER_ROOT\", root);", "banned-symbol")]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "Environment.SetEnvironmentVariable(MotifSettings.WorkerRoot, null);", "banned-symbol")]
    [InlineData("tests/SIL.Motif.Tests.Support/TestFixtures/TestProcessEnvironment.cs", "Environment.SetEnvironmentVariable(name, value);", "")]
    public void ATestWritesNoEnvironmentVariableExceptThroughTheOneScopedHelper(string path, string line, string rule) =>
        Assert.Equal(rule.Length == 0 ? [] : new[] { rule }, TestHygiene.Check([new(path, line)], TestHygiene.Allowlist.Where(a => a.File == path && line.Contains(a.Snippet, StringComparison.Ordinal)).ToArray()).Select(v => v.Rule).ToArray());

    [Theory]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "var done = process.WaitForExit(5000);")]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "process.Kill(entireProcessTree: true);")]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "process.Kill();")]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "using var child = Process.Start(start);")]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "var done = process.WaitForExit(5000);")]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "process.Kill(entireProcessTree: true);")]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "process.Kill();")]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "using var child = System.Diagnostics.Process.Start(start);")]
    [InlineData("tools/Sample/sample.cs", "using var child = Process.Start(start);")]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "using var child = new Process { StartInfo = start };")]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "var child = new Process();")]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "Process child = new();")]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "private readonly Process _child = new() { StartInfo = start };")]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "Process? child = new();")]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "var child = new System.Diagnostics.Process { StartInfo = start };")]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "var child = new global::System.Diagnostics.Process();")]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "using var child = global::System.Diagnostics.Process.Start(start);")]
    public void AnUnconfirmedProcessCallFailsInSrcTestsAndTools(string path, string line) =>
        Assert.Equal(["banned-symbol"], TestHygiene.Check([new(path, line)], []).Select(v => v.Rule).ToArray());

    [Theory]
    [InlineData("internal static Action<string>? StepHook { get; set; }")]
    [InlineData("internal static Func<CommentWrite?>? NoteWriteForTests { get; set; }")]
    [InlineData("internal static bool? SaveResultForTests { get; set; }")]
    [InlineData("internal static Action<string>? BeforeReadForTests;")]
    [InlineData("internal static Action? RetryHook;")]
    [InlineData("private static Action<string>? Seam = null;")]
    [InlineData("static Func<int> Make = () => 1;")]
    [InlineData("internal static int Limit { get; init; } = 3;")]
    [InlineData("private static TimeSpan Wait { get; set; } = TimeSpan.Zero;")]
    [InlineData("public static IPolicy Current { get; internal set; } = new Default();")]
    public void ASettableStaticATestReplacesFailsInSrc(string line) =>
        Assert.Equal(["banned-symbol"], TestHygiene.Check([new("src/SIL.Motif.Host/Sample.cs", line)], []).Select(v => v.Rule).ToArray());

    [Theory]
    [InlineData("tests/SIL.Motif.Tests.Commands/ReadingIdentityTestInitializer.cs", false)]
    [InlineData("tests/SIL.Motif.Tests.Commands/Queries/SomeTests.cs", true)]
    [InlineData("src/SIL.Motif.Host/Sample.cs", true)]
    public void SetEverywhereIsAllowedOnlyInATestInitializer(string path, bool refused) =>
        Assert.Equal(refused ? new[] { "banned-symbol" } : Array.Empty<string>(), TestHygiene.Check([new(path, "Open.SetEverywhere(path => stub);")], []).Select(v => v.Rule).ToArray());

    [Theory]
    [InlineData("internal static readonly TestHook<Action<string>> StepHook = new();")]
    [InlineData("internal static IReadOnlyList<string> Known { get; } = [];")]
    [InlineData("internal static Action? Run(Action work) => work;")]
    public void AScopedHookAndAReadOnlyStaticPass(string line) =>
        Assert.Empty(TestHygiene.Check([new("src/SIL.Motif.Host/Sample.cs", line)], []));

    [Theory]
    [InlineData("var child = CliProcess.Start(options, \"apply\");")]
    [InlineData("using var holder = LockHolderProcess.Start(slot, ready);")]
    public void AStartOnATestFixtureIsNotAProcessStart(string line) =>
        Assert.Empty(TestHygiene.Check([new("tests/SIL.Motif.Tests.Sample/SampleTests.cs", line)], []));

    [Theory]
    [InlineData("src/SIL.Motif.Host/Processes/Sample.cs", "linked.CancelAfter(bound);")]
    [InlineData("src/SIL.Motif.Host/PanGloss/Sample.cs", "_ = task.ContinueWith(_ => Done(), TaskScheduler.Default);")]
    [InlineData("src/SIL.Motif.Worker.Runtime/Jobs/Sample.cs", "using var timeout = new CancellationTokenSource(limit);")]
    [InlineData("src/SIL.Motif.Host/Processes/Sample.cs", "await Task.Delay(50, token);")]
    [InlineData("src/SIL.Motif.Host/Processes/Sample.cs", "Thread.Sleep(10);")]
    [InlineData("src/SIL.Motif.Host/PanGloss/Sample.cs", "await Task.Delay(50, token);")]
    [InlineData("src/SIL.Motif.Host/Store/Sample.cs", "Thread.Sleep(25);")]
    [InlineData("src/SIL.Motif.Host/LcmUtils/Sample.cs", "_ = Task.Run(Work);")]
    [InlineData("src/SIL.Motif.Worker.Runtime/Jobs/Sample.cs", "await Task.Delay(50, token);")]
    [InlineData("src/SIL.Motif.Worker.Runtime/Scheduling/Sample.cs", "Thread.Sleep(10);")]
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
    [InlineData("src/SIL.Motif.Host/Parsimony/Sample.cs", "await Task.Delay(50, token);")]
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
        Assert.Equal(["path-case-policy"], RulesAt(SrcPath, line));
        Assert.Equal(["path-case-policy"], RulesAt(Path, line));
    }


    [Theory]
    [InlineData("var windows = OperatingSystem.IsWindows();")]
    [InlineData("var mac = System.OperatingSystem.IsMacOS();")]
    [InlineData("var any = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);")]
    [InlineData("var any = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(OSPlatform.Linux);")]
    [InlineData("using static System.OperatingSystem;")]
    [InlineData("using Os = System.OperatingSystem;")]
    [InlineData("global using static System.Runtime.InteropServices.RuntimeInformation;")]
    [InlineData("using Info = System.Runtime.InteropServices.RuntimeInformation;")]
    public void ADirectOsCheckFailsOutsideTheHostPlatformSeam(string line)
    {
        Assert.Contains("banned-symbol", RulesAt("src/SIL.Motif.Commands/Sample.cs", line));
        Assert.Contains("banned-symbol", RulesAt("tests/SIL.Motif.Tests.Commands/SampleTests.cs", line));
        Assert.Contains("banned-symbol", RulesAt("tools/Sample/sample.cs", line));
        Assert.DoesNotContain("banned-symbol", RulesAt("src/SIL.Motif.Host/Platform/HostPlatform.cs", line));
        Assert.DoesNotContain("banned-symbol", RulesAt("src/SIL.Motif.Generator/Sample.cs", line));
        Assert.DoesNotContain("banned-symbol", RulesAt("tests/FakePanGloss/Program.cs", line));
    }

    [Theory]
    [InlineData("[DllImport(\"libc\")]")]
    [InlineData("[LibraryImport(\"libc\")]")]
    [InlineData("[System.Runtime.InteropServices.DllImport(\"libc\")]")]
    [InlineData("[System.Runtime.InteropServices.LibraryImport(\"libc\")]")]
    [InlineData("[DllImportAttribute(\"libc\")]")]
    [InlineData("[LibraryImportAttribute(\"libc\")]")]
    [InlineData("[SuppressGCTransition, DllImport(\"libc\")]")]
    [InlineData("[SuppressGCTransition, System.Runtime.InteropServices.LibraryImportAttribute(\"libc\")]")]
    public void ANativeImportFailsOutsideTheInteropSeam(string line)
    {
        Assert.Contains("banned-symbol", RulesAt("src/SIL.Motif.Commands/Sample.cs", line));
        Assert.Contains("banned-symbol", RulesAt("src/SIL.Motif.Host/Processes/Sample.cs", line));
        Assert.Contains("banned-symbol", RulesAt("tests/SIL.Motif.Tests.Commands/SampleTests.cs", line));
        Assert.Contains("banned-symbol", RulesAt("tools/Sample/sample.cs", line));
        Assert.DoesNotContain("banned-symbol", RulesAt("src/SIL.Motif.Host/Platform/NativeFiles.cs", line));
        Assert.DoesNotContain("banned-symbol", RulesAt("tests/SIL.Motif.Tests.Support/TestFixtures/NativeCalls.cs", line));
    }

    [Theory]
    [InlineData("NativeLibrary.SetDllImportResolver(assembly, resolver);")]
    [InlineData("var text = \"[DllImport(\";")]
    [InlineData("// [DllImport(\"libc\")]")]
    public void AMentionOfANativeImportThatDeclaresNothingPasses(string line) =>
        Assert.DoesNotContain("banned-symbol", RulesAt("src/SIL.Motif.Commands/Sample.cs", line));

    [Fact]
    public void ACaseRuleSplitAcrossLinesFails() =>
        Assert.Equal(["path-case-policy"], RulesAt(
            SrcPath, "var c = OperatingSystem.IsWindows()\n    ? StringComparison.OrdinalIgnoreCase\n    : StringComparison.Ordinal;"));

    [Theory]
    [InlineData("if (OperatingSystem.IsWindows()) return Path.Combine(a, \"x.exe\");")]
    [InlineData("var c = HostPaths.Comparison;")]
    [InlineData("if (OperatingSystem.IsWindows())\n    Assert.StartsWith(\"Local\", name, StringComparison.Ordinal);")]
    public void AnOsTestThatDoesNotPickACaseRulePasses(string line) =>
        Assert.Empty(RulesAt(SrcPath, line));

    [Theory]
    [InlineData("[DllImport(\"libc\", EntryPoint = \"statx\", SetLastError = true)]")]
    [InlineData("[DllImport(\"libc\", EntryPoint = \"stat$INODE64\")]")]
    [InlineData("[LibraryImport(\"kernel32.dll\", EntryPoint = \"GetFileInformationByHandle\")]")]
    [InlineData("[LibraryImport(\"System.Native\", EntryPoint = \"SystemNative_Stat\")]")]
    [InlineData("[DllImport(\"libc\")] private static extern int lstat64(string path, out Buf buffer);")]
    [InlineData("private static extern int fstatat(int dir, string path, out Buf buffer, int flags);")]
    public void ANativeFileIdentityImportFailsOutsideTheModule(string line)
    {
        Assert.Equal(["file-identity-import"], RulesAt("src/SIL.Motif.Host/Platform/NativeFiles.cs", line));
        Assert.Empty(TestHygiene.Check([new("src/SIL.Motif.Host/Platform/FileIdentity.cs", line)], []));
    }

    [Theory]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "var p = Path.Combine(root, \"assessment-sources\");", true)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "var p = Path.Combine(root, \"assessment-runs\");", true)]
    [InlineData("src/SIL.Motif.Worker.Runtime/Sample.cs", "var p = Path.Combine(root, \"baselines\");", true)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "var p = Path.Combine(root, \"captures\");", true)]
    [InlineData("src/SIL.Motif.Worker.Runtime/Sample.cs", "var p = Path.Combine(root, \"entry-owners\");", true)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "var p = Path.Combine(root, \"scratch\", \"affected-screen\");", true)]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "var p = Path.Combine(root, \"motif.db\");", true)]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "var p = Path.Combine(home, \"SIL\", \"Motif\");", true)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "var p = stem + \".motif-restore\";", true)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "var p = stem + \".motif-backups\";", true)]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "var p = store + \".trial-exports\";", true)]
    [InlineData("src/SIL.Motif.Worker.Runtime/Sample.cs", "var p = store + \".review-readings\";", true)]
    [InlineData("src/SIL.Motif.Worker.Runtime/Sample.cs", "var p = store + \".job-inputs\";", true)]
    [InlineData("src/SIL.Motif.Host/MotifDataPaths.cs", "public const string BaselinesFolder = \"baselines\";", false)]
    [InlineData("src/SIL.Motif.Host/MotifDataPaths.cs", "Path.Combine(userDataHome, \"SIL\", \"Motif\");", false)]
    [InlineData("src/SIL.Motif.Host/Platform/InstallLayout.cs", "Path.Combine(home, \"SIL\", \"Motif\");", false)]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "// Path.Combine(root, \"assessment-sources\");", false)]
    [InlineData("src/SIL.Motif.Host/Sample.cs", "var p = MotifDataPaths.Baselines(root); // \"baselines\"", false)]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "var p = Path.Combine(root, \"assessment-sources\");", false)]
    public void ARawDataPathLiteralFailsInSrcOutsideMotifDataPaths(string path, string line, bool refused) =>
        Assert.Equal(refused ? ["data-path-literal"] : [], RulesAt(path, line));

    [Theory]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "var copy = new PrivateProjectCopy(path);", true)]
    [InlineData("src/SIL.Motif.Host/LcmUtils/ScratchCacheFactory.cs", "var copy = new PrivateProjectCopy(path);", false)]
    [InlineData("src/SIL.Motif.LiveHost/Baselines/SavedProjectFileCopier.cs", "var copy = new PrivateProjectCopy(path);", false)]
    [InlineData("src/SIL.Motif.Host/Baselines/BaselineScratchFactory.cs", "var copy = new PrivateProjectCopy(path);", false)]
    [InlineData("tests/SIL.Motif.Tests.Sample/SampleTests.cs", "var copy = new PrivateProjectCopy(path);", false)]
    public void AConstructedPrivateProjectCopyIsBannedOutsideCopierFiles(string path, string line, bool refused) =>
        Assert.Equal(refused ? ["banned-symbol"] : [], RulesAt(path, line));

    [Theory]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "var lease = ProjectParseLease.TryAcquire(db);", true)]
    [InlineData("src/SIL.Motif.Worker.Runtime/Sample.cs", "var lease = ProjectParseLease.TryAcquireWithin(db, wait);", true)]
    [InlineData("src/SIL.Motif.Host/Contention.cs", "var lease = ProjectParseLease.TryAcquire(db);", false)]
    [InlineData("src/SIL.Motif.Host/Store/ProjectParseLease.cs", "public static ProjectParseLease? TryAcquire(MotifDatabase db) => null;", false)]
    [InlineData("tests/SIL.Motif.Tests.Commands/SampleTests.cs", "using var lease = ProjectParseLease.TryAcquire(db);", false)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "if (SqliteConnections.IsBusyInChain(ex)) return;", true)]
    [InlineData("src/SIL.Motif.Host/Contention.cs", "if (SqliteConnections.IsBusyInChain(ex)) return;", false)]
    [InlineData("src/SIL.Motif.Cli/Program.cs", "if (SqliteConnections.IsBusyInChain(ex)) return;", false)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "cmd.CommandText = \"PRAGMA busy_timeout = 5000;\";", true)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "// PRAGMA busy_timeout = 5000;", false)]
    [InlineData("src/SIL.Motif.Host/Store/SqliteConnections.cs", "cmd.CommandText = \"PRAGMA busy_timeout = 5000;\";", false)]
    public void ParseLeaseBusyTimeoutAndIsBusyInChainAreBannedOutsideTheirSeams(string path, string line, bool refused) =>
        Assert.Equal(refused ? ["banned-symbol"] : [], RulesAt(path, line));

    [Theory]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "using var c = new SqliteConnection(path);", true)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "using var c = new Microsoft.Data.Sqlite.SqliteConnection(path);", true)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "SqliteConnection c = new(path);", true)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "using var c = new SqliteConnection { ConnectionString = path };", true)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "using var c = new SqliteConnection", true)]
    [InlineData("src/SIL.Motif.Commands/Sample.cs", "using var c = new MotifSqliteConnection(path);", false)]
    public void SqliteConnectionsAreOpenedThroughTheMotifConnection(string path, string line, bool refused) =>
        Assert.Equal(refused ? ["banned-symbol"] : [], RulesAt(path, line));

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
}
