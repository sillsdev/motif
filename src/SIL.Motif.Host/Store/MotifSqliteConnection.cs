using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace SIL.Motif.Host.Store;

/// <summary>The one SQLite connection Motif opens, so every database gets the same per-connection settings.</summary>
/// <remarks>
/// Sorts, temporary tables and statement journals stay in memory instead of temporary files on disk. SQLite puts no
/// limit of its own on that memory, so a statement must not sort or materialize large values it can read in place.
/// </remarks>
public class MotifSqliteConnection : SqliteConnection
{
    /// <summary>Creates a closed connection for <paramref name="connectionString"/>.</summary>
    public MotifSqliteConnection(string connectionString) : base(connectionString) { }

    /// <inheritdoc />
    public override void Open()
    {
        base.Open();
        Configure(this);
    }

    /// <summary>Applies the settings to an open connection another library created.</summary>
    public static void Configure(SqliteConnection connection) => SetTemporaryStore(connection, "MEMORY");

    /// <summary>Puts temporary data on disk until disposal, for a rewrite as large as the whole database.</summary>
    internal static IDisposable UseTemporaryFiles(SqliteConnection connection)
    {
        SetTemporaryStore(connection, "FILE");
        return new RestoreMemory(connection);
    }

    private static void SetTemporaryStore(SqliteConnection connection, string store)
    {
        using DbCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA temp_store = " + store + ";";
        command.ExecuteNonQuery();
    }

    private sealed class RestoreMemory(SqliteConnection connection) : IDisposable
    {
        public void Dispose() => Configure(connection);
    }
}
