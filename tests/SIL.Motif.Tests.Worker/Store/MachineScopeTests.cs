using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Worker;

/// <summary>
/// Pins every machine-wide lock name MachineScope derives to the literal the code produced before the names moved into one
/// module, so a process on an older build still meets the same lock. Digests come from sha256sum of the old inputs.
/// </summary>
public sealed class MachineScopeTests
{
    [RequiresLinuxFact]
    public void EveryLockNameIsTheOneEarlierBuildsDerived()
    {
        Assert.Equal("Global\\Motif.StatsCache.634EFB45D2A63FC7A3A662377264D1765A8EDEF8190215ABF6F8B686B1941A17",
            MachineScope.StatsCache("/data/p/run1"));
        Assert.Equal("Global\\Motif.AssessmentSources.39025A80D0F895ADEA9448CBDAE0F0714A20D18618CECA74DC62CBC1C369F326",
            MachineScope.AssessmentSources("/data/p/assessment-sources"));
        Assert.Equal("Global\\Motif.ParseLease.21a3a02f62b05e95de2180cfcbade79329bc128f160989c17125aab3c1b0125b",
            MachineScope.ParseLease("/data/p/store.db"));
        Assert.Equal("Global\\Motif.ReviewInputs.21a3a02f62b05e95de2180cfcbade79329bc128f160989c17125aab3c1b0125b",
            MachineScope.ReviewInputs("/data/p/store.db"));
        Assert.Equal("Global\\Motif.ReviewReading.93ada537f93df63e5bf337d72e1a8cf930e79f8ae647372c36f5f85d0cb69e1a",
            MachineScope.ReviewReading("/data/p/store.db", "report-1"));
        Assert.Equal("Global\\Motif.JobExecution.d9ddd932e3aa645226cc26f6230764e4f4150d5e3f0b672bb46b160a0a59f261",
            MachineScope.JobExecution("/data/p/store.db", "job-1"));
        Assert.Equal("Global\\Motif.TrialScratch.ab", MachineScope.TrialScratch("/data/trial/ab12cd"));
        Assert.Equal("MotifBaselinePublication-e283b7399ce9afa4398324c4e70d78eed1212f6aaafd27f6026eee451b4e5988",
            MachineScope.BaselinePublication("/data/p/baselines/"));
        Assert.Equal("Motif.SerializedGlobalWritingSystemRepository.7C32311FB3E9990C65FCE2BB5A669C5D5832F7879208E5CE876E21985BC03362",
            MachineScope.WritingSystemRepository("/data/ws/3.0"));
        Assert.Equal("SIL.Motif.Worker.Owner.alice", MachineScope.WorkerOwner("alice"));
        Assert.Equal("SIL.Motif.Worker.Owner.alice.Root.074619B89D1BBED2B3471EC86CC7F5A01E7866BC9E5431655B362E8B03EC4A73",
            MachineScope.WorkerOwnerForRoot("/data/root", "alice"));
        Assert.Equal("SIL.Motif.Worker.Owner.alice.WakeWaiter", MachineScope.WorkerWakeWaiter("SIL.Motif.Worker.Owner.alice"));
        Assert.Equal("Motif.PS.7F10D14BE4EB574B",
            MachineScope.ProjectStartup("Motif.PS.", "0000000000000001.0000000000000002.0000000000000000"));
        Assert.Equal("Motif.PP.B763961603EB1094", MachineScope.ProjectStartup("Motif.PP.", "/data/p/proj.fwdata"));
        Assert.Equal("Motif.PS.7F10D14BE4EB574B.O", MachineScope.ProjectStartupMarker("Motif.PS.7F10D14BE4EB574B", sourceIndex: false));
        Assert.Equal("Motif.PS.7F10D14BE4EB574B.I", MachineScope.ProjectStartupMarker("Motif.PS.7F10D14BE4EB574B", sourceIndex: true));
    }

    [Fact]
    public void ThePanGlossSlotsAndTheUpdateGateKeepTheirNames()
    {
        Assert.Equal(["Global\\MotifPanGlossSlot-0", "Global\\MotifPanGlossSlot-1"], MachineScope.PanGlossSlots(null));
        Assert.Equal(["Global\\MotifPanGlossSlot-w9-0", "Global\\MotifPanGlossSlot-w9-1"], MachineScope.PanGlossSlots("w9"));
        Assert.Equal("Global\\MotifPanGlossSlot-0-small", MachineScope.PanGlossSmallLane(MachineScope.PanGlossSlots(null)));
        using (AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.TestUpdateGateNamespace] = "" }))
            Assert.Equal("SIL.Motif.UpdateActivity", MachineScope.UpdateGate());
        using (AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.TestUpdateGateNamespace] = "n1" }))
            Assert.Equal("SIL.Motif.UpdateActivity.Test.n1", MachineScope.UpdateGate());
    }

    [RequiresLinuxFact]
    public void TheLockFileOfAMachineWideNameIsTheOneEarlierBuildsOpened()
    {
        using (AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.TestWorkerLockNamespace] = null }))
            Assert.Equal("/tmp/motif-lock-68821ab6a77bea015bbe79fde5201fa72003b19301969454980c4ee77ee556e8",
                MachineScope.GetLockPath("motif-test-name", machineWide: true));
        using (AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.TestWorkerLockRegistryNamespace] = null,
                   [MotifSettings.TestWorkerLockNamespace] = null }))
            Assert.Equal("/tmp/motif-lock-registry-machine", MachineScope.GetRegistryPath(machineWide: true));
    }

    [Fact]
    public void ScratchPathsLiveUnderTheTempRoot()
    {
        Assert.Equal(Path.Combine(Path.GetTempPath(), "SIL.Motif.Trial"), MachineScope.Scratch("SIL.Motif.Trial"));
        Assert.Equal(Path.Combine(Path.GetTempPath(), "a", "b"), MachineScope.Scratch("a", "b"));
        var unique = MachineScope.UniqueScratch("motif-words-", ".x");
        Assert.StartsWith(Path.Combine(Path.GetTempPath(), "motif-words-"), unique);
        Assert.Matches(@"motif-words-[0-9a-f]{32}\.x$", unique);
    }
}
