using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Store;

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
    private const string FolderSuffix = StoreBackups.RestorePointFolderSuffix;
    private const string KeptPrefix = "save-failed-";
    private const string PointPrefix = "rp-";
    private const string ReplacedPrefix = "replaced-";
    private const string StagingPrefix = "tmp-";
    private const string PartialSuffix = ".partial";
    private const int ManifestVersion = 2;
    private const string ManifestName = "restore-point.json";
    private const string FwDataName = "projectfile";
    private const string RowsName = "rows.db";

    /// <summary>The folder that holds a project's restore point.</summary>
    public static string FolderFor(string fwDataPath)
    {
        var full = MachineScope.FullPath(fwDataPath);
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

    // Raises a fault at a named step ("stage", "promote", "swapped", "rows"); tests set it, nothing else does.
    internal static readonly AsyncLocal<Action<string>?> FaultForTest = new();

    /// <summary>Removes the kept clean copy of a project whose save failed, if any.</summary>
    public static void DropKept(string folder)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var each in Directory.EnumerateDirectories(folder, KeptPrefix + "*")) TryDelete(each);
    }

    /// <summary>Removes every restore point and staging folder, so no older point can be mistaken for the last Apply's.</summary>
    public static void DropAll(string fwDataPath)
    {
        var folder = FolderFor(fwDataPath);
        if (!Directory.Exists(folder)) return;
        foreach (var each in Directory.EnumerateDirectories(folder))
        {
            var name = Path.GetFileName(each);
            if (name.StartsWith(PointPrefix, StringComparison.Ordinal) || name.StartsWith(StagingPrefix, StringComparison.Ordinal))
                TryDelete(each);
        }
    }

    /// <summary>A restore point written but not yet swapped in.</summary>
    public sealed class Staged
    {
        internal Staged(MotifDatabase database, string folder, string directory)
        {
            Database = database;
            Folder = folder;
            Directory = directory;
        }

        internal MotifDatabase Database { get; }
        internal string Folder { get; }
        internal string Directory { get; }
        internal bool Done { get; set; }

        /// <summary>
        /// Keeps a staged point that was never promoted, under a name no restore or later Apply removes: it is the clean copy
        /// of a project whose save failed partway.
        /// </summary>
        /// <returns>Where the copy is now.</returns>
        public string? Keep()
        {
            if (Done) return null;
            Done = true;
            DropKept(Folder);
            var kept = Path.Combine(Folder, KeptPrefix + DateTime.UtcNow.ToString("yyyyMMddTHHmmss", CultureInfo.InvariantCulture) +
                "-" + Guid.NewGuid().ToString("N")[..8]);
            try { System.IO.Directory.Move(Directory, kept); return kept; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return Directory; }
        }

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
        var staged = new Staged(database, folder, staging);
        try
        {
            FaultForTest.Value?.Invoke("stage");
            var fwDataCopy = Path.Combine(staging, FwDataName);
            StoreBackups.CopyShared(project.FullFwDataPath, fwDataCopy);
            var rowsPath = Path.Combine(staging, RowsName);
            var schema = WriteRows(database, rowsPath, proposalId);
            var (fwBytes, fwSha) = StoreBackups.Measure(fwDataCopy);
            var (rowBytes, rowSha) = StoreBackups.Measure(rowsPath);
            var manifest = new Manifest(ManifestVersion, proposalId, DateTimeOffset.UtcNow, schema, fwBytes, fwSha, rowBytes, rowSha,
                FwDataProjectGuid.TryRead(project.FullFwDataPath), null);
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
    /// <param name="fwDataPath">The project file as Apply left it, whose digest the point records.</param>
    /// <param name="beforeSwap">A test seam that runs after the new point is written and before it is renamed.</param>
    public static RestorePointReport Promote(Staged staged, string fwDataPath, Action? beforeSwap = null)
    {
        ArgumentNullException.ThrowIfNull(staged);
        FaultForTest.Value?.Invoke("promote");
        // A restore is safe only for a project as this Apply left it, so record its digest.
        var manifestPath = Path.Combine(staged.Directory, ManifestName);
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath))!;
        // The rows as the Apply left them tell a restore which values are the Apply's to take back.
        var rowsPath = Path.Combine(staged.Directory, RowsName);
        CopyRows(staged.Database, rowsPath, manifest.ProposalId, "CREATE TABLE rp.ProposalsAfter AS SELECT * FROM main.Proposals;");
        var (rowBytes, rowSha) = StoreBackups.Measure(rowsPath);
        WriteManifest(staged.Directory, manifest with
        {
            PostApplySha256 = StoreBackups.Measure(fwDataPath).Sha256, RowsBytes = rowBytes, RowsSha256 = rowSha,
        });
        beforeSwap?.Invoke();
        var name = PointPrefix + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffff", CultureInfo.InvariantCulture) +
            "-" + Guid.NewGuid().ToString("N")[..8];
        var final = Path.Combine(staged.Folder, name);
        Directory.Move(staged.Directory, final);
        staged.Done = true;
        foreach (var older in Directory.EnumerateDirectories(staged.Folder, PointPrefix + "*"))
            if (!string.Equals(older, final, StringComparison.Ordinal)) TryDelete(older);
        DropKept(staged.Folder);
        return new RestorePointReport(true, name, manifest.ProposalId, manifest.StoreSchema,
            manifest.FwDataBytes + rowBytes);
    }

    /// <summary>
    /// The newest restore point that the project file on disk still matches, as the Apply left it or as issue writes since
    /// have left it; null when there is none.
    /// </summary>
    internal static string? PointStillMatching(string fwDataPath)
    {
        try
        {
            if (ListPoints(fwDataPath) is not [var point, ..] || Read(point).Manifest is not { } manifest) return null;
            var current = StoreBackups.Measure(fwDataPath).Sha256;
            return Same(current, manifest.PostApplySha256) || Same(current, manifest.AfterIssueWritesSha256) ? point : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Records the project file an issue write saved, beside the one the Apply left. Call it under the project lease the
    /// write held, with the point <see cref="PointStillMatching"/> gave before the save.
    /// </summary>
    internal static void RecordIssueWrite(string point, string fwDataPath, ProgressFileStamp[] saved)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(Path.Combine(point, ManifestName)))!;
            var sha = StoreBackups.Measure(fwDataPath).Sha256;
            // A digest of someone else's later write must not let a restore discard it.
            if (!ProgressSourceIdentity.Metadata(fwDataPath).SequenceEqual(saved)) return;
            WriteManifest(point, manifest with { AfterIssueWritesSha256 = sha });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // The issue is saved; an unrecorded digest only leaves the point refused as stale.
            ProjectDiagnosticLog.Append(fwDataPath, "An issue write could not be noted on the restore point.", exception);
        }
    }

    // Written whole and renamed, so a killed process leaves the old manifest or the new one.
    private static void WriteManifest(string directory, Manifest manifest)
    {
        var path = Path.Combine(directory, ManifestName);
        var next = path + ".next";
        try
        {
            File.WriteAllText(next, JsonSerializer.Serialize(manifest));
            File.Move(next, path, overwrite: true);
        }
        finally { TryDeleteFile(next); }
    }

    private static bool Same(string current, string? recorded) =>
        string.Equals(current, recorded, StringComparison.OrdinalIgnoreCase);

    /// <summary>Puts the project file and the store rows back from the newest restore point.</summary>
    public static CommandOutcome<StoreRestorePointResponse> Restore(StoreRestorePointRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<StoreRestorePointResponse>.Refused(located.Refusal!);
        var project = located.Value!;
        var storePath = ProjectDatabaseCatalog.DatabasePathFor(project);
        if (ProjectStoreCommand.Unfinished<StoreRestorePointResponse>(project, storePath, out _) is { } stopped)
            return stopped;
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
        if (manifest.ProjectGuid is not null && FwDataProjectGuid.TryRead(project.FullFwDataPath) is { } guid &&
            !string.Equals(guid, manifest.ProjectGuid, StringComparison.OrdinalIgnoreCase))
            return Refuse(RefusalCodes.StoreRestorePointInvalid, FailureReason.Refused,
                "The restore point was taken of a different project than the one at this path. Nothing was changed.",
                project, storePath, ("restorePoint", point));
        try
        {
            using var lease = ProjectApplyLease.TryAcquire(project.FullFwDataPath);
            if (lease is null) return CommandOutcome<StoreRestorePointResponse>.Refused(ProjectLeaseRefusal.Busy(project.FullFwDataPath));
            return ProjectFileExclusion.Run(project.FullFwDataPath, () => MotifDatabase.WithExclusiveStoreFiles(storePath, null,
                () => RestoreLocked(project, storePath, point, manifest, request.DropIssueChanges)));
        }
        catch (ProjectStartupBusyException exception)
        {
            return CommandOutcome<StoreRestorePointResponse>.Refused(exception.ToRefusal());
        }
        catch (MotifStoreLockException exception)
        {
            return Refuse(RefusalCodes.ProjectBusy, FailureReason.Busy,
                "The project store is in use by another Motif process, so the restore point cannot be restored now. " +
                "Close it (motif worker stop) and try again.", project, storePath, ("exceptionDetail", exception.Message));
        }
    }

    private static CommandOutcome<StoreRestorePointResponse> RestoreLocked(
        ProjectLocator project, string storePath, string point, Manifest manifest, bool dropIssueChanges)
    {
        if (!File.Exists(storePath))
            return Refuse(RefusalCodes.StoreRestorePointInvalid, FailureReason.Refused,
                "The project has no Motif store to restore the Proposal rows into. Nothing was changed.", project, storePath);
        var fwData = project.FullFwDataPath;
        if (File.Exists(fwData + ".lock")) return InUse(project, storePath);
        var directory = Path.GetDirectoryName(fwData)!;
        // A restore killed after the swap left the post-Apply file in .restore-old-*: keep it, drop staged copies.
        foreach (var leftover in Directory.EnumerateFiles(directory, Path.GetFileName(fwData) + ".restore-*"))
            if (!Path.GetFileName(leftover).Contains(".restore-old-", StringComparison.Ordinal)) TryDeleteFile(leftover);
        foreach (var partial in Directory.EnumerateFiles(FolderFor(fwData), ReplacedPrefix + "*" + PartialSuffix))
            TryDeleteFile(partial);
        var current = StoreBackups.Measure(fwData).Sha256;
        var swapped = Same(current, manifest.FwDataSha256);
        var issueChanges = !swapped && Same(current, manifest.AfterIssueWritesSha256);
        if (!swapped && !issueChanges && !Same(current, manifest.PostApplySha256))
            return Refuse(RefusalCodes.StoreRestorePointStale, FailureReason.Refused,
                "The project changed since the Apply this restore point belongs to (a later edit, Send/Receive or Apply), so " +
                "restoring it would lose that work. Nothing was changed. Next: use a FieldWorks backup, or `motif store restore` " +
                "with a `motif store backup`, if you still want to go back.", project, storePath, ("restorePoint", point));
        if (issueChanges && !dropIssueChanges)
            return Refuse(RefusalCodes.StoreRestorePointIssueChanges, FailureReason.Refused,
                "Issue changes were made since the Apply this restore point belongs to, and restoring would lose them. " +
                $"Nothing was changed. Next: `motif store restore-point --project \"{fwData}\" --drop-issue-changes` " +
                "restores anyway and keeps the current project file aside.", project, storePath, ("restorePoint", point));
        var kept = swapped && manifest.KeptFileName is { } keptName &&
            File.Exists(Path.Combine(FolderFor(fwData), keptName)) ? Path.Combine(FolderFor(fwData), keptName) : null;
        var keptNote = kept is null ? "" : $" The replaced project file is kept at {kept}.";
        var staged = fwData + ".restore-" + Guid.NewGuid().ToString("N");
        var old = fwData + ".restore-old-" + Guid.NewGuid().ToString("N");
        var replaced = swapped;
        var committed = false;
        try
        {
            using (var check = new MotifSqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = storePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 30,
            }.ToString()))
            {
                check.Open();
                using var schemaCommand = check.CreateCommand();
                schemaCommand.CommandText = "PRAGMA user_version;";
                var schema = Convert.ToInt32(schemaCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
                if (schema != manifest.StoreSchema)
                    return Refuse(RefusalCodes.StoreRestorePointInvalid, FailureReason.Refused,
                        $"The restore point was taken at store schema {manifest.StoreSchema} and the store is now at {schema}. " +
                        "Nothing was changed.", project, storePath, ("restorePoint", point));
            }
            if (!swapped)
            {
                StoreBackups.CopyShared(Path.Combine(point, FwDataName), staged);
                var (bytes, sha) = StoreBackups.Measure(staged);
                if (bytes != manifest.FwDataBytes || !string.Equals(sha, manifest.FwDataSha256, StringComparison.OrdinalIgnoreCase))
                    return Refuse(RefusalCodes.StoreRestorePointInvalid, FailureReason.Refused,
                        "The project copy in the restore point changed after it was written. Nothing was changed.",
                        project, storePath, ("restorePoint", point));
                // File first: a failed swap changes nothing; a failed row commit puts the old file back.
                if (File.Exists(fwData + ".lock")) return InUse(project, storePath);
                File.Copy(fwData, old);
                if (issueChanges)
                {
                    kept = Path.Combine(FolderFor(fwData), ReplacedPrefix +
                        DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffff", CultureInfo.InvariantCulture) + ".fwdata");
                    File.Copy(fwData, kept + PartialSuffix);
                    File.Move(kept + PartialSuffix, kept);
                    // Named before the swap, so a run after a kill can still say where it is.
                    WriteManifest(point, manifest with { KeptFileName = Path.GetFileName(kept) });
                }
                File.Move(staged, fwData, overwrite: true);
                replaced = true;
                FaultForTest.Value?.Invoke("swapped");
            }
            int rows;
            try
            {
                FaultForTest.Value?.Invoke("rows");
                using var connection = new MotifSqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = storePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 30,
                }.ToString());
                connection.Open();
                rows = ReplaceRows(connection, Path.Combine(point, RowsName), manifest.ProposalId);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                string outcome;
                if (swapped)
                    outcome = "The project file is already the restored one; run the restore again to finish the rows.";
                else
                {
                    try
                    {
                        File.Move(old, fwData, overwrite: true);
                        old = "";
                        if (kept is not null) TryDeleteFile(kept);
                        outcome = "The project file was put back as it was.";
                    }
                    catch (Exception putBack) when (putBack is not OutOfMemoryException)
                    {
                        outcome = $"The project file could not be put back; its previous content is in {old}.";
                        old = "";
                    }
                }
                return Refuse(RefusalCodes.StoreRestorePointRowsFailed, FailureReason.Refused,
                    "The store rows could not be restored: " + exception.Message + " " + outcome + (swapped ? keptNote : ""),
                    project, storePath);
            }
            committed = true;
            return CommandOutcome<StoreRestorePointResponse>.Success(new StoreRestorePointResponse(
                fwData, storePath, manifest.ProposalId, manifest.CreatedUtc, DateTimeOffset.UtcNow,
                manifest.FwDataBytes, rows, kept));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            if (replaced)
                return Refuse(RefusalCodes.StoreRestorePointRowsFailed, FailureReason.Refused,
                    "The restore failed after the project file was replaced: " + exception.Message + keptNote, project, storePath);
            return Refuse(RefusalCodes.ProjectStoreIo, FailureReason.Busy,
                "The restore point could not be restored; nothing was changed: " + exception.Message, project, storePath);
        }
        finally
        {
            TryDeleteFile(staged);
            if (kept is not null) TryDeleteFile(kept + PartialSuffix);
            if (kept is not null && !replaced) TryDeleteFile(kept);
            if (old.Length > 0 && (!replaced || committed)) TryDeleteFile(old);
            if (committed)
            {
                foreach (var leftover in Directory.EnumerateFiles(directory, Path.GetFileName(fwData) + ".restore-old-*"))
                    TryDeleteFile(leftover);
                // A restore point is a one-shot undo: run again, it would overwrite rows written since.
                TryDelete(point);
            }
        }
    }

    // One transaction puts back what the Apply changed in the Proposals, its Receipt rows and the progress pointer.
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
            // Later changes stay, and an anchor goes back only to its own revision, though a newer one also reads as none.
            string Undoable(string column) => $"(main.Proposals.\"{column}\" IS a.\"{column}\"" +
                (column == "AnchorJson" ? " AND main.Proposals.CurrentIntentDigest IS a.CurrentIntentDigest)" : ")");
            using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = "UPDATE main.Proposals SET " +
                    string.Join(", ", columns.Select(column =>
                        $"\"{column}\" = CASE WHEN {Undoable(column)} THEN s.\"{column}\" ELSE main.Proposals.\"{column}\" END")) +
                    " FROM rp.Proposals s JOIN rp.ProposalsAfter a ON a.ProposalId = s.ProposalId " +
                    "WHERE s.ProposalId = main.Proposals.ProposalId AND (" +
                    string.Join(" OR ", columns.Select(column =>
                        $"({Undoable(column)} AND s.\"{column}\" IS NOT a.\"{column}\")")) + ");";
                rows = update.ExecuteNonQuery();
            }
            // Only a restore that takes a Receipt back is an event, so a re-run after a kill adds none.
            if (Run(connection, transaction, "DELETE FROM main.Receipts WHERE ProposalId = $id;", ("$id", proposalId)) > 0)
                RecordRevert(connection, transaction, proposalId);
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

    private static void RecordRevert(SqliteConnection connection, SqliteTransaction transaction, string proposalId)
    {
        ProgressEvent? applied = null;
        var unread = false;
        try { applied = ProgressEventStore.LastApplied(connection, transaction, proposalId); }
        catch (Exception exception) when (exception is SqliteException or JsonException)
        {
            unread = true;
            System.Diagnostics.Trace.TraceWarning("The recorded Apply of '{0}' could not be read: {1}", proposalId, exception.Message);
        }
        ProgressEventStore.TryAppend(connection, transaction, ProgressEventFacts.ForRevert(proposalId, applied, unread),
            DateTimeOffset.UtcNow, exception => System.Diagnostics.Trace.TraceWarning(
                "The undo of '{0}' could not be recorded: {1}", proposalId, exception.Message));
    }

    private static int Run(SqliteConnection connection, SqliteTransaction transaction, string sql,
        params (string Name, string Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command.ExecuteNonQuery();
    }

    // Copies the changed rows into a new file; returns the store schema.
    private static int WriteRows(MotifDatabase database, string rowsPath, string proposalId)
    {
        using var connection = database.OpenConnection();
        using var schemaCommand = connection.CreateCommand();
        schemaCommand.CommandText = "PRAGMA user_version;";
        var schema = Convert.ToInt32(schemaCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        CopyRows(database, rowsPath, proposalId,
            "CREATE TABLE rp.Proposals AS SELECT * FROM main.Proposals;",
            "CREATE TABLE rp.Receipts AS SELECT * FROM main.Receipts WHERE ProposalId = $id;",
            "CREATE TABLE rp.ProgressState AS SELECT Id, PendingReceiptId FROM main.ProgressState;");
        return schema;
    }

    private static void CopyRows(MotifDatabase database, string rowsPath, string proposalId, params string[] statements)
    {
        using var connection = database.OpenConnection();
        using (var attach = connection.CreateCommand())
        {
            attach.CommandText = "ATTACH DATABASE $path AS rp;";
            attach.Parameters.AddWithValue("$path", rowsPath);
            attach.ExecuteNonQuery();
        }
        try
        {
            foreach (var sql in statements)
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
    }

    private static (Manifest? Manifest, string? Failure) Read(string point)
    {
        try
        {
            var manifestPath = Path.Combine(point, ManifestName);
            if (!File.Exists(manifestPath)) return (null, "The restore point has no manifest.");
            var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath));
            if (manifest is null) return (null, "The restore point's manifest is empty.");
            if (manifest.Version != ManifestVersion)
                return (null, "Another version of Motif wrote the restore point, so this one cannot restore it. The project as it " +
                    $"was before that Apply is kept in {Path.Combine(point, FwDataName)}.");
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

    private static CommandOutcome<StoreRestorePointResponse> InUse(ProjectLocator project, string storePath) =>
        Refuse(RefusalCodes.ProjectInUse, FailureReason.Busy,
            ProjectStoreCommand.ProjectInUseMessage(project.FullFwDataPath, "restore the project") + " Nothing was changed.",
            project, storePath);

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
        long FwDataBytes, string FwDataSha256, long RowsBytes, string RowsSha256, string? ProjectGuid, string? PostApplySha256,
        string? AfterIssueWritesSha256 = null, string? KeptFileName = null);
}
