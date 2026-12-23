using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Installation;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>A user's locks on the real machine are met by two processes whatever temporary folder each one has.</summary>
/// <remarks>Every name is unique to its test, so no lock here is one the developer's own Motif takes.</remarks>
public sealed class UserLockLocationTests : IDisposable
{
    private readonly TestTempDirectory _temp = TestTempDirectory.Create("user-lock-location-");
    private readonly string _unique = "user-lock-test-" + Guid.NewGuid().ToString("N");
    private readonly List<string> _lockFiles = [];

    [Fact]
    public void RunnerOwnersWithoutARootExclude()
    {
        using var first = OnTempRoot("a", () => JobRunnerHost.ForNamespace(Track(_unique)));
        using var second = OnTempRoot("b", () => JobRunnerHost.ForNamespace(_unique));
        Track(first.OwnerName);

        Assert.True(first.TryAcquireOwnership());
        Assert.False(second.TryAcquireOwnership());
    }

    [Fact]
    public void RunnerOwnersOfOneRootExclude()
    {
        var root = _temp.Combine("worker-root");
        using var first = OnTempRoot("a", () => JobRunnerHost.ForRoot(root, _unique));
        using var second = OnTempRoot("b", () => JobRunnerHost.ForRoot(root, _unique));
        Track(first.OwnerName, machineWide: true);

        Assert.True(first.TryAcquireOwnership());
        Assert.False(second.TryAcquireOwnership());
    }

    [Fact]
    public void RunnerWakeWaitersExclude()
    {
        var name = Track(MachineScope.WorkerWakeWaiter(_unique));

        AssertExcludes(() => new WorkerMutexOwner(name));
    }

    [Theory]
    [InlineData((int)LockKind.WritingSystemRepository)]
    public void ResourceLocksExclude(int kind)
    {
        var resource = _temp.Combine("resource");
        Track(MachineScope.LockName((LockKind)kind, resource));

        AssertExcludes(() => MachineScope.Lock((LockKind)kind, resource));
    }

    [Fact]
    public void AnUpdateIsRefusedWhileWorkUnderAnotherTempRootHoldsTheGate()
    {
        Track(_unique);

        using var activity = OnTempRoot("a", () => MotifUpdateGate.TryAcquire(_unique));
        using var update = OnTempRoot("b", () => MotifUpdateGate.TryAcquireForUpdate(_unique));

        Assert.NotNull(activity);
        Assert.Null(update);
    }

    [Fact]
    public void ARetirementRequestIsSeenFromAnotherTempRoot()
    {
        var marker = OnTempRoot("a", () => MachineScope.UpdateRetirementMarker(_unique));
        _lockFiles.Add(marker);

        Assert.Equal(marker, OnTempRoot("b", () => MachineScope.UpdateRetirementMarker(_unique)));
    }

