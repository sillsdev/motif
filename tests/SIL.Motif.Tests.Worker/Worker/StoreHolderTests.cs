using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Host.Platform;
using System.Diagnostics;
using System.Globalization;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class StoreHolderTests : IDisposable
{
    private readonly string _directory = MachineScope.UniqueScratch("motif-holder-");

    public StoreHolderTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public void AHolderFileNamesTheLiveRunnerAndAFileForADeadProcessIsRemoved()
    {
        var store = Path.Combine(_directory, "demo.motif.db");
        using var mark = StoreHolder.Publish(store, "/the/root");
        var deadPid = DeadPid();
        File.WriteAllText(StoreHolder.PathFor(store, deadPid),
            string.Join("\n", deadPid, "old build", "/other/root", "2026-01-01T00:00:00.0000000+00:00"));

        var holders = StoreHolder.ReadLive(store);

        var holder = Assert.Single(holders);
        Assert.Equal(Environment.ProcessId, holder.Pid);
        Assert.Equal("/the/root", holder.Root);
        Assert.Equal(RunnerIdentity.BuildId, holder.Build);
        Assert.False(File.Exists(StoreHolder.PathFor(store, deadPid)));
    }

    private const string Here = "host-a|linux|ns1";
    private const string Old = "2026-01-01T00:00:00.0000000+00:00";

    private string Holder(string store, int pid, string started, string? host = Here, string token = "t")
    {
        var path = StoreHolder.PathFor(store, pid);
        var lines = new List<string> { pid.ToString(), "build", "/root", started, token };
        if (host is not null) lines.Add(host);
        File.WriteAllText(path, string.Join("\n", lines));
        return path;
    }

    private static StoreHolder.HolderProbe Probe(Func<int, bool>? alive = null, bool local = true) =>
        new(alive ?? (_ => true), Here, _ => local);

    [Fact]
    public void ADeadPidOnThisHostIsPlannedAndRemovedAndALiveOneIsNeverListed()
    {
        var store = Path.Combine(_directory, "stale.motif.db");
        var dead = Holder(store, DeadPid(), Old);
        var live = Holder(store, Environment.ProcessId, RunnerProcess.SelfStartText);
        var probe = new StoreHolder.HolderProbe(HostId: Here);

        var scan = StoreHolder.Scan(store, probe);

        Assert.Equal([dead], scan.Dead);
        var removed = StoreHolder.RemoveStale(store, new HashSet<string>(scan.Dead, StringComparer.Ordinal), probe);
        Assert.Equal([dead], removed.Removed);
        Assert.True(removed.Bytes > 0);
        Assert.False(File.Exists(dead));
        Assert.True(File.Exists(live));
    }

    [Theory]
    [InlineData("not a time")]
    [InlineData("")]
    [InlineData("2020-01-01T00:00:00.0000000+00:00")]
    public void ARunningPidIsKeptWhateverStartTimeTheFileRecords(string started)
    {
        var store = Path.Combine(_directory, "running.motif.db");
        var file = Holder(store, 4242, started);

        Assert.Empty(StoreHolder.Scan(store, Probe()).Dead);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void AFileWhoseContentNamesAnotherPidThanItsFileNameIsKept()
    {
        var store = Path.Combine(_directory, "mismatch.motif.db");
        var path = StoreHolder.PathFor(store, 4242);
        File.WriteAllText(path, string.Join("\n", 4243, "build", "/root", Old, "t", Here));

        Assert.Empty(StoreHolder.Scan(store, Probe(alive: _ => false)).Dead);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void AShortFileIsKeptEvenWhenItsPidIsGone()
    {
        var store = Path.Combine(_directory, "short.motif.db");
        var path = StoreHolder.PathFor(store, 4242);
        File.WriteAllText(path, "4242\nbuild");

        Assert.Empty(StoreHolder.Scan(store, Probe(alive: _ => false)).Dead);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void AnUnreadableFileIsKept()
    {
        var store = Path.Combine(_directory, "unreadable.motif.db");
        var path = StoreHolder.PathFor(store, 4242);
        Directory.CreateDirectory(path);

        Assert.Empty(StoreHolder.Scan(store, Probe(alive: _ => false)).Dead);
        Assert.True(Directory.Exists(path));
    }

    [Fact]
    public void AFileWhoseSuffixIsNotAPidIsIgnored()
    {
        var store = Path.Combine(_directory, "suffix.motif.db");
        var odd = StoreHolder.PathFor(store, 1) + "x";
        File.WriteAllText(odd, "garbage");

        var scan = StoreHolder.Scan(store, Probe(alive: _ => false));

        Assert.Empty(scan.Dead);
        Assert.Empty(scan.KeptHostUnknown);
        Assert.True(File.Exists(odd));
    }

    [Fact]
    public void AHolderOfAnotherHostIsNeverJudgedByALocalPid()
    {
        var store = Path.Combine(_directory, "foreign.motif.db");
        var foreign = Holder(store, DeadPid(), Old, host: "other|windows|");

        var scan = StoreHolder.Scan(store, new StoreHolder.HolderProbe(HostId: Here));

        Assert.Empty(scan.Dead);
        Assert.True(File.Exists(foreign));
    }

    [LinuxFact]
    public void ASymlinkIntoASharedMountIsNotLocalWhateverTheLinkItselfSitsOn()
    {
        var real = Path.Combine(_directory, "real");
        Directory.CreateDirectory(real);
        var link = Path.Combine(_directory, "link");
        Directory.CreateSymbolicLink(link, real);
        string[] mounts =
        [
            "1 0 8:1 / / rw - ext4 /dev/sda1 rw",
            $"2 1 0:50 / {real} rw - 9p drvfs rw",
        ];

        Assert.False(RunnerProcess.IsLocalFilesystem(link, mounts));
        Assert.False(RunnerProcess.IsLocalFilesystem(real, mounts));
        Assert.True(RunnerProcess.IsLocalFilesystem(link, mounts[..1]));
    }

    [Fact]
    public void OnWindowsNoFolderIsLocalSoALegacyDeadHolderIsKeptAsHostUnknown()
    {
        Assert.False(RunnerProcess.IsLocalFilesystem(_directory, windows: true));
        var store = Path.Combine(_directory, "winlegacy.motif.db");
        var legacy = Holder(store, DeadPid(), Old, host: null);

        var scan = StoreHolder.Scan(store, new StoreHolder.HolderProbe(HostId: Here,
            IsLocalFilesystem: path => RunnerProcess.IsLocalFilesystem(path, windows: true)));

        Assert.Empty(scan.Dead);
        Assert.Equal([legacy], scan.KeptHostUnknown);
        Assert.True(File.Exists(legacy));
    }

    [LinuxFact]
    public void ARelativeSymlinkWithDotDotIntoASharedMountIsNotLocal()
    {
        var shared = Path.Combine(_directory, "shared");
        Directory.CreateDirectory(shared);
        Directory.CreateDirectory(Path.Combine(_directory, "sub"));
        var near = Path.Combine(_directory, "sub", "near");
        Directory.CreateSymbolicLink(near, Path.Combine("..", "shared"));
        var far = Path.Combine(_directory, "sub", "far");
        Directory.CreateSymbolicLink(far, string.Concat(Enumerable.Repeat("../", 40)) + "mnt/c/proj");
        string[] mounts =
        [
            "1 0 8:1 / / rw - ext4 /dev/sda1 rw",
            $"2 1 0:50 / {shared} rw - 9p drvfs rw",
            "3 1 0:51 / /mnt/c rw - 9p drvfs rw",
        ];

        Assert.False(RunnerProcess.IsLocalFilesystem(near, mounts));
        Assert.False(RunnerProcess.IsLocalFilesystem(far, mounts));
        Assert.True(RunnerProcess.IsLocalFilesystem(Path.Combine(_directory, "sub"), mounts[..1]));
    }

    [LinuxFact]
    public void ABindMountOrAnUnknownTypeIsNotLocal()
    {
        var dir = Path.Combine(_directory, "bound");
        Directory.CreateDirectory(dir);

        Assert.False(RunnerProcess.IsLocalFilesystem(dir, ["1 0 8:1 / / rw - ext4 /dev/sda1 rw", $"2 1 8:1 /data {dir} rw - ext4 /dev/sda1 rw"]));
        Assert.False(RunnerProcess.IsLocalFilesystem(dir, ["1 0 8:1 / / rw - fuseblk /dev/sda1 rw"]));
    }

    [Fact]
    public void AHolderOfTheCurrentProcessAndOfAnotherLiveProcessAreKept()
    {
        var store = Path.Combine(_directory, "livekept.motif.db");
        var start = HostPlatform.IsWindows
            ? new ProcessStartInfo("ping", "-n 60 127.0.0.1")
            : new ProcessStartInfo("sleep", "60");
        start.UseShellExecute = false;
        using var other = TestChildren.Start(start);
        var self = Holder(store, Environment.ProcessId, RunnerProcess.SelfStartText, RunnerProcess.HostId);
        var child = Holder(store, other.Id, RunnerProcess.Format(RunnerProcess.StartOf(other.Id)), RunnerProcess.HostId);

        var scan = StoreHolder.Scan(store);

        Assert.Empty(scan.Dead);
        Assert.True(File.Exists(self));
        Assert.True(File.Exists(child));
    }

    [Fact]
    public void AFileFromBeforeTheHostFieldIsRemovedOnlyOnALocalFilesystemAndOtherwiseListedAsHostUnknown()
    {
        var store = Path.Combine(_directory, "legacy.motif.db");
        var legacy = Holder(store, DeadPid(), Old, host: null);

        Assert.Equal([legacy], StoreHolder.Scan(store, new StoreHolder.HolderProbe(HostId: Here, IsLocalFilesystem: _ => true)).Dead);
        var shared = StoreHolder.Scan(store, new StoreHolder.HolderProbe(HostId: Here, IsLocalFilesystem: _ => false));
        Assert.Empty(shared.Dead);
        Assert.Equal([legacy], shared.KeptHostUnknown);
        Assert.True(File.Exists(legacy));
    }

    [Fact]
    public void APublishedHolderRecordsTheHost()
    {
        var store = Path.Combine(_directory, "host.motif.db");
        using var mark = StoreHolder.Publish(store, "/the/root");

        Assert.Equal(RunnerProcess.HostId, Assert.Single(StoreHolder.ReadLive(store)).Host);
    }

    [Fact]
    public void DisposingTheMarkRemovesTheRecord()
    {
        var store = Path.Combine(_directory, "demo.motif.db");
        var mark = StoreHolder.Publish(store, "/the/root");
        Assert.True(File.Exists(StoreHolder.PathFor(store, Environment.ProcessId)));

        mark.Dispose();

        Assert.Empty(StoreHolder.ReadLive(store));
        Assert.False(File.Exists(StoreHolder.PathFor(store, Environment.ProcessId)));
    }

    [Fact]
    public void ARuntimeOpenedUnderARootRecordsItselfUntilItIsReleased()
    {
        var project = new ProjectLocator(Path.Combine(_directory, "demo.fwdata"), "project");
        var store = ProjectDatabaseCatalog.DatabasePathFor(project);
        var ownership = WorkspaceOwnership.Bootstrap(Path.Combine(_directory, "owned"));
        var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, new Version(1, 0), "/runner/root");
        using var registry = new ProjectRuntimeRegistry(catalog,
            (jobs, key) => new WorkerRecoveryCoordinator(new WorkerRecovery(jobs), new WorkspaceCleaner(ownership)),
            new ProjectRuntimeActivity());

        var runtime = registry.GetOrOpen(project);

        var holder = Assert.Single(StoreHolder.ReadLive(store));
        Assert.Equal("/runner/root", holder.Root);
        Assert.True(registry.TryReleaseIfIdle(runtime.WorkspaceKey));
        Assert.Empty(StoreHolder.ReadLive(store));
    }

    [Fact]
    public void ARuntimeOpenedWithoutARootLeavesNoRecord()
    {
        var project = new ProjectLocator(Path.Combine(_directory, "plain.fwdata"), "project");
        var ownership = WorkspaceOwnership.Bootstrap(Path.Combine(_directory, "owned"));
        var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, new Version(1, 0));
        using var registry = new ProjectRuntimeRegistry(catalog,
            (jobs, key) => new WorkerRecoveryCoordinator(new WorkerRecovery(jobs), new WorkspaceCleaner(ownership)),
            new ProjectRuntimeActivity());

        registry.GetOrOpen(project);

        Assert.Empty(StoreHolder.ReadLive(ProjectDatabaseCatalog.DatabasePathFor(project)));
    }

    [Fact]
    public void TheRunnerIdentityOfARootIsReadOnlyWhileItsProcessIsAlive()
    {
        var root = Path.Combine(_directory, "root");
        Assert.Null(RunnerIdentity.ReadLive(root));

        RunnerIdentity.Publish(root);
        Assert.Equal((Environment.ProcessId, RunnerIdentity.BuildId, RunnerProcess.SelfStartText), RunnerIdentity.ReadLive(root));

        var deadPid = DeadPid();
        File.WriteAllText(RunnerIdentity.PathFor(root), deadPid + "\nold build");
        Assert.Null(RunnerIdentity.ReadLive(root));
    }

    [Fact]
    public void TheRunnerIdentityRecordsMemoryBudgetAndDetectsMismatchesWhenRequested()
    {
        var root = Path.Combine(_directory, "budget-root");
        var oneGig = 1L << 30;

        RunnerIdentity.Publish(root, oneGig);
        Assert.Equal(oneGig, RunnerIdentity.ReadLiveMemoryBudgetBytes(root));
        Assert.Null(RunnerIdentity.MemoryBudgetMismatchWarning(root, requestedSetting: null));
        Assert.Null(RunnerIdentity.MemoryBudgetMismatchWarning(root, requestedSetting: "1G"));
        Assert.Null(RunnerIdentity.MemoryBudgetMismatchWarning(root, requestedSetting: "1024M"));
        Assert.Null(RunnerIdentity.MemoryBudgetMismatchWarning(root, requestedSetting: "not-a-size"));

        var warning = RunnerIdentity.MemoryBudgetMismatchWarning(root, requestedSetting: "6G");
        Assert.NotNull(warning);
        Assert.Contains(Environment.ProcessId.ToString(CultureInfo.InvariantCulture), warning, StringComparison.Ordinal);
        Assert.Contains("1024 MB", warning, StringComparison.Ordinal);
        Assert.Contains("6144 MB", warning, StringComparison.Ordinal);
        Assert.Contains("motif worker stop", warning, StringComparison.Ordinal);

        // Older 3-line identity files without a budget line stay backward-compatible.
        File.WriteAllText(RunnerIdentity.PathFor(root), Environment.ProcessId + "\n" + RunnerIdentity.BuildId + "\n" + RunnerProcess.SelfStartText);
        Assert.Null(RunnerIdentity.ReadLiveMemoryBudgetBytes(root));
        Assert.Null(RunnerIdentity.MemoryBudgetMismatchWarning(root, requestedSetting: "6G"));

        // A dead runner emits no mismatch warning.
        File.WriteAllText(RunnerIdentity.PathFor(root), DeadPid() + "\n" + RunnerIdentity.BuildId + "\n" + RunnerProcess.SelfStartText + "\n" + oneGig);
        Assert.Null(RunnerIdentity.ReadLiveMemoryBudgetBytes(root));
        Assert.Null(RunnerIdentity.MemoryBudgetMismatchWarning(root, requestedSetting: "6G"));
    }

    [Fact]
    public void DisposingAnOlderMarkLeavesTheRecordOfItsReplacement()
    {
        var store = Path.Combine(_directory, "demo.motif.db");
        var older = StoreHolder.Publish(store, "/old/root");
        using var newer = StoreHolder.Publish(store, "/new/root");

        older.Dispose();

        Assert.Equal("/new/root", Assert.Single(StoreHolder.ReadLive(store)).Root);
    }

    [Fact]
    public void AHolderRecordIsNamedAfterThisProcessStartTime()
    {
        var store = Path.Combine(_directory, "demo.motif.db");
        using var mark = StoreHolder.Publish(store, "/the/root");

        var holder = Assert.Single(StoreHolder.ReadLive(store));

        Assert.True(RunnerProcess.SameStart(holder.StartedUtc, RunnerProcess.StartOf(Environment.ProcessId)!.Value));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp-holder-*"));
    }

    [Fact]
    public void AnUnreadableRecordOfALiveProcessIsKeptAndOneOfADeadProcessIsRemoved()
    {
        var store = Path.Combine(_directory, "demo.motif.db");
        var live = StoreHolder.PathFor(store, Environment.ProcessId);
        var deadPid = DeadPid();
        var dead = StoreHolder.PathFor(store, deadPid);
        File.WriteAllText(live, "");
        File.WriteAllText(dead, "");

        Assert.Empty(StoreHolder.ReadLive(store));

        Assert.True(File.Exists(live));
        Assert.False(File.Exists(dead));
    }

    [Fact]
    public void AStaleTemporaryHolderFileIsRemovedAndAFreshOneIsKept()
    {
        var store = Path.Combine(_directory, "demo.motif.db");
        var stale = store + ".tmp-holder-old";
        var fresh = store + ".tmp-holder-new";
        File.WriteAllText(stale, "x");
        File.WriteAllText(fresh, "x");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddMinutes(-5));

        StoreHolder.ReadLive(store);

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void RemoveIfLocalDeletesOnlyProvablyLocalMatchingRecords()
    {
        var store = Path.Combine(_directory, "remove-local.motif.db");
        var sameHost = Holder(store, 5001, Old, host: Here);
        var foreignHost = Holder(store, 5002, Old, host: "host-b|linux|ns2");
        var legacyLocal = Holder(store, 5003, Old, host: null);
        var legacyShared = Holder(store, 5004, Old, host: null);
        var corrupt = StoreHolder.PathFor(store, 5005);
        File.WriteAllText(corrupt, "5005\nshort");
        var mismatch = StoreHolder.PathFor(store, 5006);
        File.WriteAllText(mismatch, string.Join("\n", 9999, "build", "/root", Old, "t", Here));

        StoreHolder.RemoveIfLocal(store, 5001, Probe(local: false));
        StoreHolder.RemoveIfLocal(store, 5002, Probe(local: true));
        StoreHolder.RemoveIfLocal(store, 5003, Probe(local: true));
        StoreHolder.RemoveIfLocal(store, 5004, Probe(local: false));
        StoreHolder.RemoveIfLocal(store, 5005, Probe(local: true));
        StoreHolder.RemoveIfLocal(store, 5006, Probe(local: true));

        Assert.False(File.Exists(sameHost));
        Assert.True(File.Exists(foreignHost));
        Assert.False(File.Exists(legacyLocal));
        Assert.True(File.Exists(legacyShared));
        Assert.True(File.Exists(corrupt));
        Assert.True(File.Exists(mismatch));
    }

    [Theory]
    [InlineData("2026-11-20T10:00:01.0000000+00:00", true)]
    [InlineData("2026-11-20T10:00:09.0000000+00:00", false)]
    [InlineData("", false)]
    [InlineData("garbage", false)]
    public void ARecordedStartMatchesOnlyWithinASmallTolerance(string recorded, bool expected) =>
        Assert.Equal(expected, RunnerProcess.SameStart(recorded, DateTimeOffset.Parse("2026-11-20T10:00:00Z")));

    private static int DeadPid()
    {
        var start = HostPlatform.IsWindows
            ? new ProcessStartInfo("cmd.exe", "/c exit 0")
            : new ProcessStartInfo("true");
        start.UseShellExecute = false;
        using var child = TestChildren.Start(start);
        child.WaitForExitAsync().GetAwaiter().GetResult();
        return child.Id;
    }

    public void Dispose() => Directory.Delete(_directory, true);
}

/// <summary>A fact that runs on Linux only, where the mount table and symlinks these tests use exist for everyone.</summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!HostPlatform.IsLinux) Skip = "Linux only";
    }
}
