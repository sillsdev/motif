using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Tests.TestFixtures;
using System.Runtime.Versioning;

namespace SIL.Motif.Tests.Store;

/// <summary>The per-user data folder loses what no live store references and keeps what one does.</summary>
public sealed class UserDataSweepTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly string _root = MachineScope.UniqueScratch("motif-user-data-");
    private readonly MachineDatabase _machine;
    private readonly KnownProjectRegistry _registry;

    public UserDataSweepTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        _machine = MachineDatabase.Open(Path.Combine(_root, "data"));
        _registry = new KnownProjectRegistry(_machine);
    }

    private string Data => Path.Combine(_root, "data");

    [Fact]
    public void TheLinksACrashedAssessStagedAreSwept()
    {
        using var temp = MachineScope.UseTempRoot(Path.Combine(_root, "temp"));
        var deadOwner = $"motif-scratch-owner 1\n{Environment.MachineName}\n{int.MaxValue}\n1\ntest\nend\n";
        var sources = new[]
        {
            Path.Combine(MotifDataPaths.AssessmentSources(Data), new string('d', 64), "source.fwdata"),
            Path.Combine(MotifDataPaths.TrialScratchRoot, new string('e', 64), "Candidate", "Candidate.fwdata"),
        };
        var left = sources.Select(source =>
        {
            var folder = Path.Combine(AssessmentSourceScratch.StagingRootFor(source), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "source.fwdata"), "link");
            File.WriteAllText(folder + ".owner", deadOwner);
            return folder;
        }).ToArray();

        Sweep();

        Assert.All(left, folder => Assert.False(Directory.Exists(folder), folder));
    }

    [Theory]
    [InlineData(".fwdata")]
    [InlineData(".json")]
    public void ALeasedSourceSurvivesASweepUntilItsLeaseIsReleased(string extension)
    {
        var directory = Path.Combine(Data, "assessment-sources");
        Directory.CreateDirectory(directory);
        var (source, entry) = NewSource(directory, new string('b', 64), extension, "leased evidence");

        using (var lease = AssessmentRunLock.AcquireForFile(source))
        {
            Sweep();
            Assert.True(File.Exists(source));
        }

        // The read was a use; let a month pass before the lease-free sweep.
        if (Directory.Exists(entry)) Age(entry, 30);
        Sweep();
        Assert.False(File.Exists(source));
        Assert.False(Directory.Exists(entry) || File.Exists(entry));
    }

    [Fact]
    public void AReferencedSharedSnapshotSurvivesAndAnOrphanIsCollected()
    {
        var keptDigest = new string('a', 64);
        var goneDigest = new string('b', 64);
        AddLiveProject("snapshot", "run-snapshot-0001", baselineDigest: keptDigest);
        var directory = Path.Combine(Data, "assessment-sources");
        Directory.CreateDirectory(directory);
        var kept = Path.Combine(directory, keptDigest + ".json");
        var gone = Path.Combine(directory, goneDigest + ".json");
        File.WriteAllText(kept, "retained snapshot");
        File.WriteAllText(gone, "unreferenced snapshot");
        File.SetLastWriteTimeUtc(kept, Now.UtcDateTime.AddDays(-30));
        File.SetLastWriteTimeUtc(gone, Now.UtcDateTime.AddDays(-30));

        var result = Sweep();

        Assert.True(File.Exists(kept));
        Assert.False(File.Exists(gone));
        Assert.Equal(1, result.SourcesRemoved);
    }

    [Fact]
    public async Task SharedSourcesCanBeReadConcurrentlyWhileSweepWaits()
    {
        var directory = Path.Combine(Data, "assessment-sources");
        Directory.CreateDirectory(directory);
        var (source, _) = NewSource(directory, new string('c', 64), ".fwdata", "shared evidence");
        using var first = AssessmentRunLock.AcquireForFile(source);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        using var second = await Task.Run(() => AssessmentRunLock.AcquireForFile(source, timeout.Token));
        Sweep();

        Assert.True(File.Exists(source));
    }

    [Fact]
    public void AnOrphanOlderThanTheMinimumAgeGoesAndAReferencedRunStays()
    {
        var store = AddLiveProject("live", "run-referenced-0001");
        var kept = Run("run-referenced-0001", 30);
        var orphan = Run("run-orphan-aaaa-0002", 30);
        var fresh = Run("run-fresh-bbbb-0003", 1);

        var result = Sweep(new UserDataSweepOptions { MinimumAge = TimeSpan.FromDays(7) });

        Assert.True(Directory.Exists(kept));
        Assert.False(Directory.Exists(orphan));
        Assert.True(Directory.Exists(fresh));
        Assert.Equal(1, result.RunsRemoved);
        Assert.True(result.BytesRemoved > 0);
        Assert.True(File.Exists(store));
    }

    [Fact]
    public void ARunWhoseOwnerStoreIsGoneGoesEvenWhenItsMarkerIsTheOnlyHint()
    {
        AddLiveProject("live", "run-referenced-0001");
        Run("run-referenced-0001", 30);
        var owned = Run("run-owned-gone-0004", 30);
        File.WriteAllText(owned + ".owner", Path.Combine(_root, "deleted", "x.motif.db"));

        var result = Sweep();

        Assert.False(Directory.Exists(owned));
        Assert.False(File.Exists(owned + ".owner"));
        Assert.Equal(1, result.RunsRemoved);
    }


    // A run marked as owned by a store at the given path, aged by the injected clock like every other fixture.
    [Fact]
    public void AStartupSweepKeepsTheMarkerOfARunStillWaitingForAdmission()
    {
        var store = AddLiveProject("waiting", "run-live-wait001");
        var waiting = Path.Combine(Data, "assessment-runs", "run-waiting-0001");
        var stale = Path.Combine(Data, "assessment-runs", "run-stale-000002");
        Directory.CreateDirectory(Path.GetDirectoryName(waiting)!);
        foreach (var run in new[] { waiting, stale })
        {
            File.WriteAllText(run + ".owner", store);
            File.SetLastWriteTimeUtc(run + ".owner", DateTime.UtcNow.AddHours(-5));
        }

        using (var lease = AssessmentRunLock.Create(waiting))
        {
            Assert.True(lease.TryAcquire());
            new UserDataSweep(Data, _registry, new SteppedClock(DateTimeOffset.UtcNow)).SweepOrphans();
            Assert.True(File.Exists(waiting + ".owner"));
        }
        Assert.False(File.Exists(stale + ".owner"));
    }

    // A store moved away by an upgrade or restore that stopped, or that is running now, is not a deleted store.
    [Theory]
    [InlineData(".rebuilding")]
    [InlineData(".upgrading")]
    [InlineData("backups")]
    public void AStoreStoppedPartwayKeepsItsRunSourceAndBaselineFromEverySweep(string evidence)
    {
        AddLiveProject("live", "run-referenced-0001");
        var folder = Path.Combine(_root, "stopped");
        var store = Path.Combine(folder, "s.motif.db");
        Directory.CreateDirectory(folder);
        _registry.Record("stopped", Path.Combine(folder, "s.fwdata"), Now.AddDays(-2));
        if (evidence == "backups")
        {
            var moved = Path.Combine(folder, "s.motif-backups", "pre-upgrade-schema91-20260101T000000000Z");
            Directory.CreateDirectory(moved);
            File.WriteAllText(Path.Combine(moved, "store.sqlite"), "not yet in place");
        }
        else File.WriteAllText(store + evidence, "not yet in place");
        var run = OwnedRun("run-stopped-owner-0009", 30, store);
        var digest = new string('f', 64);
        var (source, _) = NewSource(Path.Combine(Data, "assessment-sources"), digest, ".fwdata", "wanted");
        EntryOwners.Record(Data, "assessment-sources", digest, store);
        var baseline = Path.Combine(Data, "baselines", digest);
        Directory.CreateDirectory(baseline);
        File.WriteAllText(Path.Combine(baseline, "bundle"), "wanted");
        EntryOwners.Record(Data, "baselines", digest, store);
        Age(baseline, 30);

        new UserDataSweep(Data, _registry, new SteppedClock(DateTimeOffset.UtcNow.AddDays(30))).SweepOrphans();
        Sweep(new UserDataSweepOptions { MinimumAge = TimeSpan.FromDays(1) });

        Assert.True(Directory.Exists(run), "run");
        Assert.True(File.Exists(source), "source");
        Assert.True(Directory.Exists(baseline), "baseline");
    }

    private string OwnedRun(string name, int ageDays, string ownerStore)
    {
        var run = Run(name, ageDays);
        File.WriteAllText(run + ".owner", ownerStore);
        return run;
    }

    private string GarbageStore(string name)
    {
        var path = Path.Combine(_root, "scratch", name, name + ".motif.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "not a motif store");
        return path;
    }

    [Fact]
    public void ADeletedOwnerStoreNoLongerPinsSourcesAndItsRunGoesOnTheNormalAgeRuleWithItsMarker()
    {
        AddLiveProject("live", "run-referenced-0001");
        var dead = Path.Combine(_root, "deleted", "b1", "b1.motif.db");
        var oldRun = OwnedRun("run-dead-owner-0001", 8, dead);
        var youngRun = OwnedRun("run-dead-owner-0002", 3, dead);
        var (source, _) = NewSource(Path.Combine(Data, "assessment-sources"), new string('b', 64), ".fwdata", "orphan");

        var result = Sweep(new UserDataSweepOptions { MinimumAge = TimeSpan.FromDays(7) });

        Assert.False(File.Exists(source));
        Assert.Equal(1, result.SourcesRemoved);
        Assert.False(Directory.Exists(oldRun));
        Assert.False(File.Exists(oldRun + ".owner"));
        Assert.True(Directory.Exists(youngRun));
        Assert.Equal(1, result.RunsRemoved);
    }

    [Fact]
    public void AnOwnerStoreThatExistsButCannotBeReadStillPinsItsOwnedSourceAndRunWhileUnownedSweeps()
    {
        AddLiveProject("live", "run-referenced-0001");
        var badStore = GarbageStore("bad");
        var run = OwnedRun("run-bad-owner-0003", 30, badStore);
        var (ownedSource, _) = NewSource(Path.Combine(Data, "assessment-sources"), new string('c', 64), ".fwdata", "kept");
        EntryOwners.Record(Data, "assessment-sources", new string('c', 64), badStore);
        var (unownedSource, _) = NewSource(Path.Combine(Data, "assessment-sources"), new string('d', 64), ".fwdata", "swept");

        var result = Sweep();

        Assert.True(File.Exists(ownedSource));
        Assert.False(File.Exists(unownedSource));
        Assert.True(Directory.Exists(run));
        Assert.Equal(1, result.SourcesRemoved);
        Assert.Equal(0, result.RunsRemoved);
        Assert.Equal(1, result.UnreadableStores);
        Assert.Equal(2, result.Kept!["ownerStoreUnreadable"]);
    }

    [Fact]
    public void ASourceAParseIsReadingIsKeptAndReportedInUseWhileADeadOwnerMarkerSitsBesideIt()
    {
        AddLiveProject("live", "run-referenced-0001");
        OwnedRun("run-dead-owner-0004", 30, Path.Combine(_root, "deleted", "x.motif.db"));
        var (source, entry) = NewSource(Path.Combine(Data, "assessment-sources"), new string('d', 64), ".fwdata", "read");

        UserDataSweepResult result;
        using (AssessmentRunLock.AcquireForFile(source))
        {
            // Taking the lease touched the source with the real clock; put its time back on the injected one.
            Age(entry, 30);
            result = Sweep();
        }

        Assert.True(File.Exists(source));
        Assert.Equal(0, result.SourcesRemoved);
        Assert.Equal(1, result.Kept!["inUse"]);
    }

    [Fact]
    public void AMissingProjectFolderKeepsItsOwnedEntriesAndLetsUnownedEntriesSweep()
    {
        var fwdata = Path.Combine(_root, "unmounted", "p.fwdata");
        var missingStore = Path.ChangeExtension(fwdata, ".motif.db");
        _registry.Record("absent", fwdata, Now.AddDays(-2));
        var ownedRun = OwnedRun("run-owned-0005", 30, missingStore);
        var (ownedSource, _) = NewSource(Path.Combine(Data, "assessment-sources"), new string('e', 64), ".fwdata", "kept");
        EntryOwners.Record(Data, "assessment-sources", new string('e', 64), missingStore);
        var unownedRun = Run("run-orphan-0005", 30);
        var (unownedSource, _) = NewSource(Path.Combine(Data, "assessment-sources"), new string('f', 64), ".fwdata", "gone");

        var result = Sweep();

        Assert.True(Directory.Exists(ownedRun));
        Assert.True(File.Exists(ownedSource));
        Assert.False(Directory.Exists(unownedRun));
        Assert.False(File.Exists(unownedSource));
        Assert.Equal(2, result.Kept!["projectFolderMissing"]);
        Assert.False(result.Kept.ContainsKey("unaccounted"));
    }

    [Fact]
    public void ForgettingAMissingProjectNowFreesTheEntriesItWasKeeping()
    {
        var path = Path.Combine(_root, "unmounted", "p.fwdata");
        var missingStore = Path.ChangeExtension(path, ".motif.db");
        _registry.Record("absent", path, Now.AddDays(-2));
        var orphan = OwnedRun("run-orphan-0005", 30, missingStore);
        var (source, _) = NewSource(Path.Combine(Data, "assessment-sources"), new string('e', 64), ".fwdata", "gone");
        EntryOwners.Record(Data, "assessment-sources", new string('e', 64), missingStore);

        var kept = Sweep();
        var forgotten = Sweep(new UserDataSweepOptions { ForgetMissing = new ForgetMissingSelection(false, [path]) });

        Assert.Equal(2, kept.Kept!["projectFolderMissing"]);
        Assert.Equal(1, forgotten.ProjectsForgotten);
        Assert.False(File.Exists(source));
        Assert.False(Directory.Exists(orphan));
        Assert.Null(EntryOwners.MarkerPathIfPresent(Data, "assessment-sources", new string('e', 64)));
        Assert.Empty(_registry.List());
    }

    [Fact]
    public void ForgettingOneNamedProjectLeavesAnotherMissingProjectBlockingItsOwnedEntriesAndListed()
    {
        var named = Path.Combine(_root, "unmounted", "p.fwdata");
        var other = Path.Combine(_root, "other-drive", "q.fwdata");
        var otherStore = Path.ChangeExtension(other, ".motif.db");
        _registry.Record("named", named, Now.AddDays(-2));
        _registry.Record("other", other, Now.AddDays(-2));
        NewSource(Path.Combine(Data, "assessment-sources"), new string('e', 64), ".fwdata", "kept");
        EntryOwners.Record(Data, "assessment-sources", new string('e', 64), otherStore);

        var result = Sweep(new UserDataSweepOptions { ForgetMissing = new ForgetMissingSelection(false, [named]) });

        Assert.Equal(1, result.ProjectsForgotten);
        Assert.Equal(1, result.Kept!["projectFolderMissing"]);
        Assert.Contains(result.MissingProjects!, project => project.Path == named && project.Forgotten);
        Assert.Contains(result.MissingProjects!, project => project.Path == other && !project.Forgotten);
        Assert.Equal(["other"], _registry.List().Select(project => project.WorkspaceKey));
    }

    [Fact]
    public void AGarbledMarkerIsReportedAsInvalid()
    {
        var run = Run("run-garbled-0006", 30);
        File.WriteAllText(run + ".owner", "bad\0path");

        var result = Sweep();

        Assert.Equal(1, result.Kept!["markerInvalid"]);
    }

    [UnsupportedOSPlatform("windows")]
    [RequiresNonWindowsFact]
    public void AMarkerThatCannotBeReadIsReportedAsUnreadable()
    {
        var run = Run("run-locked-0007", 30);
        var marker = run + ".owner";
        File.WriteAllText(marker, "x");
        File.SetUnixFileMode(marker, UnixFileMode.None);
        try { File.ReadAllText(marker); return; }
        catch (UnauthorizedAccessException) { }

        var result = Sweep();

        Assert.Equal(1, result.Kept!["markerUnreadable"]);
        File.SetUnixFileMode(marker, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [RequiresNonWindowsFact]
    public void ALinkedMarkerRefusesItsEntryRemovalAndSaysMarkerLinkWhileOthersSweep()
    {
        AddLiveProject("live", "run-referenced-0001");
        var target = Path.Combine(_root, "marker-target.txt");
        File.WriteAllText(target, Path.Combine(_root, "deleted", "y.motif.db"));
        var linkedKey = new string('f', 64);
        var (linkedSource, _) = NewSource(Path.Combine(Data, "assessment-sources"), linkedKey, ".fwdata", "kept");
        var ownerRoot = Path.Combine(Data, "entry-owners", "assessment-sources");
        Directory.CreateDirectory(ownerRoot);
        File.CreateSymbolicLink(Path.Combine(ownerRoot, linkedKey), target);
        var (unlinkedSource, _) = NewSource(Path.Combine(Data, "assessment-sources"), new string('e', 64), ".fwdata", "gone");

        var result = Sweep();

        Assert.True(File.Exists(linkedSource));
        Assert.False(File.Exists(unlinkedSource));
        Assert.Equal(1, result.Kept!["markerLink"]);
        Assert.Equal(1, result.SourcesRemoved);
        Assert.False(result.Kept.ContainsKey("unaccounted"));
    }

    [Fact]
    public void AnUnreferencedSourceAndBaselineGoAndAReferencedOneNever()
    {
        var digest = new string('a', 64);
        var orphanDigest = new string('b', 64);
        AddLiveProject("live", "run-referenced-0001", baselineDigest: digest);
        Run("run-referenced-0001", 30);
        Directory.CreateDirectory(Path.Combine(Data, "baselines", digest));
        File.WriteAllText(Path.Combine(Data, "baselines", digest, "x.fwdata"), "kept");
        Directory.CreateDirectory(Path.Combine(Data, "baselines", orphanDigest));
        File.WriteAllText(Path.Combine(Data, "baselines", orphanDigest, "x.fwdata"), "gone");
        // What the Guide reads keep beside a Baseline is part of it, and is not counted as another.
        var keptReads = Path.Combine(Data, "baselines", digest + MotifDataPaths.GuideReadSuffix);
        var goneReads = Path.Combine(Data, "baselines", orphanDigest + MotifDataPaths.GuideReadSuffix);
        File.WriteAllText(keptReads, "kept");
        File.WriteAllText(goneReads, "gone");
        Directory.CreateDirectory(Path.Combine(Data, "assessment-sources"));
        var (source, _) = NewSource(Path.Combine(Data, "assessment-sources"), orphanDigest, ".fwdata", "gone");
        Age(Path.Combine(Data, "baselines", digest), 30);
        Age(Path.Combine(Data, "baselines", orphanDigest), 30);

        var result = Sweep();

        Assert.True(Directory.Exists(Path.Combine(Data, "baselines", digest)));
        Assert.False(Directory.Exists(Path.Combine(Data, "baselines", orphanDigest)));
        Assert.True(File.Exists(keptReads));
        Assert.False(File.Exists(goneReads));
        Assert.False(File.Exists(source));
        Assert.False(Directory.Exists(Path.GetDirectoryName(source)));
        Assert.Equal(1, result.BaselinesRemoved);
        Assert.Equal(1, result.SourcesRemoved);
    }

    [Fact]
    public void ASourceFolderIsRemovedWholeWithItsWritingSystemStore()
    {
        var (source, folder) = NewSource(Path.Combine(Data, "assessment-sources"), new string('d', 64), ".fwdata", "gone");
        var ldml = Path.Combine(folder, "WritingSystemStore", "xx.ldml");
        Directory.CreateDirectory(Path.GetDirectoryName(ldml)!);
        File.WriteAllText(ldml, "<ldml/>");
        File.SetLastWriteTimeUtc(ldml, Now.UtcDateTime.AddDays(-30));
        Directory.SetLastWriteTimeUtc(folder, Now.UtcDateTime.AddDays(-30));

        var result = Sweep();

        Assert.False(Directory.Exists(folder));
        Assert.False(File.Exists(ldml));
        Assert.Equal(1, result.SourcesRemoved);
    }

    [Fact]
    public void AnOldFlatSourceFileAgesOutLikeAnyOtherEntry()
    {
        var directory = Path.Combine(Data, "assessment-sources");
        Directory.CreateDirectory(directory);
        var flat = Path.Combine(directory, new string('e', 64) + ".fwdata");
        File.WriteAllText(flat, "old flat source");
        File.SetLastWriteTimeUtc(flat, Now.UtcDateTime.AddDays(-30));

        Assert.True(File.Exists(flat));
        Assert.Equal(1, Sweep().SourcesRemoved);
        Assert.False(File.Exists(flat));
    }

    /// <summary>A retained source: a flat snapshot file, or a project folder.</summary>
    private static (string File, string Entry) NewSource(string directory, string id, string extension, string content)
    {
        Directory.CreateDirectory(directory);
        if (extension != ".fwdata")
        {
            var flat = Path.Combine(directory, id + extension);
            File.WriteAllText(flat, content);
            File.SetLastWriteTimeUtc(flat, Now.UtcDateTime.AddDays(-30));
            return (flat, flat);
        }
        var folder = Path.Combine(directory, id);
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "source.fwdata");
        File.WriteAllText(file, content);
        File.SetLastWriteTimeUtc(file, Now.UtcDateTime.AddDays(-30));
        Directory.SetLastWriteTimeUtc(folder, Now.UtcDateTime.AddDays(-30));
        return (file, folder);
    }

    [Fact]
    public void AProjectLastUsedLongAgoOnAnUnmountedDriveLosesNoneOfItsOwnedEntriesUntilItsFolderHasBeenMissingForTheGrace()
    {
        var fwdata = Path.Combine(_root, "unmounted", "p.fwdata");
        var missingStore = Path.ChangeExtension(fwdata, ".motif.db");
        _registry.Record("dormant", fwdata, Now.AddDays(-45));
        var baselineKey = new string('f', 64);
        var baseline = Path.Combine(Data, "baselines", baselineKey);
        Directory.CreateDirectory(baseline);
        File.WriteAllText(Path.Combine(baseline, "x.fwdata"), "kept");
        Age(baseline, 90);
        EntryOwners.Record(Data, "baselines", baselineKey, missingStore);
        var run = OwnedRun("run-dormant-0016", 90, missingStore);
        var tight = new UserDataSweepOptions();

        var first = Sweep(tight);
        var later = SweepAt(Now.AddDays(29), tight);

        Assert.Equal(0, first.ProjectsForgotten + first.BaselinesRemoved + first.RunsRemoved);
        Assert.Equal(0, later.ProjectsForgotten + later.BaselinesRemoved + later.RunsRemoved);
        Assert.NotNull(_registry.Find("dormant"));
        Assert.True(Directory.Exists(baseline));
        Assert.True(Directory.Exists(run));

        var forgotten = SweepAt(Now.AddDays(31), tight);

        Assert.Equal(1, forgotten.ProjectsForgotten);
        Assert.Null(_registry.Find("dormant"));
        Assert.False(Directory.Exists(run));
        Assert.False(Directory.Exists(baseline));
    }

    [Fact]
    public void WhenTheDriveReturnsTheMissingSinceClockStartsOver()
    {
        var folder = Path.Combine(_root, "flaky");
        var fwdata = Path.Combine(folder, "p.fwdata");
        _registry.Record("flaky", fwdata, Now.AddDays(-45));

        Sweep();
        Directory.CreateDirectory(folder);
        Sweep();
        Directory.Delete(folder);
        var result = SweepAt(Now.AddDays(40));

        Assert.Equal(0, result.ProjectsForgotten);
        Assert.NotNull(_registry.Find("flaky"));
    }

    [Fact]
    public void AProjectOnAnAbsentDriveKeepsItsOwnedEntriesUntilItsFolderHasBeenGoneForTheGraceAndLetsUnownedSweep()
    {
        var fwdata = Path.Combine(_root, "unmounted", "p.fwdata");
        var missingStore = Path.ChangeExtension(fwdata, ".motif.db");
        _registry.Record("absent", fwdata, Now.AddDays(-2));
        var digest = new string('c', 64);
        var baseline = Path.Combine(Data, "baselines", digest);
        Directory.CreateDirectory(baseline);
        File.WriteAllText(Path.Combine(baseline, "x.fwdata"), "kept");
        Age(baseline, 90);
        EntryOwners.Record(Data, "baselines", digest, missingStore);
        var unownedBaseline = Path.Combine(Data, "baselines", new string('d', 64));
        Directory.CreateDirectory(unownedBaseline);
        File.WriteAllText(Path.Combine(unownedBaseline, "x.fwdata"), "swept");
        Age(unownedBaseline, 90);
        var run = Run("run-absent-owner-0010", 90);
        File.WriteAllText(run + ".owner", missingStore);
        var young = Run("run-absent-owner-0011", 5);
        File.WriteAllText(young + ".owner", missingStore);

        var result = Sweep();

        Assert.True(Directory.Exists(baseline));
        Assert.False(Directory.Exists(unownedBaseline));
        Assert.Equal(1, result.BaselinesRemoved);
        Assert.True(Directory.Exists(run));
        Assert.True(Directory.Exists(young));
    }

    [Fact]
    public void AStoreOutsideKnownProjectsIsReadThroughItsRunMarkerAndKeepsWhatItNames()
    {
        var digest = new string('d', 64);
        var store = AddLiveProject("stranger", "run-stranger-0012", baselineDigest: digest);
        _registry.Forget(_registry.List().Single(project => project.FullFwDataPath.Contains("stranger")).WorkspaceKey);
        var run = Run("run-stranger-0012", 30);
        File.WriteAllText(run + ".owner", store);
        var baseline = Path.Combine(Data, "baselines", digest);
        Directory.CreateDirectory(baseline);
        File.WriteAllText(Path.Combine(baseline, "x.fwdata"), "kept");
        Age(baseline, 30);

        var result = Sweep();

        Assert.True(Directory.Exists(run));
        Assert.True(Directory.Exists(baseline));
        Assert.Equal(0, result.RunsRemoved + result.BaselinesRemoved);
    }

    [Fact]
    public void AGarbledOwnerMarkerKeepsItsRunAndDoesNotStopTheSweep()
    {
        var run = Run("run-garbled-0013", 90);
        File.WriteAllText(run + ".owner", "bad\0path");
        var orphan = Run("run-orphan-0014", 90);

        var result = Sweep();

        Assert.True(Directory.Exists(run));
        Assert.False(Directory.Exists(orphan));
        Assert.Equal(1, result.RunsRemoved);
    }

    [Fact]
    public void AReceiptOrClosedProposalDoesNotHoldBaselineOrSource()
    {
        var receiptBaseline = new string('1', 64);
        var receiptSource = new string('2', 64);
        var closedPropBaseline = new string('3', 64);
        var closedRevSource = new string('4', 64);
        var terminalJobBaseline = new string('5', 64);
        var frozenReportBaseline = new string('6', 64);
        var store = AddLiveProject("closed-refs", "run-live-closed");
        using (var connection = new SqliteConnection("Data Source=" + store + ";Pooling=False"))
        {
            connection.Open();
            InsertRow(connection, "Proposals", "DraftJson", "{\"baseline\":\"" + closedPropBaseline + "\"}",
                new() { ["ProposalId"] = "prop-closed", ["Status"] = "applied" });
            InsertRow(connection, "ProposalRevisions", "ProposalJson", "{\"source\":\"" + closedRevSource + "\"}",
                new() { ["ProposalId"] = "prop-closed", ["IntentDigest"] = "d1" });
            InsertRow(connection, "Receipts", "ReceiptJson",
                "{\"baseline\":\"" + receiptBaseline + "\",\"source\":\"" + receiptSource + "\"}",
                new() { ["ProposalId"] = "prop-closed" });
            InsertRow(connection, "Jobs", "ResultJson", "{\"baseline\":\"" + terminalJobBaseline + "\"}",
                new() { ["Status"] = "completed", ["Kind"] = "trial" });
            InsertRow(connection, "Reports", "ReportJson", "{\"baseline\":\"" + frozenReportBaseline + "\"}",
                new() { ["Kind"] = "parsimony" });
        }
        foreach (var b in new[] { receiptBaseline, closedPropBaseline, terminalJobBaseline, frozenReportBaseline })
        {
            var dir = Path.Combine(Data, "baselines", b);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "x.fwdata"), "closed");
            Age(dir, 90);
        }
        foreach (var s in new[] { receiptSource, closedRevSource })
            NewSource(Path.Combine(Data, "assessment-sources"), s, ".fwdata", "closed");

        var result = Sweep();

        Assert.Equal(4, result.BaselinesRemoved);
        Assert.Equal(2, result.SourcesRemoved);
        foreach (var b in new[] { receiptBaseline, closedPropBaseline, terminalJobBaseline, frozenReportBaseline })
            Assert.False(Directory.Exists(Path.Combine(Data, "baselines", b)));
        foreach (var s in new[] { receiptSource, closedRevSource })
            Assert.False(Directory.Exists(Path.Combine(Data, "assessment-sources", s)));
    }

    [Theory]
    [InlineData("proposed", null)]
    [InlineData("deferred", null)]
    [InlineData("applied", "draft-reopened")]
    public void AnOpenProposalOrActiveJobStillHoldsBaselineAndSource(string status, string? draftName)
    {
        var openBaseline = new string('7', 64);
        var openRevSource = new string('8', 64);
        var activeJobBaseline = new string('9', 64);
        var activeJobSource = new string('a', 64);
        var store = AddLiveProject("open-refs-" + status + "-" + (draftName ?? "none"), "run-live-open");
        using (var connection = new SqliteConnection("Data Source=" + store + ";Pooling=False"))
        {
            connection.Open();
            InsertRow(connection, "Proposals", "AnchorJson", "{\"baseline\":\"" + openBaseline + "\"}",
                new() { ["ProposalId"] = "prop-open", ["Status"] = status, ["DraftName"] = draftName });
            InsertRow(connection, "ProposalRevisions", "ProposalJson", "{\"source\":\"" + openRevSource + "\"}",
                new() { ["ProposalId"] = "prop-open", ["IntentDigest"] = "d1" });
            InsertRow(connection, "Jobs", "ResultJson", "{\"baseline\":\"" + activeJobBaseline + "\"}",
                new() { ["JobId"] = "job-active-1", ["Status"] = "running", ["Kind"] = "trial" });
            InsertRow(connection, "JobPayloads", "InputJson", "{\"source\":\"" + activeJobSource + "\"}",
                new() { ["JobId"] = "job-active-1" });
        }
        foreach (var b in new[] { openBaseline, activeJobBaseline })
        {
            var dir = Path.Combine(Data, "baselines", b);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "x.fwdata"), "kept");
            Age(dir, 90);
        }
        foreach (var s in new[] { openRevSource, activeJobSource })
            NewSource(Path.Combine(Data, "assessment-sources"), s, ".fwdata", "kept");

        var result = Sweep();

        Assert.Equal(0, result.BaselinesRemoved + result.SourcesRemoved);
        foreach (var b in new[] { openBaseline, activeJobBaseline })
            Assert.True(Directory.Exists(Path.Combine(Data, "baselines", b)));
        foreach (var s in new[] { openRevSource, activeJobSource })
            Assert.True(Directory.Exists(Path.Combine(Data, "assessment-sources", s)));
    }

    [Fact]
    public void CompressedRevisionOnOpenProposalRetainsSourceWhileClosedDoesNot()
    {
        var openSource = new string('c', 64);
        var closedSource = new string('d', 64);
        var store = AddLiveProject("gzip-refs", "run-live-gzip");
        using (var connection = new SqliteConnection("Data Source=" + store + ";Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Proposals (ProposalId, Status) VALUES ('prop-open', 'proposed');
                INSERT INTO Proposals (ProposalId, Status) VALUES ('prop-closed', 'applied');
                INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ('prop-open', 'd1', $open, '2026-12-01T00:00:00Z');
                INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ('prop-closed', 'd2', $closed, '2026-12-01T00:00:00Z');
                """;
            command.Parameters.AddWithValue("$open",
                SIL.Motif.Host.Store.ProposalRevisionStorage.Encode(
                    System.Text.Encoding.UTF8.GetBytes("{\"source\":\"" + openSource + "\"}")));
            command.Parameters.AddWithValue("$closed",
                SIL.Motif.Host.Store.ProposalRevisionStorage.Encode(
                    System.Text.Encoding.UTF8.GetBytes("{\"source\":\"" + closedSource + "\"}")));
            command.ExecuteNonQuery();
        }
        NewSource(Path.Combine(Data, "assessment-sources"), openSource, ".fwdata", "kept");
        NewSource(Path.Combine(Data, "assessment-sources"), closedSource, ".fwdata", "closed");

        var result = Sweep();

        Assert.Equal(1, result.SourcesRemoved);
        Assert.True(Directory.Exists(Path.Combine(Data, "assessment-sources", openSource)));
        Assert.False(Directory.Exists(Path.Combine(Data, "assessment-sources", closedSource)));
    }

    [Fact]
    public void CorruptCompressedRevisionMarksStoreUnreadableAndProtectsSources()
    {
        var source = new string('e', 64);
        var store = AddLiveProject("corrupt-gzip", "run-live-corrupt-gzip");
        using (var connection = new SqliteConnection("Data Source=" + store + ";Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Proposals (ProposalId, Status) VALUES ('prop-corrupt', 'proposed');
                INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ('prop-corrupt', 'd1', $bad, '2026-12-01T00:00:00Z');
                """;
            command.Parameters.AddWithValue("$bad", new byte[] { 0x1F, 0x8B, 0x08, 0x00, 0xDE, 0xAD });
            command.ExecuteNonQuery();
        }
        var (sourceFile, _) = NewSource(Path.Combine(Data, "assessment-sources"), source, ".fwdata", "kept");
        EntryOwners.Record(Data, "assessment-sources", source, store);

        var result = Sweep();

        Assert.Equal(1, result.UnreadableStores);
        Assert.Equal(0, result.SourcesRemoved);
        Assert.Equal(1, result.Kept!["ownerStoreUnreadable"]);
        Assert.True(File.Exists(sourceFile));
    }

    [Fact]
    public void CompactionIsStampedOnlyOnceAnOpenStoreWasVisited()
    {
        var store = AddLiveProject("compact", "run-compact-0017");
        var stamp = Path.Combine(Data, "store-compaction-stamp");

        SIL.Motif.Worker.WorkerRuntime.CompactOpenStoresWhenDue(Data, _registry, _ => null, CancellationToken.None);
        Assert.False(File.Exists(stamp));

        using var database = MotifDatabase.OpenOwned(store, new ProjectLocator(Path.Combine(_root, "compact", "compact.fwdata"), "compact"),
            MotifSchema.CurrentSchema, new Version(1, 0));
        SIL.Motif.Worker.WorkerRuntime.CompactOpenStoresWhenDue(Data, _registry, _ => database, CancellationToken.None);
        Assert.True(File.Exists(stamp));
    }

    private static void InsertRow(SqliteConnection connection, string table, string column, string value,
        Dictionary<string, string?>? overrides = null)
    {
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys = OFF;";
            pragma.ExecuteNonQuery();
        }
        var columns = new List<string>();
        var values = new List<string>();
        using var insert = connection.CreateCommand();
        using (var info = connection.CreateCommand())
        {
            info.CommandText = $"PRAGMA table_info({table});";
            using var reader = info.ExecuteReader();
            while (reader.Read())
            {
                var name = reader.GetString(1);
                if (name == column)
                {
                    columns.Add(name);
                    values.Add("$value");
                    continue;
                }
                if (overrides is not null && overrides.TryGetValue(name, out var overrideValue))
                {
                    columns.Add(name);
                    var paramName = "$o_" + name;
                    values.Add(paramName);
                    insert.Parameters.AddWithValue(paramName, (object?)overrideValue ?? DBNull.Value);
                    continue;
                }
                if (reader.GetInt32(3) == 0 || !reader.IsDBNull(4)) continue;
                columns.Add(name);
                values.Add(reader.GetString(2).Contains("INT", StringComparison.OrdinalIgnoreCase) ? "0" : "'x" + columns.Count + "'");
            }
        }
        insert.CommandText = $"INSERT INTO {table} ({string.Join(",", columns)}) VALUES ({string.Join(",", values)});";
        insert.Parameters.AddWithValue("$value", value);
        insert.ExecuteNonQuery();
    }

    [Fact]
    public void AnUnreadableLiveStoreKeepsOnlyItsOwnedEntriesAndLetsUnownedSweep()
    {
        var path = Path.Combine(_root, "old", "old.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "fwdata");
        var badStore = Path.ChangeExtension(path, ".motif.db");
        File.WriteAllText(badStore, "not a motif store");
        _registry.Record("old", path, Now);
        var owned = OwnedRun("run-owned-dddd-0006", 30, badStore);
        var unknown = Run("run-unknown-dddd-0006", 30);

        var result = Sweep();

        Assert.True(Directory.Exists(owned));
        Assert.False(Directory.Exists(unknown));
        Assert.Equal(1, result.UnreadableStores);
        Assert.Equal(1, result.RunsRemoved);
    }

    [Fact]
    public void UnreferencedEntriesGoButNeverOnesYoungerThanADay()
    {
        var oldest = Run("run-oldest-eeee-0007", 3, 4000);
        var middle = Run("run-middle-ffff-0008", 2, 4000);
        var youngest = Run("run-youngest-gggg-0009", 0, 4000);

        var result = Sweep();

        Assert.False(Directory.Exists(oldest));
        Assert.False(Directory.Exists(middle));
        Assert.True(Directory.Exists(youngest));
        Assert.Equal(2, result.RunsRemoved);
        Assert.Equal(4000, result.BytesKept);
    }

    [Fact]
    public void ReadingARetainedCopyThroughItsLeaseRefreshesItsLastUse()
    {
        var folder = Source('c', 10, 100);
        var before = Directory.GetLastWriteTimeUtc(folder);

        using (AssessmentRunLock.AcquireForFile(Path.Combine(folder, "source.fwdata"))) { }

        Assert.True(Directory.GetLastWriteTimeUtc(folder) > before.AddDays(1));
    }

    [Fact]
    public void ARunHeldByAnotherWorkerIsNotRemoved()
    {
        var held = Run("run-held-hhhh-0001", 5, 4000);
        var free = Run("run-free-iiii-0002", 4, 4000);

        UserDataSweepResult result;
        using (var lease = AssessmentRunLock.Create(held))
        {
            Assert.True(lease.TryAcquire());
            result = Sweep();
        }

        Assert.True(Directory.Exists(held));
        Assert.False(Directory.Exists(free));
        Assert.Equal(1, result.Kept!["inUse"]);
    }

    [Fact]
    public void ASourceWhoseUseCouldNotBeRecordedIsKeptForThatSweepAndLoggedOnce()
    {
        var folder = Source('f', 30, 4000);
        var other = Source('g', 30, 4000);
        AssessmentSourceFolders.TakeTouchFailures();
        using (var raised = SIL.Motif.Host.Output.InvocationOutput.Begin(null, SIL.Motif.Host.Output.NoticeMode.Collect))
        {
            Assert.False(AssessmentSourceFolders.Touch(folder, (_, _) => throw new IOException("sharing violation")));
            Assert.False(AssessmentSourceFolders.Touch(folder, (_, _) => throw new IOException("sharing violation")));
            Assert.Equal(1, raised.Notices.Count(notice => notice.Text.Contains("could not record a use")));
        }
        // A second call in the same process warns again: the once is per call.
        using (var second = SIL.Motif.Host.Output.InvocationOutput.Begin(null, SIL.Motif.Host.Output.NoticeMode.Collect))
        {
            Assert.False(AssessmentSourceFolders.Touch(folder, (_, _) => throw new IOException("sharing violation")));
            Assert.Equal(1, second.Notices.Count(notice => notice.Text.Contains("could not record a use")));
        }

        var result = Sweep();

        Assert.True(Directory.Exists(folder));
        Assert.False(Directory.Exists(other));
        Assert.Equal(1, result.SourcesRemoved);
        // The failure was for one sweep only.
        Age(folder, 30);
        Assert.Equal(1, Sweep().SourcesRemoved);
    }

    // The sweeps in these tests read the real clock, so a recent copy is stamped with the real time.
    private static void Fresh(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow);
    }

    // A retained source folder named by its digest, aged by whole days, holding the given number of bytes.
    private string Source(char digit, int ageDays, int bytes)
    {
        var folder = Path.Combine(Data, "assessment-sources", new string(digit, 64));
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "source.fwdata"), new byte[bytes]);
        Age(folder, ageDays);
        return folder;
    }

    [Fact]
    public void ASweepRemovesWhatADeadProcessLeftInMemory()
    {
        var memory = Path.Combine(_root, "memory");
        using var ram = RamScratch.Use(memory);
        using (var lent = RamScratch.TryLend("test")) Assert.NotNull(lent);
        var left = Directory.CreateDirectory(Path.Combine(memory, Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(left + ".owner", $"motif-scratch-owner 1\n{Environment.MachineName}\n{int.MaxValue}\n1\ntest\nend\n");

        var result = new UserDataSweep(Data, _registry, new SteppedClock(Now)).Sweep();

        Assert.Contains(left, result.Paths!);
        Assert.False(Directory.Exists(left));
    }

    [Fact]
    public void ADryRunNamesWhatRetainsEachKeptSourceAndDeletesNothing()
    {
        var pinnedDigest = new string('a', 64);
        var orphanDigest = new string('b', 64);
        var store = AddLiveProject("pinning", "run-pinning-0001", baselineDigest: pinnedDigest);
        var directory = Path.Combine(Data, "assessment-sources");
        Directory.CreateDirectory(directory);
        var pinned = Path.Combine(directory, pinnedDigest + ".json");
        var orphan = Path.Combine(directory, orphanDigest + ".json");
        File.WriteAllText(pinned, "pinned snapshot");
        File.WriteAllText(orphan, "orphan snapshot, longer");
        File.SetLastWriteTimeUtc(pinned, Now.UtcDateTime.AddDays(-30));
        File.SetLastWriteTimeUtc(orphan, Now.UtcDateTime.AddDays(-30));
        var options = new UserDataSweepOptions();

        var result = new UserDataSweep(Data, _registry, new SteppedClock(Now), options, dryRun: true).Sweep();

        Assert.True(File.Exists(pinned));
        Assert.True(File.Exists(orphan));
        Assert.Equal(1, result.SourcesRemoved);
        Assert.Equal(new FileInfo(orphan).Length, result.BytesRemoved);
        var group = Assert.Single(result.Groups!, g => g.Disposition == "removed");
        Assert.Equal(("assessment-sources", "unreferenced", 1), (group.Family, group.Reason, group.Count));
        var retained = Assert.Single(result.Retained!);
        Assert.Equal(pinnedDigest + ".json", retained.Name);
        Assert.Equal(new FileInfo(pinned).Length, retained.Bytes);
        var by = Assert.Single(retained.RetainedBy);
        Assert.StartsWith(Path.GetFileName(store) + ": Trial job job-aaaaaaaa", by);
        Assert.Equal(0, retained.More);
    }

    [Fact]
    public void ADryRunNamesBaselineAndReviewReportRetainersAndKeepsARunAParseIsReadingInUse()
    {
        string baselineDigest = new('c', 64), reportDigest = new('d', 64);
        var store = AddLiveProject("retainers", "run-retainers-0001");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = store, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText =
                "INSERT INTO Baselines (ProjectKey, ProjectIdentity, SemanticSnapshotDigest, ProjectionVersion, CapturedUtc, " +
                "BundleDigest, RootDirectory, FwDataPath, PublishedUtc, SourceLastWriteUtc) VALUES " +
                $"('baseline-key', 'id', 'sem', 'v1', 'now', '{baselineDigest}', 'root', 'fw', 'now', 'now');" +
                "INSERT INTO Reports (ReportId, ReportJson, CreatedUtc) VALUES " +
                $"('report-one', '{{\"source\":\"{reportDigest}\"}}', 'now');";
            command.ExecuteNonQuery();
        }
        var directory = Path.Combine(Data, "assessment-sources");
        Directory.CreateDirectory(directory);
        foreach (var digest in new[] { baselineDigest, reportDigest })
        {
            var file = Path.Combine(directory, digest + ".json");
            File.WriteAllText(file, "snapshot " + digest);
            File.SetLastWriteTimeUtc(file, Now.UtcDateTime.AddDays(-30));
        }
        var held = Run("run-held-by-parse-0001", 30, 400);
        var free = Run("run-free-of-parse-0002", 30, 200);
        var options = new UserDataSweepOptions();

        UserDataSweepResult result;
        using (var lease = AssessmentRunLock.Create(held))
        {
            Assert.True(lease.TryAcquire());
            result = new UserDataSweep(Data, _registry, new SteppedClock(Now), options, dryRun: true).Sweep();
        }

        Assert.True(Directory.Exists(held));
        Assert.True(Directory.Exists(free));
        Assert.Equal(1, result.RunsRemoved);
        Assert.Equal(200, result.BytesRemoved);
        Assert.Contains(result.Groups!, g => g is { Family: "assessment-runs", Disposition: "kept", Reason: "inUse", Count: 1, Bytes: 400 });
        Assert.Contains(result.Groups!, g => g is { Family: "assessment-runs", Disposition: "removed", Count: 1 });
        var name = Path.GetFileName(store);
        Assert.Equal([name + ": Baseline baseline-key"],
            Assert.Single(result.Retained!, r => r.Name == baselineDigest + ".json").RetainedBy);
        Assert.Equal([name + ": ReviewReport report-one"],
            Assert.Single(result.Retained!, r => r.Name == reportDigest + ".json").RetainedBy);
    }

    [Fact]
    public void ADryRunKeepsEverySourceInUseWhileAParseHoldsTheSourceFolder()
    {
        AddLiveProject("live", "run-referenced-0001");
        var (source, entry) = NewSource(Path.Combine(Data, "assessment-sources"), new string('d', 64), ".fwdata", "read");
        UserDataSweepResult result;
        using (AssessmentRunLock.AcquireForFile(source))
        {
            Age(entry, 30);
            result = new UserDataSweep(Data, _registry, new SteppedClock(Now), new UserDataSweepOptions(), dryRun: true).Sweep();
        }

        Assert.Equal(0, result.SourcesRemoved);
        Assert.Equal(1, result.Kept!["inUse"]);
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void ReleasingACandidateRemovesOnlyUnreferencedSourcesAndLeavesNoTrash()
    {
        var kept = new string('a', 64);
        var gone = new string('b', 64);
        var other = new string('c', 64);
        var store = AddLiveProject("release", "run-release-0001", baselineDigest: kept);
        var directory = Path.Combine(Data, "assessment-sources");
        NewSource(directory, kept, ".fwdata", "referenced");
        var (_, goneFolder) = NewSource(directory, gone, ".fwdata", "unreferenced");
        NewSource(directory, other, ".fwdata", "not a candidate");

        var removed = UserDataSweep.ReleaseSources(Data, store, ["sha256:" + kept, "sha256:" + gone], CancellationToken.None);

        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(goneFolder));
        Assert.True(Directory.Exists(Path.Combine(directory, kept)));
        Assert.True(Directory.Exists(Path.Combine(directory, other)));
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(directory), path => path.Contains(".trash-"));
    }

    [Fact]
    public void ReleaseSourcesAndAgedRemovesNamedFreshAndAgedUnreferencedEntriesTogether()
    {
        var kept = new string('1', 64);
        var namedFresh = new string('2', 64);
        var agedUnreferenced = new string('3', 64);
        var freshUnreferenced = new string('4', 64);
        var store = AddLiveProject("release-combined", "run-release-combined-0001", baselineDigest: kept);
        var directory = Path.Combine(Data, "assessment-sources");
        NewSource(directory, kept, ".fwdata", "referenced");
        var (namedFile, namedFolder) = NewSource(directory, namedFresh, ".fwdata", "named fresh");
        var (agedFile, agedFolder) = NewSource(directory, agedUnreferenced, ".fwdata", "aged");
        var (freshFile, freshFolder) = NewSource(directory, freshUnreferenced, ".fwdata", "fresh");
        var freshTime = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(namedFile, freshTime);
        Directory.SetLastWriteTimeUtc(namedFolder, freshTime);
        File.SetLastWriteTimeUtc(freshFile, freshTime);
        Directory.SetLastWriteTimeUtc(freshFolder, freshTime);
        var oldTime = freshTime.AddDays(-10);
        File.SetLastWriteTimeUtc(agedFile, oldTime);
        Directory.SetLastWriteTimeUtc(agedFolder, oldTime);

        var removed = UserDataSweep.ReleaseSourcesAndAged(Data, store,
            ["sha256:" + kept, "sha256:" + namedFresh], TimeSpan.FromDays(1), CancellationToken.None);

        Assert.Equal(2, removed);
        Assert.False(Directory.Exists(namedFolder));
        Assert.False(Directory.Exists(agedFolder));
        Assert.True(Directory.Exists(Path.Combine(directory, kept)));
        Assert.True(Directory.Exists(freshFolder));
    }

    [Fact]
    public void ReleasingACandidateKeepsASourceAParseStillHolds()
    {
        var digest = new string('d', 64);
        var directory = Path.Combine(Data, "assessment-sources");
        var (source, folder) = NewSource(directory, digest, ".fwdata", "held");
        AddLiveProject("held", "run-held-0001");

        using (AssessmentRunLock.AcquireForFile(source))
            Assert.Equal(0, UserDataSweep.ReleaseSources(Data, null, [digest], CancellationToken.None));
        Assert.True(Directory.Exists(folder));

        Assert.Equal(1, UserDataSweep.ReleaseSources(Data, null, [digest], CancellationToken.None));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void ReleasingACandidateNeverCreatesTheMachineStore()
    {
        var root = MachineScope.UniqueScratch("motif-release-nostore-");
        try
        {
            var digest = new string('f', 64);
            var (_, folder) = NewSource(Path.Combine(root, "assessment-sources"), digest, ".fwdata", "kept");

            Assert.Equal(0, UserDataSweep.ReleaseSources(root, null, [digest], CancellationToken.None));

            Assert.False(File.Exists(Path.Combine(root, "motif.db")));
            Assert.Empty(Directory.EnumerateFiles(root, "motif.db*"));
            Assert.True(Directory.Exists(folder));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ReleasingACandidateRefusesAnUnreadableMachineStoreWithoutThrowing()
    {
        var digest = new string('9', 64);
        var (_, folder) = NewSource(Path.Combine(Data, "assessment-sources"), digest, ".fwdata", "kept");
        var machineStore = Path.Combine(Data, "motif.db");
        File.WriteAllText(machineStore, "not a machine store");

        Assert.Equal(0, UserDataSweep.ReleaseSources(Data, null, [digest], CancellationToken.None));

        Assert.True(Directory.Exists(folder));
        Assert.Equal("not a machine store", File.ReadAllText(machineStore));
    }

    [Fact]
    public void ReleasingACandidateIgnoresAnythingThatIsNotADigest()
    {
        var directory = Path.Combine(Data, "assessment-sources");
        var (_, folder) = NewSource(directory, new string('e', 64), ".fwdata", "kept");

        Assert.Equal(0, UserDataSweep.ReleaseSources(Data, null, ["../assessment-sources", "sha256:short", ""], CancellationToken.None));
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void CandidateMatchingHandlesTokensAcrossStreamBufferBoundariesAndIgnoresNonCandidates()
    {
        const string referencedRun = "run-boundary-0001-abcdef12";
        const string orphanRun = "run-orphan-0002-12345678";
        Run(referencedRun, ageDays: 10);
        var orphanDir = Run(orphanRun, ageDays: 10);

        var store = AddLiveProject("boundary", "ignored-run-0000");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store, Pooling = false }.ToString()))
        {
            connection.Open();
            // Place referencedRun straddling the 64 KiB read chunk boundary with long non-candidate words and UTF-8 text.
            var prefix = new string('x', 65_530) + " é ";
            var payload = $"{{\"noise\":\"{prefix}\",\"path\":\"/x/{referencedRun}/stats.sqlite\",\"after\":\"{new string('y', 100)}\"}}";
            using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, LineageId, CreatedUtc, UpdatedUtc)
                VALUES ('job-boundary', 'k', 'trial', 'running', 'job-boundary', 'now', 'now');
                INSERT INTO JobPayloads (JobId, InputJson) VALUES ('job-boundary', $input);
                """;
            insert.Parameters.AddWithValue("$input", payload);
            insert.ExecuteNonQuery();
        }

        var dry = new UserDataSweep(Data, _registry, new SteppedClock(Now), dryRun: true).Sweep();
        Assert.Equal(1, dry.RunsRemoved);
        var retained = Assert.Single(dry.Retained!);
        Assert.Equal(referencedRun, retained.Name);
        Assert.Contains("Trial job job-boundary", Assert.Single(retained.RetainedBy));

        var applied = SweepAt(Now);
        Assert.Equal(1, applied.RunsRemoved);
        Assert.False(Directory.Exists(orphanDir));
        Assert.True(Directory.Exists(Path.Combine(Data, "assessment-runs", referencedRun)));
    }

    [Fact]
    public void ADryRunListsADeadDryRunsStagingFolderAndTheSweepRemovesIt()
    {
        var published = Path.Combine(Data, "baselines", new string('d', 64), "sample.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(published)!);
        File.WriteAllText(published, "project");
        var folder = "";
        var factory = new BaselineScratchFactory(null, (_, link) =>
        {
            folder = Path.GetDirectoryName(link)!;
            return 1;
        });
        Assert.Throws<BaselineStagingException>(() => factory.OpenSingleUse(published));
        // What a killed Dry Run leaves where the real staging put its folder.
        Directory.CreateDirectory(folder);
        File.WriteAllText(folder + ".owner",
            $"motif-scratch-owner 1\n{Environment.MachineName}\n{int.MaxValue}\n1\ndry-run\nend\n");

        var dry = new UserDataSweep(Data, _registry, new SteppedClock(Now), dryRun: true).Sweep();

        Assert.Contains(folder, dry.Paths!);
        Assert.True(Directory.Exists(folder));

        SweepAt(Now);

        Assert.False(Directory.Exists(folder));
        Assert.False(File.Exists(folder + ".owner"));
    }

    [Fact]
    public void AStartupSweepRemovesWhatACrashLeftAndKeepsWhatIsLiveOrHeld()
    {
        var referenced = new string('a', 64);
        var orphan = new string('b', 64);
        var held = new string('c', 64);
        var store = AddLiveProject("crash", "run-live-crash01", baselineDigest: referenced);
        var sources = Path.Combine(Data, "assessment-sources");
        NewSource(sources, referenced, ".fwdata", "referenced");
        var (_, orphanFolder) = NewSource(sources, orphan, ".fwdata", "crash orphan");
        var staging = Path.Combine(sources, ".tmp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "source.fwdata"), "half published");
        var trash = Path.Combine(sources, orphan + ".trash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(trash, "WritingSystemStore"));
        File.WriteAllText(Path.Combine(trash, "WritingSystemStore", "x.ldml"), "half deleted");
        var baselines = Path.Combine(Data, "baselines", new string('f', 64));
        Directory.CreateDirectory(baselines);
        File.WriteAllText(Path.Combine(baselines, "b.fwdata"), "baseline in the middle of capture");
        var crashedRun = OwnedRun("run-crashed-0001", store, ageHours: 5);
        var youngRun = OwnedRun("run-young-000002", store, ageHours: 0);
        var liveRun = OwnedRun("run-live-crash01", store, ageHours: 5);

        var result = new UserDataSweep(Data, _registry, new SteppedClock(DateTimeOffset.UtcNow)).SweepOrphans();

        Assert.Equal((1, 1, 1, 1), (result.Trash, result.Staging, result.Sources, result.Runs));
        Assert.False(Directory.Exists(orphanFolder));
        Assert.False(Directory.Exists(staging));
        Assert.False(Directory.Exists(trash));
        Assert.False(Directory.Exists(crashedRun));
        Assert.False(File.Exists(crashedRun + ".owner"));
        Assert.True(Directory.Exists(Path.Combine(sources, referenced)));
        Assert.True(Directory.Exists(youngRun));
        Assert.True(Directory.Exists(liveRun));
        Assert.True(Directory.Exists(baselines));
        var (heldSource, heldFolder) = NewSource(sources, held, ".fwdata", "held");
        using (AssessmentRunLock.AcquireForFile(heldSource))
        {
            var again = new UserDataSweep(Data, _registry, new SteppedClock(DateTimeOffset.UtcNow)).SweepOrphans();
            Assert.Equal((0, 0, 0, 0), (again.Trash, again.Staging, again.Sources, again.Runs));
            Assert.True(Directory.Exists(heldFolder));
        }
    }

    [Fact]
    public void AStartupSweepRemovesNothingWhileARunIsHeldOrAStoreCannotBeRead()
    {
        var store = AddLiveProject("unreadable", "run-live-unread1");
        var run = OwnedRun("run-orphan-00003", store, ageHours: 5);
        var heldRun = OwnedRun("run-orphan-00004", store, ageHours: 5);

        using (var lease = AssessmentRunLock.Create(heldRun))
        {
            Assert.True(lease.TryAcquire());
            new UserDataSweep(Data, _registry, new SteppedClock(DateTimeOffset.UtcNow)).SweepOrphans();
            Assert.True(Directory.Exists(heldRun));
        }
        Assert.False(Directory.Exists(run));

        var other = OwnedRun("run-orphan-00005", store, ageHours: 5);
        File.WriteAllText(store, "not a store");
        new UserDataSweep(Data, _registry, new SteppedClock(DateTimeOffset.UtcNow)).SweepOrphans();
        Assert.True(Directory.Exists(other));
    }

    [Fact]
    public void PerEntryOwnershipLetsHealthyAndUnownedEntriesSweepWhileMissingOrUnreadableProjectBlocksOnlyItsOwn()
    {
        var missingFw = Path.Combine(_root, "absent-drive", "missing.fwdata");
        var missingStore = Path.ChangeExtension(missingFw, ".motif.db");
        _registry.Record("missing", missingFw, Now.AddDays(-2));

        var unreadableStore = GarbageStore("unreadable-owner");
        var healthyStore = AddLiveProject("healthy", "run-healthy-live");

        var bMissing = new string('1', 64);
        var bUnreadable = new string('2', 64);
        var bHealthy = new string('3', 64);
        var bUnowned = new string('4', 64);
        var sMissing = new string('5', 64);
        var sHealthy = new string('6', 64);

        foreach (var b in new[] { bMissing, bUnreadable, bHealthy, bUnowned })
        {
            var dir = Path.Combine(Data, "baselines", b);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "x.fwdata"), "baseline");
            Age(dir, 30);
        }
        NewSource(Path.Combine(Data, "assessment-sources"), sMissing, ".fwdata", "missing-owned");
        NewSource(Path.Combine(Data, "assessment-sources"), sHealthy, ".fwdata", "healthy-owned");

        EntryOwners.Record(Data, "baselines", bMissing, missingStore);
        EntryOwners.Record(Data, "baselines", bUnreadable, unreadableStore);
        EntryOwners.Record(Data, "baselines", bHealthy, healthyStore);
        EntryOwners.Record(Data, "assessment-sources", sMissing, missingStore);
        EntryOwners.Record(Data, "assessment-sources", sHealthy, healthyStore);

        var result = Sweep();

        Assert.True(Directory.Exists(Path.Combine(Data, "baselines", bMissing)));
        Assert.True(Directory.Exists(Path.Combine(Data, "baselines", bUnreadable)));
        Assert.True(Directory.Exists(Path.Combine(Data, "assessment-sources", sMissing)));
        Assert.False(Directory.Exists(Path.Combine(Data, "baselines", bHealthy)));
        Assert.False(Directory.Exists(Path.Combine(Data, "baselines", bUnowned)));
        Assert.False(Directory.Exists(Path.Combine(Data, "assessment-sources", sHealthy)));
        Assert.Null(EntryOwners.MarkerPathIfPresent(Data, "baselines", bHealthy));
        Assert.Null(EntryOwners.MarkerPathIfPresent(Data, "assessment-sources", sHealthy));
        Assert.Equal(2, result.BaselinesRemoved);
        Assert.Equal(1, result.SourcesRemoved);
    }

    [Fact]
    public void EntryOwnerReaderSharesDeleteSoConcurrentRecordReplacementSucceeds()
    {
        var key = new string('7', 64);
        var storeA = Path.Combine(_root, "proj-a.motif.db");
        var storeB = Path.Combine(_root, "proj-b.motif.db");
        EntryOwners.Record(Data, SIL.Motif.Host.MotifDataPaths.BaselinesFolder, key, storeA);
        var marker = SIL.Motif.Host.MotifDataPaths.EntryOwner(Data, SIL.Motif.Host.MotifDataPaths.BaselinesFolder, key);

        // Keep FileShare.ReadWrite | FileShare.Delete open; Windows displaces the marker aside before replacing.
        using (new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            EntryOwners.Record(Data, SIL.Motif.Host.MotifDataPaths.BaselinesFolder, key, storeB);
            Assert.True(EntryOwners.TryReadOwners(
                Data, SIL.Motif.Host.MotifDataPaths.BaselinesFolder, key, out var openOwners, out var openError));
            Assert.Null(openError);
            Assert.Equal([MachineScope.FullPath(storeA), MachineScope.FullPath(storeB)], openOwners);
            var sweepDuringOpen = Sweep();
            Assert.Empty(sweepDuringOpen.Failures);
        }

        Assert.Equal([marker], Directory.GetFiles(Path.GetDirectoryName(marker)!));
        Assert.True(EntryOwners.TryReadOwners(
            Data, SIL.Motif.Host.MotifDataPaths.BaselinesFolder, key, out var owners, out var error));
        Assert.Null(error);
        Assert.Equal([Path.GetFullPath(storeA), Path.GetFullPath(storeB)], owners);
        var readLines = EntryOwners.ReadOwnerLines(marker);
        Assert.Equal([Path.GetFullPath(storeA), Path.GetFullPath(storeB)], readLines);
    }

    [Fact]
    public void EntryOwnersReplaceMarkerDisplacesOpenReaderAndRestoresOnMoveFailure()
    {
        var familyRoot = Path.Combine(Data, SIL.Motif.Host.MotifDataPaths.EntryOwnersFolder,
            SIL.Motif.Host.MotifDataPaths.BaselinesFolder);
        Directory.CreateDirectory(familyRoot);
        var marker = Path.Combine(familyRoot, new string('8', 64));
        File.WriteAllLines(marker, ["owner-a"]);

        // (a) Simulate Windows overwrite denial while a FileShare.Delete reader holds the marker open.
        var temporaryA = marker + ".tmp-displace";
        File.WriteAllLines(temporaryA, ["owner-a", "owner-b"]);
        using (new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            EntryOwners.ReplaceMarker(temporaryA, marker, (source, destination, overwrite) =>
            {
                if (overwrite) throw new UnauthorizedAccessException("simulated Windows sharing denial");
                File.Move(source, destination, overwrite: false);
            }, allowDisplace: true);
            Assert.Equal(["owner-a", "owner-b"], EntryOwners.ReadOwnerLines(marker));
        }
        Assert.Equal([marker], Directory.GetFiles(familyRoot));

        // (b) When moving the replacement in fails after displacement, the prior marker is restored.
        var temporaryB = marker + ".tmp-restore";
        File.WriteAllLines(temporaryB, ["owner-c"]);
        Assert.Throws<IOException>(() => EntryOwners.ReplaceMarker(temporaryB, marker, (source, destination, overwrite) =>
        {
            if (overwrite) throw new UnauthorizedAccessException("simulated Windows sharing denial");
            if (source == temporaryB) throw new IOException("simulated move failure");
            File.Move(source, destination, overwrite: false);
        }, allowDisplace: true));
        Assert.Equal(["owner-a", "owner-b"], EntryOwners.ReadOwnerLines(marker));
        Assert.Equal([marker, temporaryB], Directory.GetFiles(familyRoot).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void EntryOwnersRecordPreservesDisplacedBackupOnDoubleFailureAndRecoversOwners()
    {
        var key = new string('9', 64);
        var storeA = MachineScope.FullPath(Path.Combine(_root, "recover-a.motif.db"));
        var storeB = MachineScope.FullPath(Path.Combine(_root, "recover-b.motif.db"));
        var storeC = MachineScope.FullPath(Path.Combine(_root, "recover-c.motif.db"));
        EntryOwners.Record(Data, SIL.Motif.Host.MotifDataPaths.BaselinesFolder, key, storeA);
        var marker = SIL.Motif.Host.MotifDataPaths.EntryOwner(Data, SIL.Motif.Host.MotifDataPaths.BaselinesFolder, key);
        var familyRoot = Path.GetDirectoryName(marker)!;

        // (c) Double failure leaves the .old-* backup intact instead of deleting it in Record's finally.
        Assert.Throws<IOException>(() => EntryOwners.Record(Data, SIL.Motif.Host.MotifDataPaths.BaselinesFolder, key, storeB,
            (temporary, target) => EntryOwners.ReplaceMarker(temporary, target, (source, destination, overwrite) =>
            {
                if (overwrite) throw new UnauthorizedAccessException("simulated Windows sharing denial");
                if (source == temporary || destination == marker) throw new IOException("simulated double failure");
                File.Move(source, destination, overwrite: false);
            }, allowDisplace: true)));

        Assert.False(File.Exists(marker));
        var displacedFiles = Directory.GetFiles(familyRoot);
        Assert.Single(displacedFiles);
        Assert.StartsWith(Path.GetFileName(marker) + ".old-", Path.GetFileName(displacedFiles[0]), StringComparison.Ordinal);

        // TryReadOwners restores the displaced marker and returns the prior owners.
        Assert.True(EntryOwners.TryReadOwners(
            Data, SIL.Motif.Host.MotifDataPaths.BaselinesFolder, key, out var recovered, out var error));
        Assert.Null(error);
        Assert.Equal([storeA], recovered);
        Assert.Equal([marker], Directory.GetFiles(familyRoot));

        // ReadOwnersLocked also restores a surviving .old-* backup when marker is absent.
        var displacedForLocked = marker + ".old-locked-recovery";
        File.Move(marker, displacedForLocked);
        Assert.Equal([storeA], EntryOwners.ReadOwnersLocked(marker));
        Assert.Equal([marker], Directory.GetFiles(familyRoot));

        // Record merges prior owners from a surviving .old-* backup when marker is absent.
        var displacedForRecord = marker + ".old-record-recovery";
        File.Move(marker, displacedForRecord);
        EntryOwners.Record(Data, SIL.Motif.Host.MotifDataPaths.BaselinesFolder, key, storeC);
        Assert.Equal([storeA, storeC], EntryOwners.ReadOwnerLines(marker));
        Assert.Equal([marker], Directory.GetFiles(familyRoot));

        // Remove cleans stray .tmp-* and .old-* artifacts even when marker itself is already absent.
        File.Delete(marker);
        File.WriteAllText(marker + ".tmp-orphan", "stale");
        File.WriteAllText(marker + ".old-orphan", storeA);
        EntryOwners.Remove(Data, SIL.Motif.Host.MotifDataPaths.BaselinesFolder, key);
        Assert.False(Directory.Exists(familyRoot));
    }

    [Fact]
    public void EntryOwnersTryResolveMarkerPathAndSweepReadTokenAccountingHandleTransientArtifacts()
    {
        var dir = Path.Combine(Data, SIL.Motif.Host.MotifDataPaths.EntryOwnersFolder,
            SIL.Motif.Host.MotifDataPaths.AssessmentSourcesFolder);
        var key = new string('a', 64);
        var canonical = Path.Combine(dir, key);

        Assert.True(EntryOwners.TryResolveMarkerPath(canonical, out var resolvedCanonical));
        Assert.Equal(canonical, resolvedCanonical);
        Assert.False(EntryOwners.TryResolveMarkerPath(canonical + ".tmp-123", out _));
        Assert.True(EntryOwners.TryResolveMarkerPath(canonical + ".old-123", out var resolvedOld));
        Assert.Equal(canonical, resolvedOld);
        Assert.False(EntryOwners.TryResolveMarkerPath(Path.Combine(dir, ".old-123"), out _));

        // ReadTokenAccounting (invoked by SweepOrphans) skips .tmp-* and restores/reads .old-* to keep owned sources.
        var (source, entry) = NewSource(Path.Combine(Data, "assessment-sources"), key, ".fwdata", "owned-source");
        Directory.SetLastWriteTimeUtc(entry, Now.UtcDateTime.AddHours(-2));
        var unreadableStore = GarbageStore("orphan-sweep-unreadable");
        Directory.CreateDirectory(dir);
        File.WriteAllText(canonical + ".tmp-staging", Path.Combine(_root, "absent.motif.db"));
        File.WriteAllLines(canonical + ".old-surviving", [unreadableStore]);

        var orphanResult = new UserDataSweep(Data, _registry, new SteppedClock(Now)).SweepOrphans();

        Assert.Empty(orphanResult.Failures);
        Assert.Equal(0, orphanResult.Sources);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(canonical));
    }

    [Fact]
    public void SweepOrphansAndReleaseSourcesPruneRegularJsonFilesWhilePreservingReferencedAndOwnedOnes()
    {
        var referenced = new string('1', 64);
        var releasedOrphan = new string('2', 64);
        var startupOrphan = new string('3', 64);
        var unreadableOwned = new string('4', 64);
        var store = AddLiveProject("json-sources", "run-json-live001", baselineDigest: referenced);
        var sources = Path.Combine(Data, "assessment-sources");
        var (referencedFile, _) = NewSource(sources, referenced, ".json", "referenced-snapshot");
        var (releasedFile, _) = NewSource(sources, releasedOrphan, ".json", "released-orphan-snapshot");
        var (startupFile, _) = NewSource(sources, startupOrphan, ".json", "startup-orphan-snapshot");
        var (ownedFile, _) = NewSource(sources, unreadableOwned, ".json", "owned-snapshot");
        var badStore = GarbageStore("json-unreadable-owner");
        EntryOwners.Record(Data, "assessment-sources", referenced, store);
        EntryOwners.Record(Data, "assessment-sources", releasedOrphan, store);
        EntryOwners.Record(Data, "assessment-sources", unreadableOwned, badStore);
        var stagingFile = Path.Combine(sources, startupOrphan + ".json.tmp-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(stagingFile, "half-published-json");
        var referencedStagingFile = Path.Combine(sources, referenced + ".json.tmp-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(referencedStagingFile, "half-published-referenced-json");

        var released = UserDataSweep.ReleaseSources(Data, store, ["sha256:" + referenced, "sha256:" + releasedOrphan],
            CancellationToken.None);

        Assert.Equal(1, released);
        Assert.True(File.Exists(referencedFile));
        Assert.False(File.Exists(releasedFile));
        Assert.Null(EntryOwners.MarkerPathIfPresent(Data, "assessment-sources", releasedOrphan));

        var orphanResult = new UserDataSweep(Data, _registry, new SteppedClock(DateTimeOffset.UtcNow)).SweepOrphans();

        Assert.Equal(1, orphanResult.Sources);
        Assert.Equal(2, orphanResult.Staging);
        Assert.True(File.Exists(referencedFile));
        Assert.True(File.Exists(ownedFile));
        Assert.False(File.Exists(startupFile));
        Assert.False(File.Exists(stagingFile));
        Assert.False(File.Exists(referencedStagingFile));
    }

    [RequiresNonWindowsFact]
    public void SweepOrphansSkipsStagingSymlinkWithoutTouchingTarget()
    {
        var targetDir = Path.Combine(_root, "symlink-target");
        Directory.CreateDirectory(targetDir);
        var targetFile = Path.Combine(targetDir, "keep.txt");
        File.WriteAllText(targetFile, "must survive");
        var sources = Path.Combine(Data, "assessment-sources");
        Directory.CreateDirectory(sources);
        var linkPath = Path.Combine(sources, new string('a', 64) + ".json.tmp-link");
        File.CreateSymbolicLink(linkPath, targetDir);

        var result = new UserDataSweep(Data, _registry, new SteppedClock(DateTimeOffset.UtcNow)).SweepOrphans();

        Assert.Equal(0, result.Staging);
        Assert.True(File.Exists(targetFile));
        Assert.Equal("must survive", File.ReadAllText(targetFile));
    }

    private string OwnedRun(string name, string ownerStore, int ageHours)
    {
        var directory = Path.Combine(Data, "assessment-runs", name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "stats.sqlite"), "run");
        File.WriteAllText(directory + ".owner", ownerStore);
        var when = DateTime.UtcNow.AddHours(-ageHours).AddMinutes(-5);
        File.SetLastWriteTimeUtc(Path.Combine(directory, "stats.sqlite"), when);
        Directory.SetLastWriteTimeUtc(directory, when);
        return directory;
    }

    private UserDataSweepResult Sweep(UserDataSweepOptions? options = null) => SweepAt(Now, options);

    private UserDataSweepResult SweepAt(DateTimeOffset when, UserDataSweepOptions? options = null) =>
        new UserDataSweep(Data, _registry, new SteppedClock(when), options).Sweep();

    private string Run(string name, int ageDays, int bytes = 100)
    {
        var directory = Path.Combine(Data, "assessment-runs", name);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "stats.sqlite"), new byte[bytes]);
        Age(directory, ageDays);
        return directory;
    }

    private static void Age(string directory, int days)
    {
        var when = Now.UtcDateTime.AddDays(-days).AddHours(-1);
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, when);
        Directory.SetLastWriteTimeUtc(directory, when);
    }

    private string AddLiveProject(string name, string invocationId, string? baselineDigest = null)
    {
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        var fwdata = Path.Combine(directory, name + ".fwdata");
        File.WriteAllText(fwdata, "fwdata");
        var storePath = Path.ChangeExtension(fwdata, ".motif.db");
        using (var database = MotifDatabase.OpenOwned(storePath, new ProjectLocator(fwdata, name),
                   MotifSchema.CurrentSchema, new Version(1, 0)))
        using (var connection = database.OpenConnection())
        {
            new AssessmentRepository(database).Record(new NewAssessmentRecord(
                "assessment-1", null, null, "pangloss", "Coverage", "{}", "scope",
                new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"), "{}", "outcome",
                "semantic", "grammar", "model", "pipeline", 0,
                new AssessmentRecordMaterial.Words([new AssessedWord("word", "analysed", [])]),
                "2026-01-01T00:00:00Z"));
            if (baselineDigest is not null) Reference(connection, baselineDigest);
            Reference(connection, invocationId);
        }
        _registry.Record(name, fwdata, Now);
        return storePath;
    }

    // Names a run or Baseline the way a job's stored input names a path, so only the digest or id is what matches.
    private static void Reference(SqliteConnection connection, string token)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, LineageId, CreatedUtc, UpdatedUtc) " +
            "VALUES ($id, 'k', 'trial', 'running', $id, 'now', 'now'); " +
            "INSERT INTO JobPayloads (JobId, InputJson) VALUES ($id, $input);";
        command.Parameters.AddWithValue("$id", "job-" + token[..8] + Guid.NewGuid().ToString("N")[..6]);
        command.Parameters.AddWithValue("$input", "{\"path\":\"/data/x/" + token + "/stats.sqlite\"}");
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _machine.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }
}
