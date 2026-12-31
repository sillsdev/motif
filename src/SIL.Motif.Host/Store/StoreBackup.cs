using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using Microsoft.Data.Sqlite;

namespace SIL.Motif.Host.Store;

/// <summary>What a store file holds, read without opening it for use.</summary>
/// <param name="SchemaVersion">The store's schema generation, from SQLite's <c>user_version</c>.</param>
public sealed record StoreFileFacts(int SchemaVersion);

public sealed partial class MotifDatabase
{
    /// <summary>
    /// Copies the store at <paramref name="path"/> to <paramref name="destination"/>, so the copy is one consistent
    /// snapshot while other Motif processes read or write the store.
    /// </summary>
    /// <remarks>
    /// Where no Motif process has the store open and the disk can share blocks, the store is held for a moment, its log is
    /// folded in and its blocks are cloned, which writes almost nothing. Otherwise SQLite's online backup copies it page
    /// by page under a shared use lease, the same one every reader holds, so it runs beside readers and writers and is
    /// turned away while a process is resetting, relocating or restoring the store, or for the moment another backup holds it. Either copy is in rollback journal
    /// mode, so it is one file with no <c>-wal</c> or <c>-shm</c> beside it.
    /// </remarks>
    /// <param name="path">The existing Motif store.</param>
    /// <param name="destination">The file to create; it must not exist.</param>
    /// <returns>The copied store's schema version.</returns>
    /// <exception cref="MotifStoreLockException">Another Motif process holds the store exclusively.</exception>
    /// <exception cref="FileNotFoundException">The store, or its lease file, is absent.</exception>
    /// <exception cref="InvalidDataException">The file is not a Motif store, or is corrupt.</exception>
    /// <exception cref="IOException">SQLite could not read the store, as when it stays locked past the busy timeout.</exception>
    public static StoreFileFacts BackUpExisting(string path, string destination)
    {
        var fullPath = MachineScope.FullPath(path);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("The Motif database does not exist.", fullPath);
        if (TryShareHeld(fullPath, destination) is { } shared) return shared;
        using var lease = MotifSqliteStore.AcquireExistingReadLease(fullPath);
        return CopyOnline(fullPath, destination);
    }

    // Null, with no copy left, when the blocks cannot be shared safely.
    private static StoreFileFacts? TryShareHeld(string fullPath, string destination)
    {
        var clone = TestPoints.StoreClone.Value;
        // A store without a lease file was never opened by Motif; the page copy reports that as it always has.
        if ((clone is null && !HostPlatform.IsLinux) || !File.Exists(fullPath + ".use.lock")) return null;
        // A clone that fails removes what it made, so it must not start over a file that was already there.
        if (File.Exists(destination)) return null;
        StoreFileFacts? facts;
        try
        {
            // The exclusive lease also means this process has no other connection whose file locks a clone could drop.
            facts = MotifSqliteStore.WithExclusiveFiles(fullPath, TimeSpan.Zero,
                () => CloneUnderWriteLock(fullPath, destination, clone ?? TryCloneFile));
        }
        catch (Exception exception) when (exception is MotifStoreLockException or SqliteException or IOException
            or UnauthorizedAccessException)
        {
            return null;
        }
        if (facts is null) return null;
        try
        {
            using var target = OpenForWriting(destination);
            KeepInOneFile(target);
        }
        catch (SqliteException exception)
        {
            throw new IOException("The store's copy could not be finished.", exception);
        }
        return facts;
    }

    private static StoreFileFacts? CloneUnderWriteLock(string fullPath, string destination,
        Func<string, string, bool> clone)
    {
        using var connection = OpenForWriting(fullPath);
        SqliteConnections.SetBusyTimeout(connection, SqliteConnections.ShortBusyTimeoutMilliseconds);
        var facts = Inspect(connection);
        if (!TryFoldLog(connection)) return null;
        MotifSqliteStore.Step("backup-checkpointed");
        // Held until the clone is made: nothing can then commit, and so nothing can checkpoint into the main file.
        using var writeLock = connection.BeginTransaction(deferred: false);
        // A process that holds no lease can have committed between the checkpoint and the lock.
        if (new FileInfo(fullPath + "-wal") is { Exists: true, Length: > 0 }) return null;
        var made = false;
        try
        {
            MotifSqliteStore.Step("backup-held");
            made = clone(fullPath, destination);
            return made ? facts : null;
        }
        finally
        {
            if (!made) File.Delete(destination);
        }
    }

