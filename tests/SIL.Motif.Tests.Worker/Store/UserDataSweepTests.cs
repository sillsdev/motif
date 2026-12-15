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
    public void ALeasedSourceSurvivesBudgetSweepUntilItsLeaseIsReleased(string extension)
    {
        var directory = Path.Combine(Data, "assessment-sources");
        Directory.CreateDirectory(directory);
        var (source, entry) = NewSource(directory, new string('b', 64), extension, "leased evidence");

        using (var lease = StatsCacheLock.AcquireForFile(source))
        {
            Sweep(new UserDataSweepOptions { BudgetBytes = 1, KeepNewest = 0 });
            Assert.True(File.Exists(source));
        }

        // The read was a use; let a month pass before the lease-free sweep.
        if (Directory.Exists(entry)) Age(entry, 30);
        Sweep(new UserDataSweepOptions { BudgetBytes = 1, KeepNewest = 0 });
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

        var result = Sweep(new UserDataSweepOptions { BudgetBytes = 1, KeepNewest = 0 });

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
        using var first = StatsCacheLock.AcquireForFile(source);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        using var second = await Task.Run(() => StatsCacheLock.AcquireForFile(source, timeout.Token));
        Sweep(new UserDataSweepOptions { BudgetBytes = 1, KeepNewest = 0 });

        Assert.True(File.Exists(source));
    }

    [Fact]
    public void AnOrphanOlderThanTheMinimumAgeGoesAndAReferencedRunStays()
    {
        var store = AddLiveProject("live", "run-referenced-0001");
        var kept = Run("run-referenced-0001", 30);
        var orphan = Run("run-orphan-aaaa-0002", 30);
        var fresh = Run("run-fresh-bbbb-0003", 1);

        var result = Sweep();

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

    private static readonly UserDataSweepOptions Squeeze = new() { SourcesBudgetBytes = 1, KeepNewest = 0 };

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

        using (var lease = StatsCacheLock.Create(waiting))
        {
            Assert.True(lease.TryAcquire());
            new UserDataSweep(Data, _registry, new FixedClock(DateTimeOffset.UtcNow)).SweepOrphans();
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

        var result = Sweep(Squeeze);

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

        var result = Sweep(Squeeze);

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
        using (StatsCacheLock.AcquireForFile(source))
        {
            // Taking the lease touched the source with the real clock; put its time back on the injected one.
            Age(entry, 30);
            result = Sweep(Squeeze);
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

        var result = Sweep(Squeeze);

        Assert.Equal(2, result.Kept!["projectFolderMissing"]);
        Assert.False(result.Kept.ContainsKey("unaccounted"));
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

        var result = Sweep(Squeeze);

        Assert.True(File.Exists(source));
        Assert.Equal(1, result.Kept!["markerLink"]);
        Assert.False(result.Kept.ContainsKey("unaccounted"));
    }

    [Fact]
    public void AnUnreferencedSourceAndBaselineGoOnlyUnderTheBudgetAndNeverAReferencedOne()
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

        var idle = Sweep();
        Assert.Equal(0, idle.BaselinesRemoved + idle.SourcesRemoved);

        var result = Sweep(new UserDataSweepOptions { BudgetBytes = 10, KeepNewest = 0 });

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

        var result = Sweep(new UserDataSweepOptions { BudgetBytes = 1, KeepNewest = 0 });

        Assert.False(Directory.Exists(folder));
        Assert.False(File.Exists(ldml));
        Assert.Equal(1, result.SourcesRemoved);
    }

    [Fact]
    public void AnOldFlatSourceFileAgesOutUnderTheBudgetLikeAnyOtherEntry()
    {
        var directory = Path.Combine(Data, "assessment-sources");
        Directory.CreateDirectory(directory);
        var flat = Path.Combine(directory, new string('e', 64) + ".fwdata");
        File.WriteAllText(flat, "old flat source");
        File.SetLastWriteTimeUtc(flat, Now.UtcDateTime.AddDays(-30));

        Assert.True(File.Exists(flat));
        Assert.Equal(0, Sweep().SourcesRemoved);
        Assert.Equal(1, Sweep(new UserDataSweepOptions { BudgetBytes = 1, KeepNewest = 0 }).SourcesRemoved);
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
        var tight = new UserDataSweepOptions { BudgetBytes = 1, KeepNewest = 0 };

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
    [InlineData("Receipts", "ReceiptJson")]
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
    public void WhenOverBudgetTheOldestUnreferencedEntriesGoFirstButNeverTheYoungerThanADay()
    {
        var oldest = Run("run-oldest-eeee-0007", 3, 4000);
        var middle = Run("run-middle-ffff-0008", 2, 4000);
        var youngest = Run("run-youngest-gggg-0009", 0, 4000);

        var result = Sweep(new UserDataSweepOptions { BudgetBytes = 5000, KeepNewest = 0 });

        Assert.False(Directory.Exists(oldest));
        Assert.False(Directory.Exists(middle));
        Assert.True(Directory.Exists(youngest));
        Assert.Equal(2, result.RunsRemoved);
        Assert.Equal(4000, result.BytesKept);
    }

    [Fact]
    public void CrossingTheSourcesCapEvictsTheOldestUnreferencedCopiesFirst()
    {
        var sources = Path.Combine(Data, "assessment-sources");
        var oldest = Source('1', 6, 4000);
        var older = Source('2', 5, 4000);
        var middle = Source('3', 4, 4000);
        var newest = Source('4', 3, 4000);

        var result = Sweep(new UserDataSweepOptions { SourcesBudgetBytes = 9000, KeepNewest = 1 });

        Assert.False(Directory.Exists(oldest));
        Assert.False(Directory.Exists(older));
        Assert.True(Directory.Exists(middle));
        Assert.True(Directory.Exists(newest));
        Assert.Equal(2, result.SourcesRemoved);
        Assert.Equal(8000, result.BytesKept);
        Assert.Empty(result.OverBudget!);
        Assert.True(Directory.Exists(sources));
    }

    [Fact]
    public void AReferencedCopySurvivesOverBudgetAndTheSweepReportsTheBudgetIsExceeded()
    {
        var referenced = Source('a', 9, 4000);
        var orphan = Source('b', 8, 4000);
        AddLiveProject("live", "run-referenced-0001", baselineDigest: new string('a', 64));

        var result = Sweep(new UserDataSweepOptions { SourcesBudgetBytes = 1, KeepNewest = 0 });

        Assert.True(Directory.Exists(referenced));
        Assert.False(Directory.Exists(orphan));
        Assert.Contains("assessment-sources", result.OverBudget!);
        Assert.Equal(1, result.Kept!["referenced"]);
    }

    [Fact]
    public void TheNewestCopiesOfAFamilyStayWhateverTheBudget()
    {
        var folders = new[] { Source('1', 9, 1000), Source('2', 8, 1000), Source('3', 7, 1000), Source('4', 6, 1000) };

        var result = Sweep(new UserDataSweepOptions { SourcesBudgetBytes = 1, KeepNewest = 3 });

        Assert.False(Directory.Exists(folders[0]));
        Assert.All(folders.Skip(1), folder => Assert.True(Directory.Exists(folder)));
        Assert.Equal(1, result.SourcesRemoved);
        Assert.Equal(3, result.Kept!["newest"]);
        Assert.Contains("assessment-sources", result.OverBudget!);
    }

    [Fact]
    public void ReusingACopyRefreshesItsLastUseSoTheLessRecentlyUsedOneGoesFirst()
    {
        var sources = Path.Combine(Data, "assessment-sources");
        var projectA = Path.Combine(_root, "a.fwdata");
        var projectB = Path.Combine(_root, "b.fwdata");
        File.WriteAllText(projectA, new string('a', 3000));
        File.WriteAllText(projectB, new string('b', 3000));
        var copyA = Path.GetDirectoryName(AssessmentSourceFolders.Publish(sources, projectA))!;
        var copyB = Path.GetDirectoryName(AssessmentSourceFolders.Publish(sources, projectB))!;
        var real = DateTime.UtcNow;
        foreach (var (folder, days) in new[] { (copyA, 10), (copyB, 3) })
        {
            File.SetLastWriteTimeUtc(Path.Combine(folder, "source.fwdata"), real.AddDays(-days));
            Directory.SetLastWriteTimeUtc(folder, real.AddDays(-days));
        }

        // A was created first and is the least recently used, until it is used again.
        AssessmentSourceFolders.Publish(sources, projectA);
        SweepAt(DateTimeOffset.UtcNow, new UserDataSweepOptions { SourcesBudgetBytes = 3500, KeepNewest = 0 });

        Assert.True(Directory.Exists(copyA));
        Assert.False(Directory.Exists(copyB));
    }

    [Fact]
    public void ReadingARetainedCopyThroughItsLeaseRefreshesItsLastUse()
    {
        var folder = Source('c', 10, 100);
        var before = Directory.GetLastWriteTimeUtc(folder);

        using (StatsCacheLock.AcquireForFile(Path.Combine(folder, "source.fwdata"))) { }

        Assert.True(Directory.GetLastWriteTimeUtc(folder) > before.AddDays(1));
    }

    [Fact]
    public void ARunHeldByAnotherWorkerIsNotEvictedOverTheRunsBudget()
    {
        var held = Run("run-held-hhhh-0001", 5, 4000);
        var free = Run("run-free-iiii-0002", 4, 4000);

        UserDataSweepResult result;
        using (var lease = StatsCacheLock.Create(held))
        {
            Assert.True(lease.TryAcquire());
            result = Sweep(new UserDataSweepOptions { RunsBudgetBytes = 1, KeepNewest = 0 });
        }

        Assert.True(Directory.Exists(held));
        Assert.False(Directory.Exists(free));
        Assert.Equal(1, result.Kept!["inUse"]);
    }

    [Fact]
    public void TheRunnerOptionsReadTheBudgetsAndTheFloorFromTheEnvironment()
    {
        var options = UserDataSweepOptions.FromEnvironment(name => name switch
        {
            "MOTIF_ASSESSMENT_SOURCES_MAX_BYTES" => "123",
            "MOTIF_ASSESSMENT_RUNS_MAX_BYTES" => "bad",
            "MOTIF_ASSESSMENT_KEEP_NEWEST" => "5",
            _ => null,
        });

        Assert.Equal(123, options.SourcesBudgetBytes);
        Assert.Equal(1L << 30, options.RunsBudgetBytes);
        Assert.Equal(5, options.KeepNewest);
        Assert.Equal(3L << 30, new UserDataSweepOptions().SourcesBudgetBytes);
        Assert.Equal(3, new UserDataSweepOptions().KeepNewest);
    }

    [Fact]
    public void ANewlyRetainedCopyIsNoticedOnceAndTheFirstLookOnlySeeds()
    {
        var watch = new RetentionWatch(new Clock());
        Source('d', 1, 10);
        Assert.False(watch.Due(Data));
        Assert.False(watch.Due(Data));
        Source('e', 0, 10);
        Assert.True(watch.Due(Data));
        watch.Completed();
        Assert.False(watch.Due(Data));
    }

    [Fact]
    public void WatchSweepsAreAtLeastTheMinimumGapApart()
    {
        var clock = new Clock();
        var watch = new RetentionWatch(clock);
        Source('1', 1, 10);
        Assert.False(watch.Due(Data));
        Source('2', 1, 10);
        Assert.True(watch.Due(Data));
        watch.Completed();
        Source('3', 1, 10);
        clock.Now += TimeSpan.FromMinutes(14);
        Assert.False(watch.Due(Data));
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.True(watch.Due(Data));
    }

    [Fact]
    public void ASweepThatDidNotFinishLeavesTheNewEntryToBeTriedAgain()
    {
        var clock = new Clock();
        var watch = new RetentionWatch(clock);
        Source('1', 1, 10);
        watch.Due(Data);
        Source('2', 1, 10);
        Assert.True(watch.Due(Data));
        clock.Now += RetentionWatch.MinimumGap;

        // The sweep is cancelled, so nothing marks the entry seen.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.False(SIL.Motif.Worker.WorkerRuntime.EvictOnNewRetention(Data, _registry, watch, cancelled.Token));
        clock.Now += RetentionWatch.MinimumGap;
        Assert.True(SIL.Motif.Worker.WorkerRuntime.EvictOnNewRetention(Data, _registry, watch, CancellationToken.None));
        Assert.False(watch.Due(Data));
    }

    [Fact]
    public void AnOverBudgetStateIsLoggedWithItsReasonsOnlyWhenItChanges()
    {
        var clock = new Clock();
        var watch = new RetentionWatch(clock);
        var kept = Source('a', 9, 4000);
        AddLiveProject("live", "run-referenced-0001", baselineDigest: new string('a', 64));
        var options = new UserDataSweepOptions { SourcesBudgetBytes = 1, KeepNewest = 0 };
        var log = new List<string>();
        watch.Due(Data);

        Source('b', 9, 4000);
        clock.Now += RetentionWatch.MinimumGap;
        Assert.True(SIL.Motif.Worker.WorkerRuntime.EvictOnNewRetention(Data, _registry, watch, CancellationToken.None, log.Add, options));
        Assert.Single(log);
        Assert.Contains("still over budget after the sweep: assessment-sources", log[0]);
        Assert.Contains("referenced 1", log[0]);

        // An unreferenced arrival that goes the same way leaves the state as it was; nothing new is logged.
        var gone = Source('c', 9, 4000);
        clock.Now += RetentionWatch.MinimumGap;
        Assert.True(SIL.Motif.Worker.WorkerRuntime.EvictOnNewRetention(Data, _registry, watch, CancellationToken.None, log.Add, options));
        Assert.Equal(2, log.Count);
        Assert.Contains("removed 0 runs, 1 sources", log[1]);
        Assert.False(Directory.Exists(gone));
        Assert.True(Directory.Exists(kept));

        // A recent arrival adds a reason, which is a new state; a second one only changes a count.
        Fresh(Source('d', 0, 10));
        clock.Now += RetentionWatch.MinimumGap;
        Assert.True(SIL.Motif.Worker.WorkerRuntime.EvictOnNewRetention(Data, _registry, watch, CancellationToken.None, log.Add, options));
        Assert.Equal(3, log.Count);
        Assert.True(log[2].Contains("recent 1"), log[2]);
        Fresh(Source('e', 0, 10));
        clock.Now += RetentionWatch.MinimumGap;
        Assert.True(SIL.Motif.Worker.WorkerRuntime.EvictOnNewRetention(Data, _registry, watch, CancellationToken.None, log.Add, options));
        Assert.Equal(3, log.Count);
    }

    [Fact]
    public void ASourceWhoseUseCouldNotBeRecordedIsKeptForThatSweepAndLoggedOnce()
    {
        var folder = Source('f', 30, 4000);
        var other = Source('g', 30, 4000);
        AssessmentSourceFolders.TakeTouchFailures();
        var original = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            Assert.False(AssessmentSourceFolders.Touch(folder, (_, _) => throw new IOException("sharing violation")));
            Assert.False(AssessmentSourceFolders.Touch(folder, (_, _) => throw new IOException("sharing violation")));
        }
        finally { Console.SetError(original); }
        Assert.Equal(1, captured.ToString().Split("could not record a use").Length - 1);

        var result = Sweep(new UserDataSweepOptions { SourcesBudgetBytes = 1, KeepNewest = 0 });

        Assert.True(Directory.Exists(folder));
        Assert.False(Directory.Exists(other));
        Assert.Equal(1, result.SourcesRemoved);
        // The failure was for one sweep only.
        Age(folder, 30);
        Assert.Equal(1, Sweep(new UserDataSweepOptions { SourcesBudgetBytes = 1, KeepNewest = 0 }).SourcesRemoved);
    }

    [Fact]
    public void ABadEnvironmentValueIsWarnedAboutOnceAndTheDefaultStays()
    {
        var warnings = new List<string>();
        string? Read(string name) => name == "MOTIF_ASSESSMENT_RUNS_MAX_BYTES" ? "12x-warn" : null;

        var first = UserDataSweepOptions.FromEnvironment(Read, warnings.Add);
        UserDataSweepOptions.FromEnvironment(Read, warnings.Add);

        Assert.Equal(1L << 30, first.RunsBudgetBytes);
        var warning = Assert.Single(warnings);
        Assert.Contains("MOTIF_ASSESSMENT_RUNS_MAX_BYTES", warning);
        Assert.Contains("12x-warn", warning);
    }

    // The sweeps in these tests read the real clock, so a recent copy is stamped with the real time.
    private static void Fresh(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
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
        var options = new UserDataSweepOptions { BudgetBytes = 0, SourcesBudgetBytes = 0, RunsBudgetBytes = 0, KeepNewest = 0 };

        var result = new UserDataSweep(Data, _registry, new FixedClock(Now), options, dryRun: true).Sweep();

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
        var options = new UserDataSweepOptions { BudgetBytes = 0, SourcesBudgetBytes = 0, RunsBudgetBytes = 0, KeepNewest = 0 };

        UserDataSweepResult result;
        using (var lease = StatsCacheLock.Create(held))
        {
            Assert.True(lease.TryAcquire());
            result = new UserDataSweep(Data, _registry, new FixedClock(Now), options, dryRun: true).Sweep();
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
        using (StatsCacheLock.AcquireForFile(source))
        {
            Age(entry, 30);
            result = new UserDataSweep(Data, _registry, new FixedClock(Now), Squeeze, dryRun: true).Sweep();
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

        using (StatsCacheLock.AcquireForFile(source))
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

        var result = new UserDataSweep(Data, _registry, new FixedClock(DateTimeOffset.UtcNow)).SweepOrphans();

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
        using (StatsCacheLock.AcquireForFile(heldSource))
        {
            var again = new UserDataSweep(Data, _registry, new FixedClock(DateTimeOffset.UtcNow)).SweepOrphans();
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

        using (var lease = StatsCacheLock.Create(heldRun))
        {
            Assert.True(lease.TryAcquire());
            new UserDataSweep(Data, _registry, new FixedClock(DateTimeOffset.UtcNow)).SweepOrphans();
            Assert.True(Directory.Exists(heldRun));
        }
        Assert.False(Directory.Exists(run));

        var other = OwnedRun("run-orphan-00005", store, ageHours: 5);
        File.WriteAllText(store, "not a store");
        new UserDataSweep(Data, _registry, new FixedClock(DateTimeOffset.UtcNow)).SweepOrphans();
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
        new UserDataSweep(Data, _registry, new FixedClock(when), options).Sweep();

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
                "assessment-1", null, null, "pangloss", "ParseTime", "{}", "scope",
                new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"), "{}", "outcome",
                "semantic", "grammar", "model", "pipeline", 0,
                new AssessmentRecordMaterial.Words([new AssessedWord("word", "complete", [])], null, null, []),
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

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    public void Dispose()
    {
        _machine.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }
}
