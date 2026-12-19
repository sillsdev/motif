using SIL.Motif.Host.Platform;
using SIL.Motif.Host;
using System.Diagnostics;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Worker;

public sealed class UnixWorkerLockFactAttribute : FactAttribute
{
    public UnixWorkerLockFactAttribute()
    {
        if (!HostPlatform.IsLinux && !HostPlatform.IsMacOS)
            Skip = "This test exercises flock-based worker locks, which are available only on Linux and macOS.";
    }
}

public sealed class UnixWorkerMutexTests
{
    private const string LockNameVariable = "MOTIF_UNIX_WORKER_LOCK_TEST_NAME";
    private const string ReadyPathVariable = "MOTIF_UNIX_WORKER_LOCK_TEST_READY";
    private const string StartPathVariable = "MOTIF_UNIX_WORKER_LOCK_TEST_START";
    private const string OccupancyPathVariable = "MOTIF_UNIX_WORKER_LOCK_TEST_OCCUPANCY";
    private const string IterationsVariable = "MOTIF_UNIX_WORKER_LOCK_TEST_ITERATIONS";

    [Fact]
    public void TestLocksLiveUnderTheSweptNamespace()
    {
        var path = MachineScope.GetLockPath("test-" + Guid.NewGuid().ToString("N"), machineWide: true);
        Assert.Contains(MachineScope.ScopesRoot, path,
            StringComparison.Ordinal);
    }

