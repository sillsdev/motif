using SIL.Motif.Host;
using System.Globalization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

/// <summary>Rewrites a project store to give back free pages, when that is worth its disk and time.</summary>
public static class StoreCompaction
{
    /// <summary>The free bytes inside the file below which a full rewrite is not worth its disk and time.</summary>
    public const long MinimumFreeBytes = 16L * 1024 * 1024;

    /// <summary>Compacts the store while this process holds the project's parse lease; false when it was skipped.</summary>
    /// <remarks>
    /// Write-ahead mode writes the new copy through the log, so the check asks for two copies of the used pages.
    /// </remarks>
    public static bool CompactWhenWorthwhile(MotifDatabase database, ProjectParseLease lease)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(lease);
        using var connection = database.OpenConnection();
        return CompactWhenWorthwhile(connection, database.FullPath);
    }

    /// <summary>Compacts the store behind an open connection; the caller holds the project's parse lease.</summary>
    internal static bool CompactWhenWorthwhile(SqliteConnection connection, string path)
    {
        try
        {
            long free;
            long size;
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT freelist_count * page_size, page_count * page_size FROM pragma_freelist_count, pragma_page_size, pragma_page_count;";
                using var reader = command.ExecuteReader();
                if (!reader.Read()) return false;
                free = reader.GetInt64(0);
                size = reader.GetInt64(1);
            }
            if (free < MinimumFreeBytes || free * 4 < size) return false;
            var used = size - free;
            var copies = Journal(connection).Equals("wal", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
            var root = Path.GetPathRoot(MachineScope.FullPath(path));
            if (root is null || new DriveInfo(root).AvailableFreeSpace < used * copies + MinimumFreeBytes) return false;
            using var noWait = SqliteConnections.TemporaryBusyTimeout(connection, SqliteConnections.NoWaitBusyTimeoutMilliseconds);
            // VACUUM builds a copy of the whole database, which must not be held in memory.
            using var onDisk = MotifSqliteConnection.UseTemporaryFiles(connection);
            // Run directly so Microsoft.Data.Sqlite does not retry SQLITE_BUSY for its 30 s CommandTimeout.
            var rc = SQLitePCL.raw.sqlite3_exec(connection.Handle!, "PRAGMA auto_vacuum = INCREMENTAL; VACUUM;", null, null, out var error);
            if (rc == SQLitePCL.raw.SQLITE_OK) return true;
            var failure = new SqliteException(error ?? "SQLite compaction failed.", rc & 0xFF, rc);
            if (IsBusyOrFull(failure)) return false;
            throw failure;
        }
        catch (SqliteException exception) when (IsBusyOrFull(exception))
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Best-effort non-blocking WAL truncate checkpoint and incremental vacuum (when enabled), returning false if
    /// another connection holds a lock rather than failing the caller.
    /// </summary>
    internal static bool TryCheckpointAndIncrementalVacuum(MotifDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        try
        {
            using var connection = database.OpenConnection();
            return TryCheckpointAndIncrementalVacuum(connection);
        }
        catch (SqliteException exception) when (IsBusyOrFull(exception))
        {
            return false;
        }
    }

    internal static bool TryCheckpointAndIncrementalVacuum(SqliteConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        try
        {
            using (SqliteConnections.TemporaryBusyTimeout(connection, SqliteConnections.NoWaitBusyTimeoutMilliseconds))
            {
                var first = TryCheckpoint(connection);
                var vacuumed = true;
                if (first && IsIncrementalVacuum(connection) && FreelistCount(connection) > 0)
                {
                    try
                    {
                        using var vacuum = connection.CreateCommand();
                        vacuum.CommandText = "PRAGMA incremental_vacuum;";
                        vacuum.ExecuteNonQuery();
                    }
                    catch (SqliteException exception) when (IsBusyOrFull(exception))
                    {
                        vacuumed = false;
                    }
                }
                var last = TryCheckpoint(connection);
                return first && vacuumed && last;
            }
        }
        catch (SqliteException exception) when (IsBusyOrFull(exception))
        {
            return false;
        }
    }

    internal static bool TryCheckpoint(SqliteConnection connection)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            using var reader = command.ExecuteReader();
            return reader.Read() && reader.GetInt64(0) == 0;
        }
        catch (SqliteException exception) when (IsBusyOrFull(exception))
        {
            return false;
        }
    }

    private static bool IsBusyOrFull(SqliteException exception) => SqliteConnections.IsBusy(exception) || exception.SqliteErrorCode == 13;

    private static bool IsIncrementalVacuum(SqliteConnection connection) => PragmaInt(connection, "auto_vacuum") == 2;
    private static long FreelistCount(SqliteConnection connection) => PragmaInt(connection, "freelist_count");

    private static long PragmaInt(SqliteConnection connection, string name)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {name};";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static string Journal(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode;";
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? "";
    }
}
