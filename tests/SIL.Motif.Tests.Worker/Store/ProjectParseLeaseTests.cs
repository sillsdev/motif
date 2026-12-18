using SIL.Motif.Host;
using System.Threading.Tasks;
using System.Diagnostics;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Store;

public sealed class ProjectParseLeaseTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-parse-lease-");

    [Fact]
    public void IndependentConnectionsAdmitOnlyOneOwnerAndReleaseOnDispose()
    {
        using var first = Open();
        using var second = Open();
        using (var lease = ProjectParseLease.TryAcquire(first))
        {
            Assert.NotNull(lease);
            Assert.Null(ProjectParseLease.TryAcquire(second));
        }
        using var next = ProjectParseLease.TryAcquire(second);
        Assert.NotNull(next);
    }

    [Fact]
    public void TakingTheLeaseDoesNotWriteTheStore()
    {
        using var database = Open();
        var before = ReadShared(database.FullPath);
        using (var lease = ProjectParseLease.TryAcquire(database)) Assert.NotNull(lease);
        Assert.Equal(before, ReadShared(database.FullPath));
    }

    [Fact]
    public void ALeaseCanBeTakenOnAStoreOpenedReadOnly()
    {
        Open().Dispose();
        using var readOnly = MotifDatabase.OpenExistingReadOnly(Path.Combine(_root, "project.motif.db"),
            new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project"));
        using var lease = ProjectParseLease.TryAcquire(readOnly);
        Assert.NotNull(lease);
    }

    [Fact]
    public void ReleasingEarlyFreesTheStoreAndDisposeAfterwardsDoesNothing()
    {
        using var database = Open();
        var lease = ProjectParseLease.TryAcquire(database)!;
        lease.Release();
        using var next = ProjectParseLease.TryAcquire(database);
        Assert.NotNull(next);
        lease.Dispose();
        Assert.Null(ProjectParseLease.TryAcquire(database));
    }

    [Fact]
    public async Task AWorkerClaimingBetweenCommitAndReleaseWaitsForTheHandoff()
    {
        using var database = Open();
        using var enqueuer = ProjectParseLease.TryAcquire(database)!;
        Assert.Null(ProjectParseLease.TryAcquire(database));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hook = ProjectParseLease.WaitAttemptHook.Set(() => waiting.TrySetResult());
        var workerTask = Task.Run(() => ProjectParseLease.TryAcquireWithin(database, TimeSpan.FromSeconds(60)));
        await Wait.Bound(waiting.Task, "the worker attempted the held parse lease and began waiting");
        Assert.False(workerTask.IsCompleted);
        enqueuer.Release();
        using var worker = await Wait.Bound(workerTask, "the worker acquired the parse lease after handoff");
        Assert.NotNull(worker);
    }

    [Fact]
    public void WaitingForTheLeaseIsBoundedWhenTheHolderStaysPut()
    {
        using var database = Open();
        using var holder = ProjectParseLease.TryAcquire(database)!;
        Assert.Null(ProjectParseLease.TryAcquireWithin(database, TimeSpan.FromMilliseconds(200)));
    }

    [RequiresNonWindowsFact]
    public void ASymlinkedAncestorGivesTheSameLock()
    {
        using var database = Open();
        var alias = MachineScope.UniqueScratch("motif-lease-alias-");
        Directory.CreateSymbolicLink(alias, _root);
        try
        {
            using var held = ProjectParseLease.TryAcquire(database)!;
            using var viaAlias = MotifDatabase.OpenOwned(Path.Combine(alias, "project.motif.db"),
                new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project"), MotifSchema.CurrentSchema, new Version(1, 0));
            Assert.Null(ProjectParseLease.TryAcquire(viaAlias));
        }
        finally { File.Delete(alias); }
    }

    [RequiresLinuxFact]
    public void ACrashedHoldersLeaseDoesNotBlockTheNextParse()
    {
        using var database = Open();
        var lockPath = SIL.Motif.Host.PanGloss.UnixFileLock.GetLockPath(MachineScope.LockName(LockKind.ParseLease, database.OpenConnection().DataSource), true);
        var readyFile = lockPath + ".ready";
        var start = new ProcessStartInfo("bash")
        {
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("exec 9>\"$0\"; flock -n 9 || exit 3; : > \"$1\"; exec sleep 600");
        start.ArgumentList.Add(lockPath);
        start.ArgumentList.Add(readyFile);
        using var holder = TestChildren.Start(start);
        Assert.True(Wait.For(() => File.Exists(readyFile), Wait.Scaled(TimeSpan.FromSeconds(30))), "The holder never took the lease lock.");
        Assert.Null(ProjectParseLease.TryAcquire(database));
        holder.Stop();
        using var recovered = ProjectParseLease.TryAcquire(database);
        Assert.NotNull(recovered);
    }

    [Fact]
    public void DifferentProjectStoresCanHoldParseLeasesAtTheSameTime()
    {
        using var first = Open("first");
        using var second = Open("second");

        using var firstLease = ProjectParseLease.TryAcquire(first);
        using var secondLease = ProjectParseLease.TryAcquire(second);

        Assert.NotNull(firstLease);
        Assert.NotNull(secondLease);
    }

    [RequiresSymbolicLinkFact]
    public void AStoreOpenedThroughADirectoryAliasKeepsItsLeaseForPublication()
    {
        Directory.CreateDirectory(_root);
        var target = Path.Combine(_root, "target");
        Directory.CreateDirectory(target);
        var alias = Path.Combine(_root, "alias");
        Directory.CreateSymbolicLink(alias, target);
        using var database = MotifDatabase.OpenOwned(Path.Combine(alias, "project.motif.db"),
            new ProjectLocator(Path.Combine(target, "project.fwdata"), "project"),
            MotifSchema.CurrentSchema, new Version(1, 0));
        using var lease = ProjectParseLease.TryAcquire(database)!;
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        lease.EnsureHeld(connection);
        lease.Release();
        Assert.Throws<ObjectDisposedException>(() => lease.EnsureHeld(connection));
        transaction.Commit();
    }

    [Fact]
    public void PublicationIntoAnotherStoreIsRefused()
    {
        using var first = Open("first");
        using var second = Open("second");
        using var lease = ProjectParseLease.TryAcquire(first)!;
        using var connection = second.OpenConnection();
        using var transaction = connection.BeginTransaction();
        Assert.Throws<InvalidOperationException>(() => lease.EnsureHeld(connection));
    }

    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private MotifDatabase Open(string name = "project")
    {
        Directory.CreateDirectory(_root);
        return MotifDatabase.OpenOwned(Path.Combine(_root, name + ".motif.db"),
            new ProjectLocator(Path.Combine(_root, name + ".fwdata"), name), MotifSchema.CurrentSchema, new Version(1, 0));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