    [Fact]
    public void ReadingTheRetirementRequestCreatesNothing()
    {
        using var environment = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [MotifSettings.MachineScope] = _unique,
        });
        var folder = Path.GetDirectoryName(MachineScope.UpdateRetirementMarker(_unique))!;

        Assert.False(MotifUpdateGate.IsRetirementRequested(_unique));

        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void AnAccountWithoutLocalApplicationDataIsRefused() =>
        Assert.Throws<IOException>(() => MachineScope.WindowsLockFolder(string.Empty));

    [UnixWorkerLockFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void AnotherUsersFolderIsRefusedEvenWhenItsModeCouldBeChanged()
    {
        var folder = _temp.Combine("theirs");
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead);
        var before = File.GetUnixFileMode(folder);

        Assert.Throws<IOException>(
            () => MachineScope.SecurePrivateFolder(folder, UnixNative.GetEffectiveUserId() + 1));

        Assert.Equal(before, File.GetUnixFileMode(folder));
        MachineScope.SecurePrivateFolder(folder);
    }

    [UnixWorkerLockFact]
    public async Task AProcessWithItsOwnTmpdirMeetsTheSameUserLock()
    {
        const string nameVariable = "MOTIF_TEST_USER_LOCK_NAME";
        const string answerVariable = "MOTIF_TEST_USER_LOCK_ANSWER";
        if (Environment.GetEnvironmentVariable(nameVariable) is { Length: > 0 } childName)
        {
            using var real = AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.MachineScope] = null });
            using var contender = new WorkerMutexOwner(childName);
            await File.WriteAllTextAsync(Environment.GetEnvironmentVariable(answerVariable)!,
                contender.TryAcquire() ? "acquired" : "excluded");
            return;
        }

        var name = Track(_unique);
        using var owner = OnTempRoot("a", () => new WorkerMutexOwner(name));
        Assert.True(owner.TryAcquire());

        // Short and outside the run root, since the child derives a path-named mutex from it that macOS caps.
        var childTemp = Path.Combine("/tmp", "mt-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(childTemp);
        try
        {
            var answer = _temp.Combine("answer");
            var start = TestChildren.DotnetTestStartInfo(
                Path.Combine(RepositoryRoot(), "tests", "SIL.Motif.Tests.Worker", "SIL.Motif.Tests.Worker.csproj"),
                "FullyQualifiedName=SIL.Motif.Tests.Worker.UserLockLocationTests." +
                nameof(AProcessWithItsOwnTmpdirMeetsTheSameUserLock));
            start.Environment[nameVariable] = name;
            start.Environment[answerVariable] = answer;
            foreach (var variable in new[] { "TMPDIR", "TMP", "TEMP" }) start.Environment[variable] = childTemp;
            using var child = TestChildren.Start(start);
            var output = child.Output;
            var error = child.Error;
            try
            {
                await Wait.Bound(child.WaitForExitAsync(), "the child test run exited", TimeSpan.FromSeconds(45));
            }
            finally
            {
                if (!child.HasExited) child.Stop();
            }

            Assert.True(child.ExitCode == 0, $"Child test failed. stdout: {await output} stderr: {await error}");
            Assert.Equal("excluded", await File.ReadAllTextAsync(answer));
        }
        finally
        {
            Directory.Delete(childTemp, recursive: true);
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Motif.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not find Motif.sln.");
    }

    [Fact]
    public void AScopedMachineExcludesAcrossTempRootsAndNotTheRealMachine()
    {
        var name = Track(_unique);
        using var scoped = OnTempRoot("a", () => new WorkerMutexOwner(name), _unique);
        using var scopedPeer = OnTempRoot("b", () => new WorkerMutexOwner(name), _unique);
        using var real = OnTempRoot("a", () => new WorkerMutexOwner(name));

        Assert.True(scoped.TryAcquire());
        Assert.False(scopedPeer.TryAcquire());
        // On Windows the lock is a named mutex, which no scope reaches.
        if (!HostPlatform.IsWindows) Assert.True(real.TryAcquire());
    }

    [RequiresLinuxFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void AUsersLocksArePrivateToThatUser()
    {
        var user = UnixNative.GetEffectiveUserId();
        var name = Track(_unique);
        using var owner = OnTempRoot("a", () => new WorkerMutexOwner(name));
        Assert.True(owner.TryAcquire());

        var path = OnTempRoot("a", () => MachineScope.GetLockPath(name, machineWide: false));
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"user:{user}:{name}")));
        Assert.Equal($"/tmp/motif-user-{user}/motif-lock-{digest}", path);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(Path.GetDirectoryName(path)!));
    }

    [RequiresLinuxFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void ALinkInPlaceOfTheUsersFolderIsRefused()
    {
        var target = _temp.Combine("elsewhere");
        var link = _temp.Combine("folder");
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(link, target);

        Assert.Throws<IOException>(() => MachineScope.SecurePrivateFolder(link));
    }

    private void AssertExcludes(Func<WorkerMutexOwner> create)
    {
        using var first = OnTempRoot("a", create);
        using var second = OnTempRoot("b", create);

        Assert.True(first.TryAcquire());
        Assert.False(second.TryAcquire());
    }

    private T OnTempRoot<T>(string folder, Func<T> create, string? scope = null)
    {
        var root = _temp.Combine(folder);
        Directory.CreateDirectory(root);
        using var environment = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [MotifSettings.MachineScope] = scope, [MotifSettings.TempRoot] = root,
        });
        return create();
    }

    // Outside a scope the lock file is in the user's real folder, so the test removes its own.
    private string Track(string name, bool machineWide = false)
    {
        using var environment = AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.MachineScope] = null });
        _lockFiles.Add(MachineScope.GetLockPath(name, machineWide));
        return name;
    }

    public void Dispose()
    {
        foreach (var file in _lockFiles) File.Delete(file);
        _temp.Dispose();
    }
}
