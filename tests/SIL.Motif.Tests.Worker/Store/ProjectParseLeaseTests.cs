using System.Threading.Tasks;
using System.Diagnostics;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Store;

public sealed class ProjectParseLeaseTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-parse-lease-" + Guid.NewGuid().ToString("N"));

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

    [Trait("QuarantineOffLinux", "#1018")]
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
        var enqueuer = ProjectParseLease.TryAcquire(database)!;
        Assert.Null(ProjectParseLease.TryAcquire(database));
        // A dedicated thread, so a saturated thread pool cannot delay the hand-off past the worker's patience.
        var release = Task.Factory.StartNew(() => { Thread.Sleep(300); enqueuer.Release(); }, TaskCreationOptions.LongRunning);
        using var worker = ProjectParseLease.TryAcquireWithin(database, TimeSpan.FromSeconds(60));
        await release;
        Assert.NotNull(worker);
    }

    [Fact]
    public void WaitingForTheLeaseIsBoundedWhenTheHolderStaysPut()
    {
        using var database = Open();
        using var holder = ProjectParseLease.TryAcquire(database)!;
        Assert.Null(ProjectParseLease.TryAcquireWithin(database, TimeSpan.FromMilliseconds(200)));
    }

    [Fact]

    [Trait("QuarantineOffLinux", "#1018")]
    public void ASymlinkedAncestorGivesTheSameLock()
    {
        if (OperatingSystem.IsWindows()) return;
        using var database = Open();
        var alias = Path.Combine(Path.GetTempPath(), "motif-lease-alias-" + Guid.NewGuid().ToString("N"));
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

    [Fact]

    [Trait("QuarantineOffLinux", "#1018")]
    public void ACrashedHoldersLeaseDoesNotBlockTheNextParse()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var database = Open();
        var lockPath = SIL.Motif.Host.PanGloss.UnixFileLock.GetLockPath(ProjectParseLease.LockName(database.OpenConnection().DataSource), true);
        var start = new ProcessStartInfo("bash")
        {
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("exec 9>\"$0\"; flock -n 9 || exit 3; echo held; exec sleep 600");
        start.ArgumentList.Add(lockPath);
        using var holder = Process.Start(start)!;
        try
        {
            Assert.Equal("held", holder.StandardOutput.ReadLine());
            Assert.Null(ProjectParseLease.TryAcquire(database));
            holder.Kill();
            holder.WaitForExit();
            using var recovered = ProjectParseLease.TryAcquire(database);
            Assert.NotNull(recovered);
        }
        finally
        {
            if (!holder.HasExited) holder.Kill();
        }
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
