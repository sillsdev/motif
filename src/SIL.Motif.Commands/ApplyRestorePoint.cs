using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// The one restore point Apply keeps beside a project: a copy of the <c>.fwdata</c> as it was before the Apply, and the
/// store rows the Apply changes (the Proposals, the Receipt rows of the applied Proposal and the progress
/// pending-receipt pointer), in <c>&lt;stem&gt;.motif-restore/rp-&lt;time&gt;</c>.
/// </summary>
/// <remarks>
/// <para>
/// Apply stages the point before it changes anything and promotes it once the Receipt has committed. Staging writes into a
/// <c>tmp-*</c> folder, with the manifest (sizes and sha256) last; promoting renames it to <c>rp-*</c>, which is atomic, then deletes
/// the older <c>rp-*</c> folders. A process killed before the rename leaves the previous point valid and a <c>tmp-*</c> folder
/// the next stage removes; killed after it, two valid points that the next promote or the restore resolves to the newest.
/// </para>
/// <para>
/// A restore needs the store only for the rows it replaces: it takes the store's exclusive lease and writes those rows from the
/// point. It does not undo what Apply did elsewhere in the store (released Trial evidence, Answers, Baselines): a Trial can be
/// run again and <c>baseline capture</c> measures the restored project.
/// </para>
/// </remarks>
public static class ApplyRestorePoint
{
    private const string FolderSuffix = ".motif-restore";
    private const string PointPrefix = "rp-";
    private const string StagingPrefix = "tmp-";
    private const string ManifestName = "restore-point.json";
    private const string FwDataName = "project.fwdata";
    private const string RowsName = "rows.db";

    /// <summary>The folder that holds a project's restore point.</summary>
    public static string FolderFor(string fwDataPath)
    {
        var full = Path.GetFullPath(fwDataPath);
        return Path.Combine(Path.GetDirectoryName(full)!, Path.GetFileNameWithoutExtension(full) + FolderSuffix);
    }

    /// <summary>The restore points on disk, newest first (normally one).</summary>
    public static IReadOnlyList<string> ListPoints(string fwDataPath)
    {
        var folder = FolderFor(fwDataPath);
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateDirectories(folder, PointPrefix + "*")
            .Order(StringComparer.Ordinal).Reverse().ToArray();
    }

    /// <summary>A restore point written but not yet swapped in.</summary>
    public sealed class Staged
    {
        internal Staged(string folder, string directory) { Folder = folder; Directory = directory; }
        internal string Folder { get; }
        internal string Directory { get; }
        internal bool Done { get; set; }

        /// <summary>Removes a staged point that was never promoted.</summary>
        public void Discard()
        {
            if (Done) return;
            Done = true;
            TryDelete(Directory);
        }
    }

