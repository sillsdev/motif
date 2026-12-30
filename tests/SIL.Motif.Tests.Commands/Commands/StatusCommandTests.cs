using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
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

    [Fact]
    public void MissingProjectRefuses()
    {
        var missing = Path.Combine(_root, "Missing.fwdata");
        var outcome = StatusCommand.Read(new StatusRequest(missing));
        Assert.False(outcome.Succeeded);
        Assert.NotNull(outcome.Refusal);
    }

    [Fact]
    public void ReportsFlexLockReconciliationRestorePointsAndMissingCacheState()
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
        Assert.Equal("rebuilt", status.CacheState);
        Assert.True(status.ReconciliationNeeded);
        Assert.Equal(2, status.PendingUndoCount);
        Assert.True(ProjectReconciliationMarker.Exists(fwData));
        Assert.True(File.Exists(fwData + ".lock"));
    }

    [Fact]
    public void ClearsOnlyStaleTrialLocksAndNeverTouchesApplyOrFlexLocks()
    {
        var fwData = CreateFakeProject("Locks");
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

        var outcome = StatusCommand.Read(new StatusRequest(fwData));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var status = outcome.Value!;

        Assert.Equal(2, status.StaleLocksCleared);
        Assert.False(File.Exists(staleTrial));
        Assert.False(File.Exists(staleNamedTrial));
        Assert.True(File.Exists(liveTrial));
        Assert.True(File.Exists(applyLock));
        Assert.True(File.Exists(trialApplyLock));
        Assert.True(File.Exists(flexLock));
    }

    [Fact]
    public void ReadsActiveStateWithoutClaimingAppliedWithoutAReceipt()
    {
        var fwData = CreateFakeProject("Overlay");
        var motifDir = StatusCommand.MotifDirFor(fwData);
        Directory.CreateDirectory(motifDir);

        var earlier = DateTimeOffset.UtcNow.AddHours(-2);
        File.SetLastWriteTimeUtc(fwData, DateTime.UtcNow);
        File.WriteAllText(StatusCommand.ActiveStatePathFor(fwData), JsonSerializer.Serialize(new
        {
            lastCaptureUtc = earlier.ToString("O"),
            activeJob = new { id = "job-9", step = 2, totalSteps = 4, etaSeconds = 12, safeToClose = true },
            lastSavedChange = new { name = "Add plural", timestamp = earlier.ToString("O"), applied = true },
        }));

        var outcome = StatusCommand.Read(new StatusRequest(fwData));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var status = outcome.Value!;

        Assert.True(status.ExternalChangeDetected);
        Assert.NotNull(status.ActiveJob);
        Assert.Equal("job-9", status.ActiveJob!.Id);
        Assert.Equal(2, status.ActiveJob.Step);
        Assert.Equal(4, status.ActiveJob.TotalSteps);
        Assert.Equal(12, status.ActiveJob.EtaSeconds);
        Assert.True(status.ActiveJob.SafeToClose);
        Assert.NotNull(status.LastSavedChange);
        Assert.Equal("Add plural", status.LastSavedChange!.Name);
        Assert.False(status.LastSavedChange.Applied);
    }

    [Fact]
    public void MarksActiveJobUnsafeToCloseWhenApplyLockOrReconciliationExists()
    {
        var fwData = CreateFakeProject("Unsafe");
        var motifDir = StatusCommand.MotifDirFor(fwData);
        Directory.CreateDirectory(motifDir);
        File.WriteAllText(Path.Combine(motifDir, "apply.lock"), "999995");
        File.WriteAllText(StatusCommand.ActiveStatePathFor(fwData), JsonSerializer.Serialize(new
        {
            activeJob = new { id = "job-apply", step = 1, totalSteps = 2, safeToClose = true },
        }));

        var outcome = StatusCommand.Read(new StatusRequest(fwData));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.NotNull(outcome.Value!.ActiveJob);
        Assert.False(outcome.Value.ActiveJob!.SafeToClose);
    }

    [Fact]
    public void MarksActiveJobUnsafeToCloseWhenProjectApplyLeaseIsHeld()
    {
        var fwData = CreateFakeProject("Leased");
        var motifDir = StatusCommand.MotifDirFor(fwData);
        Directory.CreateDirectory(motifDir);
        File.WriteAllText(StatusCommand.ActiveStatePathFor(fwData), JsonSerializer.Serialize(new
        {
            activeJob = new { id = "job-during-apply", step = 1, totalSteps = 2, safeToClose = true },
        }));

        using var lease = ProjectApplyLease.TryAcquire(fwData);
        Assert.NotNull(lease);

        var outcome = StatusCommand.Read(new StatusRequest(fwData));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.NotNull(outcome.Value!.ActiveJob);
        Assert.False(outcome.Value.ActiveJob!.SafeToClose);
    }
}
