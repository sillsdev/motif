using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Tests.TestFixtures;
using System.Runtime.Versioning;

namespace SIL.Motif.Tests.Store;

/// <summary>The per-user data folder loses what no live store references and keeps what one does.</summary>
public sealed class UserDataSweepTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-user-data-" + Guid.NewGuid().ToString("N"));
    private readonly MachineDatabase _machine;
    private readonly KnownProjectRegistry _registry;

    public UserDataSweepTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        _machine = MachineDatabase.Open(Path.Combine(_root, "data"));
        _registry = new KnownProjectRegistry(_machine);
    }

    private string Data => Path.Combine(_root, "data");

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
    public void AnOwnerStoreThatExistsButCannotBeReadStillPinsSourcesAndItsRun()
    {
        AddLiveProject("live", "run-referenced-0001");
        var run = OwnedRun("run-bad-owner-0003", 30, GarbageStore("bad"));
        var (source, _) = NewSource(Path.Combine(Data, "assessment-sources"), new string('c', 64), ".fwdata", "kept");

        var result = Sweep();

        Assert.True(File.Exists(source));
        Assert.True(Directory.Exists(run));
        Assert.Equal(0, result.SourcesRemoved + result.RunsRemoved);
        Assert.Equal(1, result.UnreadableStores);
        Assert.Equal(1, result.Kept!["ownerStoreUnreadable"]);
        Assert.Equal(1, result.Kept["storeUnreadable"]);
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
    public void AMissingProjectFolderKeepsEveryUnownedEntryAndSaysSo()
    {
        _registry.Record("absent", Path.Combine(_root, "unmounted", "p.fwdata"), Now.AddDays(-2));
        Run("run-orphan-0005", 30);
        NewSource(Path.Combine(Data, "assessment-sources"), new string('e', 64), ".fwdata", "kept");

        var result = Sweep();

        Assert.Equal(2, result.Kept!["projectFolderMissing"]);
        Assert.False(result.Kept.ContainsKey("unaccounted"));
    }

    [Fact]
    public void ForgettingAMissingProjectNowFreesTheEntriesItWasKeeping()
    {
        var path = Path.Combine(_root, "unmounted", "p.fwdata");
        _registry.Record("absent", path, Now.AddDays(-2));
        var orphan = Run("run-orphan-0005", 30);
        var (source, _) = NewSource(Path.Combine(Data, "assessment-sources"), new string('e', 64), ".fwdata", "gone");

        var kept = Sweep();
        var forgotten = Sweep(new UserDataSweepOptions { ForgetMissing = new ForgetMissingSelection(false, [path]) });

        Assert.Equal(2, kept.Kept!["projectFolderMissing"]);
        Assert.Equal(1, forgotten.ProjectsForgotten);
        Assert.False(File.Exists(source));
        Assert.False(Directory.Exists(orphan));
        Assert.Empty(_registry.List());
    }

    [Fact]
    public void ForgettingOneNamedProjectLeavesAnotherMissingProjectBlockingAndListed()
    {
        var named = Path.Combine(_root, "unmounted", "p.fwdata");
        var other = Path.Combine(_root, "other-drive", "q.fwdata");
        _registry.Record("named", named, Now.AddDays(-2));
        _registry.Record("other", other, Now.AddDays(-2));
        NewSource(Path.Combine(Data, "assessment-sources"), new string('e', 64), ".fwdata", "kept");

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
    public void ALinkedMarkerRefusesSourceRemovalAndSaysMarkerLink()
    {
        AddLiveProject("live", "run-referenced-0001");
        var target = Path.Combine(_root, "marker-target.txt");
        File.WriteAllText(target, Path.Combine(_root, "deleted", "y.motif.db"));
        var run = Run("run-linked-0008", 1);
        File.CreateSymbolicLink(run + ".owner", target);
        var (source, _) = NewSource(Path.Combine(Data, "assessment-sources"), new string('f', 64), ".fwdata", "kept");

        var result = Sweep();

        Assert.True(File.Exists(source));
        Assert.Equal(1, result.Kept!["markerLink"]);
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
        Directory.CreateDirectory(Path.Combine(Data, "assessment-sources"));
        var (source, _) = NewSource(Path.Combine(Data, "assessment-sources"), orphanDigest, ".fwdata", "gone");
        Age(Path.Combine(Data, "baselines", digest), 30);
        Age(Path.Combine(Data, "baselines", orphanDigest), 30);

        var result = Sweep();

        Assert.True(Directory.Exists(Path.Combine(Data, "baselines", digest)));
        Assert.False(Directory.Exists(Path.Combine(Data, "baselines", orphanDigest)));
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
    public void AProjectLastUsedLongAgoOnAnUnmountedDriveLosesNothingUntilItsFolderHasBeenMissingForTheGrace()
    {
        _registry.Record("dormant", Path.Combine(_root, "unmounted", "p.fwdata"), Now.AddDays(-45));
        var baseline = Path.Combine(Data, "baselines", new string('f', 64));
        Directory.CreateDirectory(baseline);
        File.WriteAllText(Path.Combine(baseline, "x.fwdata"), "kept");
        Age(baseline, 90);
        var run = Run("run-dormant-0016", 90);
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
    public void AProjectOnAnAbsentDriveKeepsEveryUnownedEntryUntilItsFolderHasBeenGoneForTheGrace()
    {
        _registry.Record("absent", Path.Combine(_root, "unmounted", "p.fwdata"), Now.AddDays(-2));
        var digest = new string('c', 64);
        var baseline = Path.Combine(Data, "baselines", digest);
        Directory.CreateDirectory(baseline);
        File.WriteAllText(Path.Combine(baseline, "x.fwdata"), "kept");
        Age(baseline, 90);
        var run = Run("run-absent-owner-0010", 90);
        File.WriteAllText(run + ".owner", Path.Combine(_root, "unmounted", "p.motif.db"));
        var young = Run("run-absent-owner-0011", 5);
        File.WriteAllText(young + ".owner", Path.Combine(_root, "unmounted", "p.motif.db"));

        var result = Sweep();

        Assert.True(Directory.Exists(baseline));
        Assert.Equal(1, result.UnreadableStores);
        Assert.Equal(0, result.BaselinesRemoved);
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

    [Theory]
    [InlineData("Proposals", "DraftJson")]
    [InlineData("Proposals", "AnchorJson")]
    [InlineData("ProposalRevisions", "ProposalJson")]
    public void ABaselineNamedOnlyByProposalMaterialIsKept(string table, string column)
    {
        var digest = new string('e', 64);
        var store = AddLiveProject("proposal-" + table.ToLowerInvariant(), "run-live-0015");
        using (var connection = new SqliteConnection("Data Source=" + store + ";Pooling=False"))
        {
            connection.Open();
            InsertRow(connection, table, column, "{\"baseline\":\"" + digest + "\"}");
        }
        var baseline = Path.Combine(Data, "baselines", digest);
        Directory.CreateDirectory(baseline);
        File.WriteAllText(Path.Combine(baseline, "x.fwdata"), "kept");
        Age(baseline, 90);

        Sweep();

        Assert.True(Directory.Exists(baseline));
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

    private static void InsertRow(SqliteConnection connection, string table, string column, string value)
    {
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys = OFF;";
            pragma.ExecuteNonQuery();
        }
        var columns = new List<string>();
        var values = new List<string>();
        using (var info = connection.CreateCommand())
        {
            info.CommandText = $"PRAGMA table_info({table});";
            using var reader = info.ExecuteReader();
            while (reader.Read())
            {
                var name = reader.GetString(1);
                if (name == column) { columns.Add(name); values.Add("$value"); continue; }
                if (reader.GetInt32(3) == 0 || !reader.IsDBNull(4)) continue;
                columns.Add(name);
                values.Add(reader.GetString(2).Contains("INT", StringComparison.OrdinalIgnoreCase) ? "0" : "'x" + columns.Count + "'");
            }
        }
        using var insert = connection.CreateCommand();
        insert.CommandText = $"INSERT INTO {table} ({string.Join(",", columns)}) VALUES ({string.Join(",", values)});";
        insert.Parameters.AddWithValue("$value", value);
        insert.ExecuteNonQuery();
    }

    [Fact]
    public void AnUnreadableLiveStoreKeepsEveryEntryThatHasNoMissingOwner()
    {
        var path = Path.Combine(_root, "old", "old.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "fwdata");
        File.WriteAllText(Path.ChangeExtension(path, ".motif.db"), "not a motif store");
        _registry.Record("old", path, Now);
        var unknown = Run("run-unknown-dddd-0006", 30);

        var result = Sweep();

        Assert.True(Directory.Exists(unknown));
        Assert.Equal(1, result.UnreadableStores);
        Assert.Equal(0, result.RunsRemoved);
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
        var root = Path.Combine(Path.GetTempPath(), "motif-release-nostore-" + Guid.NewGuid().ToString("N"));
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
                new AssessmentRecordMaterial.Words([new AssessedWord("word", "complete", [])]),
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
            "VALUES ($id, 'k', 'trial', 'succeeded', $id, 'now', 'now'); " +
            "INSERT INTO JobPayloads (JobId, InputJson) VALUES ($id, $input);";
        command.Parameters.AddWithValue("$id", "job-" + token[..8] + Guid.NewGuid().ToString("N")[..6]);
        command.Parameters.AddWithValue("$input", "{\"path\":\"/data/x/" + token + "/stats.sqlite\"}");
        command.ExecuteNonQuery();
    }

    private static void Exec(string store, string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = new SqliteConnection("Data Source=" + store + ";Pooling=False;Foreign Keys=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    private string Baseline(string digest, string? owner, bool created = true, int bytes = 1000)
    {
        var folder = Path.Combine(Data, "baselines", digest);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "x.fwdata"), new byte[bytes]);
        Age(folder, 30);
        if (owner is not null) EntryOwners.Record(Data, "baselines", digest, owner, created);
        return folder;
    }

    [Theory]
    [InlineData("Receipts")]
    [InlineData("ProposalRevisions")]
    public void AReceiptOrAClosedProposalsRecordDoesNotHoldABaselineOrASource(string table)
    {
        var digest = new string('e', 64);
        var store = AddLiveProject("history-" + table.ToLowerInvariant(), "run-live-0016");
        var json = "{\"baseline\":\"" + digest + "\"}";
        Exec(store, "INSERT INTO Proposals (ProposalId, Status) VALUES ('p1', 'applied');");
        Exec(store, table == "Receipts"
            ? "INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc) VALUES ('r1', 'p1', 'i', $json, 'now');"
            : "INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ('p1', 'i', $json, 'now');",
            ("$json", json));
        var baseline = Baseline(digest, null);
        var (source, _) = NewSource(Path.Combine(Data, "assessment-sources"), digest, ".fwdata", "gone");
        Age(Path.GetDirectoryName(source)!, 30);

        Sweep();

        Assert.False(Directory.Exists(baseline));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public void AnOpenProposalsRecordStillHoldsABaseline()
    {
        var digest = new string('e', 64);
        var store = AddLiveProject("open-proposal", "run-live-0016");
        Exec(store, "INSERT INTO Proposals (ProposalId, Status, DraftName, Role) VALUES ('p1', 'proposed', 'd', 'pending-changes');");
        Exec(store, "INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ('p1', 'i', $json, 'now');",
            ("$json", "{\"baseline\":\"" + digest + "\"}"));
        var baseline = Baseline(digest, null);

        Sweep();

        Assert.True(Directory.Exists(baseline));
    }

    [Fact]
    public void AMissingProjectHoldsOnlyTheEntriesItOwnsAndEntriesWithNoOwnerStayHeldByAnyMissingProject()
    {
        var live = AddLiveProject("live-owner", "run-live-0020");
        var gone = Path.Combine(_root, "unmounted", "p.fwdata");
        _registry.Record("absent", gone, Now.AddDays(-2));
        var goneStore = Path.ChangeExtension(gone, ".motif.db");
        var ownedByLive = Baseline(new string('1', 64), live);
        var ownedByGone = Baseline(new string('2', 64), goneStore);
        var shared = Baseline(new string('3', 64), live);
        EntryOwners.Record(Data, "baselines", new string('3', 64), goneStore, created: false);
        var legacy = Baseline(new string('4', 64), null);
        var unknownPast = Baseline(new string('5', 64), live, created: false);

        var result = Sweep();

        Assert.False(Directory.Exists(ownedByLive));
        Assert.True(Directory.Exists(ownedByGone));
        Assert.True(Directory.Exists(shared));
        Assert.True(Directory.Exists(legacy));
        Assert.True(Directory.Exists(unknownPast));
        Assert.Equal(1, result.BaselinesRemoved);
        Assert.False(File.Exists(Path.Combine(Data, "entry-owners", "baselines", new string('1', 64))));
    }

    [Fact]
    public void AnUnreadableOwnerStoreKeepsOnlyItsOwnEntries()
    {
        var readable = AddLiveProject("readable-owner", "run-live-0021");
        var broken = AddLiveProject("broken-owner", "run-live-0022");
        File.WriteAllText(broken, "not a store");
        var mine = Baseline(new string('1', 64), readable);
        var theirs = Baseline(new string('2', 64), broken);

        Sweep();

        Assert.False(Directory.Exists(mine));
        Assert.True(Directory.Exists(theirs));
    }

    [Fact]
    public void AStoreWithNoRecordedOwnerForAnExistingEntryReadsAsUnattributed()
    {
        var store = AddLiveProject("owner-sentinel", "run-live-0023");
        var digest = new string('7', 64);
        Baseline(digest, store, created: false);

        Assert.Null(EntryOwners.Read(Data, "baselines", digest));
        EntryOwners.Record(Data, "baselines", new string('8', 64), store, created: true);
        Assert.Equal(new[] { Path.GetFullPath(store) }, EntryOwners.Read(Data, "baselines", new string('8', 64))!.ToArray());
    }

    [Fact]
    public void TwentyApplyCyclesLeaveABoundedWorkerRoot()
    {
        var store = AddLiveProject("cycles", "run-live-0030");
        var sources = Path.Combine(Data, "assessment-sources");
        string? previous = null;
        for (var cycle = 0; cycle < 20; cycle++)
        {
            var digest = cycle.ToString("x2").PadLeft(64, 'a');
            var baseline = Baseline(digest, store, bytes: 10_000);
            var (_, sourceFolder) = NewSource(sources, digest, ".fwdata", new string('s', 5_000));
            Age(sourceFolder, 30);
            EntryOwners.Record(Data, "assessment-sources", digest, store, created: true);
            Exec(store, "DELETE FROM Baselines;");
            Exec(store, "INSERT INTO Baselines (ProjectKey, ProjectIdentity, SemanticSnapshotDigest, ProjectionVersion, CapturedUtc, BundleDigest, RootDirectory, FwDataPath, PublishedUtc, SourceLastWriteUtc) VALUES ('k', 'i', 's', 'v', 'now', $digest, $root, $root, 'now', 'now');",
                ("$digest", "sha256:" + digest), ("$root", baseline));
            // The Apply closes its Proposal; the Receipt and the revision cite this cycle's Baseline and source.
            Exec(store, "INSERT INTO Proposals (ProposalId, Status) VALUES ($id, 'applied');", ("$id", "p" + cycle));
            Exec(store, "INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc) VALUES ($id, $id, 'i', $json, 'now');",
                ("$id", "p" + cycle), ("$json", "{\"baseline\":\"" + digest + "\",\"source\":\"" + digest + "\"}"));
            Exec(store, "INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ($id, 'i', $json, 'now');",
                ("$id", "p" + cycle), ("$json", "{\"baseline\":\"" + digest + "\"}"));
            UserDataSweep.ReleaseSupersededBaselines(Data, store, digest, CancellationToken.None, out _);
            if (previous is not null) UserDataSweep.ReleaseSources(Data, store, [previous], CancellationToken.None);
            previous = digest;
        }

        var baselines = Directory.GetDirectories(Path.Combine(Data, "baselines"));
        var retainedSources = Directory.GetDirectories(sources);
        Assert.Single(baselines);
        Assert.Single(retainedSources);
        var bytes = baselines.Concat(retainedSources)
            .Sum(folder => new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length));
        Assert.True(bytes <= 15_000, $"{bytes} bytes retained");
    }

    public void Dispose()
    {
        _machine.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }
}
