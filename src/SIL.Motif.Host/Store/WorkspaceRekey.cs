using System.Globalization;
using Microsoft.Data.Sqlite;

namespace SIL.Motif.Host.Store;

/// <summary>
/// Moves every per-workspace row of a store from one workspace key to another. A workspace key is derived from the project
/// path, so a store pointed at a new path must carry its rows to the key the new path derives.
/// </summary>
public static class WorkspaceRekey
{
    /// <summary>The distinct workspace keys the store's rows sit under.</summary>
    public static IReadOnlyList<string> KeysIn(SqliteConnection connection, SqliteTransaction transaction)
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var table in TablesWithKey(connection, transaction))
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT DISTINCT ProjectKey FROM \"{table}\";";
            using var reader = command.ExecuteReader();
            while (reader.Read()) if (!reader.IsDBNull(0)) keys.Add(reader.GetString(0));
        }
        return [.. keys];
    }

    /// <summary>
    /// Moves the rows under <paramref name="oldKey"/> to <paramref name="newKey"/> in the caller's transaction, and returns
    /// how many it moved; a row already under <paramref name="newKey"/> throws and nothing moves.
    /// </summary>
    public static int Rekey(SqliteConnection connection, SqliteTransaction transaction, string oldKey, string newKey)
    {
        if (string.Equals(oldKey, newKey, StringComparison.Ordinal)) return 0;
        var tables = TablesWithKey(connection, transaction);
        if (tables.Any(table => Count(connection, transaction, table, newKey) > 0))
            throw new NewKeyHoldsRowsException();
        // Children name the Baselines row they belong to, so every table moves before the keys are checked.
        using (var defer = connection.CreateCommand())
        {
            defer.Transaction = transaction;
            defer.CommandText = "PRAGMA defer_foreign_keys = ON;";
            defer.ExecuteNonQuery();
        }
        var moved = 0;
        foreach (var table in tables)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"UPDATE \"{table}\" SET ProjectKey = $new WHERE ProjectKey = $old;";
            command.Parameters.AddWithValue("$new", newKey);
            command.Parameters.AddWithValue("$old", oldKey);
            moved += command.ExecuteNonQuery();
        }
        return moved;
    }

    /// <summary>
    /// Adopts the rows of a store whose rows all sit under one other key and none under <paramref name="ownKey"/>, so a store
    /// relocated before rows followed it still finds its Baseline. Anything else is left alone rather than guessed at.
    /// </summary>
    /// <returns>The key the rows were adopted from, or null when nothing was adopted.</returns>
    public static string? AdoptSingleOtherKey(MotifDatabase database, string ownKey)
    {
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        // Nearly every call finds the Baselines under its own key, so look there before scanning every table.
        using (var probe = connection.CreateCommand())
        {
            probe.Transaction = transaction;
            probe.CommandText = "SELECT COUNT(*), COALESCE(SUM(ProjectKey = $own), 0) FROM Baselines;";
            probe.Parameters.AddWithValue("$own", ownKey);
            using var reader = probe.ExecuteReader();
            reader.Read();
            if (reader.GetInt64(0) == 0 || reader.GetInt64(1) > 0) return null;
        }
        var keys = KeysIn(connection, transaction);
        if (keys.Count != 1 || string.Equals(keys[0], ownKey, StringComparison.Ordinal)) return null;
        Rekey(connection, transaction, keys[0], ownKey);
        transaction.Commit();
        return keys[0];
    }

    private static List<string> TablesWithKey(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT m.name FROM sqlite_master m JOIN pragma_table_info(m.name) p " +
            "WHERE m.type = 'table' AND p.name = 'ProjectKey' ORDER BY m.name;";
        var tables = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) tables.Add(reader.GetString(0));
        return tables;
    }

    private static long Count(SqliteConnection connection, SqliteTransaction transaction, string table, string key)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT COUNT(*) FROM \"{table}\" WHERE ProjectKey = $key;";
        command.Parameters.AddWithValue("$key", key);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>The new workspace key already has rows, so moving the old key's rows to it would merge two projects.</summary>
    public sealed class NewKeyHoldsRowsException() : InvalidOperationException("The store already holds rows under the new workspace key.");
}
