using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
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
        Assert.Equal("Global\\Motif.AssessmentRun.634EFB45D2A63FC7A3A662377264D1765A8EDEF8190215ABF6F8B686B1941A17",
            MachineScope.LockName(LockKind.AssessmentRun, "/data/p/run1"));
        Assert.Equal("Global\\Motif.AssessmentSources.39025A80D0F895ADEA9448CBDAE0F0714A20D18618CECA74DC62CBC1C369F326",
            MachineScope.LockName(LockKind.AssessmentSources, "/data/p/assessment-sources"));
        Assert.Equal("Global\\Motif.ParseLease.21a3a02f62b05e95de2180cfcbade79329bc128f160989c17125aab3c1b0125b",
            MachineScope.LockName(LockKind.ParseLease, "/data/p/store.db"));
        Assert.Equal("Global\\Motif.ReviewInputs.21a3a02f62b05e95de2180cfcbade79329bc128f160989c17125aab3c1b0125b",
            MachineScope.LockName(LockKind.ReviewInputs, "/data/p/store.db"));
        Assert.Equal("Global\\Motif.JobExecution.d9ddd932e3aa645226cc26f6230764e4f4150d5e3f0b672bb46b160a0a59f261",
            MachineScope.LockName(LockKind.JobExecution, "/data/p/store.db", "job-1"));
        Assert.Equal("Global\\Motif.TrialScratch.ab", MachineScope.LockName(LockKind.TrialScratch, "/data/trial/ab12cd"));
        Assert.Equal("MotifBaselinePublication-e283b7399ce9afa4398324c4e70d78eed1212f6aaafd27f6026eee451b4e5988",
            MachineScope.LockName(LockKind.BaselinePublication, "/data/p/baselines/"));
        Assert.Equal("Motif.SerializedGlobalWritingSystemRepository.7C32311FB3E9990C65FCE2BB5A669C5D5832F7879208E5CE876E21985BC03362",
            MachineScope.LockName(LockKind.WritingSystemRepository, "/data/ws/3.0"));
        Assert.Equal("SIL.Motif.Worker.Owner.alice", MachineScope.WorkerOwner("alice"));
        Assert.Equal("SIL.Motif.Worker.Owner.alice.Root.074619B89D1BBED2B3471EC86CC7F5A01E7866BC9E5431655B362E8B03EC4A73",
            MachineScope.WorkerOwnerForRoot("/data/root", "alice"));
        Assert.Equal("SIL.Motif.Worker.Owner.alice.WakeWaiter", MachineScope.WorkerWakeWaiter("SIL.Motif.Worker.Owner.alice"));
    }

    [Fact]
    public void TheProjectStartupLockAndItsMarkersAreDerivedFromTheProjectIdentity()
    {
        Assert.Equal("Global\\Motif.ProjectStartup.608be96690617f7a77c8a78546fda02fa295a63eebf1db3f9c7a718a266c9afc",
            MachineScope.LockName(LockKind.ProjectStartup, "id:0000000000000001.0000000000000002.0000000000000000"));
        Assert.Equal("Global\\Motif.ProjectStartup.d6b22a18f3d13032112d256f71110d90cf116587453cf58e7e132c4695889d26",
            MachineScope.LockName(LockKind.ProjectStartup, "path:/data/p/proj.fwdata"));
        Assert.NotEqual(MachineScope.LockName(LockKind.ProjectStartupOpening, "path:/data/p/proj.fwdata"),
            MachineScope.LockName(LockKind.ProjectStartupIndexing, "path:/data/p/proj.fwdata"));
    }

    [Fact]
    public void ThePanGlossSlotsAndTheUpdateGateKeepTheirNames()
    {
        Assert.Equal(["Global\\MotifPanGlossSlot-0", "Global\\MotifPanGlossSlot-1"], MachineScope.PanGlossSlots(null));
        Assert.Equal(["Global\\MotifPanGlossSlot-w9-0", "Global\\MotifPanGlossSlot-w9-1"], MachineScope.PanGlossSlots("w9"));
        Assert.Equal("Global\\MotifPanGlossSlot-0-small", MachineScope.PanGlossSmallLane(MachineScope.PanGlossSlots(null)));
        using (AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.MachineScope] = "" }))
            Assert.Equal("SIL.Motif.UpdateActivity", MachineScope.UpdateGate());
        using (AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.MachineScope] = "n1" }))
            Assert.Equal("SIL.Motif.UpdateActivity.Test.n1", MachineScope.UpdateGate());
    }

    [Fact]
    public void SlotsFollowTheWorkerRootOnlyUnderAScope()
    {
        static IReadOnlyList<string> Slots(string? scope, string root)
        {
            using var environment = AmbientEnvironment.Push(new Dictionary<string, string?>
            {
                [MotifSettings.MachineScope] = scope, [MotifSettings.WorkerRoot] = root,
            });
            return MachinePanGlossQueue.GetDefaultSlotNames(MachineScope.SlotScope);
        }

        Assert.Equal(Slots(null, "/data/a"), Slots(null, "/data/b"));
        Assert.Equal(["Global\\MotifPanGlossSlot-0", "Global\\MotifPanGlossSlot-1"], Slots(null, "/data/a"));
        Assert.NotEqual(Slots("s1", "/data/a"), Slots("s1", "/data/b"));
        Assert.Equal(Slots("s1", "/data/a"), Slots("s1", "/data/a/"));
    }

    [RequiresLinuxFact]
    public void TheLockFileOfAMachineWideNameIsTheOneEarlierBuildsOpened()
    {
        using (AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.MachineScope] = null }))
        {
            Assert.Equal("/tmp/motif-lock-68821ab6a77bea015bbe79fde5201fa72003b19301969454980c4ee77ee556e8",
                MachineScope.GetLockPath("motif-test-name", machineWide: true));
            Assert.Equal("/tmp/motif-lock-registry-machine", MachineScope.GetRegistryPath(machineWide: true));
        }
    }

    [RequiresLinuxFact]
    public void ScopesFallBackToTheTemporaryFolderWithOneWarningWhenSharedMemoryCannotHoldThem()
    {
        var root = MachineScope.UniqueScratch("motif-scopes-");
        Directory.CreateDirectory(root);
        try
        {
            var warnings = new List<string>();
            Assert.Equal(root, MachineScope.ChooseScopesParent(root, "/elsewhere", warnings.Add));
            Assert.Empty(warnings);
            // A file where the folder should be stands for a place nothing can be made in, for root too.
            var file = Path.Combine(root, "not-a-folder");
            File.WriteAllText(file, "");
            foreach (var unusable in new[] { file, Path.Combine(root, "missing") })
            {
                warnings.Clear();
                Assert.Equal("/elsewhere", MachineScope.ChooseScopesParent(unusable, "/elsewhere", warnings.Add));
                Assert.Single(warnings);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void OneMachineScopeMovesLocksRegistryAndSlotsTogether()
    {
        using (AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.MachineScope] = "s1" }))
        {
            var folder = Path.GetDirectoryName(MachineScope.GetLockPath("any", machineWide: true));
            Assert.StartsWith(MachineScope.ScopesRoot, folder, StringComparison.Ordinal);
            Assert.Equal(folder, Path.GetDirectoryName(MachineScope.GetRegistryPath(machineWide: true)));
            var slotScope = MachineScope.SlotScope!;
            Assert.StartsWith("s1", slotScope, StringComparison.Ordinal);
            Assert.Equal([$"Global\\MotifPanGlossSlot-{slotScope}-0", $"Global\\MotifPanGlossSlot-{slotScope}-1"],
                MachinePanGlossQueue.GetDefaultSlotNames(slotScope));
            Assert.Equal("SIL.Motif.UpdateActivity.Test.s1", MachineScope.UpdateGate());
        }
    }

    [Fact]
    public void ScratchPathsLiveUnderTheTempRoot()
    {
        Assert.Equal(Path.Combine(MachineScope.TempRoot, "SIL.Motif.Trial"), MachineScope.Scratch("SIL.Motif.Trial"));
        Assert.Equal(Path.Combine(MachineScope.TempRoot, "a", "b"), MachineScope.Scratch("a", "b"));
        var unique = MachineScope.UniqueScratch("motif-words-", ".x");
        Assert.StartsWith(Path.Combine(MachineScope.TempRoot, "motif-words-"), unique);
        Assert.Matches(@"motif-words-[0-9a-f]{32}\.x$", unique);
    }

    [RequiresLinuxFact]
    public void ReviewInputsLockNameFollowsSymlinksAndFoldsMntCase()
    {
        var root = MachineScope.UniqueScratch("motif-review-lock-link-");
        try
        {
            var realDir = Path.Combine(root, "real");
            var linkDir = Path.Combine(root, "link");
            Directory.CreateDirectory(realDir);
            var realStore = Path.Combine(realDir, "project.motif.db");
            File.WriteAllBytes(realStore, []);
            Directory.CreateSymbolicLink(linkDir, realDir);
            var linkStore = Path.Combine(linkDir, "project.motif.db");

            Assert.Equal(
                MachineScope.LockName(LockKind.ReviewInputs, realStore),
                MachineScope.LockName(LockKind.ReviewInputs, linkStore));
            Assert.Equal(
                MachineScope.LockName(LockKind.ReviewInputs, "/mnt/C/data/p/store.db"),
                MachineScope.LockName(LockKind.ReviewInputs, "/mnt/c/data/p/store.db"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
