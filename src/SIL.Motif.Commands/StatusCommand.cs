using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// Reads live project status for people, assistants, and host hooks from <c>Project.motif.db</c>
/// and fast <c>(size, mtime)</c> metadata on <c>.fwdata</c> (never hashing <c>.fwdata</c>).
/// Strictly read-only by default; only <c>--repair</c> clears stale Trial locks or runs store recovery.
/// </summary>
public static class StatusCommand
{
    private static readonly TimeSpan ExternalEditTolerance = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan UnpidStaleTrialLockAge = TimeSpan.FromHours(1);

    /// <summary>Returns the <c>.motif</c> folder beside a FieldWorks project.</summary>
    public static string MotifDirFor(string fwDataPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fwDataPath);
        var full = MachineScope.FullPath(fwDataPath);
        return Path.Combine(Path.GetDirectoryName(full)!, ".motif");
    }

    /// <summary>
    /// Reads the project status snapshot without modifying <c>.fwdata</c>, <c>Project.motif.db</c>,
    /// or lock files.
    /// </summary>
    public static CommandOutcome<StatusResponse> Read(StatusRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<StatusResponse>.Refused(located.Refusal!);

        return InspectReadOnly(located.Value!, staleLocksCleared: 0, repaired: false, repairSummary: null, rebuiltStore: false, out _);
    }

    /// <summary>
    /// Explicitly clears stale Trial locks, recovers or upgrades an older Motif store, and verifies SQLite integrity.
    /// </summary>
    public static CommandOutcome<StatusResponse> Repair(string projectPath)
    {
        var located = ProjectStoreCommand.LocateProject(projectPath);
        if (!located.Succeeded) return CommandOutcome<StatusResponse>.Refused(located.Refusal!);

        return RepairProject(located.Value!);
    }

    /// <summary>
    /// Reads live status and <c>ProgressState.PendingReceiptId</c> in a single read-only store open for hooks.
    /// </summary>
    public static (StatusResponse Status, string? PendingReceiptId)? ReadForHook(string? fwDataPath)
    {
        if (string.IsNullOrWhiteSpace(fwDataPath)) return null;
        var located = ProjectStoreCommand.LocateProject(fwDataPath);
        if (!located.Succeeded) return null;
        var outcome = InspectReadOnly(located.Value!, staleLocksCleared: 0, repaired: false, repairSummary: null, rebuiltStore: false, out var pendingReceiptId);
        return outcome.Succeeded ? (outcome.Value!, pendingReceiptId) : null;
    }

    /// <summary>
    /// Reads <c>ProgressState.PendingReceiptId</c> directly from <c>Project.motif.db</c> without writing.
    /// Returns <see langword="null"/> when no project, store, or pending receipt exists.
    /// </summary>
    public static string? ReadPendingReceiptId(string? fwDataPath)
    {
        if (string.IsNullOrWhiteSpace(fwDataPath)) return null;
        try
        {
            var located = ProjectStoreCommand.LocateProject(fwDataPath);
            if (!located.Succeeded) return null;
            var project = located.Value!;
            var storePath = ProjectDatabaseCatalog.DatabasePathFor(project);
            if (!MotifDatabase.Exists(storePath, project)) return null;
            using var database = MotifDatabase.OpenExistingReadOnly(storePath, project);
            return ReadProgressSnapshot(database)?.PendingReceiptId;
        }
        catch (Exception ex) when (ex is SqliteException or InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or MotifStoreVersionException or MotifStoreLockException)
        {
            return null;
        }
    }

    private static CommandOutcome<StatusResponse> RepairProject(ProjectLocator project)
    {
        using var writes = ReadVerbStoreAccess.AllowWrites();
        var fwDataPath = project.FullFwDataPath;
        var staleLocksCleared = ClearStaleTrialLocks(fwDataPath);
        var notes = new List<string>();
        if (staleLocksCleared > 0)
            notes.Add($"cleared {staleLocksCleared} stale Trial lock(s)");

        var openOutcome = ProjectStoreCommand.OpenAndUpgradeStore(fwDataPath, MotifProductVersion.CurrentText);
        if (!openOutcome.Succeeded)
        {
            var refusal = openOutcome.Refusal!;
            var nextCommand = refusal.Code switch
            {
                RefusalCodes.ProjectBusy => $"motif worker stop --project \"{fwDataPath}\"",
                RefusalCodes.StoreOtherVersion when refusal.Facts.ContainsKey(RefusalFactNames.StoreNewer) =>
                    "Install the newer Motif version that created this store (never delete or reset it).",
                RefusalCodes.StoreOtherVersion => $"motif open \"{fwDataPath}\"",
                RefusalCodes.StoreUpgradeDeletesResults => $"motif open \"{fwDataPath}\" --delete-saved-results",
                RefusalCodes.StoreOtherProject => $"motif store relocate --project \"{fwDataPath}\"",
                _ => $"motif store restore --project \"{fwDataPath}\" <backup-dir>",
            };
            notes.Add($"store recovery failed: {refusal.Message}");
            var summary = Capitalize(string.Join("; ", notes)) + ".";
            var failed = InspectReadOnly(project, staleLocksCleared, repaired: false, repairSummary: summary, rebuiltStore: false, out _);
            if (!failed.Succeeded) return failed;
            return CommandOutcome<StatusResponse>.Success(failed.Value! with
            {
                CacheState = "needs-resync",
                NextCommand = nextCommand,
                Repaired = false,
                RepairSummary = summary,
            });
        }

        var openState = openOutcome.Value!;
        var rebuiltStore = false;
        var repaired = staleLocksCleared > 0;
        if (openState.State == StoreOpenState.Absent)
        {
            notes.Add("no Motif store exists yet");
        }
        else
        {
            if (openState.State == StoreOpenState.Upgraded)
            {
                rebuiltStore = true;
                repaired = true;
                notes.Add($"upgraded Motif store from schema {openState.FromSchema} to {openState.ToSchema}");
            }

            var integrity = VerifyStoreIntegrity(project);
            if (!integrity.Ok)
            {
                notes.Add($"store integrity check failed: {integrity.Detail}");
                var summary = Capitalize(string.Join("; ", notes)) + ".";
                var bad = InspectReadOnly(project, staleLocksCleared, repaired: false, repairSummary: summary, rebuiltStore: false, out _);
                if (!bad.Succeeded) return bad;
                return CommandOutcome<StatusResponse>.Success(bad.Value! with
                {
                    CacheState = "needs-resync",
                    NextCommand = $"motif store restore --project \"{fwDataPath}\" <backup-dir>",
                    Repaired = false,
                    RepairSummary = summary,
                });
            }

            notes.Add("verified Motif store integrity (ok)");
        }

        if (notes.Count == 1 && staleLocksCleared == 0 && openState.State == StoreOpenState.Current)
            notes.Add("no repair was needed");

        var repairSummaryText = Capitalize(string.Join("; ", notes)) + ".";
        return InspectReadOnly(project, staleLocksCleared, repaired, repairSummaryText, rebuiltStore, out _);
    }

    private static CommandOutcome<StatusResponse> InspectReadOnly(
        ProjectLocator project,
        int staleLocksCleared,
        bool repaired,
        string? repairSummary,
        bool rebuiltStore,
        out string? pendingReceiptId)
    {
        var fwDataPath = project.FullFwDataPath;
        var flexOpen = File.Exists(fwDataPath + ".lock");
        var reconciliationNeeded = ProjectReconciliationMarker.Exists(fwDataPath);
        var pendingUndoCount = ApplyRestorePoint.ListPoints(fwDataPath).Count;
        var fileInfo = ReadFileInfo(fwDataPath);

        var cacheState = "healthy";
        string? nextCommand = null;
        var externalChangeDetected = false;
        StatusActiveJob? activeJob = null;
        StatusSavedChange? lastSavedChange = null;
        DateTimeOffset? lastKnownWriteUtc = null;
        ProgressFileStamp? recordedProjectStamp = null;
        pendingReceiptId = null;
        var hasBaseline = false;
        var storeReadable = false;
        string? storeProblem = null;

        var storePath = ProjectDatabaseCatalog.DatabasePathFor(project);
        try
        {
            if (!MotifDatabase.Exists(storePath, project))
            {
                cacheState = "missing-baseline";
                nextCommand = $"motif baseline capture --project \"{fwDataPath}\"";
            }
            else
            {
                using var database = MotifDatabase.OpenExistingReadOnly(storePath, project);
                storeReadable = true;
                var workspaceKey = ProjectWorkspaceKey.Compute(project);
                var baseline = new BaselineRepository(database).GetCurrentPublished(workspaceKey);
                if (baseline is not null)
                {
                    hasBaseline = true;
                    lastKnownWriteUtc = baseline.SourceLastWriteUtc;
                }

                var progress = ReadProgressSnapshot(database);
                if (progress is not null)
                {
                    pendingReceiptId = progress.PendingReceiptId;
                    recordedProjectStamp = progress.ProjectStamp;
                }

                var receipt = ReadLatestReceipt(database);
                if (receipt is not null)
                {
                    lastSavedChange = receipt.Value.Summary;
                    if (receipt.Value.TimestampUtc is { } receiptUtc &&
                        (lastKnownWriteUtc is null || receiptUtc > lastKnownWriteUtc))
                        lastKnownWriteUtc = receiptUtc;
                }

                var jobs = new JobRepository(database).ListActive(workspaceKey);
                if (jobs.Count > 0)
                    activeJob = ToActiveJob(jobs[0], reconciliationNeeded || HasApplyLock(fwDataPath));
            }
        }
        catch (MotifStoreLockException)
        {
            cacheState = "needs-resync";
            nextCommand = $"motif worker stop --project \"{fwDataPath}\"";
        }
        catch (MotifStoreVersionException ex) when (ex.Newer)
        {
            storeProblem = ex.Message;
            cacheState = "needs-resync";
            nextCommand = "Install the newer Motif version that created this store (never delete or reset it).";
        }
        catch (MotifStoreVersionException ex) when (ex.Upgradable)
        {
            storeProblem = ex.Message;
            cacheState = "needs-resync";
            nextCommand = $"motif open \"{fwDataPath}\"";
        }
        catch (Exception ex) when (ex is SqliteException or InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or MotifStoreVersionException)
        {
            if (ex is MotifStoreVersionException) storeProblem = ex.Message;
            cacheState = "needs-resync";
            nextCommand = $"motif status --project \"{fwDataPath}\" --repair";
        }

        if (storeReadable)
        {
            externalChangeDetected = CheckExternalChange(fileInfo, recordedProjectStamp, lastKnownWriteUtc);
            if (pendingReceiptId is not null)
            {
                cacheState = "needs-resync";
                nextCommand = $"motif baseline capture --project \"{fwDataPath}\"";
            }
            else if (!hasBaseline)
            {
                cacheState = "missing-baseline";
                nextCommand = $"motif baseline capture --project \"{fwDataPath}\"";
            }
            else if (externalChangeDetected)
            {
                cacheState = "stale";
                nextCommand = $"motif baseline capture --project \"{fwDataPath}\"";
            }
            else
            {
                cacheState = rebuiltStore ? "rebuilt" : "healthy";
                nextCommand = null;
            }
        }

        if (reconciliationNeeded)
        {
            cacheState = "needs-resync";
            nextCommand = $"Inspect {ProjectReconciliationMarker.PathFor(fwDataPath)} and run `motif proposals --project \"{fwDataPath}\"` to reconcile the unconfirmed Apply; do not retry Apply automatically.";
        }

        return CommandOutcome<StatusResponse>.Success(new StatusResponse(
            fwDataPath,
            flexOpen,
            externalChangeDetected,
            cacheState,
            activeJob,
            lastSavedChange,
            pendingUndoCount,
            reconciliationNeeded,
            staleLocksCleared,
            nextCommand,
            repaired,
            repairSummary,
            storeProblem));
    }

    private static (bool Ok, string Detail) VerifyStoreIntegrity(ProjectLocator project)
    {
        try
        {
            var storePath = ProjectDatabaseCatalog.DatabasePathFor(project);
            using var database = MotifDatabase.OpenExistingReadOnly(storePath, project);
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check;";
            var result = command.ExecuteScalar()?.ToString()?.Trim();
            return string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase)
                ? (true, "ok")
                : (false, result ?? "unknown result");
        }
        catch (Exception ex) when (ex is SqliteException or InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or MotifStoreVersionException or MotifStoreLockException)
        {
            return (false, ex.Message);
        }
    }

    private static (long Length, DateTimeOffset LastWriteUtc)? ReadFileInfo(string fwDataPath)
    {
        try
        {
            var info = new FileInfo(fwDataPath);
            if (!info.Exists) return null;
            return (info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool CheckExternalChange(
        (long Length, DateTimeOffset LastWriteUtc)? fileInfo,
        ProgressFileStamp? recordedProjectStamp,
        DateTimeOffset? lastKnownWriteUtc)
    {
        if (fileInfo is not { } live) return false;
        if (recordedProjectStamp is { } stamp)
        {
            if (live.Length != stamp.Length) return true;
            var deltaTicks = Math.Abs(live.LastWriteUtc.UtcDateTime.Ticks - stamp.LastWriteTicks);
            return deltaTicks > ExternalEditTolerance.Ticks;
        }

        if (lastKnownWriteUtc is { } knownWriteUtc)
            return live.LastWriteUtc > knownWriteUtc + ExternalEditTolerance;

        return false;
    }

    private sealed record ProgressSnapshot(string? PendingReceiptId, ProgressFileStamp? ProjectStamp);

    private static ProgressSnapshot? ReadProgressSnapshot(MotifDatabase database)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT PendingReceiptId, SourceIdentityJson FROM ProgressState WHERE Id = 1;";
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        var pendingReceiptId = reader.IsDBNull(0) ? null : reader.GetString(0);
        if (string.IsNullOrWhiteSpace(pendingReceiptId)) pendingReceiptId = null;
        var sourceIdentityJson = reader.IsDBNull(1) ? null : reader.GetString(1);
        var identity = ProgressSourceIdentity.Parse(sourceIdentityJson);
        var projectStamp = identity?.Files?.FirstOrDefault(file => string.Equals(file.Name, "project", StringComparison.Ordinal));
        return new ProgressSnapshot(pendingReceiptId, projectStamp);
    }

    /// <summary>
    /// Removes stale Trial lock files inside <c>.motif/</c>. Never removes Apply locks,
    /// <c>.fwdata.lock</c>, or reconciliation markers.
    /// </summary>
    internal static int ClearStaleTrialLocks(string fwDataPath)
    {
        var motifDir = MotifDirFor(fwDataPath);
        if (!Directory.Exists(motifDir)) return 0;

        var cleared = 0;
        var now = DateTime.UtcNow;
        IEnumerable<string> lockFiles;
        try
        {
            lockFiles = Directory.EnumerateFiles(motifDir, "*.lock").ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        foreach (var file in lockFiles)
        {
            var name = Path.GetFileName(file);
            if (!IsTrialLockFileName(name)) continue;
            if (IsStaleLockFile(file, now))
            {
                try
                {
                    File.Delete(file);
                    cleared++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        return cleared;
    }

    private static bool IsTrialLockFileName(string fileName)
    {
        if (fileName.Contains("apply", StringComparison.OrdinalIgnoreCase)) return false;
        return string.Equals(fileName, "trial.lock", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".trial.lock", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasApplyLock(string fwDataPath)
    {
        if (ProjectApplyLease.ReadHolder(fwDataPath) is not null)
            return true;

        var motifDir = MotifDirFor(fwDataPath);
        if (!Directory.Exists(motifDir)) return false;
        try
        {
            return Directory.EnumerateFiles(motifDir, "*.lock")
                .Any(file => Path.GetFileName(file).Contains("apply", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsStaleLockFile(string path, DateTime nowUtc)
    {
        string content;
        try { content = File.ReadAllText(path).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        var pid = TryExtractPid(content);
        if (pid is { } parsedPid)
            return !IsProcessAlive(parsedPid);

        try
        {
            var lastWriteUtc = File.GetLastWriteTimeUtc(path);
            return nowUtc - lastWriteUtc > UnpidStaleTrialLockAge;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static int? TryExtractPid(string content)
    {
        if (string.IsNullOrEmpty(content)) return null;
        if (int.TryParse(content, NumberStyles.Integer, CultureInfo.InvariantCulture, out var barePid) && barePid > 0)
            return barePid;
        try
        {
            using var doc = JsonDocument.Parse(content);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("pid", out var pidProp) &&
                pidProp.ValueKind == JsonValueKind.Number &&
                pidProp.TryGetInt32(out var jsonPid) &&
                jsonPid > 0)
                return jsonPid;
        }
        catch (JsonException)
        {
        }
        return null;
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid == Environment.ProcessId) return true;
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
        catch (Exception ex) when (ex is Win32Exception or NotSupportedException)
        {
            // Fail safe: if we cannot inspect a process, treat it as alive rather than deleting its lock.
            return true;
        }
    }

    private static StatusActiveJob ToActiveJob(JobRecord job, bool unsafeToClose)
    {
        var step = job.Status == JobStatus.Running ? 1 : 0;
        var totalSteps = 1;
        int? etaSeconds = null;

        if (!string.IsNullOrWhiteSpace(job.ProgressJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(job.ProgressJson);
                var root = doc.RootElement;
                if (root.TryGetProperty("step", out var stepProp) && stepProp.TryGetInt32(out var parsedStep))
                    step = parsedStep;
                if (root.TryGetProperty("steps", out var stepsProp) && stepsProp.TryGetInt32(out var parsedSteps) && parsedSteps > 0)
                    totalSteps = parsedSteps;
                else if (root.TryGetProperty("totalSteps", out var totalProp) && totalProp.TryGetInt32(out var parsedTotal) && parsedTotal > 0)
                    totalSteps = parsedTotal;
                if (root.TryGetProperty("etaSeconds", out var etaProp) && etaProp.TryGetInt32(out var parsedEta))
                    etaSeconds = parsedEta;
            }
            catch (JsonException)
            {
            }
        }

        // Worker jobs operate on scratch copies so closing the assistant is safe unless Apply is in flight.
        return new StatusActiveJob(job.JobId, step, totalSteps, etaSeconds, !unsafeToClose);
    }

    private static (StatusSavedChange Summary, DateTimeOffset? TimestampUtc)? ReadLatestReceipt(MotifDatabase database)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.ProposalId, p.Label, r.ReceiptJson, r.RecordedUtc
            FROM Receipts r
            LEFT JOIN Proposals p ON p.ProposalId = r.ProposalId
            ORDER BY r.RecordedUtc DESC
            LIMIT 1;
            """;
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        var proposalId = reader.GetString(0);
        var label = reader.IsDBNull(1) ? null : reader.GetString(1);
        var receiptJson = reader.GetString(2);
        var recordedUtc = reader.GetString(3);

        var applied = true;
        var timestamp = recordedUtc;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("applied", out var appliedProp) && appliedProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                applied = appliedProp.GetBoolean();
            if (root.TryGetProperty("AppliedLogEntry", out var entry) &&
                entry.ValueKind == JsonValueKind.Object &&
                entry.TryGetProperty("TimestampUtc", out var tsProp) &&
                tsProp.GetString() is { Length: > 0 } entryTs)
                timestamp = entryTs;
        }
        catch (JsonException)
        {
            applied = false;
        }

        var name = string.IsNullOrWhiteSpace(label) ? proposalId : label;
        // Use post-save RecordedUtc so clean Applies taking >1s do not look stale.
        DateTimeOffset? parsedTimestamp = DateTimeOffset.TryParse(
            recordedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var recordedDt)
            ? recordedDt
            : DateTimeOffset.TryParse(
                timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
                ? dt
                : null;
        return (new StatusSavedChange(name, timestamp, applied), parsedTimestamp);
    }

    private static string Capitalize(string value) =>
        string.IsNullOrEmpty(value) ? value : char.ToUpperInvariant(value[0]) + value[1..];
}