    // The mode SQLite gives the page copy; the default would leave the store's copy group-writable.
    internal static FileStreamOptions CloneOutput()
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!HostPlatform.IsWindows)
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead |
                UnixFileMode.OtherRead;
        return options;
    }

    private static bool TryCloneFile(string source, string destination)
    {
        using var input = LinkedFiles.OpenRead(source, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(destination, CloneOutput());
        return NativeFiles.TryShareBlocks(input.SafeFileHandle, output.SafeFileHandle);
    }

    private static MotifSqliteConnection OpenForWriting(string path)
    {
        var connection = new MotifSqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 1,
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    // A copy keeps the source's WAL header; this leaves one self-contained file.
    private static void KeepInOneFile(SqliteConnection copy)
    {
        using var command = copy.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = DELETE;";
        command.ExecuteNonQuery();
    }

    // Columns of the checkpoint: busy, log frames, checkpointed frames; the last two are -1 outside WAL mode.
    private static bool TryFoldLog(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        using var reader = command.ExecuteReader();
        return !reader.Read() || (reader.GetInt64(0) == 0 && reader.GetInt64(1) <= 0);
    }

    /// <summary>
    /// Copies the store like <see cref="BackUpExisting"/> for a caller that already holds it exclusively, which the
    /// shared lease <see cref="BackUpExisting"/> takes would turn away.
    /// </summary>
    /// <param name="path">The existing Motif store.</param>
    /// <param name="destination">The file to create; it must not exist.</param>
    /// <returns>The copied store's schema version.</returns>
    /// <exception cref="FileNotFoundException">The store is absent.</exception>
    /// <exception cref="InvalidDataException">The file is not a Motif store, or is corrupt.</exception>
    /// <exception cref="IOException">SQLite could not read the store.</exception>
    public static StoreFileFacts BackUpHeldExclusively(string path, string destination)
    {
        var fullPath = MachineScope.FullPath(path);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("The Motif database does not exist.", fullPath);
        return CopyOnline(fullPath, destination);
    }

    /// <summary>Reads a store file's application id and schema, refusing a file that is not a Motif store.</summary>
    /// <exception cref="InvalidDataException">The file is not a Motif store, or is corrupt.</exception>
    public static StoreFileFacts ReadStoreFileFacts(string path)
    {
        try
        {
            using var connection = OpenReadOnlyUnpooled(MachineScope.FullPath(path));
            return Inspect(connection);
        }
        catch (SqliteException exception) when (SqliteConnections.IsCorruption(exception))
        {
            throw new InvalidDataException("The file is corrupt or is not a Motif database.", exception);
        }
        catch (SqliteException exception)
        {
            throw new IOException("The Motif database is unavailable.", exception);
        }
    }

    private static StoreFileFacts CopyOnline(string fullPath, string destination)
    {
        try
        {
            using var source = OpenReadOnlyUnpooled(fullPath);
            var facts = Inspect(source);
            using (var target = new MotifSqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = destination, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false,
            }.ToString()))
            {
                target.Open();
                source.BackupDatabase(target);
                KeepInOneFile(target);
            }
            return facts;
        }
        catch (SqliteException exception) when (SqliteConnections.IsCorruption(exception))
        {
            throw new InvalidDataException("The Motif database is corrupt or is not a database.", exception);
        }
        catch (SqliteException exception)
        {
            throw new IOException("The Motif database is unavailable.", exception);
        }
    }

    /// <summary>
    /// Folds the store's WAL into the main file and empties it, for a caller that holds the store exclusively, so the main
    /// file alone holds every committed transaction. A hot rollback journal is recovered by opening the store.
    /// </summary>
    /// <exception cref="IOException">The checkpoint could not finish (the store stayed busy, or log frames were left).</exception>
    /// <exception cref="InvalidDataException">The file is not a readable Motif store.</exception>
    public static void CheckpointHeldExclusively(string path)
    {
        var fullPath = MachineScope.FullPath(path);
        try
        {
            using var connection = new MotifSqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = fullPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 30,
            }.ToString());
            connection.Open();
            Inspect(connection);
            if (!TryFoldLog(connection))
                throw new IOException("The store's write-ahead log could not be fully checkpointed.");
        }
        catch (SqliteException exception) when (SqliteConnections.IsCorruption(exception))
        {
            throw new InvalidDataException("The Motif database is corrupt or is not a database.", exception);
        }
        catch (SqliteException exception)
        {
            throw new IOException("The Motif database is unavailable.", exception);
        }
    }

    private static SqliteConnection OpenReadOnlyUnpooled(string fullPath)
    {
        var shortTimeout = MotifSqliteStore.HasShortTestTimeout(fullPath);
        var connection = new MotifSqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = fullPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = shortTimeout ? 1 : 30,
        }.ToString());
        try
        {
            connection.Open();
            if (shortTimeout) SqliteConnections.SetBusyTimeout(connection, SqliteConnections.ShortBusyTimeoutMilliseconds);
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static StoreFileFacts Inspect(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA application_id;";
        if (Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != MotifSchema.ApplicationId)
            throw new InvalidDataException("The file is not a Motif project database.");
        command.CommandText = "PRAGMA user_version;";
        var schema = Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        if (schema < 1) throw new InvalidDataException("The Motif project database has not been initialized.");
        return new StoreFileFacts(schema);
    }

    /// <summary>
    /// Runs <paramref name="act"/> while no other Motif process has the store open: under the creation lock and an
    /// exclusive use lease, without opening the store itself. The store file need not exist.
    /// </summary>
    /// <exception cref="MotifStoreLockException">Another Motif process holds the store open.</exception>
    public static T WithExclusiveStoreFiles<T>(string path, TimeSpan? ownershipPatience, Func<T> act)
    {
        ArgumentNullException.ThrowIfNull(act);
        return MotifSqliteStore.WithExclusiveFiles(path, ownershipPatience, act);
    }
}
