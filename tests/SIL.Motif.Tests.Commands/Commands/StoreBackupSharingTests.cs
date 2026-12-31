using System.Globalization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Skips unless the build output's disk can clone a file's blocks.</summary>
public sealed class SharingDiskFactAttribute : FactAttribute
{
    public SharingDiskFactAttribute()
    {
        var probe = Path.Combine(AppContext.BaseDirectory, "share-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllBytes(probe, new byte[8192]);
            if (!HostPlatform.IsLinux || !ScratchCopies.CanShare(probe, AppContext.BaseDirectory))
                Skip = "The build output's file system does not share file blocks.";
        }
        finally { File.Delete(probe); }
    }
}

/// <summary>
/// A store backup clones the store's blocks only while it holds the store and its write lock with an empty log, and
/// otherwise copies page by page, so either way the backup is one consistent store.
/// </summary>
public sealed class StoreBackupSharingTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-backup-share-");
    private int _clones;

    public StoreBackupSharingTests() => Create(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Store => Path.Combine(_root, "Koro.motif.db");

    private string Backup => Path.Combine(_root, "copy.sqlite");

    [Fact]
    public async Task AWriterWaitsWhileTheStoreIsClonedAndThenGoesOn()
    {
        Add(Store, 2);
        Task? writer = null;
        using var clone = Cloning();
        using var held = MotifSqliteStore.StepHook.Set(step =>
        {
            if (step != "backup-held") return;
            Assert.Equal(5, Assert.Throws<SqliteException>(() => Add(Store, 1, timeoutMilliseconds: 0)).SqliteErrorCode);
            writer = Task.Run(() => Add(Store, 2, timeoutMilliseconds: 30_000));
        });

        MotifDatabase.BackUpExisting(Store, Backup);

        await Wait.Bound(writer!, "the writer that met the backup's lock to finish");
        Assert.Equal(1, _clones);
        Assert.Equal(2, Count(Backup));
        Assert.Equal(4, Count(Store));
        AssertOneSoundFile(Backup);
    }

    [Fact]
    public async Task BackupsTakenWhileAnotherConnectionKeepsWritingAreSoundAndWholeTransactions()
    {
        Add(Store, 2);
        using var stop = new CancellationTokenSource();
        var writer = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested && Count(Store) < 2_000) Add(Store, 2, timeoutMilliseconds: 30_000);
        });
        using var clone = Cloning();
        try
        {
            for (var n = 0; n < 8; n++)
            {
                var copy = Path.Combine(_root, $"busy-{n}.sqlite");
                var before = Count(Store);
                MotifDatabase.BackUpExisting(Store, copy);
                Assert.InRange(Count(copy), before, Count(Store));
                Assert.Equal(0, Count(copy) % 2);
                AssertOneSoundFile(copy);
            }
        }
        finally
        {
            stop.Cancel();
            await Wait.Bound(writer, "the continuous writer to stop");
        }
    }

    [Fact]
    public void ACommitBetweenTheCheckpointAndTheLockIsCopiedByPage()
    {
        using var keeper = Open(Store);
        using var clone = Cloning();
        using var between = MotifSqliteStore.StepHook.Set(step =>
        {
            if (step == "backup-checkpointed") Execute(keeper, "INSERT INTO marker VALUES (1), (2);");
        });

        MotifDatabase.BackUpExisting(Store, Backup);

        Assert.Equal(0, _clones);
        Assert.Equal(2, Count(Backup));
        AssertOneSoundFile(Backup);
    }

    [Fact]
    public void ALogThatDoesNotFoldIsCopiedByPage()
    {
        using var reader = Open(Store);
        Execute(reader, "BEGIN;");
        Assert.Equal(0, Scalar(reader, "SELECT COUNT(*) FROM marker;"));
        Add(Store, 2);
        using var clone = Cloning();

        MotifDatabase.BackUpExisting(Store, Backup);

        Assert.Equal(0, _clones);
        Assert.Equal(2, Count(Backup));
        AssertOneSoundFile(Backup);
    }

    [Fact]
    public void AStoreAnotherMotifProcessHasOpenIsCopiedByPage()
    {
        Add(Store, 2);
        using var open = new FileStream(Store + ".use.lock", FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var clone = Cloning();

        MotifDatabase.BackUpExisting(Store, Backup);

        Assert.Equal(0, _clones);
        Assert.Equal(2, Count(Backup));
    }

    [Fact]
    public void ADiskThatRefusesTheCloneIsCopiedByPage()
    {
        Add(Store, 2);
        using var refused = TestPoints.StoreClone.Set((_, _) => false);

        MotifDatabase.BackUpExisting(Store, Backup);

        Assert.Equal(2, Count(Backup));
        AssertOneSoundFile(Backup);
    }

    [Fact]
    public void ABackupThatDiesAfterTheCheckpointLeavesTheStoreWholeAndFree()
    {
        Add(Store, 2);
        using var clone = Cloning();
        using (MotifSqliteStore.StepHook.Set(step =>
        {
            if (step == "backup-held") throw new InvalidOperationException("died");
        }))
            Assert.Throws<InvalidOperationException>(() => MotifDatabase.BackUpExisting(Store, Backup));

        Assert.False(File.Exists(Backup));
        Add(Store, 2, timeoutMilliseconds: 0);
        Assert.Equal(4, Count(Store));
        MotifDatabase.BackUpExisting(Store, Backup);
        Assert.Equal(4, Count(Backup));
    }

    [Fact]
    public async Task ASecondBackupDuringTheHoldWaitsForItInsteadOfBeingRefused()
    {
        Add(Store, 2);
        using var waiting = new ManualResetEventSlim();
        Task? second = null;
        using var clone = Cloning();
        using var held = MotifSqliteStore.StepHook.Set(step =>
        {
            if (step == "read-lease-waiting") waiting.Set();
            if (step != "backup-held" || second is not null) return;
            second = Task.Run(() => MotifDatabase.BackUpExisting(Store, Path.Combine(_root, "second.sqlite")));
            _ = second.ContinueWith(_ => waiting.Set(), TaskScheduler.Default);
            Wait.Bound(waiting, "the second backup to meet the hold");
        });

        MotifDatabase.BackUpExisting(Store, Backup);

        await Wait.Bound(second!, "the second backup to finish");
        Assert.Equal(2, Count(Path.Combine(_root, "second.sqlite")));
    }

    [RequiresUnixFact]
    public void AClonedBackupIsCreatedNoMoreWritableThanAPageCopy() =>
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            MotifDatabase.CloneOutput().UnixCreateMode);

    [SharingDiskFact]
    public void ABackupOfAnUnchangedStoreSharesItsBlocks()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "backup-share-" + Guid.NewGuid().ToString("N"));
        try
        {
            Create(root);
            var store = Path.Combine(root, "Koro.motif.db");
            using (var connection = Open(store))
                Execute(connection, "CREATE TABLE bulk (value BLOB); INSERT INTO bulk VALUES (randomblob(4194304));");
            var before = BytesWrittenByThisThread();

            var result = StoreBackupCommand.Backup(
                new StoreBackupRequest(Path.Combine(root, "Koro.fwdata"), Path.Combine(root, "b")), TestActors.Person);

            var written = BytesWrittenByThisThread() - before;
            Assert.True(result.Succeeded, result.Refusal?.Message);
            Assert.InRange(written, 0, 1024 * 1024);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private IDisposable Cloning() => TestPoints.StoreClone.Set((source, destination) =>
    {
        _clones++;
        File.Copy(source, destination);
        return true;
    });

    private static void Create(string root)
    {
        Directory.CreateDirectory(root);
        var project = Path.Combine(root, "Koro.fwdata");
        File.WriteAllText(project, "<languageproject />");
        Assert.True(ProjectStoreCommand.Run(project, MotifProductVersion.CurrentText,
            (_, _) => CommandOutcome<string>.Success("created")).Succeeded);
        using var connection = Open(Path.Combine(root, "Koro.motif.db"));
        Execute(connection, "CREATE TABLE marker (value INTEGER);");
    }

    private static long BytesWrittenByThisThread() => long.Parse(File.ReadLines("/proc/thread-self/io")
        .Single(line => line.StartsWith("write_bytes:", StringComparison.Ordinal)).Split(' ')[1],
        CultureInfo.InvariantCulture);

    private static SqliteConnection Open(string path, int timeoutMilliseconds = 30_000)
    {
        var connection = new SqliteConnection("Data Source=" + path + ";Pooling=False");
        connection.Open();
        Execute(connection, $"PRAGMA busy_timeout = {timeoutMilliseconds};");
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        // The provider retries a busy store for this long on top of SQLite's own wait.
        command.CommandTimeout = 1;
        command.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void Add(string path, int rows, int timeoutMilliseconds = 30_000)
    {
        using var connection = Open(path, timeoutMilliseconds);
        Execute(connection, "INSERT INTO marker VALUES " + string.Join(", ", Enumerable.Repeat("(1)", rows)) + ";");
    }

    private static long Count(string path)
    {
        using var connection = Open(path);
        return Scalar(connection, "SELECT COUNT(*) FROM marker;");
    }

    private static void AssertOneSoundFile(string path)
    {
        Assert.False(File.Exists(path + "-wal"));
        using var connection = new SqliteConnection("Data Source=" + path + ";Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        Assert.Equal("ok", command.ExecuteScalar());
    }
}
