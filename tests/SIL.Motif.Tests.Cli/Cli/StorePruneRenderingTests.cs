using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class StorePruneRenderingTests
{
    [Fact]
    public void PruneTextReportsDirectoryCountsAndIncompleteReclamation()
    {
        var result = CommandTextRenderer.Render(CommandOutcome<StorePruneResponse>.Success(
            new StorePruneResponse(2, 300, 200, false, 3, 4, 500, false, "/fixture/runs", Applied: true)), asJson: false);

        Assert.Contains("Removed 2 Assessments and 3 invocation directories", result.Output);
        Assert.Contains("kept 4 unowned directories (500 bytes) in /fixture/runs", result.Output);
        Assert.Contains("store: 300 to 200 bytes", result.Output);
        Assert.Contains("The unowned directory size is incomplete", result.Output);
        Assert.Contains("Reclamation is incomplete", result.Output);
    }

    [Fact]
    public void PlanTextSaysNothingWasWrittenAndNamesThePlanToApply()
    {
        var result = CommandTextRenderer.Render(CommandOutcome<StorePruneResponse>.Success(
            new StorePruneResponse(2, 300, 300, true, PlanId: "plan-abc", AssessmentBytesRemoved: 40, SourcesRemoved: 1,
                UserDataBytesRemoved: 900, UserDataBytesKept: 5000, BytesInUse: 260,
                UserDataGroups: [new SweepGroup("assessment-sources", "removed", "unreferenced", 1, 900),
                    new SweepGroup("assessment-sources", "kept", "referenced", 1, 5000)],
                Retained: [new SweepRetained("assessment-sources", "abc.json", 5000,
                    ["koro.motif.db: Trial job job-1"], 2)])), asJson: false);

        Assert.Contains("Plan plan-abc, no store changed. Would remove 2 Assessments (about 40 bytes)", result.Output);
        Assert.Contains("store prune --apply --plan plan-abc", result.Output);
        Assert.Contains("assessment-sources would remove unreferenced: 1 entries, 900 bytes", result.Output);
        Assert.Contains("assessment-sources keep referenced: 1 entries, 5000 bytes", result.Output);
        Assert.Contains("abc.json (5000 bytes) is kept by: koro.motif.db: Trial job job-1 (and 2 more)", result.Output);
    }

    [Fact]
    public void PruneTextReportsWhatWasKeptByReason()
    {
        var result = CommandTextRenderer.Render(CommandOutcome<StorePruneResponse>.Success(
            new StorePruneResponse(0, 300, 200, true, 0, 0, 0, true, "/fixture/runs", BytesInUse: 150,
                AssessmentsKept: new Dictionary<string, int> { ["openProposal"] = 3 },
                RunDirectoriesKept: new Dictionary<string, int> { ["referenced"] = 2 },
                SourcesRemoved: 4, BaselinesRemoved: 1, UserDataBytesRemoved: 900, UserDataBytesKept: 50,
                UserDataKept: new Dictionary<string, int> { ["inUse"] = 1 }, Applied: true)), asJson: false);

        Assert.DoesNotContain("budget", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Kept Assessments by reason: openProposal=3.", result.Output);
        Assert.Contains("Kept run directories by reason: referenced=2.", result.Output);
        Assert.Contains("removed 4 sources and 1 Baselines (up to 900 bytes); 50 bytes kept.", result.Output);
        Assert.Contains("Kept per-user data entries by reason: inUse=1.", result.Output);
    }

    [Fact]
    public void PruneTextReportsReleasedTrialEvidenceSidecarsAndOldSchemaBackups()
    {
        var result = CommandTextRenderer.Render(CommandOutcome<StorePruneResponse>.Success(
            new StorePruneResponse(0, 300, 200, true, ClosedProposalsEvicted: 7, TrialJobsRemoved: 9,
                SidecarBytesRemoved: 800, SidecarBytesKept: 60, SidecarOverBudget: true, SchemaBackupsRemoved: 4,
                SchemaBackupBytesRemoved: 1000, Applied: true)), asJson: false);

        Assert.Contains("released the Trial evidence of 7 (9 Trial Jobs)", result.Output);
        Assert.Contains("removed 800 bytes, 60 bytes kept (over the sidecar target; live Proposals hold the rest)", result.Output);
        Assert.Contains("removed 4 old schema backups (1000 bytes)", result.Output);
    }
}
