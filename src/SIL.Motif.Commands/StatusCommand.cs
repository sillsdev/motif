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
/// Reads live project status for people, assistants, and host hooks without mutating <c>.fwdata</c>.
/// Clears stale Trial lock files only and never clears an interrupted Apply marker or lock.
/// </summary>
public static class StatusCommand
{
    private static readonly TimeSpan ExternalEditTolerance = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan UnpidStaleTrialLockAge = TimeSpan.FromHours(1);

    /// <summary>Returns the <c>.motif/active-state.json</c> path beside a FieldWorks project.</summary>
    public static string ActiveStatePathFor(string fwDataPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fwDataPath);
        var full = MachineScope.FullPath(fwDataPath);
        return Path.Combine(Path.GetDirectoryName(full)!, ".motif", "active-state.json");
    }

    /// <summary>Returns the <c>.motif</c> folder beside a FieldWorks project.</summary>
    public static string MotifDirFor(string fwDataPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fwDataPath);
        var full = MachineScope.FullPath(fwDataPath);
        return Path.Combine(Path.GetDirectoryName(full)!, ".motif");
    }

    /// <summary>Reads the project status snapshot and auto-clears stale Trial locks only.</summary>
    public static CommandOutcome<StatusResponse> Read(StatusRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<StatusResponse>.Refused(located.Refusal!);

        var project = located.Value!;
        var fwDataPath = project.FullFwDataPath;
        var flexOpen = File.Exists(fwDataPath + ".lock");
        var reconciliationNeeded = ProjectReconciliationMarker.Exists(fwDataPath);
        var staleLocksCleared = ClearStaleTrialLocks(fwDataPath);
        var pendingUndoCount = ApplyRestorePoint.ListPoints(fwDataPath).Count;
        var fwDataLastWriteUtc = File.Exists(fwDataPath)
            ? new DateTimeOffset(File.GetLastWriteTimeUtc(fwDataPath), TimeSpan.Zero)
            : (DateTimeOffset?)null;

        var activeState = ReadActiveState(fwDataPath);

        var cacheState = "fresh";
        var externalChangeDetected = false;
        StatusActiveJob? activeJob = null;
        StatusSavedChange? lastSavedChange = null;
        DateTimeOffset? lastKnownWriteUtc = null;

        var storePath = ProjectDatabaseCatalog.DatabasePathFor(project);
        try
        {
            if (!MotifDatabase.Exists(storePath, project))
            {
                cacheState = "rebuilt";
            }
            else
            {
                using var database = MotifDatabase.OpenExistingReadOnly(storePath, project);
                var workspaceKey = ProjectWorkspaceKey.Compute(project);
                var baseline = new BaselineRepository(database).GetCurrentPublished(workspaceKey);
                if (baseline?.SourceLastWriteUtc is { } baselineUtc)
                    lastKnownWriteUtc = baselineUtc;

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
        catch (Exception ex) when (ex is SqliteException or InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or MotifStoreVersionException or MotifStoreLockException)
        {
            cacheState = "rebuilt";
        }

        if (activeState is not null)
        {
            if (lastKnownWriteUtc is null && activeState.LastCaptureOrApplyUtc is { } stateUtc)
                lastKnownWriteUtc = stateUtc;
            if (activeJob is null && activeState.ActiveJob is { } stateJob)
                activeJob = reconciliationNeeded || HasApplyLock(fwDataPath)
                    ? stateJob with { SafeToClose = false }
                    : stateJob;
            if (lastSavedChange is null && activeState.LastSavedChange is { } stateChange)
                // Never claim applied: true solely from active-state.json without an atomic Receipt.
                lastSavedChange = stateChange with { Applied = false };
        }

        if (fwDataLastWriteUtc is { } currentWriteUtc && lastKnownWriteUtc is { } knownWriteUtc &&
            currentWriteUtc > knownWriteUtc + ExternalEditTolerance)
        {
            externalChangeDetected = true;
            if (cacheState == "fresh")
                cacheState = "resynced";
        }

        if (cacheState == "fresh" && activeState?.ExternalChangeDetected == true)
        {
            externalChangeDetected = true;
            cacheState = "resynced";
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
            staleLocksCleared));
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

    private sealed record ActiveStateOverlay(
        StatusActiveJob? ActiveJob,
        StatusSavedChange? LastSavedChange,
        DateTimeOffset? LastCaptureOrApplyUtc,
        bool ExternalChangeDetected);

    private static ActiveStateOverlay? ReadActiveState(string fwDataPath)
    {
        var path = ActiveStatePathFor(fwDataPath);
        if (!File.Exists(path)) return null;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            StatusActiveJob? activeJob = null;
            if (root.TryGetProperty("activeJob", out var jobEl) && jobEl.ValueKind == JsonValueKind.Object)
            {
                var id = jobEl.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "active" : "active";
                var step = jobEl.TryGetProperty("step", out var stepEl) && stepEl.TryGetInt32(out var s) ? s : 0;
                var totalSteps = jobEl.TryGetProperty("totalSteps", out var totalEl) && totalEl.TryGetInt32(out var t) && t > 0 ? t : 1;
                int? eta = jobEl.TryGetProperty("etaSeconds", out var etaEl) && etaEl.TryGetInt32(out var e) ? e : null;
                var safe = !jobEl.TryGetProperty("safeToClose", out var safeEl) || safeEl.ValueKind != JsonValueKind.False;
                activeJob = new StatusActiveJob(id, step, totalSteps, eta, safe);
            }

            StatusSavedChange? savedChange = null;
            DateTimeOffset? lastUtc = null;
            if (root.TryGetProperty("lastSavedChange", out var savedEl) && savedEl.ValueKind == JsonValueKind.Object)
            {
                var name = savedEl.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "unknown" : "unknown";
                var ts = savedEl.TryGetProperty("timestamp", out var tsEl) ? tsEl.GetString() ?? string.Empty : string.Empty;
                savedChange = new StatusSavedChange(name, ts, Applied: false);
                if (DateTimeOffset.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedTs))
                    lastUtc = parsedTs;
            }

            if (root.TryGetProperty("lastCaptureUtc", out var capEl) && capEl.GetString() is { Length: > 0 } capStr &&
                DateTimeOffset.TryParse(capStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var capUtc))
            {
                if (lastUtc is null || capUtc > lastUtc) lastUtc = capUtc;
            }

            var external = root.TryGetProperty("externalChangeDetected", out var extEl) && extEl.ValueKind == JsonValueKind.True;
            return new ActiveStateOverlay(activeJob, savedChange, lastUtc, external);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
