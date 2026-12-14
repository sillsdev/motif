using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class StorePruneCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-prune-command-" + Guid.NewGuid().ToString("N"));

    public StorePruneCommandTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void PruneUsesTheProjectSettingAndReportsTheCheckpointedStore()
    {
        var project = Path.Combine(_root, "project.fwdata");
        File.WriteAllText(project, "fixture");
        File.WriteAllText(Path.Combine(_root, "project.motif.toml"), "[retention]\nstandalone-assessments-per-kind = 1\n");
        var seeded = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            var repository = new AssessmentRepository(database);
            for (var i = 0; i < 3; i++)
                repository.Record(new NewAssessmentRecord($"assessment-{i}", null, null, "pangloss", "ParseTime",
                    "{}", "scope", new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"),
                    "{}", "outcome", "semantic", "grammar", "model", "pipeline", 0,
                    new AssessmentRecordMaterial.Words([new AssessedWord("word", "complete", [])], null, null, []),
                    DateTimeOffset.UtcNow.AddMinutes(i - 3).ToString("O")));
            return CommandOutcome<string>.Success("seeded");
        });
        Assert.True(seeded.Succeeded, seeded.Refusal?.Message);

        var result = StorePruneCommand.Run(new StorePruneRequest(project));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal(2, result.Value!.AssessmentsRemoved);
        Assert.True(result.Value.CheckpointComplete);
        Assert.True(result.Value.BytesBefore > 0);
        Assert.True(result.Value.BytesAfter > 0);
        var remaining = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText,
            (database, _) => CommandOutcome<string>.Success(new AssessmentRepository(database).Get("assessment-2").AssessmentId));
        Assert.Equal("assessment-2", remaining.Value);
    }

    [Fact]
    public void AStoreOverItsBudgetIsRewrittenWhenItWasNotInIncrementalMode()
    {
        var project = Path.Combine(_root, "legacy.fwdata");
        var store = SeedBulkyStore(project, legacy: true);
        var before = new FileInfo(store).Length;

        var result = StorePruneCommand.Run(new StorePruneRequest(project, ByteBudget: 8_000_000));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.True(result.Value!.FullyVacuumed);
        Assert.False(result.Value.OverBudget);
        Assert.True(result.Value.AssessmentsRemoved >= 20);
        var after = new FileInfo(store).Length;
        Assert.True(after < before / 2, $"{before} bytes before and {after} after");
        Assert.True(after <= 10_000_000);
        using var connection = new SqliteConnection($"Data Source={store};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var mode = connection.CreateCommand();
        mode.CommandText = "PRAGMA auto_vacuum;";
        Assert.Equal(2L, (long)mode.ExecuteScalar()!);
    }

    [Fact]
    public void AnIncrementalStoreGivesItsSpaceBackWithoutARewrite()
    {
        var project = Path.Combine(_root, "current.fwdata");
        var store = SeedBulkyStore(project, legacy: false);
        var before = new FileInfo(store).Length;

        var result = StorePruneCommand.Run(new StorePruneRequest(project, ByteBudget: 8_000_000));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.False(result.Value!.FullyVacuumed);
        Assert.True(new FileInfo(store).Length < before / 2);
    }

    [Fact]
    public void ThePruneAfterAnAssessNeverRewritesTheFileAndTheWorkerCompactionDoes()
    {
        var project = Path.Combine(_root, "afterassess.fwdata");
        var store = SeedBulkyStore(project, legacy: true);

        var held = ProjectStoreCommand.Run<StorePruneResponse>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            using var lease = ProjectParseLease.TryAcquire(database)!;
            return StorePruneCommand.RunHeld(database, locator, lease, 20, byteBudget: 8_000_000);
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
        SqliteConnection.ClearAllPools();
        Assert.True(new FileInfo(store).Length < afterPrune / 2);
    }

    [Fact]
    public void AStoreFullOfPicturesReportsOverBudgetAndLosesNone()
    {
        var project = Path.Combine(_root, "pictures.fwdata");
        File.WriteAllText(project, "fixture");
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

        var result = StorePruneCommand.Run(new StorePruneRequest(project, ByteBudget: 3_000_000));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.True(result.Value!.OverBudget);
        Assert.True(result.Value.BytesAfter > 3_000_000);
        var remaining = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
            CommandOutcome<string>.Success(new ProposalPictureRepository(database).List(id).Count.ToString()));
        Assert.Equal("6", remaining.Value);
    }

    private static string SeedBulkyStore(string project, bool legacy)
    {
        File.WriteAllText(project, "fixture");
        var store = Path.ChangeExtension(project, ".motif.db");
        var created = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText,
            (_, _) => CommandOutcome<string>.Success("created"));
        Assert.True(created.Succeeded, created.Refusal?.Message);
        if (legacy)
        {
            using var connection = new SqliteConnection($"Data Source={store};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode=DELETE; PRAGMA auto_vacuum=NONE; VACUUM; PRAGMA journal_mode=WAL;";
            command.ExecuteNonQuery();
        }
        var seeded = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            var repository = new AssessmentRepository(database);
            var bulky = new string('x', 1_000_000);
            for (var i = 0; i < 30; i++)
                repository.Record(new NewAssessmentRecord($"assessment-{i:D2}", null, null, "pangloss", "ParseTime",
                    "{}", "scope", new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"),
                    "{}", "outcome", "semantic", "grammar", "model", "pipeline", 0,
                    new AssessmentRecordMaterial.Words([new AssessedWord(bulky + i, "complete", [])], null, null, []),
                    DateTimeOffset.UtcNow.AddMinutes(i - 30).ToString("O")));
            return CommandOutcome<string>.Success("seeded");
        });
        Assert.True(seeded.Succeeded, seeded.Refusal?.Message);
        return store;
    }

    [Fact]
    public void ExpiredSelectedEvidenceBecomesACataloguedRefusal()
    {
        var project = Path.Combine(_root, "project.fwdata");
        File.WriteAllText(project, "fixture");
        var result = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText,
            (_, _) => throw new AssessmentExpiredException("assessment-1"));

        Assert.Equal(RefusalCodes.AssessmentExpired, result.Refusal!.Code);
        Assert.Equal(FailureReason.NotFound, result.Refusal.Reason);
        Assert.True(RefusalCatalog.Specs.ContainsKey(RefusalCodes.AssessmentExpired));
    }

    [Fact]
    public void PruneReleasesAClosedProposalsTrialEvidenceAndItsFiles()
    {
        var project = Path.Combine(_root, "closed.fwdata");
        File.WriteAllText(project, "fixture");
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
            var key = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes("job-closed")));
            Execute(database, $"INSERT INTO Reports (ReportId, ReportJson, CreatedUtc, Kind) VALUES ('trial-export/{key}', " +
                "'{\"proposalId\":\"closed\"}', '2026-01-01T00:00:00Z', 'trial-export-binding');");
            var directory = MotifDatabase.TrialExportDirectory(database.FullPath);
            Directory.CreateDirectory(directory);
            export = Path.Combine(directory, key + "." + new string('e', 64) + ".json");
            File.WriteAllText(export, "{}");
            File.SetLastWriteTimeUtc(export, DateTime.UtcNow.AddDays(-2));
            return CommandOutcome<string>.Success("seeded");
        });
        Assert.True(seeded.Succeeded, seeded.Refusal?.Message);

        var result = StorePruneCommand.Run(new StorePruneRequest(project));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal(1, result.Value!.ClosedProposalsEvicted);
        Assert.Equal(1, result.Value.TrialJobsRemoved);
        Assert.True(result.Value.SidecarBytesRemoved > 0);
        Assert.False(File.Exists(export));
    }

    [Fact]
    public void PruneDeletesAnOldSchemaBakOnlyWhenAVerifiedBackupFolderCoversIt()
    {
        var project = Path.Combine(_root, "baks.fwdata");
        File.WriteAllText(project, "fixture");
        var seeded = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText,
            (_, _) => CommandOutcome<string>.Success("seeded"));
        Assert.True(seeded.Succeeded, seeded.Refusal?.Message);
        var store = Path.Combine(_root, "baks.motif.db");
        var bak = store + ".schema60.bak";
        File.WriteAllBytes(bak, new byte[10]);

        Assert.Equal(0, StorePruneCommand.Run(new StorePruneRequest(project)).Value!.SchemaBackupsRemoved);
        Assert.True(File.Exists(bak));

        var folder = Path.Combine(_root, "baks.motif-backups", "pre-upgrade-schema60-20261101T000000000Z");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, StoreBackups.ReceiptName), "{}");

        Assert.Equal(1, StorePruneCommand.Run(new StorePruneRequest(project)).Value!.SchemaBackupsRemoved);
        Assert.False(File.Exists(bak));
    }

    [Fact]
    public void ADryRunChangesNoStoreAndReportsWhatARealPruneThenRemoves()
    {
        var project = Path.Combine(_root, "dry.fwdata");
        File.WriteAllText(project, "fixture");
        File.WriteAllText(Path.Combine(_root, "dry.motif.toml"), "[retention]\nstandalone-assessments-per-kind = 1\n");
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
            var repository = new AssessmentRepository(database);
            for (var i = 0; i < 3; i++)
                repository.Record(new NewAssessmentRecord($"assessment-{i}", null, null, "pangloss", "ParseTime",
                    "{}", "scope", new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"),
                    "{}", "outcome", "semantic", "grammar", "model", "pipeline", 0,
                    new AssessmentRecordMaterial.Words([new AssessedWord("word", "complete", [])], null, null, []),
                    DateTimeOffset.UtcNow.AddMinutes(i - 3).ToString("O")));
            // The oldest Assessment, which the prune removes, is the only thing naming the third source.
            Execute(database, "INSERT INTO AssessmentInvocations (InvocationId, EvidenceJson) VALUES " +
                $"('invocation-goes-0001', '{{\"source\":\"{unpinned}\"}}'), ('invocation-stays-0002', '{{\"source\":\"{kept}\"}}');" +
                "UPDATE Assessments SET InvocationId = 'invocation-goes-0001' WHERE AssessmentId = 'assessment-0';" +
                "UPDATE Assessments SET InvocationId = 'invocation-stays-0002' WHERE AssessmentId = 'assessment-2';");
            return CommandOutcome<string>.Success("seeded");
        });
        Assert.True(seeded.Succeeded, seeded.Refusal?.Message);
        var store = Path.ChangeExtension(project, ".motif.db");
        string Snapshot() => string.Join("|", Directory.EnumerateFiles(sources).Order().Select(Path.GetFileName)) + "|" +
            string.Join(",", ProjectStoreCommand.Run<string[]>(project, MotifProductVersion.CurrentText, (database, _) =>
                CommandOutcome<string[]>.Success(Query(database, "SELECT AssessmentId FROM Assessments ORDER BY 1;"))).Value!);
        var before = Snapshot();
        MachineDatabase.Open(data).Dispose();
        SqliteConnection.ClearAllPools();
        StorePruneResponse Prune(bool dryRun)
        {
            if (dryRun)
            {
                var outcome = StorePruneCommand.RunDry(new StorePruneRequest(project, DryRun: true), data);
                Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
                return outcome.Value!;
            }
            return ProjectStoreCommand.Run<StorePruneResponse>(project, MotifProductVersion.CurrentText, (database, locator) =>
            {
                using var lease = ProjectParseLease.TryAcquire(database)!;
                return StorePruneCommand.RunHeld(database, locator, lease, 1, data, sweepUserData: true);
            }).Value!;
        }

        var dry = Prune(dryRun: true);

        Assert.True(dry.DryRun);
        Assert.Equal(before, Snapshot());
        Assert.Equal(2, dry.AssessmentsRemoved);
        Assert.Equal(2, dry.SourcesRemoved);
        Assert.Equal(2, dry.InvocationDirectoriesRemoved);
        Assert.True(dry.UserDataBytesRemoved >= 600);
        var retained = Assert.Single(dry.Retained!);
        Assert.Equal(kept + ".json", retained.Name);
        Assert.Contains("Assessment run invocation-stays-0002", Assert.Single(retained.RetainedBy));

        var real = Prune(dryRun: false);

        Assert.False(real.DryRun);
        Assert.Equal(dry.AssessmentsRemoved, real.AssessmentsRemoved);
        Assert.Equal(dry.SourcesRemoved, real.SourcesRemoved);
        Assert.Equal(dry.UserDataBytesRemoved, real.UserDataBytesRemoved);
        Assert.Equal(dry.UserDataBytesKept, real.UserDataBytesKept);
        Assert.Equal(dry.UserDataKept, real.UserDataKept);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(data, "assessment-runs")));
        Assert.Equal([kept + ".json"], Directory.EnumerateFiles(sources).Select(Path.GetFileName));
        Assert.True(File.Exists(store));
    }

    [Fact]
    public void ADryRunLeavesTheProjectStoreAndTheMachineStoreByteAndTimestampIdenticalWhileReportingRemovals()
    {
        var (project, data) = SeedStores("untouched", assessments: 4);
        File.WriteAllText(Path.Combine(_root, "untouched.motif.toml"), "[retention]\nstandalone-assessments-per-kind = 1\n");
        var source = Path.Combine(data, "assessment-sources", new string('e', 64) + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "orphan source");
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddDays(-30));
        AgedRun(data, "run-orphan-cccc-0003", 30, 300);
        var files = new[] { Path.ChangeExtension(project, ".motif.db"), Path.Combine(data, "motif.db") };
        string Fingerprint() => string.Join("|", files.Select(file =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))) + "@" +
            File.GetLastWriteTimeUtc(file).Ticks)) + "|" + string.Join(",",
            new[] { _root, data }.SelectMany(root => Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
                .Where(entry => !entry.EndsWith("-wal") && !entry.EndsWith("-shm")).Order(StringComparer.Ordinal));
        var before = Fingerprint();

        var result = StorePruneCommand.RunDry(new StorePruneRequest(project, DryRun: true), data);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.True(result.Value!.DryRun);
        Assert.Equal(3, result.Value.AssessmentsRemoved);
        Assert.Equal(1, result.Value.SourcesRemoved);
        Assert.Equal(1, result.Value.InvocationDirectoriesRemoved);
        SqliteConnection.ClearAllPools();
        Assert.Equal(before, Fingerprint());
        Assert.Empty(Directory.EnumerateFiles(Path.GetTempPath(), "motif-dryrun-*.db"));
    }

    [Fact]
    public void ADryRunKeepsARunAndASourceAParseIsReadingAsInUse()
    {
        var (project, data) = SeedStores("inuse");
        var run = AgedRun(data, "run-read-by-parse-0004", 30, 300);
        var source = Path.Combine(data, "assessment-sources", new string('f', 64) + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "read by a parse");

        StorePruneResponse response;
        using (var runLease = StatsCacheLock.Create(run))
        using (StatsCacheLock.AcquireForFile(source))
        {
            Assert.True(runLease.TryAcquire());
            // Taking the source lease touched the file with the real clock; put it back so the age rule would remove it.
            File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddDays(-30));
            var result = StorePruneCommand.RunDry(new StorePruneRequest(project, DryRun: true), data);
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
    public void ADryRunRefusesWhenTheTempDiskCannotHoldTheCopyAndLeavesNoCopyBehind()
    {
        var (project, data) = SeedStores("nospace");
        var result = StorePruneCommand.RunDry(new StorePruneRequest(project, DryRun: true), data, _ => 1024);

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.StorePruneDryRunNoTempSpace, result.Refusal!.Code);
        Assert.Equal(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), result.Refusal.Facts["tempFolder"].TrimEnd(Path.DirectorySeparatorChar));
        Assert.True(long.Parse(result.Refusal.Facts["storeBytes"], System.Globalization.CultureInfo.InvariantCulture) > 0);
        Assert.Empty(Directory.EnumerateFiles(Path.GetTempPath(), "motif-dryrun-*.db"));
    }

    [Fact]
    public void ADryRunDoesNotTakeTheParseLease()
    {
        var (project, data) = SeedStores("leaseless");
        var held = ProjectStoreCommand.Run<ProjectParseLease>(project, MotifProductVersion.CurrentText,
            (database, _) => CommandOutcome<ProjectParseLease>.Success(ProjectParseLease.TryAcquire(database)!));
        using var lease = held.Value!;

        var result = StorePruneCommand.RunDry(new StorePruneRequest(project, DryRun: true), data);

        Assert.True(result.Succeeded, result.Refusal?.Message);
    }

    [Fact]
    public void ADryRunRefusesAMissingProjectStoreWithoutCreatingIt()
    {
        var project = Path.Combine(_root, "nostore.fwdata");
        File.WriteAllText(project, "fixture");
        var data = Path.Combine(_root, "data-nostore");
        MachineDatabase.Open(data).Dispose();

        var result = StorePruneCommand.RunDry(new StorePruneRequest(project, DryRun: true), data);

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.StorePruneDryRunNoStore, result.Refusal!.Code);
        Assert.Equal("project", result.Refusal.Facts["store"]);
        Assert.False(File.Exists(Path.ChangeExtension(project, ".motif.db")));
    }

    [Fact]
    public void ADryRunRefusesAMissingMachineStoreWithoutCreatingIt()
    {
        var (project, _) = SeedStores("nomachine");
        var empty = Path.Combine(_root, "empty-root");
        Directory.CreateDirectory(empty);

        var result = StorePruneCommand.RunDry(new StorePruneRequest(project, DryRun: true), empty);

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.StorePruneDryRunNoStore, result.Refusal!.Code);
        Assert.Equal("machine", result.Refusal.Facts["store"]);
        Assert.Empty(Directory.EnumerateFileSystemEntries(empty));
    }

    [Fact]
    public void ADryRunRefusesAnOlderMachineStoreWithoutUpgradingOrBackingItUp()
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

        var result = StorePruneCommand.RunDry(new StorePruneRequest(project, DryRun: true), data);

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.StorePruneDryRunNoStore, result.Refusal!.Code);
        Assert.Equal(bytes, File.ReadAllBytes(machine));
        Assert.False(Directory.Exists(MachineDatabase.BackupsRoot(data)));
    }

    // A project with a saved Assessment and a machine store beside it, both closed so their files are at rest.
    private (string Project, string Data) SeedStores(string name, int assessments = 1)
    {
        var project = Path.Combine(_root, name + ".fwdata");
        File.WriteAllText(project, "fixture");
        var data = Path.Combine(_root, "data-" + name);
        var seeded = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            for (var i = 0; i < assessments; i++)
                new AssessmentRepository(database).Record(new NewAssessmentRecord($"assessment-{i}", null, null, "pangloss",
                    "ParseTime", "{}", "scope", new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"),
                    "{}", "outcome", "semantic", "grammar", "model", "pipeline", 0,
                    new AssessmentRecordMaterial.Words([new AssessedWord("word", "complete", [])], null, null, []),
                    DateTimeOffset.UtcNow.AddMinutes(i - assessments).ToString("O")));
            return CommandOutcome<string>.Success("seeded");
        });
        Assert.True(seeded.Succeeded, seeded.Refusal?.Message);
        MachineDatabase.Open(data).Dispose();
        SqliteConnection.ClearAllPools();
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
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }
}
