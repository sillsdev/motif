using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Trait("MotifTestLevel", "Unit")]
public sealed class StatusCommandTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-status-test-");

    public StatusCommandTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private string CreateFakeProject(string name = "Sample")
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        var fwData = Path.Combine(dir, name + ".fwdata");
        File.WriteAllText(fwData, "<languageproject />");
        return fwData;
    }

    private static (string StorePath, string WorkspaceKey) SeedStore(
        string fwData,
        bool withBaseline = false,
        string? pendingReceiptId = null,
        long? recordedSize = null,
        DateTimeOffset? recordedWriteUtc = null)
    {
        var located = ProjectStoreCommand.LocateProject(fwData);
        Assert.True(located.Succeeded, located.Refusal?.Message);
        var project = located.Value!;
        var storePath = ProjectDatabaseCatalog.DatabasePathFor(project);
        var workspaceKey = ProjectWorkspaceKey.Compute(project);

        using var database = MotifDatabase.OpenOwned(storePath, project, MotifSchema.CurrentSchema, MotifProductVersion.Current);
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();

        var writeUtc = recordedWriteUtc ?? new DateTimeOffset(File.GetLastWriteTimeUtc(fwData), TimeSpan.Zero);
        if (withBaseline)
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO Baselines (ProjectKey, ProjectIdentity, SemanticSnapshotDigest, ProjectionVersion,
                    CapturedUtc, BundleDigest, RootDirectory, FwDataPath, PublishedUtc, SourceLastWriteUtc)
                VALUES ($projectKey, $identity, $digest, 'v1', $pubUtc, $bundle, $root, $fwData, $pubUtc, $sourceUtc);
                """;
            insert.Parameters.AddWithValue("$projectKey", workspaceKey);
            insert.Parameters.AddWithValue("$identity", project.FieldWorksProjectIdentity);
            insert.Parameters.AddWithValue("$digest", "sha256:" + new string('0', 64));
            insert.Parameters.AddWithValue("$bundle", "sha256:" + new string('1', 64));
            insert.Parameters.AddWithValue("$root", Path.GetDirectoryName(fwData)!);
            insert.Parameters.AddWithValue("$fwData", fwData);
            insert.Parameters.AddWithValue("$sourceUtc", writeUtc.UtcDateTime.ToString("O"));
            insert.Parameters.AddWithValue("$pubUtc", writeUtc.UtcDateTime.ToString("O"));
            insert.ExecuteNonQuery();
        }

        if (pendingReceiptId is not null || recordedSize is not null)
        {
            var size = recordedSize ?? new FileInfo(fwData).Length;
            var stampJson = JsonSerializer.Serialize(new
            {
                Digest = "sha256:00",
                Files = new[] { new { Name = "project", Length = size, LastWriteTicks = writeUtc.UtcDateTime.Ticks } },
            });
            using var insertProgress = connection.CreateCommand();
            insertProgress.Transaction = transaction;
            insertProgress.CommandText = """
                INSERT INTO ProgressState (Id, Revision, ContentRevision, JudgementRevision, SourceLastWriteUtc,
                    PendingReceiptId, TotalsJson, ExcludedJson, SourceIdentityJson)
                VALUES (1, 'r1', 'c1', 'j1', $sourceUtc, $pending, '{}', '{}', $identity)
                ON CONFLICT(Id) DO UPDATE SET
                    PendingReceiptId = excluded.PendingReceiptId,
                    SourceLastWriteUtc = excluded.SourceLastWriteUtc,
                    SourceIdentityJson = excluded.SourceIdentityJson;
                """;
            insertProgress.Parameters.AddWithValue("$sourceUtc", writeUtc.UtcDateTime.ToString("O"));
            insertProgress.Parameters.AddWithValue("$pending", (object?)pendingReceiptId ?? DBNull.Value);
            insertProgress.Parameters.AddWithValue("$identity", stampJson);
            insertProgress.ExecuteNonQuery();
        }

        transaction.Commit();
        return (storePath, workspaceKey);
    }

    [Fact]
    public void MissingProjectRefuses()
    {
        var missing = Path.Combine(_root, "Missing.fwdata");
        var outcome = StatusCommand.Read(new StatusRequest(missing));
        Assert.False(outcome.Succeeded);
        Assert.NotNull(outcome.Refusal);
    }

    [Fact]
    public void ReportsMissingBaselineWithoutCreatingStoreOrClaimingRebuilt()
    {
        var fwData = CreateFakeProject("Koro");
        File.WriteAllText(fwData + ".lock", "123");
        ProjectReconciliationMarker.Mark(fwData);

        var restoreDir = ApplyRestorePoint.FolderFor(fwData);
        Directory.CreateDirectory(Path.Combine(restoreDir, "rp-20261229T000000Z-a"));
        Directory.CreateDirectory(Path.Combine(restoreDir, "rp-20261229T010000Z-b"));

        var outcome = StatusCommand.Read(new StatusRequest(fwData));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var status = outcome.Value!;
        Assert.Equal(MachineScope.FullPath(fwData), status.ProjectPath);
        Assert.True(status.FlexOpen);
        Assert.Equal("needs-resync", status.CacheState);
        Assert.Contains(ProjectReconciliationMarker.PathFor(fwData), status.NextCommand, StringComparison.Ordinal);
        Assert.Contains($"motif proposals --project \"{MachineScope.FullPath(fwData)}\"", status.NextCommand, StringComparison.Ordinal);
        Assert.DoesNotContain("motif baseline capture", status.NextCommand, StringComparison.Ordinal);
        Assert.DoesNotContain("--repair", status.NextCommand, StringComparison.Ordinal);
        Assert.True(status.ReconciliationNeeded);
        Assert.Equal(2, status.PendingUndoCount);
        Assert.Equal(0, status.StaleLocksCleared);
        Assert.False(status.Repaired);
        Assert.True(ProjectReconciliationMarker.Exists(fwData));
        Assert.True(File.Exists(fwData + ".lock"));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(fwData)!, "Koro.motif.db")));
        Assert.False(Directory.Exists(StatusCommand.MotifDirFor(fwData)));
    }

    [Fact]
    public void MissingStoreWithoutReconciliationReportsMissingBaselineAndCaptureNextCommand()
    {
        var fwData = CreateFakeProject("NoStore");
        var outcome = StatusCommand.Read(new StatusRequest(fwData));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var status = outcome.Value!;
        Assert.Equal("missing-baseline", status.CacheState);
        Assert.Contains("motif baseline capture", status.NextCommand, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(fwData)!, "NoStore.motif.db")));
    }

    [Fact]
    public void ReadOnlyStatusNeverDeletesStaleTrialLocksAndRepairClearsOnlyStaleTrialLocks()
    {
        var fwData = CreateFakeProject("Locks");
        SeedStore(fwData, withBaseline: true, recordedSize: new FileInfo(fwData).Length);
        var motifDir = StatusCommand.MotifDirFor(fwData);
        Directory.CreateDirectory(motifDir);

        var staleTrial = Path.Combine(motifDir, "trial.lock");
        var staleNamedTrial = Path.Combine(motifDir, "job-42.trial.lock");
        var liveTrial = Path.Combine(motifDir, "live.trial.lock");
        var applyLock = Path.Combine(motifDir, "apply.lock");
        var trialApplyLock = Path.Combine(motifDir, "apply.trial.lock");
        var flexLock = fwData + ".lock";

        File.WriteAllText(staleTrial, JsonSerializer.Serialize(new { pid = 999999 }));
        File.WriteAllText(staleNamedTrial, "999998");
        File.WriteAllText(liveTrial, JsonSerializer.Serialize(new { pid = Environment.ProcessId }));
        File.WriteAllText(applyLock, JsonSerializer.Serialize(new { pid = 999997 }));
        File.WriteAllText(trialApplyLock, JsonSerializer.Serialize(new { pid = 999996 }));
        File.WriteAllText(flexLock, "flex");

        // Strictly read-only: nothing is deleted.
        var readOnly = StatusCommand.Read(new StatusRequest(fwData));
        Assert.True(readOnly.Succeeded, readOnly.Refusal?.Message);
        Assert.Equal(0, readOnly.Value!.StaleLocksCleared);
        Assert.False(readOnly.Value.Repaired);
        Assert.Equal("healthy", readOnly.Value.CacheState);
        Assert.True(File.Exists(staleTrial));
        Assert.True(File.Exists(staleNamedTrial));

        // Explicit --repair clears stale Trial locks only and verifies SQLite integrity.
        var repaired = StatusCommand.Read(new StatusRequest(fwData, Repair: true));
        Assert.True(repaired.Succeeded, repaired.Refusal?.Message);
        var status = repaired.Value!;
        Assert.True(status.Repaired);
        Assert.Equal(2, status.StaleLocksCleared);
        Assert.Contains("verified Motif store integrity (ok)", status.RepairSummary, StringComparison.Ordinal);
        Assert.False(File.Exists(staleTrial));
        Assert.False(File.Exists(staleNamedTrial));
        Assert.True(File.Exists(liveTrial));
        Assert.True(File.Exists(applyLock));
        Assert.True(File.Exists(trialApplyLock));
        Assert.True(File.Exists(flexLock));
    }

    [Fact]
    public void DetectsStaleStateFromFwDataSizeChangeWithoutWaitingForMtime()
    {
        var fwData = CreateFakeProject("SizeChanged");
        var originalWrite = new DateTimeOffset(File.GetLastWriteTimeUtc(fwData), TimeSpan.Zero);
        var originalSize = new FileInfo(fwData).Length;
        SeedStore(fwData, withBaseline: true, recordedSize: originalSize, recordedWriteUtc: originalWrite);

        var healthy = StatusCommand.Read(new StatusRequest(fwData));
        Assert.True(healthy.Succeeded, healthy.Refusal?.Message);
        Assert.Equal("healthy", healthy.Value!.CacheState);
        Assert.False(healthy.Value.ExternalChangeDetected);
        Assert.Null(healthy.Value.NextCommand);

        // Change file size while keeping mtime identical.
        File.WriteAllText(fwData, "<languageproject><edited /></languageproject>");
        File.SetLastWriteTimeUtc(fwData, originalWrite.UtcDateTime);

        var stale = StatusCommand.Read(new StatusRequest(fwData));
        Assert.True(stale.Succeeded, stale.Refusal?.Message);
        Assert.Equal("stale", stale.Value!.CacheState);
        Assert.True(stale.Value.ExternalChangeDetected);
        Assert.Contains("motif baseline capture", stale.Value.NextCommand, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportsNeedsResyncWhenPendingReceiptExistsInStore()
    {
        var fwData = CreateFakeProject("PendingReceipt");
        SeedStore(fwData, withBaseline: true, pendingReceiptId: "rcpt-42");

        var outcome = StatusCommand.Read(new StatusRequest(fwData));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal("needs-resync", outcome.Value!.CacheState);
        Assert.Equal($"motif baseline capture --project \"{MachineScope.FullPath(fwData)}\"", outcome.Value.NextCommand);
    }

    [Fact]
    public void NewerStoreVersionReportsNeedsResyncWithUpgradeMotifGuidanceNotRestoreOrRepair()
    {
        var fwData = CreateFakeProject("NewerStore");
        var (storePath, _) = SeedStore(fwData, withBaseline: false);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = storePath, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite, Pooling = false,
            }.ToString()))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"PRAGMA user_version = {MotifSchema.CurrentSchema + 1};";
            cmd.ExecuteNonQuery();
        }

        var read = StatusCommand.Read(new StatusRequest(fwData));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Equal("needs-resync", read.Value!.CacheState);
        Assert.Contains("newer Motif", read.Value.NextCommand, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--repair", read.Value.NextCommand, StringComparison.Ordinal);

        var repair = StatusCommand.Read(new StatusRequest(fwData, Repair: true));
        Assert.True(repair.Succeeded, repair.Refusal?.Message);
        Assert.Equal("needs-resync", repair.Value!.CacheState);
        Assert.False(repair.Value.Repaired);
        Assert.Contains("newer Motif", repair.Value.NextCommand, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("store restore", repair.Value.NextCommand, StringComparison.Ordinal);
    }

    [Fact]
    public void CorruptStoreReportsNeedsResyncAndRepairRefusesToClaimRecovered()
    {
        var fwData = CreateFakeProject("Corrupt");
        var storePath = Path.Combine(Path.GetDirectoryName(fwData)!, "Corrupt.motif.db");
        File.WriteAllText(storePath, "not a sqlite database");

        var read = StatusCommand.Read(new StatusRequest(fwData));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Equal("needs-resync", read.Value!.CacheState);
        Assert.Contains("--repair", read.Value.NextCommand, StringComparison.Ordinal);

        var repair = StatusCommand.Read(new StatusRequest(fwData, Repair: true));
        Assert.True(repair.Succeeded, repair.Refusal?.Message);
        Assert.Equal("needs-resync", repair.Value!.CacheState);
        Assert.False(repair.Value.Repaired);
        Assert.Contains("motif store restore", repair.Value.NextCommand, StringComparison.Ordinal);
    }
}
