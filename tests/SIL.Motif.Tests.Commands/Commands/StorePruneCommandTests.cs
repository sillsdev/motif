using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.QueryScale;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class StorePruneCommandTests : IClassFixture<StorePruneCommandTests.SharedStoreFixture>, IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-prune-command-");
    private readonly SharedStoreFixture _shared;

    public StorePruneCommandTests(SharedStoreFixture shared)
    {
        _shared = shared;
        Directory.CreateDirectory(_root);
    }

    public sealed class SharedStoreFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-prune-shared-");
        private readonly string _workDir;
        private readonly string _workProject;
        private readonly string _workStore;
        private readonly string _emptyProjectDir;
        private readonly string _emptyMachineDir;
        private readonly string _assessments23Dir;
        private readonly string _bulkyLegacyDir;
        private readonly string _words6000Dir;
        private bool _emptyProjectBuilt;
        private bool _emptyMachineBuilt;
        private bool _assessments23Built;
        private bool _bulkyLegacyBuilt;
        private bool _words6000Built;

        public SharedStoreFixture()
        {
            _workDir = Path.Combine(_root, "work");
            _workProject = Path.Combine(_workDir, "project.fwdata");
            _workStore = Path.ChangeExtension(_workProject, ".motif.db");
            _emptyProjectDir = Path.Combine(_root, "empty-project");
            _emptyMachineDir = Path.Combine(_root, "empty-machine");
            _assessments23Dir = Path.Combine(_root, "assessments-23");
            _bulkyLegacyDir = Path.Combine(_root, "bulky-legacy");
            _words6000Dir = Path.Combine(_root, "words-6000");
        }

        internal string WorkDir => _workDir;

        internal string RestoreEmptyProject()
        {
            if (!_emptyProjectBuilt)
            {
                BuildProjectTemplate(_emptyProjectDir, null);
                _emptyProjectBuilt = true;
            }
            return RestoreWorkDirectory(_emptyProjectDir);
        }

        internal void RestoreMachine(string dataDir)
        {
            if (!_emptyMachineBuilt)
            {
                BuildMachineTemplate(_emptyMachineDir);
                _emptyMachineBuilt = true;
            }
            RestoreMachineDatabase(_emptyMachineDir, dataDir);
        }

        internal string RestoreAssessments23()
        {
            if (!_assessments23Built)
            {
                BuildProjectTemplate(_assessments23Dir, database =>
                {
                    var repository = new AssessmentRepository(database);
                    for (var i = 0; i < 23; i++)
                        repository.Record(new NewAssessmentRecord($"assessment-{i}", null, null, "pangloss",
                            "Coverage", "{}", "scope",
                            new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"),
                            "{}", "outcome", "semantic", "grammar", "model", "pipeline", 0,
                            new AssessmentRecordMaterial.Words([new AssessedWord("word", "analysed", [])]),
                            DateTimeOffset.UtcNow.AddMinutes(i - 30).ToString("O")));
                });
                _assessments23Built = true;
            }
            return RestoreWorkDirectory(_assessments23Dir);
        }

        internal string RestoreBulkyLegacy()
        {
            if (!_bulkyLegacyBuilt)
            {
                BuildBulkyLegacyTemplate(_bulkyLegacyDir);
                _bulkyLegacyBuilt = true;
            }
            return RestoreWorkDirectory(_bulkyLegacyDir);
        }

        internal string RestoreWords6000()
        {
            if (!_words6000Built)
            {
                var names = Enumerable.Range(0, 6_000).Select(index => "w" + index).ToArray();
                BuildProjectTemplate(_words6000Dir, database =>
                {
                    var repository = new AssessmentRepository(database);
                    foreach (var (id, age) in new[] { ("older", -2), ("newer", -1) })
                        repository.Record(new NewAssessmentRecord(id, null, null, "pangloss", "Coverage",
                            "{}", "scope", new AssessmentSubject.Words(Selection.Create("fixture", names), "none", "1"),
                            "{}", "outcome", "semantic", "grammar", "model", "pipeline", 0,
                            new AssessmentRecordMaterial.Words(
                                names.Select(name => new AssessedWord(name, "analysed", [])).ToArray()),
                            DateTimeOffset.UtcNow.AddMinutes(age).ToString("O")));
                });
                _words6000Built = true;
            }
            return RestoreWorkDirectory(_words6000Dir);
        }

        private void BuildProjectTemplate(string snapshotDir, Action<MotifDatabase>? seed)
        {
            // Project stores bind to their absolute .fwdata path, so templates are built at _workDir.
            ResetWorkDirectory();
            File.WriteAllText(_workProject, "fixture");
            var created = ProjectStoreCommand.Run<string>(_workProject, MotifProductVersion.CurrentText,
                (database, _) =>
                {
                    seed?.Invoke(database);
                    return CommandOutcome<string>.Success("seeded");
                });
            Assert.True(created.Succeeded, created.Refusal?.Message);
            SnapshotWorkDirectoryAtomic(snapshotDir);
        }

        private void BuildBulkyLegacyTemplate(string snapshotDir)
        {
            ResetWorkDirectory();
            File.WriteAllText(_workProject, "fixture");
            var created = ProjectStoreCommand.Run<string>(_workProject, MotifProductVersion.CurrentText,
                (_, _) => CommandOutcome<string>.Success("created"));
            Assert.True(created.Succeeded, created.Refusal?.Message);
            using (var connection = new SqliteConnection($"Data Source={_workStore};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText =
                    "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode=DELETE; " +
                    "PRAGMA auto_vacuum=NONE; VACUUM; PRAGMA journal_mode=WAL;";
                command.ExecuteNonQuery();
            }
            var seeded = ProjectStoreCommand.Run<string>(_workProject, MotifProductVersion.CurrentText,
                (database, _) =>
                {
                    SeedBulkyAssessments(database);
                    return CommandOutcome<string>.Success("seeded");
                });
            Assert.True(seeded.Succeeded, seeded.Refusal?.Message);
            SnapshotWorkDirectoryAtomic(snapshotDir);
        }

        private void ResetWorkDirectory()
        {
            QuiesceAllDatabases(_workDir);
            if (Directory.Exists(_workDir))
                Directory.Delete(_workDir, recursive: true);
            StoreFiles.DeleteOrphanSidecars(_workStore);
            Directory.CreateDirectory(_workDir);
        }

        private void SnapshotWorkDirectoryAtomic(string targetDir)
        {
            QuiesceAllDatabases(_workDir);
            StoreFiles.Quiesce(_workStore);
            if (File.Exists(_workStore))
                MotifDatabase.CheckpointHeldExclusively(_workStore);
            var stagingDir = targetDir + ".staging";
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
            try
            {
                CopyDirectory(_workDir, stagingDir);
                if (Directory.Exists(targetDir))
                    Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private string RestoreWorkDirectory(string snapshotDir)
        {
            QuiesceAllDatabases(_workDir);
            if (Directory.Exists(_workDir))
                Directory.Delete(_workDir, recursive: true);
            StoreFiles.DeleteOrphanSidecars(_workStore);
            CopyDirectory(snapshotDir, _workDir);
            return _workProject;
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        private static void BuildMachineTemplate(string targetDir)
        {
            var stagingDir = targetDir + ".staging";
            QuiesceAllDatabases(stagingDir);
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
            try
            {
                Directory.CreateDirectory(stagingDir);
                MachineDatabase.Open(stagingDir).Dispose();
                var machinePath = Path.Combine(stagingDir, "motif.db");
                StoreFiles.Quiesce(machinePath);
                // Checkpoint motif.db into the main file so restore never copies WAL sidecars.
                using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                       {
                           DataSource = machinePath,
                           Mode = SqliteOpenMode.ReadWrite,
                           Pooling = false,
                           DefaultTimeout = 30,
                       }.ToString()))
                {
                    connection.Open();
                    using var checkpoint = connection.CreateCommand();
                    checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    checkpoint.ExecuteNonQuery();
                }
                StoreFiles.Quiesce(machinePath);
                if (Directory.Exists(targetDir))
                    Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                QuiesceAllDatabases(stagingDir);
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static void RestoreMachineDatabase(string snapshotDir, string dataDir)
        {
            Directory.CreateDirectory(dataDir);
            var machinePath = Path.Combine(dataDir, "motif.db");
            StoreFiles.Quiesce(machinePath);
            StoreFiles.DeleteWithSidecars(machinePath);
            foreach (var file in Directory.GetFiles(snapshotDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = Path.Combine(dataDir, Path.GetRelativePath(snapshotDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        internal static void QuiesceAllDatabases(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var databasePath in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                {
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
        }

        internal static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            QuiesceAllDatabases(_root);
            TryDeleteDirectory(_root);
        }
    }

    private CommandOutcome<StorePruneResponse> Apply(string project)
    {
        var data = Path.Combine(_root, "apply-" + Guid.NewGuid().ToString("N"));
        _shared.RestoreMachine(data);
        var plan = StorePruneCommand.RunPlan(new StorePruneRequest(project), data);
        Assert.True(plan.Succeeded, plan.Refusal?.Message);
        return ProjectStoreCommand.Run<StorePruneResponse>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            using var lease = ProjectParseLease.TryAcquire(database)!;
            return StorePruneCommand.RunHeld(database, locator, lease, AssessmentRetention.StandaloneRetainedPerKind,
                data, compact: true, sweepUserData: true, expectedPlanId: plan.Value!.PlanId);
        });
    }

    [Fact]
    public void ANamedForgetPathSelectsOnlyThatProjectAndAllSelectsEvery()
    {
        var one = new StorePruneRequest("p.fwdata", ForgetMissing: Path.Combine(_root, "gone", "a.fwdata")).Selection!;
        var all = new StorePruneRequest("p.fwdata", ForgetMissing: StorePruneRequest.AllMissing).Selection!;

        Assert.False(one.All);
        Assert.Single(one.Paths);
        Assert.True(all.All);
        Assert.Null(new StorePruneRequest("p.fwdata").Selection);
    }

    [Fact]
    public void ANamedForgetPathThatIsNotAMissingKnownProjectIsRefusedByName()
    {
        var data = Path.Combine(_root, "forget-" + Guid.NewGuid().ToString("N"));
        var missing = Path.Combine(_root, "unmounted", "a.fwdata");
        var present = Path.Combine(_root, "present", "b.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(present)!);
        using (var machine = MachineDatabase.Open(data))
        {
            var registry = new KnownProjectRegistry(machine);
            registry.Record("a", missing, DateTimeOffset.UtcNow);
            registry.Record("b", present, DateTimeOffset.UtcNow);
        }

        Assert.Null(StorePruneCommand.UnknownForgetPath(new StorePruneRequest("p", ForgetMissing: missing), data));
        Assert.Null(StorePruneCommand.UnknownForgetPath(new StorePruneRequest("p", ForgetMissing: StorePruneRequest.AllMissing), data));
        Assert.Equal(present, StorePruneCommand.UnknownForgetPath(new StorePruneRequest("p", ForgetMissing: present), data));
        var typo = Path.Combine(_root, "unmounted", "typo.fwdata");
        Assert.Equal(typo, StorePruneCommand.UnknownForgetPath(new StorePruneRequest("p", ForgetMissing: typo), data));
    }

    [Fact]
    public void PruneKeepsOnlyTheNewestStandalonePerKindAndReportsTheCheckpointedStore()
    {
        var project = _shared.RestoreAssessments23();

        var result = Apply(project);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal(22, result.Value!.AssessmentsRemoved);
        Assert.True(result.Value.CheckpointComplete);
        Assert.True(result.Value.BytesBefore > 0);
        Assert.True(result.Value.BytesAfter > 0);
        var remaining = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText,
            (database, _) => CommandOutcome<string>.Success(new AssessmentRepository(database).Get("assessment-22").AssessmentId));
        Assert.Equal("assessment-22", remaining.Value);
    }

    [Theory]
    [InlineData(6_000, false, 1L)]
    [InlineData(6_000, true, 1L)]
    [InlineData(1, false, 2L)]
    public void RemovingManyWordsUsesTemporaryFilesAndTheConnectionReturnsToMemory(int words, bool fail, long during)
    {
        var project = words == 6_000
            ? _shared.RestoreWords6000()
            : _shared.RestoreEmptyProject();
        var names = Enumerable.Range(0, words).Select(index => "w" + index).ToArray();
        var outcome = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            if (words != 6_000)
            {
                var repository = new AssessmentRepository(database);
                foreach (var (id, age) in new[] { ("older", -2), ("newer", -1) })
                    repository.Record(new NewAssessmentRecord(id, null, null, "pangloss", "Coverage",
                        "{}", "scope", new AssessmentSubject.Words(Selection.Create("fixture", names), "none", "1"),
                        "{}", "outcome", "semantic", "grammar", "model", "pipeline", 0,
                        new AssessmentRecordMaterial.Words(
                            names.Select(name => new AssessedWord(name, "analysed", [])).ToArray()),
                        DateTimeOffset.UtcNow.AddMinutes(age).ToString("O")));
            }
            using var lease = ProjectParseLease.TryAcquire(database)!;
            using var connection = database.OpenConnection();
            var seen = new List<long>();
            void Removing(string line)
            {
                seen.Add(TemporaryStore(connection));
                if (fail) throw new IOException("stopped");
            }

            var release = () => StorePruneCommand.ReleaseRows(connection, database, locator, lease,
                AssessmentRetention.StandaloneRetainedPerKind, [], fullPass: false, default, Removing,
                largeRemovalWords: 10_000);
            if (fail) Assert.Throws<IOException>(() => release());
            else Assert.Equal(1, release().Removed);

            Assert.NotEmpty(seen);
            Assert.All(seen, value => Assert.Equal(during, value));
            Assert.Equal(2L, TemporaryStore(connection));
            return CommandOutcome<string>.Success("released");
        });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);

        static long TemporaryStore(SqliteConnection connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA temp_store;";
            return (long)command.ExecuteScalar()!;
        }
    }

    [Fact]
    public void AStoreIsRewrittenWhenItWasNotInIncrementalMode()
    {
        var (project, store) = SeedBulkyStore(legacy: true);
        var before = new FileInfo(store).Length;

        var result = Apply(project);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.True(result.Value!.FullyVacuumed);
        Assert.True(result.Value.AssessmentsRemoved >= 30);
        var after = new FileInfo(store).Length;
        Assert.True(after < before / 2, $"{before} bytes before and {after} after");
        using var connection = new SqliteConnection($"Data Source={store};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var mode = connection.CreateCommand();
        mode.CommandText = "PRAGMA auto_vacuum;";
        Assert.Equal(2L, (long)mode.ExecuteScalar()!);
    }

    [Fact]
    public void AnIncrementalStoreGivesItsSpaceBackWithoutARewrite()
    {
        var (project, store) = SeedBulkyStore(legacy: false);
        var before = new FileInfo(store).Length;

        var result = Apply(project);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.False(result.Value!.FullyVacuumed);
        Assert.True(new FileInfo(store).Length < before / 2);
    }

    [Fact]
    public void ThePruneAfterAnAssessNeverRewritesTheFileAndTheWorkerCompactionDoes()
    {
        var (project, store) = SeedBulkyStore(legacy: true);

        var held = ProjectStoreCommand.Run<StorePruneResponse>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            using var lease = ProjectParseLease.TryAcquire(database)!;
            return StorePruneCommand.RunHeld(database, locator, lease, AssessmentRetention.StandaloneRetainedPerKind);
        });

        Assert.True(held.Succeeded, held.Refusal?.Message);
        Assert.False(held.Value!.FullyVacuumed);
        var afterPrune = new FileInfo(store).Length;
        var compacted = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            using var lease = ProjectParseLease.TryAcquire(database)!;
            return CommandOutcome<string>.Success(StoreCompaction.CompactWhenWorthwhile(database, lease).ToString());
        });
        Assert.Equal("True", compacted.Value);
        Assert.True(new FileInfo(store).Length < afterPrune / 2);
    }

    [Fact]
    public void AStoreFullOfPicturesLosesNone()
    {
        var project = _shared.RestoreEmptyProject();
        var id = SIL.Motif.Contract.Ids.CanonicalId.Mint();
        var seeded = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            using (var connection = database.OpenConnection())
            using (var insert = connection.CreateCommand())
            {
                insert.CommandText = "INSERT INTO Proposals (ProposalId, Status) VALUES ($id, 'proposed');";
                insert.Parameters.AddWithValue("$id", id.Value);
                insert.ExecuteNonQuery();
            }
            var pictures = new ProposalPictureRepository(database);
            var bytes = new byte[1_000_000];
            for (var i = 0; i < 6; i++)
            {
                new Random(i).NextBytes(bytes);
                Assert.Equal(PictureWriteOutcome.Written, pictures.Add(id, null, "image/png", 10, 10, bytes).Outcome);
            }
            return CommandOutcome<string>.Success("seeded");
        });
        Assert.True(seeded.Succeeded, seeded.Refusal?.Message);

        var result = Apply(project);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.True(result.Value!.BytesAfter > 3_000_000);
        var remaining = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
            CommandOutcome<string>.Success(new ProposalPictureRepository(database).List(id).Count.ToString()));
        Assert.Equal("6", remaining.Value);
    }

    private (string Project, string Store) SeedBulkyStore(bool legacy)
    {
        if (legacy)
        {
            var legacyProject = _shared.RestoreBulkyLegacy();
            return (legacyProject, Path.ChangeExtension(legacyProject, ".motif.db"));
        }
        var project = _shared.RestoreEmptyProject();
        var store = Path.ChangeExtension(project, ".motif.db");
        var seeded = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            SeedBulkyAssessments(database);
            return CommandOutcome<string>.Success("seeded");
        });
        Assert.True(seeded.Succeeded, seeded.Refusal?.Message);
        return (project, store);
    }

    private static void SeedBulkyAssessments(MotifDatabase database)
    {
        var repository = new AssessmentRepository(database);
        var bulky = new string('x', 1_000_000);
        for (var i = 0; i < 50; i++)
            repository.Record(new NewAssessmentRecord($"assessment-{i:D2}", null, null, "pangloss", "Coverage",
                "{}", "scope", new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"),
                "{}", "outcome", "semantic", "grammar", "model", "pipeline", 0,
                new AssessmentRecordMaterial.Words([new AssessedWord(bulky + i, "analysed", [])]),
                DateTimeOffset.UtcNow.AddMinutes(i - 50).ToString("O")));
    }

    [Fact]
    public void ExpiredSelectedEvidenceBecomesACataloguedRefusal()
    {
        var project = _shared.RestoreEmptyProject();
        var result = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText,
            (_, _) => throw new AssessmentExpiredException("assessment-1"));

        Assert.Equal(RefusalCodes.AssessmentExpired, result.Refusal!.Code);
        Assert.Equal(FailureReason.NotFound, result.Refusal.Reason);
        Assert.True(RefusalCatalog.Specs.ContainsKey(RefusalCodes.AssessmentExpired));
    }

    [Fact]
    public void PruneReleasesAClosedProposalsTrialEvidenceAndItsFiles()
    {
        var project = _shared.RestoreEmptyProject();
        string export = "";
        var seeded = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            Execute(database, "INSERT INTO Proposals (ProposalId, Status) VALUES ('closed', 'withdrawn'), ('live', 'proposed');");
            var input = System.Text.Json.JsonSerializer.Serialize(new
            {
                proposalJson = System.Text.Json.JsonSerializer.Serialize(new { proposalId = "closed" }),
            });
            new SIL.Motif.Worker.Jobs.JobRepository(database).Create("job-closed", "project", "trial", input, "2026-01-01T00:00:00Z");
            Execute(database, "UPDATE Jobs SET Status = 'completed' WHERE JobId = 'job-closed';");
            var directory = MotifDataPaths.TrialExports(database.FullPath);
            Directory.CreateDirectory(directory);
            export = Path.Combine(directory, "legacy-export.json");
            File.WriteAllText(export, "{}");
            File.SetLastWriteTimeUtc(export, DateTime.UtcNow.AddDays(-2));
            return CommandOutcome<string>.Success("seeded");
        });
        Assert.True(seeded.Succeeded, seeded.Refusal?.Message);

        var result = Apply(project);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal(1, result.Value!.ClosedProposalsEvicted);
        Assert.Equal(1, result.Value.TrialJobsRemoved);
        Assert.True(result.Value.SidecarBytesRemoved > 0);
        Assert.False(File.Exists(export));
    }

    [Fact]
    public void PruneDeletesAnOldSchemaBakOnlyWhenAVerifiedBackupFolderCoversIt()
    {
        var project = _shared.RestoreEmptyProject();
        var store = Path.ChangeExtension(project, ".motif.db");
        var bak = store + ".schema60.bak";
        File.WriteAllBytes(bak, new byte[10]);

        Assert.Equal(0, Apply(project).Value!.SchemaBackupsRemoved);
        Assert.True(File.Exists(bak));

        var folder = Path.Combine(Path.GetDirectoryName(project)!,
            Path.GetFileNameWithoutExtension(project) + ".motif-backups",
            "pre-upgrade-schema60-20261101T000000000Z");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, StoreBackups.ReceiptName), "{}");

        Assert.Equal(1, Apply(project).Value!.SchemaBackupsRemoved);
        Assert.False(File.Exists(bak));
    }

    [Fact]
    public void APlanChangesNoStoreAndReportsWhatARealPruneThenRemoves()
    {
        var project = _shared.RestoreAssessments23();
        var store = Path.ChangeExtension(project, ".motif.db");
        File.WriteAllText(Path.ChangeExtension(project, ".motif.toml"), "[regression]\ngate = true\n");
        var data = Path.Combine(_root, "data");
        var sources = Path.Combine(data, "assessment-sources");
        Directory.CreateDirectory(sources);
        string unreferenced = new('a', 64), kept = new('b', 64), unpinned = new('c', 64);
        foreach (var digest in new[] { unreferenced, kept, unpinned })
        {
            var file = Path.Combine(sources, digest + ".json");
            File.WriteAllText(file, "source " + digest);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-30));
        }
        foreach (var run in new[] { "run-orphan-aaaa-0001", "run-orphan-bbbb-0002" })
            AgedRun(data, run, 30, 300);
        var seeded = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            // The oldest Assessment, which the prune removes, is the only thing naming the third source.
            Execute(database, "INSERT INTO AssessmentInvocations (InvocationId, EvidenceJson) VALUES " +
                $"('invocation-goes-0001', '{{\"source\":\"{unpinned}\"}}'), ('invocation-stays-0002', '{{\"source\":\"{kept}\"}}');" +
                "UPDATE Assessments SET InvocationId = 'invocation-goes-0001' WHERE AssessmentId = 'assessment-0';" +
                "UPDATE Assessments SET InvocationId = 'invocation-stays-0002' WHERE AssessmentId = 'assessment-22';");
            return CommandOutcome<string>.Success("seeded");
        });
        Assert.True(seeded.Succeeded, seeded.Refusal?.Message);
        string Snapshot() => string.Join("|", Directory.EnumerateFiles(sources).Order().Select(Path.GetFileName)) + "|" +
            string.Join(",", ProjectStoreCommand.Run<string[]>(project, MotifProductVersion.CurrentText, (database, _) =>
                CommandOutcome<string[]>.Success(Query(database, "SELECT AssessmentId FROM Assessments ORDER BY 1;"))).Value!);
        var before = Snapshot();
        _shared.RestoreMachine(data);
        StorePruneResponse Prune(bool dryRun, string? expectedPlan = null)
        {
            if (dryRun)
            {
                var outcome = StorePruneCommand.RunPlan(new StorePruneRequest(project), data);
                Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
                return outcome.Value!;
            }
            return ProjectStoreCommand.Run<StorePruneResponse>(project, MotifProductVersion.CurrentText, (database, locator) =>
            {
                using var lease = ProjectParseLease.TryAcquire(database)!;
                return StorePruneCommand.RunHeld(database, locator, lease, AssessmentRetention.StandaloneRetainedPerKind,
                    data, sweepUserData: true, expectedPlanId: expectedPlan);
            }).Value!;
        }

        var dry = Prune(dryRun: true);

        Assert.False(dry.Applied);
        Assert.NotNull(dry.PlanId);
        Assert.Equal(before, Snapshot());
        Assert.Equal(22, dry.AssessmentsRemoved);
        Assert.Equal(2, dry.SourcesRemoved);
        Assert.Equal(2, dry.InvocationDirectoriesRemoved);
        Assert.True(dry.UserDataBytesRemoved >= 600);
        var retained = Assert.Single(dry.Retained!);
        Assert.Equal(kept + ".json", retained.Name);
        Assert.Contains("Assessment run invocation-stays-0002", Assert.Single(retained.RetainedBy));

        var real = Prune(dryRun: false, expectedPlan: dry.PlanId);

        Assert.True(real.Applied);
        Assert.Equal(dry.AssessmentsRemoved, real.AssessmentsRemoved);
        Assert.Equal(dry.PlanId, real.PlanId);
        Assert.Equal(dry.SourcesRemoved, real.SourcesRemoved);
        Assert.Equal(dry.UserDataBytesRemoved, real.UserDataBytesRemoved);
        Assert.Equal(dry.UserDataBytesKept, real.UserDataBytesKept);
        Assert.Equal(dry.UserDataKept, real.UserDataKept);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(data, "assessment-runs")));
        Assert.Equal([kept + ".json"], Directory.EnumerateFiles(sources).Select(Path.GetFileName));
        Assert.True(File.Exists(store));
    }

    [Fact]
    public void APlanLeavesTheProjectStoreAndTheMachineStoreByteAndTimestampIdenticalWhileReportingRemovals()
    {
        var (project, data) = SeedStores("untouched", assessments: 23);
        File.WriteAllText(Path.ChangeExtension(project, ".motif.toml"), "[regression]\ngate = true\n");
        var source = Path.Combine(data, "assessment-sources", new string('e', 64) + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "orphan source");
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddDays(-30));
        AgedRun(data, "run-orphan-cccc-0003", 30, 300);
        var files = new[] { Path.ChangeExtension(project, ".motif.db"), Path.Combine(data, "motif.db") };
        string Fingerprint() => string.Join("|", files.Select(file =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))) + "@" +
            File.GetLastWriteTimeUtc(file).Ticks)) + "|" + string.Join(",",
            new[] { Path.GetDirectoryName(project)!, data }.SelectMany(root => Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
                .Where(entry => !entry.EndsWith("-wal") && !entry.EndsWith("-shm")).Order(StringComparer.Ordinal));
        var before = Fingerprint();

        var result = StorePruneCommand.RunPlan(new StorePruneRequest(project), data);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.False(result.Value!.Applied);
        Assert.Equal(22, result.Value.AssessmentsRemoved);
        Assert.Equal(1, result.Value.SourcesRemoved);
        Assert.Equal(1, result.Value.InvocationDirectoriesRemoved);
        Assert.Equal(before, Fingerprint());
    }

    [Fact]
    public void PlanDoesNotLoadWordRowsForCurrentBaselineAssessment()
    {
        const int wordCount = 200;
        var directory = Path.Combine(_root, "id-only");
        Directory.CreateDirectory(directory);
        var data = Path.Combine(_root, "data-id-only");
        using var fixture = new TrialsTests.ProjectFixture(directory);
        fixture.SetDefaultSelection([fixture.TextId], []);
        var words = Enumerable.Range(0, wordCount).Select(i =>
            new AssessedWord($"word-{i:000}", "analysed", [])).ToArray();
        fixture.RecordProjectAssessment("coverage-current", AssessmentKinds.Coverage, words);
        fixture.RecordProjectAssessment("coverage-old", AssessmentKinds.Coverage, words);
        _shared.RestoreMachine(data);

        using var reads = SIL.Motif.Tests.TestFixtures.ScaleCountHarness.ObserveRepositoryReads();
        var plan = StorePruneCommand.RunPlan(new StorePruneRequest(fixture.Project.FullFwDataPath), data);
        var count = reads.Snapshot();

        Assert.True(plan.Succeeded, plan.Refusal?.Message);
        Assert.Equal(1, plan.Value!.AssessmentsRemoved);
        Assert.True(count.RecordsDeserialized < 10,
            $"store prune deserialized {count.RecordsDeserialized} records for a {wordCount}-word current Assessment.");
    }

    [Fact]
    public void ClosedProposalEvictionKeepsLegacyTrialAssessmentWhenSupersedingTrialIsHidden()
    {
        var (project, _) = SeedStores("legacy-superseded", assessments: 2);
        var proposal = SIL.Motif.Contract.Ids.CanonicalId.Mint("proposal/");
        var proposalId = proposal.Value;
        var seeded = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            Execute(database, $"INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ('{proposalId}', 'sha256:d', 'rejected');");
            var repo = new AssessmentRepository(database);
            var scopeJson = System.Text.Json.JsonSerializer.Serialize(new { words = new[] { "word" } });
            var subject = new AssessmentSubject.Words(Selection.Create("Default", ["word"]), "none", "1");
            repo.Record(new NewAssessmentRecord("old-assmt",
                proposal, "sha256:d", "pangloss",
                "Coverage", scopeJson, "scope", subject, "{}", "o", "s", "g", "m", "p", 0,
                new AssessmentRecordMaterial.Words([new AssessedWord("word", "analysed", [])]),
                "2026-09-24T10:00:00Z"));
            repo.Record(new NewAssessmentRecord("new-assmt",
                proposal, "sha256:d", "pangloss",
                "Coverage", scopeJson, "scope", subject, "{}", "o", "s", "g", "m", "p", 0,
                new AssessmentRecordMaterial.Words([new AssessedWord("word", "analysed", [])]),
                "2026-09-24T11:00:00Z"));
            var inputJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                proposalJson = System.Text.Json.JsonSerializer.Serialize(new { proposalId }),
            });
            var oldResult = System.Text.Json.JsonSerializer.Serialize(new { assessmentIds = new[] { "old-assmt" } });
            var newResult = System.Text.Json.JsonSerializer.Serialize(new { assessmentIds = new[] { "new-assmt" } });
            Execute(database, $"""
                INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, LineageId, CreatedUtc, UpdatedUtc, ResultJson, TrialProposalId)
                VALUES ('old-trial', 'k', 'trial', 'completed', 'old-trial', '2026-09-24T10:00:00Z', '2026-09-24T10:00:00Z',
                        '{oldResult}', NULL),
                       ('new-trial', 'k', 'trial', 'completed', 'new-trial', '2026-09-24T11:00:00Z', '2026-09-24T11:00:00Z',
                        '{newResult}', '{proposalId}');
                INSERT INTO JobPayloads (JobId, InputJson)
                VALUES ('old-trial', '{inputJson.Replace("'", "''")}'),
                       ('new-trial', '{inputJson.Replace("'", "''")}');
                """);
            return CommandOutcome<string>.Success("ok");
        });
        Assert.True(seeded.Succeeded, seeded.Refusal?.Message);

        var verified = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            using var connection = database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            using var plan = new RetentionPlan(connection, transaction);
            var cache = new AssessmentRetention.RetentionCache(connection, transaction);
            var standalone = AssessmentRetention.PlanStandalone(connection, transaction, plan,
                AssessmentRetention.StandaloneRetainedPerKind, [], out _, default, null, cache);
            Assert.Contains(cache.GetSupersededTrials(), trial => trial.JobId == "old-trial");

            var closed = ClosedProposalEvidence.PlanEviction(connection, transaction, plan, [], fullPass: true, cache);
            var kept = AssessmentRetention.ExplainKept(connection, transaction, [], cache);

            // Hiding new-trial invalidates cached supersession so legacy old-trial still holds old-assmt.
            Assert.Equal(1, standalone);
            Assert.Equal(1, closed.Assessments);
            Assert.Empty(cache.GetSupersededTrials());
            Assert.Equal(1, kept["openTrial"]);
            return CommandOutcome<string>.Success("ok");
        });
        Assert.True(verified.Succeeded, verified.Refusal?.Message);
    }

    [Fact]
    public void APlanKeepsARunAndASourceAParseIsReadingAsInUse()
    {
        var (project, data) = SeedStores("inuse");
        var run = AgedRun(data, "run-read-by-parse-0004", 30, 300);
        var source = Path.Combine(data, "assessment-sources", new string('f', 64) + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "read by a parse");

        StorePruneResponse response;
        using (var runLease = AssessmentRunLock.Create(run))
        using (AssessmentRunLock.AcquireForFile(source))
        {
            Assert.True(runLease.TryAcquire());
            // Taking the source lease touched the file with the real clock; put it back so the age rule would remove it.
            File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddDays(-30));
            var result = StorePruneCommand.RunPlan(new StorePruneRequest(project), data);
            Assert.True(result.Succeeded, result.Refusal?.Message);
            response = result.Value!;
        }

        Assert.Equal(2, response.UserDataKept!["inUse"]);
        Assert.Equal(0, response.SourcesRemoved);
        Assert.Equal(0, response.InvocationDirectoriesRemoved);
        Assert.True(Directory.Exists(run));
        Assert.True(File.Exists(source));
        Assert.Contains(response.UserDataGroups!, g => g is { Family: "assessment-runs", Disposition: "kept", Reason: "inUse" });
    }

    [Fact]
    public async Task ApplyRemovesAPlannedDeadHolderFileAndKeepsALiveOne()
    {
        var (project, data) = SeedStores("holders");
        var store = Path.ChangeExtension(project, ".motif.db");
        var start = HostPlatform.IsWindows
            ? new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c exit 0")
            : new System.Diagnostics.ProcessStartInfo("true");
        start.UseShellExecute = false;
        using var child = TestChildren.Start(start);
        await child.WaitForExitAsync();
        var dead = StoreHolder.PathFor(store, child.Id);
        File.WriteAllText(dead, string.Join("\n", child.Id, "old", "/root", "2026-01-01T00:00:00.0000000+00:00", "t",
            RunnerProcess.HostId));
        var live = StoreHolder.PathFor(store, Environment.ProcessId);
        File.WriteAllText(live, string.Join("\n", Environment.ProcessId, "b", "/root",
            RunnerProcess.SelfStartText, "t", RunnerProcess.HostId));

        var plan = StorePruneCommand.RunPlan(new StorePruneRequest(project), data).Value!;

        Assert.Contains(dead, plan.Files!);
        Assert.DoesNotContain(live, plan.Files!);
        Assert.Equal(1, plan.HolderFilesRemoved);
        Assert.True(plan.HolderBytesRemoved > 0);
        Assert.True(File.Exists(dead));
        var applied = ProjectStoreCommand.Run<StorePruneResponse>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            using var lease = ProjectParseLease.TryAcquire(database)!;
            return StorePruneCommand.RunHeld(database, locator, lease, AssessmentRetention.StandaloneRetainedPerKind,
                data, compact: true, sweepUserData: true, expectedPlanId: plan.PlanId);
        });
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.Equal(1, applied.Value!.HolderFilesRemoved);
        Assert.False(File.Exists(dead));
        Assert.True(File.Exists(live));
    }

    [Fact]
    public void StorePruneDeletesExpiredParseResumeFilesAndKeepsFreshAndTempFiles()
    {
        var (project, data) = SeedStores("parse-resume-prune");
        var store = Path.ChangeExtension(project, ".motif.db");
        var folder = MotifDataPaths.ParseResume(store);
        Directory.CreateDirectory(folder);
        var now = DateTime.UtcNow;
        string WriteResume(string name, int daysOld)
        {
            var path = Path.Combine(folder, name);
            File.WriteAllBytes(path, [1, 2, 3, 4]);
            File.SetLastWriteTimeUtc(path, now.AddDays(-daysOld));
            return path;
        }
        var expired = WriteResume(new string('a', 64) + ".jsonl.gz", 8);
        var fresh = WriteResume(new string('b', 64) + ".jsonl.gz", 1);
        var temp = WriteResume(new string('c', 64) + ".jsonl.gz.1234.tmp", 8);

        var plan = StorePruneCommand.RunPlan(new StorePruneRequest(project), data).Value!;

        Assert.Contains(expired, plan.Files!);
        Assert.DoesNotContain(fresh, plan.Files!);
        Assert.DoesNotContain(temp, plan.Files!);
        var applied = ProjectStoreCommand.Run<StorePruneResponse>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            using var lease = ProjectParseLease.TryAcquire(database)!;
            return StorePruneCommand.RunHeld(database, locator, lease, AssessmentRetention.StandaloneRetainedPerKind,
                data, compact: false, sweepUserData: true, expectedPlanId: plan.PlanId);
        });
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.False(File.Exists(expired));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(temp));
    }

    [Fact]
    public void APlanDoesNotTakeTheParseLease()
    {
        var (project, data) = SeedStores("leaseless");
        var held = ProjectStoreCommand.Run<ProjectParseLease>(project, MotifProductVersion.CurrentText,
            (database, _) => CommandOutcome<ProjectParseLease>.Success(ProjectParseLease.TryAcquire(database)!));
        using var lease = held.Value!;

        var result = StorePruneCommand.RunPlan(new StorePruneRequest(project), data);

        Assert.True(result.Succeeded, result.Refusal?.Message);
    }

    [Fact]
    public void APlanRefusesAMissingProjectStoreWithoutCreatingIt()
    {
        var project = Path.Combine(_root, "nostore.fwdata");
        File.WriteAllText(project, "fixture");
        var data = Path.Combine(_root, "data-nostore");
        _shared.RestoreMachine(data);

        var result = StorePruneCommand.RunPlan(new StorePruneRequest(project), data);

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.StorePrunePlanNoStore, result.Refusal!.Code);
        Assert.Equal("project", result.Refusal.Facts["store"]);
        Assert.False(File.Exists(Path.ChangeExtension(project, ".motif.db")));
    }

    [Fact]
    public void APlanRefusesAMissingMachineStoreWithoutCreatingIt()
    {
        var (project, _) = SeedStores("nomachine");
        var empty = Path.Combine(_root, "empty-root");
        Directory.CreateDirectory(empty);

        var result = StorePruneCommand.RunPlan(new StorePruneRequest(project), empty);

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.StorePrunePlanNoStore, result.Refusal!.Code);
        Assert.Equal("machine", result.Refusal.Facts["store"]);
        Assert.Empty(Directory.EnumerateFileSystemEntries(empty));
    }

    [Fact]
    public void APlanRefusesAnOlderMachineStoreWithoutUpgradingOrBackingItUp()
    {
        var (project, data) = SeedStores("oldmachine");
        var machine = Path.Combine(data, "motif.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = machine, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version = 1;";
            command.ExecuteNonQuery();
        }
        var bytes = File.ReadAllBytes(machine);

        var result = StorePruneCommand.RunPlan(new StorePruneRequest(project), data);

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.StorePrunePlanNoStore, result.Refusal!.Code);
        Assert.Equal(bytes, File.ReadAllBytes(machine));
        Assert.False(Directory.Exists(MachineDatabase.BackupsRoot(data)));
    }

    [Fact]
    public void AnApplyRefusesAStalePlanAndRemovesNothing()
    {
        var (project, data) = SeedStores("stale", assessments: 23);
        var plan = StorePruneCommand.RunPlan(new StorePruneRequest(project), data).Value!;
        ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            new AssessmentRepository(database).Record(new NewAssessmentRecord("assessment-new", null, null, "pangloss",
                "Coverage", "{}", "scope", new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"),
                "{}", "outcome", "semantic", "grammar", "model", "pipeline", 0,
                new AssessmentRecordMaterial.Words([new AssessedWord("word", "analysed", [])]),
                DateTimeOffset.UtcNow.ToString("O")));
            return CommandOutcome<string>.Success("seeded");
        });

        var outcome = ProjectStoreCommand.Run<StorePruneResponse>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            using var lease = ProjectParseLease.TryAcquire(database)!;
            return StorePruneCommand.RunHeld(database, locator, lease, AssessmentRetention.StandaloneRetainedPerKind,
                data, sweepUserData: true, expectedPlanId: plan.PlanId);
        });

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.StorePrunePlanStale, outcome.Refusal!.Code);
        Assert.Equal(plan.PlanId, outcome.Refusal.Facts["expectedPlanId"]);
        var count = ProjectStoreCommand.Run<string[]>(project, MotifProductVersion.CurrentText, (database, _) =>
            CommandOutcome<string[]>.Success(Query(database, "SELECT AssessmentId FROM Assessments;"))).Value!;
        Assert.Equal(24, count.Length);
    }

    [Fact]
    public void APlanListsTheFilesItDeletesAndAnApplyDeletesOnlyThose()
    {
        var (project, data) = SeedStores("listed");
        var store = Path.ChangeExtension(project, ".motif.db");
        var bak = store + ".schema60.bak";
        File.WriteAllBytes(bak, new byte[10]);
        var folder = Path.Combine(Path.GetDirectoryName(project)!,
            Path.GetFileNameWithoutExtension(project) + ".motif-backups",
            "pre-upgrade-schema60-20261101T000000000Z");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, StoreBackups.ReceiptName), "{}");
        var oldSource = Path.Combine(data, "assessment-sources", new string('d', 64) + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(oldSource)!);
        File.WriteAllText(oldSource, "source");
        File.SetLastWriteTimeUtc(oldSource, DateTime.UtcNow.AddDays(-30));

        var plan = StorePruneCommand.RunPlan(new StorePruneRequest(project), data).Value!;

        Assert.Contains(bak, plan.Files!);
        Assert.Contains(oldSource, plan.Files!);
        Assert.True(File.Exists(bak) && File.Exists(oldSource));
        var applied = ProjectStoreCommand.Run<StorePruneResponse>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            using var lease = ProjectParseLease.TryAcquire(database)!;
            return StorePruneCommand.RunHeld(database, locator, lease, AssessmentRetention.StandaloneRetainedPerKind,
                data, sweepUserData: true, expectedPlanId: plan.PlanId);
        });
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.Equal(plan.Files, applied.Value!.Files);
        Assert.False(File.Exists(bak));
        Assert.False(File.Exists(oldSource));
    }

    [Fact]
    public void AFileThatAppearsBetweenPlanAndApplyIsNotDeleted()
    {
        var (project, data) = SeedStores("appears");
        var store = Path.ChangeExtension(project, ".motif.db");
        var folder = Path.Combine(Path.GetDirectoryName(project)!,
            Path.GetFileNameWithoutExtension(project) + ".motif-backups",
            "pre-upgrade-schema60-20261101T000000000Z");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, StoreBackups.ReceiptName), "{}");
        var plan = StorePruneCommand.RunPlan(new StorePruneRequest(project), data).Value!;
        Assert.Empty(plan.Files!);
        var late = store + ".schema59.bak";
        File.WriteAllBytes(late, new byte[10]);
        var lateSource = Path.Combine(data, "assessment-sources", new string('e', 64) + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(lateSource)!);
        File.WriteAllText(lateSource, "source");
        File.SetLastWriteTimeUtc(lateSource, DateTime.UtcNow.AddDays(-30));

        var outcome = ProjectStoreCommand.Run<StorePruneResponse>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            using var lease = ProjectParseLease.TryAcquire(database)!;
            return StorePruneCommand.RunHeld(database, locator, lease, AssessmentRetention.StandaloneRetainedPerKind,
                data, sweepUserData: true, expectedPlanId: plan.PlanId);
        });

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.StorePrunePlanStale, outcome.Refusal!.Code);
        Assert.True(File.Exists(late));
        Assert.True(File.Exists(lateSource));
    }

    [Fact]
    public void AFileThatCrossesTheAgeLineAfterTheIdCheckIsNotDeleted()
    {
        var (project, data) = SeedStores("ages");
        var source = Path.Combine(data, "assessment-sources", new string('d', 64) + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "source");
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddMinutes(-10));
        var plan = StorePruneCommand.RunPlan(new StorePruneRequest(project), data).Value!;
        Assert.Empty(plan.Files!);

        var outcome = ProjectStoreCommand.Run<StorePruneResponse>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            using var lease = ProjectParseLease.TryAcquire(database)!;
            return StorePruneCommand.RunHeld(database, locator, lease, AssessmentRetention.StandaloneRetainedPerKind,
                data, sweepUserData: true,
                expectedPlanId: plan.PlanId, afterPlanChecked: () => File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddDays(-30)));
        });

        Assert.True(outcome.Succeeded);
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void AnApplyWithoutAPlanIdRefusesBeforeTouchingTheStore()
    {
        var (project, _) = SeedStores("noplan", assessments: 23);

        var result = StorePruneCommand.Run(new StorePruneRequest(project, Apply: true));

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.StorePrunePlanRequired, result.Refusal!.Code);
    }

    [Fact]
    public void APlanReadsThroughTheViewsWithoutLeavingThemOnTheConnection()
    {
        var (project, data) = SeedStores("views", assessments: 23);

        var first = StorePruneCommand.RunPlan(new StorePruneRequest(project), data).Value!;
        var second = StorePruneCommand.RunPlan(new StorePruneRequest(project), data).Value!;

        Assert.Equal(22, first.AssessmentsRemoved);
        Assert.Equal(first.PlanId, second.PlanId);
        Assert.True(first.AssessmentBytesRemoved > 0);
        var all = ProjectStoreCommand.Run<string[]>(project, MotifProductVersion.CurrentText, (database, _) =>
            CommandOutcome<string[]>.Success(Query(database, "SELECT AssessmentId FROM Assessments;"))).Value!;
        Assert.Equal(23, all.Length);
    }

    [Fact]
    public void FiveApplyCyclesLeaveTheSourcesAndRunsOfOne()
    {
        var project = _shared.RestoreEmptyProject();
        var data = Path.Combine(_root, "data-cycles");
        _shared.RestoreMachine(data);
        var counts = new List<(int Sources, int Runs, long Bytes)>();
        var cycled = ProjectStoreCommand.RunShared<string>(project, MotifProductVersion.CurrentText, (_, _) =>
        {
            for (var cycle = 1; cycle <= 5; cycle++)
            {
                var live = SeedTrialCycle(project, data, cycle);
                Release(project, data, live);
                CaptureBaseline(project, data, cycle);
                counts.Add(Measure(data));
            }
            return CommandOutcome<string>.Success("cycled");
        });
        Assert.True(cycled.Succeeded, cycled.Refusal?.Message);
        Assert.Single(Directory.EnumerateDirectories(Path.Combine(data, "baselines")));
        Assert.True(Directory.Exists(Path.Combine(data, "baselines", BaselineDigest(5))));

        Assert.Equal((1, 1), (counts[0].Sources, counts[0].Runs));
        foreach (var later in counts.Skip(1))
        {
            Assert.Equal(counts[0].Sources, later.Sources);
            Assert.Equal(counts[0].Runs, later.Runs);
            Assert.InRange(later.Bytes, counts[0].Bytes * 0.9, counts[0].Bytes * 1.1);
        }
        Assert.True(Directory.Exists(AgedSourcePath(data, Digest(5))));
    }

    [Fact]
    public void ThreeApplyCyclesLeaveABoundedWorkerRoot() =>
        RunApplyCyclesLeaveABoundedWorkerRoot(cycles: 3, prefix: "three");

    [SlowScaleFact]
    [Trait("Category", "SlowScale")]
    public void TwentyApplyCyclesLeaveABoundedWorkerRoot() =>
        RunApplyCyclesLeaveABoundedWorkerRoot(cycles: 20, prefix: "twenty");

    private void RunApplyCyclesLeaveABoundedWorkerRoot(int cycles, string prefix)
    {
        var project = _shared.RestoreEmptyProject();
        var data = Path.Combine(_root, $"data-{prefix}-cycles");
        _shared.RestoreMachine(data);
        var sizes = new List<long>();
        var sidecarSizes = new List<long>();
        var cycled = ProjectStoreCommand.RunShared<string>(project, MotifProductVersion.CurrentText, (_, locator) =>
        {
        var workspaceKey = SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(locator);

        var sourceStamp = new DateTimeOffset(File.GetLastWriteTimeUtc(project), TimeSpan.Zero)
            .ToString("O", System.Globalization.CultureInfo.InvariantCulture);

        var summaryJson = System.Text.Json.JsonSerializer.Serialize(
            new SIL.Motif.Host.Texts.ProjectSummarySnapshot(0, 0, 0, 0, [], []),
            SIL.Motif.Contract.MotifJson.CreateOptions()).Replace("'", "''", StringComparison.Ordinal);

        for (var cycle = 1; cycle <= cycles; cycle++)
        {
            var prevBaseline = cycle == 1 ? null : "sha256:" + BaselineDigest(cycle - 1);
            var curBaseline = BaselineDigest(cycle);
            var sourceDigest = Digest(cycle);
            var runName = $"run-{prefix}-{cycle:D4}-aaaa";
            var standId = $"standalone-{cycle}";
            var trialId = $"trial-after-{cycle}";
            var proposalId = $"proposal-{prefix}-{cycle}";
            var jobId = $"job-{prefix}-{cycle}";
            var nowUtc = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            var capturedUtc = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

            // 1. Capture new Baseline with EntryOwners and release replaced Baseline.
            var baselineDir = Path.Combine(data, "baselines", curBaseline);
            Directory.CreateDirectory(baselineDir);
            File.WriteAllBytes(Path.Combine(baselineDir, "x.fwdata"), new byte[2000]);
            Directory.SetLastWriteTimeUtc(baselineDir, DateTime.UtcNow.AddDays(-30));
            var step1 = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
            {
                EntryOwners.Record(data, MotifDataPaths.BaselinesFolder, curBaseline, database.FullPath);
                Execute(database, "INSERT OR REPLACE INTO Baselines (ProjectKey, ProjectIdentity, SemanticSnapshotDigest, " +
                    "ProjectionVersion, CapturedUtc, BundleDigest, RootDirectory, FwDataPath, PublishedUtc, SourceLastWriteUtc) VALUES " +
                    $"('{workspaceKey}', 'id', 'sha256:{sourceDigest}', 'v1', '{capturedUtc}', 'sha256:{curBaseline}', '{baselineDir}', " +
                    $"'{Path.Combine(baselineDir, "x.fwdata")}', '{nowUtc}', '{sourceStamp}');" +
                    $"INSERT OR REPLACE INTO BaselineSummaries (ProjectKey, SummaryJson) VALUES ('{workspaceKey}', '{summaryJson}');");
                BaselineSupersede.ReleaseReplaced(database, data, workspaceKey, prevBaseline, "sha256:" + curBaseline);
                return CommandOutcome<string>.Success("baseline");
            });
            Assert.True(step1.Succeeded, step1.Refusal?.Message);

            var tokenJson = System.Text.Json.JsonSerializer.Serialize(
                new SIL.Motif.Contract.Baselines.BaselineToken("id", $"sha256:{sourceDigest}", "v1", capturedUtc, $"sha256:{curBaseline}"),
                SIL.Motif.Contract.MotifJson.CreateOptions());

            // 2. Standalone Assess run with EntryOwners and inline release of superseded standalone run + source.
            AgedSource(data, sourceDigest);
            var step2 = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
            {
                EntryOwners.Record(data, MotifDataPaths.AssessmentSourcesFolder, sourceDigest, database.FullPath);
                var runDir = new SIL.Motif.Worker.Assess.AssessmentRunStore(
                    WorkspaceOwnership.Bootstrap(data), database.FullPath).DirectoryFor(runName);
                Directory.CreateDirectory(runDir);
                File.WriteAllBytes(Path.Combine(runDir, "stats.sqlite"), new byte[300]);
                Execute(database, $"INSERT INTO AssessmentInvocations (InvocationId, EvidenceJson) VALUES ('{runName}', " +
                    $"'{{\"source\":\"{sourceDigest}\"}}');");
                new AssessmentRepository(database).Record(new NewAssessmentRecord(standId, null, null, "pangloss", "Coverage",
                    "{}", "scope", new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"),
                    tokenJson, "outcome", "semantic", "grammar", "model", "pipeline", 0,
                    new AssessmentRecordMaterial.Words([new AssessedWord("word", "analysed", [])]),
                    DateTimeOffset.UtcNow.AddMinutes(cycle - 30).ToString("O")));
                Execute(database, $"UPDATE Assessments SET InvocationId = '{runName}' WHERE AssessmentId = '{standId}';");
                using var lease = ProjectParseLease.TryAcquire(database)!;
                var pruned = StorePruneCommand.RunHeld(database, new SIL.Motif.Contract.Projects.ProjectLocator(project, prefix),
                    lease, AssessmentRetention.StandaloneRetainedPerKind, data,
                    protectedAssessments: [standId], releaseSupersededSources: true);
                return pruned.Succeeded ? CommandOutcome<string>.Success("assess") : CommandOutcome<string>.Refused(pruned.Refusal!);
            });
            Assert.True(step2.Succeeded, step2.Refusal?.Message);

            // 3. Trial -> Apply with Receipt, closed Proposal, revision, completed Job, ReviewReport.
            var step3 = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
            {
                var revJson = $"{{\"proposalId\":\"{proposalId}\",\"baseline\":\"{curBaseline}\",\"source\":\"{sourceDigest}\"}}";
                Execute(database, $"INSERT INTO Proposals (ProposalId, Status, DraftJson, AnchorJson) VALUES " +
                    $"('{proposalId}', 'applied', '{revJson}', '{revJson}');" +
                    $"INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES " +
                    $"('{proposalId}', 'intent-{cycle}', X'{Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(revJson))}', '{nowUtc}');" +
                    $"INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc) VALUES " +
                    $"('receipt-{cycle}', '{proposalId}', 'intent-{cycle}', '{{\"baseline\":\"{curBaseline}\",\"source\":\"{sourceDigest}\"}}', '{nowUtc}');");
                var input = System.Text.Json.JsonSerializer.Serialize(new { proposalJson = revJson, baseline = curBaseline });
                new SIL.Motif.Worker.Jobs.JobRepository(database).Create(jobId, workspaceKey, "trial", input, nowUtc);
                Execute(database, $"UPDATE Jobs SET Status = 'completed', TrialProposalId = '{proposalId}', " +
                    $"ResultJson = '{{\"baseline\":\"{curBaseline}\"}}' WHERE JobId = '{jobId}';");
                var reportId = $"review-{prefix}-{cycle}";
                Execute(database, $"INSERT INTO ReviewReports (ReportId, ProjectKey, ProposalId, TrialJobId, ManifestDigest, " +
                    $"SummaryJson, SummaryDigest, InputReferencesJson, DetailAvailable, DetailBytes, CreatedUtc) VALUES " +
                    $"('{reportId}', '{workspaceKey}', '{proposalId}', '{jobId}', 'm-{cycle}', '{{}}', 's', '[]', 1, 100, '{nowUtc}');");
                new AssessmentRepository(database).Record(new NewAssessmentRecord(trialId, null, null, "pangloss", "Coverage",
                    "{}", "scope", new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"),
                    tokenJson, "outcome", "semantic", "grammar", "model", "pipeline", 0,
                    new AssessmentRecordMaterial.Words([new AssessedWord("word", "analysed", [])]),
                    DateTimeOffset.UtcNow.AddMinutes(cycle).ToString("O")));
                Execute(database, $"UPDATE Assessments SET ProposalId = '{proposalId}', InvocationId = '{runName}' WHERE AssessmentId = '{trialId}';");
                return CommandOutcome<string>.Success("apply");
            });
            Assert.True(step3.Succeeded, step3.Refusal?.Message);

            Release(project, data, standId);
            sizes.Add(DirectoryBytesExcludingMachineDb(data));
            sidecarSizes.Add(long.Parse(ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText,
                (database, _) => CommandOutcome<string>.Success(
                    ClosedProposalEvidence.Size(database).ToString(System.Globalization.CultureInfo.InvariantCulture))).Value!,
                System.Globalization.CultureInfo.InvariantCulture));
        }
        return CommandOutcome<string>.Success("cycled");
        });
        Assert.True(cycled.Succeeded, cycled.Refusal?.Message);

        Assert.Single(Directory.EnumerateDirectories(Path.Combine(data, "baselines")));
        Assert.True(Directory.Exists(Path.Combine(data, "baselines", BaselineDigest(cycles))));
        Assert.Equal((1, 1), (Measure(data).Sources, Measure(data).Runs));
        Assert.InRange(sizes[cycles - 1], sizes[0] * 0.8, sizes[0] * 1.2);
        Assert.All(sidecarSizes, size => Assert.Equal(0L, size));
        Assert.Single(Directory.EnumerateFiles(Path.Combine(data, "entry-owners", "baselines")));
        Assert.Single(Directory.EnumerateFiles(Path.Combine(data, "entry-owners", "assessment-sources")));
    }

    private static long DirectoryBytesExcludingMachineDb(string data) =>
        new DirectoryInfo(data).EnumerateFiles("*", SearchOption.AllDirectories)
            .Where(file => !file.Name.StartsWith("motif.db", StringComparison.Ordinal))
            .Sum(file => file.Length);

    [Fact]
    public void ReleaseSupersededSourcesInlineRemovesOldSourcesWhilePreservingReferencedAndHeldOnes()
    {
        var project = _shared.RestoreEmptyProject();
        var data = Path.Combine(_root, "data-inline-sources");
        _shared.RestoreMachine(data);
        var sharedRun = ProjectStoreCommand.RunShared<string>(project, MotifProductVersion.CurrentText, (_, _) =>
        {
        var oldStand = SeedStandaloneCycle(project, data, 1);
        var pinnedStand = SeedStandaloneCycle(project, data, 2);
        var lockedStand = SeedStandaloneCycle(project, data, 3);
        var live = SeedStandaloneCycle(project, data, 4);
        ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            Execute(database, $"INSERT INTO AssessmentPins VALUES ('{pinnedStand}', 'person', '2026-01-01T00:00:00Z');");
            return CommandOutcome<string>.Success("pinned");
        });

        // Step 1 (no lock): superseded standalone run releases its source inline while pinned/protected sources stay.
        ProjectStoreCommand.Run<StorePruneResponse>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            using var lease = ProjectParseLease.TryAcquire(database)!;
            return StorePruneCommand.RunHeld(database, locator, lease, AssessmentRetention.StandaloneRetainedPerKind,
                data, protectedAssessments: [pinnedStand, lockedStand, live], releaseSupersededSources: true);
        });
        Assert.False(Directory.Exists(AgedSourcePath(data, Digest(1))));
        Assert.True(Directory.Exists(AgedSourcePath(data, Digest(2))));
        Assert.True(Directory.Exists(AgedSourcePath(data, Digest(3))));
        Assert.True(Directory.Exists(AgedSourcePath(data, Digest(4))));

        // Step 2: a held shared source lock defers source deletion without blocking.
        using (AssessmentRunLock.AcquireForFile(AgedSourcePath(data, Digest(3))))
        {
            ProjectStoreCommand.Run<StorePruneResponse>(project, MotifProductVersion.CurrentText, (database, locator) =>
            {
                using var lease = ProjectParseLease.TryAcquire(database)!;
                return StorePruneCommand.RunHeld(database, locator, lease, AssessmentRetention.StandaloneRetainedPerKind,
                    data, protectedAssessments: [live], releaseSupersededSources: true);
            });
            Assert.True(Directory.Exists(AgedSourcePath(data, Digest(3))), "held source stays while reader holds shared source lock");
        }

        // Step 3: after release, an orphan sweep deletes unpinned sources and keeps pinned and live ones.
        RunnerStartSweep(project, data);
        Assert.True(Directory.Exists(AgedSourcePath(data, Digest(2))));
        Assert.False(Directory.Exists(AgedSourcePath(data, Digest(3))));
        Assert.True(Directory.Exists(AgedSourcePath(data, Digest(4))));
        _ = oldStand;
        return CommandOutcome<string>.Success("done");
        });
        Assert.True(sharedRun.Succeeded, sharedRun.Refusal?.Message);
    }

    private static string SeedStandaloneCycle(string project, string data, int cycle)
    {
        AgedSource(data, Digest(cycle));
        var invocation = $"run-stand-{cycle:D4}-aaaa";
        var id = $"standalone-cycle-{cycle}";
        ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            Execute(database, $"INSERT INTO AssessmentInvocations (InvocationId, EvidenceJson) VALUES ('{invocation}', " +
                $"'{{\"source\":\"{Digest(cycle)}\"}}');");
            new AssessmentRepository(database).Record(new NewAssessmentRecord(id, null, null, "pangloss", "Coverage",
                "{}", "scope", new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"),
                "{}", "outcome", "semantic", "grammar", "model", "pipeline", 0,
                new AssessmentRecordMaterial.Words([new AssessedWord("word", "analysed", [])]),
                DateTimeOffset.UtcNow.AddMinutes(cycle - 30).ToString("O")));
            Execute(database, $"UPDATE Assessments SET InvocationId = '{invocation}' WHERE AssessmentId = '{id}';");
            return CommandOutcome<string>.Success("seeded");
        });
        return id;
    }

    [Fact]
    public void AnApplyReleaseRemovesWhatItSupersededAndKeepsWhatAPinOrAnOpenProposalNames()
    {
        var project = _shared.RestoreEmptyProject();
        var data = Path.Combine(_root, "data-pinned");
        _shared.RestoreMachine(data);
        var sharedRun = ProjectStoreCommand.RunShared<string>(project, MotifProductVersion.CurrentText, (_, _) =>
        {
        SeedTrialCycle(project, data, 1);
        var pinned = SeedTrialCycle(project, data, 2);
        ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            Execute(database, $"INSERT INTO AssessmentPins VALUES ('{pinned}', 'person', '2026-01-01T00:00:00Z');");
            return CommandOutcome<string>.Success("pinned");
        });
        AgedSource(data, Digest(90));
        OwnedRun(project, data, "run-open-aaaa-0090");
        ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            Execute(database, "INSERT INTO Proposals (ProposalId, Status) VALUES ('open', 'proposed');" +
                "INSERT INTO AssessmentInvocations (InvocationId, EvidenceJson) VALUES ('run-open-aaaa-0090', " +
                $"'{{\"source\":\"{Digest(90)}\"}}');");
            return CommandOutcome<string>.Success("open");
        });
        SeedAssessment(project, "open-trial", "open", "run-open-aaaa-0090");
        var live = SeedTrialCycle(project, data, 3);

        var released = Release(project, data, live);

        Assert.Equal(1, released.Sources);
        Assert.False(Directory.Exists(AgedSourcePath(data, Digest(1))), "the superseded source goes");
        Assert.False(Directory.Exists(Path.Combine(data, "assessment-runs", "run-cycle-0001-aaaa")), "the superseded run goes");
        Assert.True(Directory.Exists(AgedSourcePath(data, Digest(2))), "a pinned Assessment keeps its source");
        Assert.True(Directory.Exists(Path.Combine(data, "assessment-runs", "run-cycle-0002-aaaa")));
        Assert.True(Directory.Exists(AgedSourcePath(data, Digest(90))), "an open Proposal's Trial keeps its source");
        Assert.True(Directory.Exists(Path.Combine(data, "assessment-runs", "run-open-aaaa-0090")));
        Assert.True(Directory.Exists(AgedSourcePath(data, Digest(3))));
        return CommandOutcome<string>.Success("done");
        });
        Assert.True(sharedRun.Succeeded, sharedRun.Refusal?.Message);
    }

    [Fact]
    public void ASupersededRunsSourceThatAKeptRunStillNamesSurvivesTheRelease()
    {
        var project = _shared.RestoreEmptyProject();
        var data = Path.Combine(_root, "data-shared");
        _shared.RestoreMachine(data);
        var sharedRun = ProjectStoreCommand.RunShared<string>(project, MotifProductVersion.CurrentText, (_, _) =>
        {
        SeedTrialCycle(project, data, 1);
        OwnedRun(project, data, "run-open-aaaa-0091");
        ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            Execute(database, "INSERT INTO Proposals (ProposalId, Status) VALUES ('open', 'proposed');" +
                "INSERT INTO AssessmentInvocations (InvocationId, EvidenceJson) VALUES ('run-open-aaaa-0091', " +
                $"'{{\"source\":\"{Digest(1)}\"}}');");
            return CommandOutcome<string>.Success("open");
        });
        SeedAssessment(project, "open-trial", "open", "run-open-aaaa-0091");
        var live = SeedTrialCycle(project, data, 3);

        Release(project, data, live);

        Assert.False(Directory.Exists(Path.Combine(data, "assessment-runs", "run-cycle-0001-aaaa")), "the superseded run goes");
        Assert.True(Directory.Exists(AgedSourcePath(data, Digest(1))), "a kept run still reads the source");
        return CommandOutcome<string>.Success("done");
        });
        Assert.True(sharedRun.Succeeded, sharedRun.Refusal?.Message);
    }

    [Fact]
    public void AReaderHoldingTheSourcesDefersTheirReleaseAndTheNextReleaseTakesThem()
    {
        var project = _shared.RestoreEmptyProject();
        var data = Path.Combine(_root, "data-reader");
        _shared.RestoreMachine(data);
        var sharedRun = ProjectStoreCommand.RunShared<string>(project, MotifProductVersion.CurrentText, (_, _) =>
        {
        SeedTrialCycle(project, data, 1);
        var live = SeedTrialCycle(project, data, 2);

        StorePruneCommand.SupersededRelease held;
        using (AssessmentRunLock.AcquireForFile(AgedSourcePath(data, Digest(1))))
            held = Release(project, data, live);

        Assert.Equal(0, held.Sources);
        Assert.True(Directory.Exists(AgedSourcePath(data, Digest(1))), "a source a parse reads stays");
        RunnerStartSweep(project, data);
        Assert.False(Directory.Exists(AgedSourcePath(data, Digest(1))));
        return CommandOutcome<string>.Success("done");
        });
        Assert.True(sharedRun.Succeeded, sharedRun.Refusal?.Message);
    }

    [Fact]
    public void ACrashBetweenTheRowCommitAndTheFileReleaseLosesNothingLiveAndTheNextReleaseFinishes()
    {
        var project = _shared.RestoreEmptyProject();
        var data = Path.Combine(_root, "data-crash");
        _shared.RestoreMachine(data);
        var sharedRun = ProjectStoreCommand.RunShared<string>(project, MotifProductVersion.CurrentText, (_, _) =>
        {
        var previous = SeedTrialCycle(project, data, 1);
        var live = SeedTrialCycle(project, data, 2);

        var crash = Assert.Throws<InvalidOperationException>(() => Release(project, data, live, () =>
            throw new InvalidOperationException("killed after commit")));

        Assert.Equal("killed after commit", crash.Message);
        Assert.True(Directory.Exists(AgedSourcePath(data, Digest(2))));
        Assert.True(Directory.Exists(Path.Combine(data, "assessment-runs", "run-cycle-0002-aaaa")));
        Assert.True(Directory.Exists(AgedSourcePath(data, Digest(1))), "the unreferenced files wait for the next release");
        Assert.Equal([live], ProjectStoreCommand.Run<string[]>(project, MotifProductVersion.CurrentText, (database, _) =>
            CommandOutcome<string[]>.Success(Query(database, "SELECT AssessmentId FROM Assessments;"))).Value!);
        _ = previous;

        RunnerStartSweep(project, data);

        Assert.False(Directory.Exists(AgedSourcePath(data, Digest(1))));
        Assert.False(Directory.Exists(Path.Combine(data, "assessment-runs", "run-cycle-0001-aaaa")));
        Assert.True(Directory.Exists(AgedSourcePath(data, Digest(2))));
        RunnerStartSweep(project, data);
        Assert.Equal((1, 1), (Measure(data).Sources, Measure(data).Runs));
        return CommandOutcome<string>.Success("done");
        });
        Assert.True(sharedRun.Succeeded, sharedRun.Refusal?.Message);
    }

    // What the runner does at start: it removes the files a release that never ran, or ran in part, left behind.
    private static void RunnerStartSweep(string project, string data)
    {
        using var machine = MachineDatabase.Open(data);
        new UserDataSweep(data, new KnownProjectRegistry(machine), alsoLive: [Path.ChangeExtension(project, ".motif.db")])
            .SweepOrphans();
    }

    // A run directory with the owner marker a real parse writes, so the release treats it as this project's.
    private static string OwnedRun(string project, string data, string name) =>
        ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            var directory = new SIL.Motif.Worker.Assess.AssessmentRunStore(
                WorkspaceOwnership.Bootstrap(data), database.FullPath).DirectoryFor(name);
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, "stats.sqlite"), new byte[300]);
            File.SetLastWriteTimeUtc(Path.Combine(directory, "stats.sqlite"), DateTime.UtcNow.AddDays(-2));
            Directory.SetLastWriteTimeUtc(directory, DateTime.UtcNow.AddDays(-2));
            return CommandOutcome<string>.Success(directory);
        }).Value!;

    private static string BaselineDigest(int n) => n.ToString("D2") + new string('a', 62);

    // One Baseline capture: publish the new folder, then release the replaced one.
    private static void CaptureBaseline(string project, string data, int cycle)
    {
        var folder = Path.Combine(data, "baselines", BaselineDigest(cycle));
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "x.fwdata"), new byte[2000]);
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddDays(-30));
        ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            BaselineSupersede.ReleaseReplaced(database, data, "workspace-key",
                cycle == 1 ? null : "sha256:" + BaselineDigest(cycle - 1), "sha256:" + BaselineDigest(cycle));
            return CommandOutcome<string>.Success("captured");
        });
    }

    [Fact]
    public void FiveBaselineCapturesLeaveOneBaselineFolder()
    {
        var project = _shared.RestoreEmptyProject();
        var data = Path.Combine(_root, "data-captures");
        _shared.RestoreMachine(data);

        var captured = ProjectStoreCommand.RunShared<string>(project, MotifProductVersion.CurrentText, (_, _) =>
        {
            for (var cycle = 1; cycle <= 5; cycle++) CaptureBaseline(project, data, cycle);
            return CommandOutcome<string>.Success("captured");
        });
        Assert.True(captured.Succeeded, captured.Refusal?.Message);

        Assert.Equal([BaselineDigest(5)], Directory.EnumerateDirectories(Path.Combine(data, "baselines"))
            .Select(path => Path.GetFileName(path)));
    }

    [Fact]
    public void ABaselineAPinOrALiveRecordStillNamesSurvivesBeingReplaced()
    {
        var project = _shared.RestoreEmptyProject();
        var data = Path.Combine(_root, "data-pinned-baseline");
        _shared.RestoreMachine(data);
        CaptureBaseline(project, data, 1);
        ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            Execute(database, "INSERT INTO AssessmentInvocations (InvocationId, EvidenceJson) VALUES ('run-pin-aaaa-0001', " +
                $"'{{\"baseline\":\"{BaselineDigest(1)}\"}}');");
            return CommandOutcome<string>.Success("named");
        });

        CaptureBaseline(project, data, 2);

        Assert.True(Directory.Exists(Path.Combine(data, "baselines", BaselineDigest(1))), "a named Baseline stays");
        Assert.True(Directory.Exists(Path.Combine(data, "baselines", BaselineDigest(2))));
    }

    [Fact]
    public void ABusyLeaseLeavesAMarkerTheNextAssessFinishes()
    {
        var project = _shared.RestoreEmptyProject();
        var data = Path.Combine(_root, "data-busy-capture");
        _shared.RestoreMachine(data);
        CaptureBaseline(project, data, 1);
        var old = Path.Combine(data, "baselines", BaselineDigest(1));

        ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            using (var held = ProjectParseLease.TryAcquire(database))
            {
                Assert.NotNull(held);
                CaptureBaseline2(database, data, SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(locator));
                Assert.True(Directory.Exists(old), "a busy lease leaves the old Baseline for later");
            }
            using var lease = ProjectParseLease.TryAcquire(database)!;
            PendingReleaseFinisher.Finish(database, locator, lease, data, CancellationToken.None);
            return CommandOutcome<string>.Success("finished");
        });

        Assert.False(Directory.Exists(old), "the next Assess finishes the release");
        Assert.Empty(Directory.Exists(Path.Combine(data, "pending-release"))
            ? Directory.EnumerateFiles(Path.Combine(data, "pending-release")) : []);
    }

    [Fact]
    public void ACaptureThatReusesAPendingDigestCancelsItsReleaseSoTheFolderSurvives()
    {
        var project = _shared.RestoreEmptyProject();
        var data = Path.Combine(_root, "data-reuse-capture");
        _shared.RestoreMachine(data);
        CaptureBaseline(project, data, 1);
        var reused = Path.Combine(data, "baselines", BaselineDigest(1));

        ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var key = SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(locator);
            using (var held = ProjectParseLease.TryAcquire(database))
            {
                Assert.NotNull(held);
                CaptureBaseline2(database, data, key);
            }
            Assert.NotNull(PendingRelease.Read(data, key, out _));
            // The project returns to the first state: its capture reuses the folder a release is still pending for.
            using (AssessmentRunLock.AcquireForBaselineRoot(data, CancellationToken.None))
                BaselineSupersede.MarkReplacement(data, key, "sha256:" + BaselineDigest(2), "sha256:" + BaselineDigest(1));
            using var lease = ProjectParseLease.TryAcquire(database)!;
            PendingReleaseFinisher.Finish(database, locator, lease, data, CancellationToken.None);
            return CommandOutcome<string>.Success("finished");
        });

        Assert.True(Directory.Exists(reused), "the reused Baseline folder survives its cancelled release");
        Assert.False(Directory.Exists(Path.Combine(data, "baselines", BaselineDigest(2))));
    }

    [Fact]
    public void StorePruneLeavesAnUnreferencedBaselineASharedReaderHolds()
    {
        var project = _shared.RestoreEmptyProject();
        var data = Path.Combine(_root, "data-prune-reader");
        _shared.RestoreMachine(data);
        CaptureBaseline(project, data, 1);
        var folder = Path.Combine(data, "baselines", BaselineDigest(1));
        var store = Path.ChangeExtension(project, ".motif.db");

        using (SIL.Motif.Host.PanGloss.AssessmentRunLock.AcquireForBaselineRoot(data))
            UserDataSweep.SweepAfterRelease(data, store, TimeSpan.Zero, CancellationToken.None);
        Assert.True(Directory.Exists(folder), "a reader holding the lease keeps the Baseline");

        UserDataSweep.SweepAfterRelease(data, store, TimeSpan.Zero, CancellationToken.None);
        Assert.False(Directory.Exists(folder), "prune removes it once no reader holds it");
    }

    [Fact]
    public void AReadOfAReleasedBaselineIsAProperRefusalNotAFileNotFound()
    {
        var path = Path.Combine(_root, "data-missing", "baselines", BaselineDigest(9), "x.fwdata");

        Assert.Throws<SIL.Motif.Host.Baselines.BaselineFolderMissingException>(() =>
            SIL.Motif.Host.Baselines.BaselineReadCache.Open(path));
    }

    [Fact]
    public void ReleaseSupersededSweepsAgedOrphanedJsonSourcesEvenWhenZeroAssessmentsWereReleased()
    {
        var (project, data) = SeedStores("release-zero-trials");
        var sources = Path.Combine(data, "assessment-sources");
        Directory.CreateDirectory(sources);
        var orphanJson = Path.Combine(sources, new string('a', 64) + ".json");
        var referencedJson = Path.Combine(sources, new string('b', 64) + ".json");
        var heldJson = Path.Combine(sources, new string('c', 64) + ".json");
        File.WriteAllText(orphanJson, "{\"snapshot\":\"orphan\"}");
        File.WriteAllText(referencedJson, "{\"snapshot\":\"referenced\"}");
        File.WriteAllText(heldJson, "{\"snapshot\":\"held\"}");
        var aged = DateTime.UtcNow.AddHours(-2);
        File.SetLastWriteTimeUtc(orphanJson, aged);
        File.SetLastWriteTimeUtc(referencedJson, aged);
        File.SetLastWriteTimeUtc(heldJson, aged);
        ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            Execute(database, "INSERT INTO Proposals (ProposalId, Status) VALUES ('open-proposal', 'proposed');" +
                "INSERT INTO AssessmentInvocations (InvocationId, EvidenceJson) VALUES " +
                $"('run-live-0001', '{{\"ImportedSnapshotPath\":\"{referencedJson.Replace("\\", "\\\\")}\"}}');");
            return CommandOutcome<string>.Success("seeded");
        });
        var live = SeedAssessment(project, "live-assessment", "open-proposal", "run-live-0001");

        using (AssessmentRunLock.AcquireForFile(heldJson))
        {
            var duringHold = Release(project, data, live);
            Assert.Equal(0, duringHold.Assessments);
            Assert.Equal(0, duringHold.Sources);
            Assert.True(File.Exists(orphanJson));
            Assert.True(File.Exists(referencedJson));
            Assert.True(File.Exists(heldJson));
        }

        var afterRelease = Release(project, data, live);
        Assert.Equal(0, afterRelease.Assessments);
        Assert.Equal(2, afterRelease.Sources);
        Assert.False(File.Exists(orphanJson));
        Assert.False(File.Exists(heldJson));
        Assert.True(File.Exists(referencedJson));
    }

    [Fact]
    public void PostReleaseCheckpointsAndTruncatesWalWithoutThrowingWhenConcurrentReaderHoldsSnapshot()
    {
        var (project, data) = SeedStores("wal-checkpoint");
        ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            Execute(database, "INSERT INTO Proposals (ProposalId, Status) VALUES ('open-proposal', 'proposed');" +
                "INSERT INTO AssessmentInvocations (InvocationId, EvidenceJson) VALUES ('run-wal-live', '{}');");
            return CommandOutcome<string>.Success("seeded");
        });
        var live = SeedAssessment(project, "live-wal", "open-proposal", "run-wal-live");
        SeedTrialCycle(project, data, 1);

        var dbPath = Path.ChangeExtension(project, ".motif.db");
        var walPath = dbPath + "-wal";

        // Grow the WAL under a pinned reader snapshot, then verify release truncates -wal once clear.
        using (var reader = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            reader.Open();
            using var begin = reader.CreateCommand();
            begin.CommandText = "BEGIN DEFERRED; SELECT COUNT(*) FROM Assessments;";
            begin.ExecuteScalar();

            ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
            {
                new SIL.Motif.Worker.Jobs.JobRepository(database).Create("wal-pad", "k", "trial",
                    "{\"pad\":\"" + new string('x', 1_000_000) + "\"}", DateTimeOffset.UtcNow.ToString("O"));
                return CommandOutcome<string>.Success("padded");
            });

            // Must not throw SQLITE_BUSY when a concurrent reader holds a snapshot.
            Release(project, data, live);
        }

        // Now with no concurrent reader, release must checkpoint and truncate -wal.
        Release(project, data, live);
        Assert.True(!File.Exists(walPath) || new FileInfo(walPath).Length == 0,
            $"Expected -wal to be truncated, actual length={(File.Exists(walPath) ? new FileInfo(walPath).Length : 0)}");
    }

    [Fact]
    public void NoSourceFileStillCarriesAStoreBudgetOrRetentionSetting()
    {
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "Motif.sln"))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        var banned = new[] { "MOTIF_ASSESSMENT_SOURCES_MAX_BYTES", "MOTIF_ASSESSMENT_RUNS_MAX_BYTES", "MOTIF_ASSESSMENT_KEEP_NEWEST",
            "StoreBudgetBytes", "RetentionWatch", "purge-on-apply", "standalone-assessments-per-kind" };
        var hits = Directory.EnumerateFiles(Path.Combine(root!, "src"), "*.*", SearchOption.AllDirectories)
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) &&
                !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) &&
                (path.EndsWith(".cs") || path.EndsWith(".md") || path.EndsWith(".json")))
            .SelectMany(path => banned.Where(File.ReadAllText(path).Contains).Select(word => path + ": " + word))
            .ToArray();
        Assert.Empty(hits);
    }

    private static void CaptureBaseline2(MotifDatabase database, string data, string key)
    {
        var folder = Path.Combine(data, "baselines", BaselineDigest(2));
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "x.fwdata"), new byte[2000]);
        BaselineSupersede.ReleaseReplaced(database, data, key,
            "sha256:" + BaselineDigest(1), "sha256:" + BaselineDigest(2));
    }

    private static string Digest(int n) => n.ToString("D2") + new string('f', 62);

    private static string AgedSourcePath(string data, string digest) =>
        Path.Combine(data, "assessment-sources", digest);

    private static string AgedSource(string data, string digest)
    {
        var file = AgedSourcePath(data, digest);
        Directory.CreateDirectory(file);
        File.WriteAllBytes(Path.Combine(file, "grammar.bin"), new byte[2000]);
        return file;
    }

    private static (int Sources, int Runs, long Bytes) Measure(string data)
    {
        int Count(string family) => Directory.Exists(Path.Combine(data, family))
            ? Directory.EnumerateFileSystemEntries(Path.Combine(data, family)).Count(path => !path.EndsWith(".owner") && !path.EndsWith(".prune")) : 0;
        var bytes = new[] { "assessment-sources", "assessment-runs" }
            .Where(family => Directory.Exists(Path.Combine(data, family)))
            .Sum(family => new DirectoryInfo(Path.Combine(data, family)).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length));
        return (Count("assessment-sources"), Count("assessment-runs"), bytes);
    }

    // One Assess, Trial and Apply of Proposal <cycle>: its source, run and Trial Assessment, left aged on disk.
    private string SeedTrialCycle(string project, string data, int cycle)
    {
        AgedSource(data, Digest(cycle));
        OwnedRun(project, data, $"run-cycle-{cycle:D4}-aaaa");
        var invocation = $"run-cycle-{cycle:D4}-aaaa";
        var proposal = $"proposal-{cycle}";
        ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            Execute(database, $"INSERT INTO Proposals (ProposalId, Status) VALUES ('{proposal}', 'applied');" +
                $"INSERT INTO AssessmentInvocations (InvocationId, EvidenceJson) VALUES ('{invocation}', " +
                $"'{{\"source\":\"{Digest(cycle)}\"}}');");
            return CommandOutcome<string>.Success("seeded");
        });
        return SeedAssessment(project, $"trial-after-{cycle}", proposal, invocation);
    }

    private static string SeedAssessment(string project, string id, string proposal, string invocation)
    {
        ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            new AssessmentRepository(database).Record(new NewAssessmentRecord(id, null, null, "pangloss", "Coverage",
                "{}", "scope", new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"),
                "{}", "outcome", "semantic", "grammar", "model", "pipeline", 0,
                new AssessmentRecordMaterial.Words([new AssessedWord("word", "analysed", [])]),
                DateTimeOffset.UtcNow.ToString("O")));
            Execute(database, $"UPDATE Assessments SET ProposalId = '{proposal}', InvocationId = '{invocation}' " +
                $"WHERE AssessmentId = '{id}';");
            return CommandOutcome<string>.Success("seeded");
        });
        return id;
    }

    private static StorePruneCommand.SupersededRelease Release(string project, string data, string live, Action? afterRows = null)
    {
        var outcome = ProjectStoreCommand.Run<StorePruneCommand.SupersededRelease>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            using var lease = ProjectParseLease.TryAcquire(database)!;
            return CommandOutcome<StorePruneCommand.SupersededRelease>.Success(StorePruneCommand.ReleaseSuperseded(
                database, locator, lease, [live], data, afterRowsCommitted: afterRows));
        });
        Assert.True(outcome.Succeeded, $"{outcome.Refusal?.Message} facts={string.Join(",", outcome.Refusal?.Facts?.Select(p => $"{p.Key}={p.Value}") ?? [])}");
        return outcome.Value!;
    }

    // A project with a saved Assessment and a machine store beside it, both closed so their files are at rest.
    private (string Project, string Data) SeedStores(string name, int assessments = 1)
    {
        var data = Path.Combine(_root, "data-" + name);
        string project;
        if (assessments == 23)
            project = _shared.RestoreAssessments23();
        else
        {
            project = _shared.RestoreEmptyProject();
            var seeded = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
            {
                for (var i = 0; i < assessments; i++)
                    new AssessmentRepository(database).Record(new NewAssessmentRecord($"assessment-{i}", null, null,
                        "pangloss", "Coverage", "{}", "scope",
                        new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"),
                        "{}", "outcome", "semantic", "grammar", "model", "pipeline", 0,
                        new AssessmentRecordMaterial.Words([new AssessedWord("word", "analysed", [])]),
                        DateTimeOffset.UtcNow.AddMinutes(i - assessments).ToString("O")));
                return CommandOutcome<string>.Success("seeded");
            });
            Assert.True(seeded.Succeeded, seeded.Refusal?.Message);
        }
        _shared.RestoreMachine(data);
        return (project, data);
    }

    // An unreferenced run directory under the per-user data folder, older than the minimum age.
    private static string AgedRun(string data, string name, int ageDays, int bytes)
    {
        var directory = Path.Combine(data, "assessment-runs", name);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "stats.sqlite"), new byte[bytes]);
        var when = DateTime.UtcNow.AddDays(-ageDays);
        File.SetLastWriteTimeUtc(Path.Combine(directory, "stats.sqlite"), when);
        Directory.SetLastWriteTimeUtc(directory, when);
        return directory;
    }

    private static string[] Query(MotifDatabase database, string sql)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(reader.GetString(0));
        return [.. rows];
    }

    private static void Execute(MotifDatabase database, string sql)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SharedStoreFixture.QuiesceAllDatabases(_shared.WorkDir);
        SharedStoreFixture.QuiesceAllDatabases(_root);
        SharedStoreFixture.TryDeleteDirectory(_root);
    }
}
