using SIL.Motif.Host;
using Microsoft.Data.Sqlite;

namespace SIL.Motif.Host.Store;

/// <summary>
/// The one owner of a store file's connection string, pool and on-disk removal. Pools are process-wide and keyed by
/// connection string, so clearing one store's pool must never go through a call that empties every store's.
/// </summary>
internal static class StoreFiles
{
    private static readonly object PoolOwnersGate = new();
    private static readonly Dictionary<string, int> PoolOwnerCounts = new(StringComparer.Ordinal);

    internal static string ConnectionString(string path, bool pooled, bool readOnly = false) => new SqliteConnectionStringBuilder
    {
        // Opening the main file through a URI enables read-only URI ATTACH elsewhere in this process.
        DataSource = new Uri(path).AbsoluteUri,
        Pooling = pooled,
        Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate
    }.ToString();

    internal static string PoolKey(string path, bool readOnly) => ConnectionString(path, pooled: true, readOnly: readOnly);

    /// <summary>
    /// Drops the pooled connections to one path, so the file can be replaced or deleted. It covers both the pooled form
    /// the store opens with and the plain form a bare connection to the same file pools under.
    /// </summary>
    internal static void Quiesce(string path)
    {
        var full = MachineScope.FullPath(path);
        ClearPool(ConnectionString(full, pooled: true));
        ClearPool(ConnectionString(full, pooled: true, readOnly: true));
        ClearPool(new SqliteConnectionStringBuilder { DataSource = full }.ToString());
    }

    internal static void DeleteWithSidecars(string file)
    {
        foreach (var suffix in new[] { "-wal", "-shm", "-journal", "" })
            if (File.Exists(file + suffix)) File.Delete(file + suffix);
    }

    /// <summary>Removes the log and journal a main file that is gone left behind, so a new file there never replays them.</summary>
    internal static void DeleteOrphanSidecars(string file)
    {
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            if (File.Exists(file + suffix)) File.Delete(file + suffix);
    }

    internal static void RegisterPoolOwner(string poolKey)
    {
        lock (PoolOwnersGate)
        {
            PoolOwnerCounts.TryGetValue(poolKey, out var count);
            PoolOwnerCounts[poolKey] = count + 1;
        }
    }

    internal static void ReleasePoolOwner(string poolKey)
    {
        lock (PoolOwnersGate)
        {
            if (!PoolOwnerCounts.TryGetValue(poolKey, out var count))
                throw new InvalidOperationException("A pooled Motif store has no registered owner.");
            if (count > 1)
            {
                PoolOwnerCounts[poolKey] = count - 1;
                return;
            }

            try
            {
                // Clear the pool before releasing the last owner's use lease.
                ClearPool(poolKey);
            }
            finally
            {
                PoolOwnerCounts.Remove(poolKey);
            }
        }
    }

    private static void ClearPool(string connectionString)
    {
        using var pooled = new MotifSqliteConnection(connectionString);
        SqliteConnection.ClearPool(pooled);
    }
}