    /// <summary>
    /// Writes the restore point into a staging folder: the project file as it stands and the rows Apply will change.
    /// Nothing existing is touched, apart from staging folders a killed process left.
    /// </summary>
    public static Staged Stage(MotifDatabase database, ProjectLocator project, string proposalId)
    {
        var folder = FolderFor(project.FullFwDataPath);
        Directory.CreateDirectory(folder);
        foreach (var leftover in Directory.EnumerateDirectories(folder, StagingPrefix + "*")) TryDelete(leftover);
        var staging = Path.Combine(folder, StagingPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var staged = new Staged(folder, staging);
        try
        {
            var fwDataCopy = Path.Combine(staging, FwDataName);
            SIL.Motif.Host.Store.StoreBackups.CopyShared(project.FullFwDataPath, fwDataCopy);
            var rowsPath = Path.Combine(staging, RowsName);
            var schema = WriteRows(database, rowsPath, proposalId);
            var (fwBytes, fwSha) = StoreBackups.Measure(fwDataCopy);
            var (rowBytes, rowSha) = StoreBackups.Measure(rowsPath);
            var manifest = new Manifest(1, proposalId, DateTimeOffset.UtcNow, schema, fwBytes, fwSha, rowBytes, rowSha);
            File.WriteAllText(Path.Combine(staging, ManifestName), JsonSerializer.Serialize(manifest));
            return staged;
        }
        catch
        {
            staged.Discard();
            throw;
        }
    }

    /// <summary>
    /// Swaps a staged point in: renames it to its final name, then deletes every older point. Call it only after the
    /// Receipt has committed.
    /// </summary>
    /// <param name="staged">The point <see cref="Stage"/> wrote.</param>
    /// <param name="beforeSwap">A test seam that runs after the new point is written and before it is renamed.</param>
    public static void Promote(Staged staged, Action? beforeSwap = null)
    {
        ArgumentNullException.ThrowIfNull(staged);
        beforeSwap?.Invoke();
        var name = PointPrefix + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffff", CultureInfo.InvariantCulture) +
            "-" + Guid.NewGuid().ToString("N")[..8];
        var final = Path.Combine(staged.Folder, name);
        Directory.Move(staged.Directory, final);
        staged.Done = true;
        foreach (var older in Directory.EnumerateDirectories(staged.Folder, PointPrefix + "*"))
            if (!string.Equals(older, final, StringComparison.Ordinal)) TryDelete(older);
    }

    /// <summary>Puts the project file and the store rows back from the newest restore point.</summary>
    public static CommandOutcome<StoreRestorePointResponse> Restore(StoreRestorePointRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<StoreRestorePointResponse>.Refused(located.Refusal!);
        var project = located.Value!;
        var storePath = ProjectDatabaseCatalog.DatabasePathFor(project);
        var points = ListPoints(project.FullFwDataPath);
        if (points.Count == 0)
            return Refuse(RefusalCodes.StoreRestorePointMissing, FailureReason.NotFound,
                $"There is no restore point for {project.FullFwDataPath}. Apply writes one each time it changes the project.",
                project, storePath);
        var point = points[0];
        var read = Read(point);
        if (read.Failure is { } failure) return Refuse(RefusalCodes.StoreRestorePointInvalid, FailureReason.Refused,
            failure + " Nothing was changed.", project, storePath, ("restorePoint", point));
        var manifest = read.Manifest!;
        try
        {
            return MotifDatabase.WithExclusiveStoreFiles(storePath, null, () => RestoreLocked(project, storePath, point, manifest));
        }
        catch (MotifStoreLockException exception)
        {
            return Refuse(RefusalCodes.ProjectBusy, FailureReason.Busy,
                "The project store is in use by another Motif process, so the restore point cannot be restored now. " +
                "Close it (motif worker stop) and try again.", project, storePath, ("exceptionDetail", exception.Message));
        }
    }

    private static CommandOutcome<StoreRestorePointResponse> RestoreLocked(
        ProjectLocator project, string storePath, string point, Manifest manifest)
    {
        if (!File.Exists(storePath))
            return Refuse(RefusalCodes.StoreRestorePointInvalid, FailureReason.Refused,
                "The project has no Motif store to restore the Proposal rows into. Nothing was changed.", project, storePath);
        var rowsPath = Path.Combine(point, RowsName);
        var stagedFile = project.FullFwDataPath + ".restore-" + Guid.NewGuid().ToString("N");
        try
        {
            StoreBackups.CopyShared(Path.Combine(point, FwDataName), stagedFile);
            var (bytes, sha) = StoreBackups.Measure(stagedFile);
            if (bytes != manifest.FwDataBytes || !string.Equals(sha, manifest.FwDataSha256, StringComparison.OrdinalIgnoreCase))
                return Refuse(RefusalCodes.StoreRestorePointInvalid, FailureReason.Refused,
                    "The project copy in the restore point changed after it was written. Nothing was changed.",
                    project, storePath, ("restorePoint", point));
            int rows;
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = storePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 30,
            }.ToString()))
            {
                connection.Open();
                using var schemaCommand = connection.CreateCommand();
                schemaCommand.CommandText = "PRAGMA user_version;";
                var schema = Convert.ToInt32(schemaCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
                if (schema != manifest.StoreSchema)
                    return Refuse(RefusalCodes.StoreRestorePointInvalid, FailureReason.Refused,
                        $"The restore point was taken at store schema {manifest.StoreSchema} and the store is now at {schema}. " +
                        "Nothing was changed.", project, storePath, ("restorePoint", point));
                rows = ReplaceRows(connection, rowsPath, manifest.ProposalId);
            }
            File.Move(stagedFile, project.FullFwDataPath, overwrite: true);
            stagedFile = "";
            return CommandOutcome<StoreRestorePointResponse>.Success(new StoreRestorePointResponse(
                project.FullFwDataPath, storePath, manifest.ProposalId, manifest.CreatedUtc, DateTimeOffset.UtcNow,
                manifest.FwDataBytes, rows));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            return Refuse(RefusalCodes.ProjectStoreIo, FailureReason.Busy,
                "The restore point could not be restored: " + exception.Message, project, storePath);
        }
        finally
        {
            if (stagedFile.Length > 0) TryDeleteFile(stagedFile);
        }
    }

    // Replaces the changed rows from the point in one transaction: the Proposals it holds, the applied Proposal's Receipt rows
    // and the progress pointer to a Receipt that no longer exists.
    private static int ReplaceRows(SqliteConnection connection, string rowsPath, string proposalId)
    {
        using (var attach = connection.CreateCommand())
        {
            attach.CommandText = "ATTACH DATABASE $path AS rp;";
            attach.Parameters.AddWithValue("$path", rowsPath);
            attach.ExecuteNonQuery();
        }
        try
        {
            var columns = new List<string>();
            using (var info = connection.CreateCommand())
            {
                info.CommandText = "SELECT name FROM pragma_table_info('Proposals', 'rp') WHERE name <> 'ProposalId' ORDER BY cid;";
                using var reader = info.ExecuteReader();
                while (reader.Read()) columns.Add(reader.GetString(0));
            }
            using var transaction = connection.BeginTransaction();
            int rows;
            using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = "UPDATE main.Proposals SET " +
                    string.Join(", ", columns.Select(column => $"\"{column}\" = s.\"{column}\"")) +
                    " FROM rp.Proposals s WHERE s.ProposalId = main.Proposals.ProposalId;";
                rows = update.ExecuteNonQuery();
            }
            Run(connection, transaction, "DELETE FROM main.Receipts WHERE ProposalId = $id;", ("$id", proposalId));
            Run(connection, transaction, "INSERT INTO main.Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc) " +
                "SELECT ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc FROM rp.Receipts;");
            Run(connection, transaction, "UPDATE main.ProgressState SET PendingReceiptId = (SELECT PendingReceiptId FROM rp.ProgressState s " +
                "WHERE s.Id = main.ProgressState.Id) WHERE Id IN (SELECT Id FROM rp.ProgressState);");
            transaction.Commit();
            return rows;
        }
        finally
        {
            using var detach = connection.CreateCommand();
            detach.CommandText = "DETACH DATABASE rp;";
            try { detach.ExecuteNonQuery(); } catch (SqliteException) { }
        }
    }

    private static void Run(SqliteConnection connection, SqliteTransaction transaction, string sql,
        params (string Name, string Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    // Writes the changed rows into a new database file and returns the store's schema version.
    private static int WriteRows(MotifDatabase database, string rowsPath, string proposalId)
    {
        using var connection = database.OpenConnection();
        using var schemaCommand = connection.CreateCommand();
        schemaCommand.CommandText = "PRAGMA user_version;";
        var schema = Convert.ToInt32(schemaCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        using (var attach = connection.CreateCommand())
        {
            attach.CommandText = "ATTACH DATABASE $path AS rp;";
            attach.Parameters.AddWithValue("$path", rowsPath);
            attach.ExecuteNonQuery();
        }
        try
        {
            foreach (var sql in new[]
            {
                "CREATE TABLE rp.Proposals AS SELECT * FROM main.Proposals;",
                "CREATE TABLE rp.Receipts AS SELECT * FROM main.Receipts WHERE ProposalId = $id;",
                "CREATE TABLE rp.ProgressState AS SELECT Id, PendingReceiptId FROM main.ProgressState;",
            })
            {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                command.Parameters.AddWithValue("$id", proposalId);
                command.ExecuteNonQuery();
            }
        }
        finally
        {
            using var detach = connection.CreateCommand();
            detach.CommandText = "DETACH DATABASE rp;";
            detach.ExecuteNonQuery();
        }
        return schema;
    }

    private static (Manifest? Manifest, string? Failure) Read(string point)
    {
        try
        {
            var manifestPath = Path.Combine(point, ManifestName);
            if (!File.Exists(manifestPath)) return (null, "The restore point has no manifest.");
            var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath));
            if (manifest is null || manifest.Version != 1) return (null, "The restore point's manifest is not one this Motif reads.");
            var (rowBytes, rowSha) = StoreBackups.Measure(Path.Combine(point, RowsName));
            if (rowBytes != manifest.RowsBytes || !string.Equals(rowSha, manifest.RowsSha256, StringComparison.OrdinalIgnoreCase))
                return (null, "The rows in the restore point changed after they were written.");
            if (!File.Exists(Path.Combine(point, FwDataName))) return (null, "The restore point has no project copy.");
            return (manifest, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, "The restore point could not be read: " + exception.Message);
        }
    }

    private static CommandOutcome<StoreRestorePointResponse> Refuse(string code, FailureReason reason, string message,
        ProjectLocator project, string storePath, params (string Name, string Value)[] facts)
    {
        var all = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["fwDataPath"] = project.FullFwDataPath,
            [RefusalFactNames.StorePath] = storePath,
        };
        foreach (var (name, value) in facts) all[name] = value;
        return CommandOutcome<StoreRestorePointResponse>.Refused(new Refusal(code, reason, message, all));
    }

    private static void TryDelete(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private sealed record Manifest(int Version, string ProposalId, DateTimeOffset CreatedUtc, int StoreSchema,
        long FwDataBytes, string FwDataSha256, long RowsBytes, string RowsSha256);
}