    [UnixWorkerLockFact]
    public async Task ReleaseKeepsLockFilesAndConcurrentProcessesNeverOverlap()
    {
        if (Environment.GetEnvironmentVariable(LockNameVariable) is { Length: > 0 } childLockName)
        {
            await RunCompetingWorkerAsync(childLockName,
                Environment.GetEnvironmentVariable(ReadyPathVariable)!,
                Environment.GetEnvironmentVariable(StartPathVariable)!,
                Environment.GetEnvironmentVariable(OccupancyPathVariable)!);
            return;
        }

        var lockName = "MotifWorkerLockCleanupTest-" + Guid.NewGuid().ToString("N");
        var lockPath = UnixFileLock.GetLockPath(lockName, machineWide: true);
        using var lockFileCleanup = new DeleteLockFileOnDispose(lockPath);
        Assert.False(File.Exists(lockPath));

        using (var owner = new WorkerMutexOwner(lockName, machineWide: true))
        {
            for (var index = 0; index < 20; index++)
            {
                Assert.True(owner.TryAcquire());
                Assert.True(File.Exists(lockPath));
                owner.Release();
                Assert.True(File.Exists(lockPath));
            }
        }

        var scratch = MachineScope.UniqueScratch("MotifWorkerLockCleanup-");
        Directory.CreateDirectory(scratch);
        var readyPath = Path.Combine(scratch, "ready");
        var startPath = Path.Combine(scratch, "start");
        var occupancyPath = Path.Combine(scratch, "occupied");
        var projectPath = Path.Combine(FindRepositoryRoot(), "tests", "SIL.Motif.Tests.Worker",
            "SIL.Motif.Tests.Worker.csproj");
        var childStart = TestChildren.DotnetTestStartInfo(projectPath,
            "FullyQualifiedName=SIL.Motif.Tests.Worker.UnixWorkerMutexTests.ReleaseKeepsLockFilesAndConcurrentProcessesNeverOverlap");
        childStart.Environment[LockNameVariable] = lockName;
        childStart.Environment[ReadyPathVariable] = readyPath;
        childStart.Environment[StartPathVariable] = startPath;
        childStart.Environment[OccupancyPathVariable] = occupancyPath;

        using var child = TestChildren.Start(childStart);
        var output = child.Output;
        var error = child.Error;
        try
        {
            await WaitForFileAsync(readyPath, child);
            await File.WriteAllTextAsync(startPath, string.Empty);
            await RunCompetingWorkerAsync(lockName, Path.Combine(scratch, "parent-ready"), startPath, occupancyPath);
            await Wait.Bound(child.WaitForExitAsync(),
                "the competing child mutex test process exited", TimeSpan.FromSeconds(30));

            Assert.True(child.ExitCode == 0, $"Child test failed. stdout: {await output} stderr: {await error}");
            Assert.True(File.Exists(lockPath));
            Assert.False(File.Exists(occupancyPath));
        }
        finally
        {
            await File.WriteAllTextAsync(startPath, string.Empty);
            if (!child.HasExited)
            {
                try
                {
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (TimeoutException)
                {
                    child.Stop();
                    await child.WaitForExitAsync();
                }
            }
            if (File.Exists(occupancyPath)) File.Delete(occupancyPath);
            Directory.Delete(scratch, recursive: true);
        }
    }

    [UnixWorkerLockFact]
    public async Task ProcessesCanReacquireOneLockFile()
    {
        if (Environment.GetEnvironmentVariable(LockNameVariable) is { Length: > 0 } childLockName)
        {
            await RunLockStressWorkerAsync(childLockName,
                Environment.GetEnvironmentVariable(ReadyPathVariable)!,
                Environment.GetEnvironmentVariable(StartPathVariable)!);
            return;
        }

        var lockName = "MotifWorkerLockRegistryRaceTest-" + Guid.NewGuid().ToString("N");
        var lockPath = UnixFileLock.GetLockPath(lockName, machineWide: true);
        var scratch = MachineScope.UniqueScratch("MotifWorkerLockRegistryRace-");
        Directory.CreateDirectory(scratch);
        var startPath = Path.Combine(scratch, "start");
        const int childCount = 3;
        const int iterations = 2_000;
        var projectPath = Path.Combine(FindRepositoryRoot(), "tests", "SIL.Motif.Tests.Worker",
            "SIL.Motif.Tests.Worker.csproj");
        var children = new List<(TestChild Process, Task<string> Output, Task<string> Error)>();

        try
        {
            for (var index = 0; index < childCount; index++)
            {
                var childStart = TestChildren.DotnetTestStartInfo(projectPath,
                    "FullyQualifiedName=SIL.Motif.Tests.Worker.UnixWorkerMutexTests.ProcessesCanReacquireOneLockFile");
                childStart.Environment[LockNameVariable] = lockName;
                childStart.Environment[ReadyPathVariable] = Path.Combine(scratch, $"ready-{index}");
                childStart.Environment[StartPathVariable] = startPath;
                childStart.Environment[IterationsVariable] = iterations.ToString();

                var child = TestChildren.Start(childStart);
                children.Add((child, child.Output, child.Error));
            }

            for (var index = 0; index < children.Count; index++)
                await WaitForFileAsync(Path.Combine(scratch, $"ready-{index}"), children[index].Process);

            var parentWorker = RunLockStressWorkerAsync(lockName, Path.Combine(scratch, "parent-ready"), startPath);
            await WaitForFileAsync(Path.Combine(scratch, "parent-ready"), children[0].Process);
            await File.WriteAllTextAsync(startPath, string.Empty);
            await Wait.Bound(parentWorker, "the parent lock-stress worker finished", TimeSpan.FromSeconds(90));
            foreach (var child in children)
                await Wait.Bound(child.Process.WaitForExitAsync(),
                    "the child lock-stress worker exited", TimeSpan.FromSeconds(90));

            foreach (var child in children)
                Assert.True(child.Process.ExitCode == 0,
                    $"Child stress process failed. stdout: {await child.Output} stderr: {await child.Error}");
        }
        finally
        {
            await File.WriteAllTextAsync(startPath, string.Empty);
            foreach (var child in children)
            {
                if (!child.Process.HasExited)
                {
                    try { await child.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
                    catch (TimeoutException)
                    {
                        child.Process.Stop();
                        await child.Process.WaitForExitAsync();
                    }
                }
                child.Process.Dispose();
            }
            if (File.Exists(lockPath)) File.Delete(lockPath);
            Directory.Delete(scratch, recursive: true);
        }
    }

    [UnixWorkerLockFact]
    public void SharedWorkersKeepTheLockFileUntilTheLastReaderLeaves()
    {
        var lockName = "MotifWorkerSharedLockCleanupTest-" + Guid.NewGuid().ToString("N");
        var lockPath = UnixFileLock.GetLockPath(lockName, machineWide: false);
        using var lockFileCleanup = new DeleteLockFileOnDispose(lockPath);
        using var readerA = new WorkerMutexOwner(lockName, machineWide: false, WorkerLockAccess.Shared);
        using var readerB = new WorkerMutexOwner(lockName, machineWide: false, WorkerLockAccess.Shared);
        using var writer = new WorkerMutexOwner(lockName, machineWide: false, WorkerLockAccess.Exclusive);

        Assert.True(readerA.TryAcquire());
        Assert.True(readerB.TryAcquire());
        Assert.True(File.Exists(lockPath));
        Assert.False(writer.TryAcquire());

        readerA.Release();
        Assert.True(File.Exists(lockPath));
        Assert.False(writer.TryAcquire());

        readerB.Release();
        Assert.True(File.Exists(lockPath));
        Assert.True(writer.TryAcquire());
        writer.Release();
        Assert.True(File.Exists(lockPath));
    }

    [UnixWorkerLockFact]
    public void TryAcquireRetriesWhenLockFileIsReplacedBeforeFlockAndCannotAcquireCompetingInode()
    {
        var lockName = "MotifWorkerLockUnlinkRaceTest-" + Guid.NewGuid().ToString("N");
        var lockPath = UnixFileLock.GetLockPath(lockName, machineWide: true);
        using var lockFileCleanup = new DeleteLockFileOnDispose(lockPath);
        var competingDescriptor = -1;
        var fired = 0;

        try
        {
            using var hook = UnixFileLock.BeforeFlockHook.Set(path =>
            {
                if (!string.Equals(path, lockPath, StringComparison.Ordinal)) return;
                if (Interlocked.Exchange(ref fired, 1) != 0) return;
                File.Delete(path);
                File.WriteAllBytes(path, []);
                var nativePath = UnixNative.Utf8(path);
                try
                {
                    competingDescriptor = UnixNative.Open(nativePath, 2);
                    Assert.True(competingDescriptor >= 0, $"open failed with errno {UnixNative.LastError}");
                    Assert.Equal(0, UnixNative.Flock(competingDescriptor, UnixNative.LockExclusive | UnixNative.LockNonBlocking));
                }
                finally
                {
                    System.Runtime.InteropServices.Marshal.FreeHGlobal(nativePath);
                }
            });

            using var contender = new WorkerMutexOwner(lockName, machineWide: true);
            Assert.False(contender.TryAcquire());
            Assert.Equal(1, fired);

            Assert.Equal(0, UnixNative.Close(competingDescriptor));
            competingDescriptor = -1;
            Assert.True(contender.TryAcquire());
            contender.Release();
        }
        finally
        {
            if (competingDescriptor >= 0) _ = UnixNative.Close(competingDescriptor);
        }
    }

    [UnixWorkerLockFact]
    public void TryAcquireRefreshesStaleLockFileLastWriteTime()
    {
        var lockName = "MotifWorkerLockMtimeTest-" + Guid.NewGuid().ToString("N");
        var lockPath = UnixFileLock.GetLockPath(lockName, machineWide: true);
        var registryPath = MachineScope.GetRegistryPath(machineWide: true);
        using var lockFileCleanup = new DeleteLockFileOnDispose(lockPath);
        using var owner = new WorkerMutexOwner(lockName, machineWide: true);
        Assert.True(owner.TryAcquire());
        owner.Release();

        var stale = DateTime.UtcNow.AddDays(-2);
        File.SetLastWriteTimeUtc(lockPath, stale);
        File.SetLastWriteTimeUtc(registryPath, stale);

        var threshold = DateTime.UtcNow.AddMinutes(-1);
        Assert.True(owner.TryAcquire());
        owner.Release();

        Assert.True(File.GetLastWriteTimeUtc(lockPath) >= threshold,
            $"Expected lock mtime >= {threshold:O}, got {File.GetLastWriteTimeUtc(lockPath):O}");
        Assert.True(File.GetLastWriteTimeUtc(registryPath) >= threshold,
            $"Expected registry mtime >= {threshold:O}, got {File.GetLastWriteTimeUtc(registryPath):O}");
    }

    [UnixWorkerLockFact]
    public void ReleaseWithDeleteOnReleaseDoesNotDeleteReplacedLockFile()
    {
        var lockName = "MotifWorkerTransientLockReplaceTest-" + Guid.NewGuid().ToString("N");
        var lockPath = UnixFileLock.GetLockPath(lockName, machineWide: true);
        using var lockFileCleanup = new DeleteLockFileOnDispose(lockPath);
        using (var owner = WorkerMutexOwner.ForTransientRoot(lockName))
        {
            Assert.True(owner.TryAcquire());
            File.Delete(lockPath);
            File.WriteAllText(lockPath, "replacement");
            owner.Release();
        }
        Assert.True(File.Exists(lockPath));
        Assert.Equal("replacement", File.ReadAllText(lockPath));
    }

    private static async Task RunCompetingWorkerAsync(string lockName, string readyPath, string startPath,
        string occupancyPath)
    {
        using var owner = new WorkerMutexOwner(lockName, machineWide: true);
        await File.WriteAllTextAsync(readyPath, string.Empty);
        await Wait.UntilAsync(() => File.Exists(startPath), timeout: TimeSpan.FromSeconds(20));

        for (var index = 0; index < 40; index++)
        {
            while (!owner.TryAcquire()) await Task.Delay(1);
            FileStream? occupancy = null;
            try
            {
                occupancy = new FileStream(occupancyPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await Task.Delay(1);
            }
            catch (IOException exception)
            {
                throw new InvalidOperationException("Two processes entered one worker lock at the same time.",
                    exception);
            }
            finally
            {
                if (occupancy is not null)
                {
                    occupancy.Dispose();
                    File.Delete(occupancyPath);
                }
                owner.Release();
            }
        }
    }

    private static async Task RunLockStressWorkerAsync(string lockName, string readyPath, string startPath)
    {
        using var owner = new WorkerMutexOwner(lockName, machineWide: true);
        await File.WriteAllTextAsync(readyPath, string.Empty);
        await Wait.UntilAsync(() => File.Exists(startPath), timeout: TimeSpan.FromSeconds(30));

        var iterations = int.Parse(Environment.GetEnvironmentVariable(IterationsVariable) ?? "2000");
        for (var index = 0; index < iterations; index++)
        {
            while (!owner.TryAcquire()) await Task.Yield();
            owner.Release();
        }
    }

    private static async Task WaitForFileAsync(string path, TestChild child)
    {
        if (await Wait.ForAsync(() => File.Exists(path) || child.HasExited, TimeSpan.FromSeconds(20)) && File.Exists(path)) return;
        if (child.HasExited)
            throw new InvalidOperationException($"Child test exited before signaling readiness with code {child.ExitCode}.");
        throw new TimeoutException($"Child test did not signal readiness through {path}.");
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Motif.sln"))) return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Could not find Motif.sln above the test output directory.");
    }

    private sealed class DeleteLockFileOnDispose(string lockPath) : IDisposable
    {
        public void Dispose()
        {
            if (File.Exists(lockPath)) File.Delete(lockPath);
        }
    }
}
