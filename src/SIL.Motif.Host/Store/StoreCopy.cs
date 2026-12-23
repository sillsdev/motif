using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Projects;

namespace SIL.Motif.Host.Store;

public sealed partial class MotifDatabase
{
    // These rows name Baseline and evidence folders in the shared worker root; children come first.
    private static readonly string[] CopyDroppedTables =
    [
        "ParsimonyBuildClaims", "ParsimonyReaderLeases", "CurrentParsimonyBundles", "ParsimonyBundleReferences",
        "ParsimonyBundles", "RetainedInvocationMembers", "RetainedInvocations", "BaselineSummaries", "BaselineTextWords",
        "BaselineTextWordforms", "BaselineTextReadIndex", "Baselines",
    ];

    /// <summary>
    /// Makes a fresh copy of a store the store of <paramref name="copy"/> alone, in one transaction and without
    /// upgrading it: drops unfinished jobs, Dry Run jobs (their input names the original's Baseline files) and the
    /// rows that name shared folders, unbinds every Proposal's Dry Run so
    /// nothing tried on the original authorizes an Apply, moves the remaining rows to the copy's workspace key and
    /// gives the file its own store id. An older schema is edited where it has the table or column.
    /// </summary>
    /// <param name="path">The copied store, which no other process knows of.</param>
    /// <returns>The ids of the jobs the copy keeps, which name folders the original made.</returns>
    internal static IReadOnlyList<string> DetachCopiedStore(string path, ProjectLocator copy, Func<ProjectLocator, string> workspaceKeyOf)
    {
        using var connection = new MotifSqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = MachineScope.FullPath(path), Mode = SqliteOpenMode.ReadWrite, Pooling = false,
        }.ToString());
        connection.Open();
        using (var enforce = connection.CreateCommand())
        {
            enforce.CommandText = "PRAGMA foreign_keys = ON;";
            enforce.ExecuteNonQuery();
        }
        using var transaction = connection.BeginTransaction();
        bool Has(string table, string column)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name = $column;";
            command.Parameters.AddWithValue("$table", table);
            command.Parameters.AddWithValue("$column", column);
            return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0;
        }

        var (stored, _) = MotifSchema.ReadMetadata(connection, transaction);
        if (Has("Jobs", "Status"))
        {
            // An interrupted job is queued again by recovery when the infrastructure stopped it.
            var interrupted = Has("Jobs", "FailureCategory")
                ? "(Status = 'interrupted' AND FailureCategory = 'infrastructure')"
                : "Status = 'interrupted'";
            Execute(connection, transaction, "DELETE FROM Jobs WHERE Status IN " +
                "('queued', 'running', 'waiting-for-baseline', 'waiting-for-project-host') OR " + interrupted + ";");
        }
        if (Has("Jobs", "Kind")) Execute(connection, transaction, "DELETE FROM Jobs WHERE Kind = 'dry-run';");
        foreach (var table in CopyDroppedTables)
            if (TableExists(connection, transaction, table))
                Execute(connection, transaction, $"DELETE FROM \"{table}\";");
        if (Has("Proposals", "AnchorJson"))
            Execute(connection, transaction, "UPDATE Proposals SET AnchorJson = NULL;");
        Execute(connection, transaction,
            "UPDATE MotifMetadata SET FullFwDataPath = $path, FieldWorksProjectIdentity = $identity WHERE Id = 1;",
            ("$path", copy.FullFwDataPath), ("$identity", copy.FieldWorksProjectIdentity));
        WorkspaceRekey.Rekey(connection, transaction, workspaceKeyOf(stored), workspaceKeyOf(copy));
        if (Has("MotifStoreIdentity", "StoreId"))
            Execute(connection, transaction, "UPDATE MotifStoreIdentity SET StoreId = $id;", ("$id", Guid.NewGuid().ToString("N")));
        var carried = new List<string>();
        if (Has("Jobs", "JobId"))
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT JobId FROM Jobs;";
            using var reader = command.ExecuteReader();
            while (reader.Read()) carried.Add(reader.GetString(0));
        }
        transaction.Commit();
        return carried;
    }
}
