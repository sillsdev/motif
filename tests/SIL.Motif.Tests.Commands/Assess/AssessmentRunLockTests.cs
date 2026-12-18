using SIL.Motif.Host;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;
using Xunit;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Assess;

public sealed class AssessmentRunLockTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.Tests.CommandScratch", Guid.NewGuid().ToString("N"));

    public AssessmentRunLockTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private string RunFile(string invocation)
    {
        var directory = Path.Combine(_root, "assessment-runs", invocation);
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "source.fwdata");
    }

    // The old lease was one of 256 machine-wide stripes named by the first two hex digits of this hash.
    private static string OldStripe(string directory)
    {
        var path = Path.GetFullPath(directory);
        path = HostPaths.Key(path);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..2];
    }

    private (string First, string Second) CollidingInvocations()
    {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < 100000; index++)
        {
            var name = "run" + index;
            var stripe = OldStripe(Path.Combine(_root, "assessment-runs", name));
            if (seen.TryGetValue(stripe, out var other)) return (other, name);
            seen[stripe] = name;
        }
        throw new InvalidOperationException("No two names share a stripe.");
    }

    [Fact]
    public async Task UnrelatedDirectoriesWhoseOldStripesCollideDoNotBlockEachOther()
    {
        var (first, second) = CollidingInvocations();
        Assert.Equal(OldStripe(Path.GetDirectoryName(RunFile(first))!), OldStripe(Path.GetDirectoryName(RunFile(second))!));
        using var holder = AssessmentRunLock.Create(Path.GetDirectoryName(RunFile(first))!);
        Assert.True(holder.TryAcquire());

        var reader = Task.Run(() => AssessmentRunLock.AcquireForFile(RunFile(second)));

        using var acquired = await Wait.Bound(reader, "the reader on an unrelated directory acquired its lock");
        Assert.NotNull(acquired);
    }

    [Fact]
    public async Task AReaderOnTheSameDirectoryWaitsInsteadOfRefusingThenSucceeds()
    {
        var file = RunFile("same");
        using var holder = AssessmentRunLock.Create(Path.GetDirectoryName(file)!);
        Assert.True(holder.TryAcquire());
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hook = AssessmentRunLock.WaitAttemptHook.Set(() => waiting.TrySetResult());
        var reader = Task.Run(() => AssessmentRunLock.AcquireForFile(file));

        await Wait.Bound(waiting.Task, "the reader attempted the held lock and began waiting");
        Assert.False(reader.IsCompleted, "the reader waits instead of refusing");
        holder.Release();

        using var acquired = await Wait.Bound(reader, "the reader acquired the lock after release");
        Assert.NotNull(acquired);
    }

    [Fact]
    public async Task CancellationEndsTheWait()
    {
        var file = RunFile("cancel");
        using var holder = AssessmentRunLock.Create(Path.GetDirectoryName(file)!);
        Assert.True(holder.TryAcquire());
        using var cancel = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hook = AssessmentRunLock.WaitAttemptHook.Set(() => waiting.TrySetResult());
        var reader = Task.Run(() => AssessmentRunLock.AcquireForFile(file, cancel.Token));

        await Wait.Bound(waiting.Task, "the reader attempted the held lock and began waiting");
        Assert.False(reader.IsCompleted);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Wait.Bound(reader, "the reader ended on cancellation"));
        holder.Release();
        using var after = AssessmentRunLock.AcquireForFile(file);
        Assert.NotNull(after);
    }

    [RequiresNonWindowsFact]
    public void AReleasedLeaseLeavesNoLockFileInTheTemporaryFolder()
    {
        var directory = Path.GetDirectoryName(RunFile("cleanup"))!;
        var lockFile = MachineScope.GetLockPath(MachineScope.LockName(LockKind.AssessmentRun, directory), machineWide: true);

        using (var lease = AssessmentRunLock.Create(directory))
        {
            Assert.True(lease.TryAcquire());
            Assert.True(File.Exists(lockFile));
        }

        Assert.False(File.Exists(lockFile));
    }
}
