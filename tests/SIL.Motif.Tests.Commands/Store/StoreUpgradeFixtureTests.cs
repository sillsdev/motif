using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Store;
using Xunit;
using static SIL.Motif.Tests.Commands.StoreSchemaFixtures;

namespace SIL.Motif.Tests.Commands;

/// <summary>Each supported old schema, as a small store built by <see cref="StoreSchemaFixtures"/>, upgraded through the real open path.</summary>
public sealed class StoreUpgradeFixtureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-upgrade-fixture", Guid.NewGuid().ToString("N"));
    private string Source => Path.Combine(_root, "real", "project.motif.db");
    private ProjectLocator Project => new(Path.Combine(_root, "project.fwdata"), "fixture-project");

    // Columns the upgrade rewrites or stamps; every other authored column is carried byte for byte.
    private static readonly HashSet<string> Rewritten =
    [
        "Proposals.AnchorJson", "Proposals.Note", "Proposals.NoteIntentDigest", "Proposals.NoteUpdatedUtc",
        "NamedSelections.PerWordParserWorkLimit", "NamedSelections.PerWordStepLimit", "ProposalDifferences.WordDetailDroppedUtc",
    ];

    public static IEnumerable<object[]> Schemas() => StoreSchemaFixtures.All.Select(schema => new object[] { schema });

    [Fact]
    public void EveryStepHasAFixtureOfTheSchemaBeforeIt()
    {
        // A schema bump adds a step; the store from before it must be buildable, or the bump is untested.
        foreach (var step in StoreUpgradeSteps.All.Where(step => step.To > 49))
            Assert.Contains(step.To - 1, StoreSchemaFixtures.All);
        Assert.Contains(MotifSchema.CurrentSchema - 1, StoreSchemaFixtures.All);
    }

    [Theory]
    [MemberData(nameof(Schemas))]
    public void TheFixtureIsInTheShapeOfItsSchema(int schema)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
        Create(Source, Project, schema);
        using var db = Open(Source);
        Assert.Equal(schema, Scalar(db, "PRAGMA user_version;"));
        Assert.Equal(schema >= 55 ? 1 : 0, Scalar(db, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'ProposalDifferences';"));
        Assert.Equal(schema >= 56 ? 1 : 0, Scalar(db, "SELECT COUNT(*) FROM pragma_table_info('ProposalDifferences') WHERE name = 'Reference';"));
        Assert.Equal(schema >= 75 ? 1 : 0, Scalar(db, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'ProposalComments';"));
        Assert.Equal(schema >= 77 ? 1 : 0, Scalar(db, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'GrammarCoverageMeasurements';"));
        Assert.Equal(schema >= 79 ? 1 : 0, Scalar(db, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'WordTypeDispositions';"));
        Assert.Equal(schema >= 80 ? 1 : 0, Scalar(db, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'CorpusScreenSummaries';"));
        if (schema is >= 50 and < 60)
            Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM pragma_table_info('NamedSelections') WHERE name = 'PerWordStepLimit';"));
    }

    [Fact]
    public void EveryStepStatesWhatItChangesAndNamesOnlyTablesAGroupKeeps()
    {
        Assert.Empty(StoreUpgradeSteps.Problems(StoreUpgradeSteps.All));
        var bare = new StoreUpgradeStep(99, "x", [], [], Changes: null!);
        var stray = new StoreUpgradeStep(99, "x", [], [], Changes: ["Proposals"]);
        Assert.Contains("does not say whether it changes", Assert.Single(StoreUpgradeSteps.Problems([bare])), StringComparison.Ordinal);
        Assert.Contains("Proposals", Assert.Single(StoreUpgradeSteps.Problems([stray])), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("UPDATE Baselines SET ProjectionVersion = '0';")]
    [InlineData("ALTER TABLE BaselineSummaries ADD COLUMN Extra TEXT;")]
    public void ABaselineMadeByAnotherProjectionOrWithAnotherShapeIsDroppedNotCarried(string change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
        Create(Source, Project, 79);
        using (var db = Open(Source)) Execute(db, change);
        SqliteConnection.ClearAllPools();
        using (MotifDatabase.OpenOwned(Source, Project, MotifSchema.CurrentSchema, new Version(1, 0))) { }
        SqliteConnection.ClearAllPools();
        var report = JsonSerializer.Deserialize<MotifStoreUpgrade.Report>(File.ReadAllText(Source + ".upgrade.json"))!;
        Assert.Equal(1L, report.DroppedCounts!["Baselines"]);
        Assert.True(report.KeptComputed is null || !report.KeptComputed.ContainsKey("Baselines"));
        using var upgraded = Open(Source);
        Assert.Equal(0, Scalar(upgraded, "SELECT COUNT(*) FROM Baselines;"));
    }

    [Fact]
    public void AReviewReportStoredBeforeDeclaredSetsExistedUpgradesAndReadsWithNoDeclaredSets()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
        Create(Source, Project, 80);
        string json;
        using (var stream = typeof(StoreSchemaFixtures).Assembly.GetManifestResourceStream("SIL.Motif.Tests.Commands.Store.review-report-before-declared-sets.json")!)
        using (var reader = new StreamReader(stream)) json = reader.ReadToEnd();
        Assert.DoesNotContain("declaredSets", json, StringComparison.Ordinal);
        Assert.Contains("\"declaredGate\":{", json, StringComparison.Ordinal);
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json)));
        using (var db = Open(Source))
            Execute(db, "INSERT INTO ReviewReports (ReportId, ProjectKey, ProposalId, TrialJobId, ManifestDigest, SummaryJson, SummaryDigest, " +
                "InputReferencesJson, DetailAvailable, DetailBytes, CreatedUtc) VALUES ('report/old', 'k', 'p-open', 'j1', 'm', $json, $digest, '[]', 1, 10, '2020');",
                ("$json", json), ("$digest", digest));
        SqliteConnection.ClearAllPools();
        using (MotifDatabase.OpenOwned(Source, Project, MotifSchema.CurrentSchema, new Version(1, 0))) { }
        SqliteConnection.ClearAllPools();
        using var upgraded = Open(Source);
        Assert.Equal(1, Scalar(upgraded, "SELECT COUNT(*) FROM ReviewReports WHERE ReportId = 'report/old';"));
        using var command = upgraded.CreateCommand();
        command.CommandText = "SELECT SummaryJson FROM ReviewReports WHERE ReportId = 'report/old';";
        var report = JsonSerializer.Deserialize<SIL.Motif.Contract.Review.ReportView>((string)command.ExecuteScalar()!, SIL.Motif.Contract.Review.ReviewJson.Options)!;
        Assert.Equal("test", report.ReportDigest);
        Assert.Equal("policy", report.DeclaredGate!.PolicyDigest);
        Assert.Empty(report.DeclaredGate.DeclaredSets.Sets);
    }

    [Fact]
    public void AStoreFromBeforeCreatorsWereRecordedReadsEveryProposalAsHavingNoCreator()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
        Create(Source, Project, 86);
        var draft = SIL.Motif.Contract.Ids.CanonicalId.Mint();
        using (var db = Open(Source))
            Execute(db, "INSERT INTO Proposals (ProposalId, Status, DraftName, DraftJson) VALUES ($id, 'draft', 'old-draft', '{}');", ("$id", draft.Value));
        SqliteConnection.ClearAllPools();
        using (var upgraded = MotifDatabase.OpenOwned(Source, Project, MotifSchema.CurrentSchema, new Version(1, 0)))
        {
            var repository = new ProposalRepository(upgraded);
            Assert.Null(repository.CreatorOf(draft));
            using var connection = upgraded.OpenConnection();
            Assert.Equal(0, Scalar(connection, "SELECT COUNT(*) FROM Proposals WHERE CreatedBy IS NOT NULL;"));
        }
    }

    [Fact]
    public void AStoreFromBeforeAnswersHoldsNoCorpusOpinionsAndKeepsItsProposals()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
        Create(Source, Project, 87);
        var draft = SIL.Motif.Contract.Ids.CanonicalId.Mint();
        using (var db = Open(Source))
            Execute(db, "INSERT INTO Proposals (ProposalId, Status, DraftName, DraftJson) VALUES ($id, 'draft', 'old-draft', '{}');", ("$id", draft.Value));
        SqliteConnection.ClearAllPools();
        using var upgraded = MotifDatabase.OpenOwned(Source, Project, MotifSchema.CurrentSchema, new Version(1, 0));
        using var connection = upgraded.OpenConnection();
        Assert.Equal(1, Scalar(connection, $"SELECT COUNT(*) FROM Proposals WHERE ProposalId = '{draft.Value}';"));
        Assert.Equal(0, Scalar(connection, "SELECT COUNT(*) FROM CorpusWordOpinions;"));
    }

    [Fact]
    public void AStoreFromBeforeTheBacklogKeepsItsProposalsAndGainsEmptyBacklogTables()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
        Create(Source, Project, 89);
        SqliteConnection.ClearAllPools();
        using var upgraded = MotifDatabase.OpenOwned(Source, Project, MotifSchema.CurrentSchema, new Version(1, 0));
        using var connection = upgraded.OpenConnection();
        Assert.Equal(2, Scalar(connection, "SELECT COUNT(*) FROM Proposals;"));
        foreach (var table in new[] { "BacklogItems", "BacklogLabels", "BacklogOwnerLabels", "BacklogLinks" })
            Assert.Equal(0, Scalar(connection, $"SELECT COUNT(*) FROM {table};"));
    }

    [Fact]
    public void AStoreFromBeforeExcludedTextsKeepsItsSelectionAndReadsNoneExcluded()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
        Create(Source, Project, 90);
        SqliteConnection.ClearAllPools();
        using var upgraded = MotifDatabase.OpenOwned(Source, Project, MotifSchema.CurrentSchema, new Version(1, 0));
        using var connection = upgraded.OpenConnection();
        Assert.Equal(1, Scalar(connection, "SELECT COUNT(*) FROM NamedSelections WHERE SelectionName = 'sel' AND ExcludedTextIdsJson = '[]';"));
        Assert.Equal(1, Scalar(connection, "SELECT COUNT(*) FROM NamedSelections;"));
    }

    [Fact]
    public void BacklogItemsLabelsAndLinksSurviveAStoreUpgrade()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
        using (var first = MotifDatabase.OpenOwned(Source, Project, MotifSchema.CurrentSchema, new Version(1, 0)))
        {
            var repository = new BacklogRepository(first);
            repository.DefineLabel("area:verb", "Verb work");
            var parent = repository.Add(new BacklogRepository.NewItem("Verb classes", null, null, null, [], null, null, false, null, null, "cli:test", null));
            var child = repository.Add(new BacklogRepository.NewItem("Class 3", "why", "slot NEG", null, [], null, null, false, parent.ItemId, null, "cli:test", null));
            repository.AddLabel(child.ItemId, "area:verb");
            repository.AddLink(child.ItemId, "blocked-by", "pangloss#891", null, "cli:test");
        }
        SqliteConnection.ClearAllPools();
        // Downgrade the stamped version so the next open crosses a step and runs the upgrade copy.
        using (var db = Open(Source)) Execute(db, "PRAGMA user_version = 89;");
        SqliteConnection.ClearAllPools();
        using var upgraded = MotifDatabase.OpenOwned(Source, Project, MotifSchema.CurrentSchema, new Version(1, 0));
        var kept = new BacklogRepository(upgraded);
        Assert.Equal(["BI-1", "BI-2"], kept.AllItems().Select(item => item.ItemId));
        Assert.Equal("BI-1", kept.Get("BI-2")!.ParentId);
        Assert.Equal(["area:verb"], kept.LabelsOf("BI-2"));
        Assert.Equal("pangloss#891", Assert.Single(kept.LinksOf("BI-2")).Ref);
        Assert.Equal("Verb work", Assert.Single(kept.Labels()).Description);
    }

    [Fact]
    public void AStoreFromBeforeJobPayloadsDropsItsJobsKeepsItsProposalsAndGainsTheEmptyPayloadTable()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
        Create(Source, Project, 88);
        using (var db = Open(Source))
            Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM Jobs;"));
        SqliteConnection.ClearAllPools();
        using var upgraded = MotifDatabase.OpenOwned(Source, Project, MotifSchema.CurrentSchema, new Version(1, 0));
        using var connection = upgraded.OpenConnection();
        Assert.Equal(0, Scalar(connection, "SELECT COUNT(*) FROM Jobs;"));
        Assert.Equal(0, Scalar(connection, "SELECT COUNT(*) FROM JobPayloads;"));
        Assert.Equal(2, Scalar(connection, "SELECT COUNT(*) FROM Proposals;"));
        Assert.Equal(0, Scalar(connection, "SELECT COUNT(*) FROM pragma_table_info('Jobs') WHERE name IN ('InputJson', 'DryRunJson');"));
    }

    [Theory]
    [MemberData(nameof(Schemas))]
    public void AnOldStoreUpgradesThroughTheRealOpen(int schema)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
        Create(Source, Project, schema);

        using (MotifDatabase.OpenOwned(Source, Project, MotifSchema.CurrentSchema, new Version(1, 0))) { }
        SqliteConnection.ClearAllPools();
        var real = JsonSerializer.Deserialize<MotifStoreUpgrade.Report>(File.ReadAllText(Source + ".upgrade.json"))!;

        Assert.Equal(schema, real.SourceSchema);
        Assert.Equal(MotifSchema.CurrentSchema, real.TargetSchema);
        Assert.Equal(StoreUpgradeSteps.PlanFor(schema).Crossed.Select(step => $"{step.To}: {step.Summary}"), real.Steps);

        // Steps that leave the Baseline tables alone keep the Baseline; a step that changes them drops it and says so.
        var touched = StoreUpgradeSteps.PlanFor(schema).Crossed.Any(step => step.Changes.Contains("Baselines"));
        var notice = new StoreUpgradeNotice(Source, schema, MotifSchema.CurrentSchema, real.BackupDirectory,
            real.BackupReceiptPath, real.DroppedCounts!, KeptCounts: real.KeptComputed);
        var advice = SIL.Motif.Commands.Queries.BaselineAdvice.FromStore("This project has no Baseline yet.", Source);
        if (schema != 49 && !touched)
        {
            Assert.Equal(1L, real.KeptComputed!["Baselines"]);
            Assert.False(real.DroppedCounts!.ContainsKey("Baselines"));
            Assert.DoesNotContain("Baselines", real.Dropped);
            Assert.Contains("Baselines (1)", notice.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("store upgrade on", advice, StringComparison.Ordinal);
        }
        else if (schema != 49)
        {
            Assert.Equal(1L, real.DroppedCounts!["Baselines"]);
            Assert.True(real.KeptComputed is null || !real.KeptComputed.ContainsKey("Baselines"));
            Assert.NotNull(real.UpgradedUtc);
            Assert.Contains(notice.Rebuild, result => result.What == "the Baseline" &&
                result.Command == "motif baseline capture --project <fwdata>");
            Assert.Contains("the Baseline: run `motif baseline capture --project <fwdata>`", notice.Message, StringComparison.Ordinal);
            Assert.Contains("The store upgrade on " + real.UpgradedUtc!.Value.UtcDateTime.ToString("yyyy-MM-dd") + " dropped the Baseline.",
                advice, StringComparison.Ordinal);
        }

        // The backup exists, verifies and opens.
        Assert.False(File.Exists(Source + $".schema{schema}.bak"));
        Assert.StartsWith(Path.Combine(_root, "real", "project.motif-backups", $"pre-upgrade-schema{schema}-"), real.BackupDirectory, StringComparison.Ordinal);
        var receipt = JsonSerializer.Deserialize<StoreBackupResponse>(File.ReadAllText(real.BackupReceiptPath!), StoreBackups.ReceiptOptions)!;
        Assert.Equal(schema, receipt.SchemaVersion);
        StoreBackups.Verify(receipt, schema);
        using var backup = Open(Path.Combine(real.BackupDirectory!, StoreBackups.StoreName));
        Assert.Equal(schema, Scalar(backup, "PRAGMA user_version;"));
        Assert.Equal(2, Scalar(backup, "SELECT COUNT(*) FROM Proposals;"));

        using var upgraded = Open(Source);
        Assert.Equal(MotifSchema.CurrentSchema, Scalar(upgraded, "PRAGMA user_version;"));
        if (schema != 49) Assert.Equal(touched ? 0 : 1, Scalar(upgraded, "SELECT COUNT(*) FROM Baselines;"));
        AssertAuthoredDataIsCarried(schema, real, backup, upgraded);
        AssertDerivedDataIsDroppedAndCounted(schema, real, upgraded);
        AssertStepEffects(schema, upgraded);
        AssertSchemaMatchesAFreshStore(upgraded);

        // A second open has nothing to do and takes no further backup.
        var backups = Directory.GetDirectories(Path.Combine(_root, "real", "project.motif-backups")).Length;
        SqliteConnection.ClearAllPools();
        using (MotifDatabase.OpenOwned(Source, Project, MotifSchema.CurrentSchema, new Version(1, 0))) { }
        Assert.Equal(backups, Directory.GetDirectories(Path.Combine(_root, "real", "project.motif-backups")).Length);
    }

    private static void AssertAuthoredDataIsCarried(int schema, MotifStoreUpgrade.Report report, SqliteConnection old, SqliteConnection upgraded)
    {
        Assert.Equal(2, report.Carried["Proposals"]);
        Assert.Equal(2, report.Carried["ProposalRevisions"]);
        foreach (var table in StoreUpgradeSteps.PlanFor(schema).Kept)
        {
            if (table == "ProposalDifferences" || Scalar(old, $"SELECT COUNT(*) FROM sqlite_master WHERE name = '{table}';") == 0) continue;
            var columns = Columns(old, table).Intersect(Columns(upgraded, table)).Where(column => !Rewritten.Contains(table + "." + column)).ToArray();
            Assert.NotEmpty(columns);
            Assert.Equal(Digest(old, table, columns), Digest(upgraded, table, columns));
            Assert.Equal(Scalar(old, $"SELECT COUNT(*) FROM \"{table}\";"), report.Carried[table]);
        }
        // The revision bytes, whatever they hold, are carried as stored.
        Assert.Equal("00FF10EE", Hex(upgraded, "SELECT hex(ProposalJson) FROM ProposalRevisions WHERE ProposalId = 'p-applied';"));
    }

    private static void AssertDerivedDataIsDroppedAndCounted(int schema, MotifStoreUpgrade.Report report, SqliteConnection upgraded)
    {
        Assert.Contains("Jobs", report.Dropped);
        Assert.Equal(1L, report.DroppedCounts!["Jobs"]);
        Assert.Equal(0, Scalar(upgraded, "SELECT COUNT(*) FROM Jobs;"));
        if (schema >= 75)
        {
            // The progress tables belong to the Baseline group, which step 92 drops from every older store.
            var kept = false;
            Assert.Equal(kept ? 0L : 1L, report.DroppedCounts.GetValueOrDefault("ProgressState"));
            Assert.Equal(kept ? 1 : 0, Scalar(upgraded, "SELECT COUNT(*) FROM ProgressState;"));
        }
        if (schema >= 77)
        {
            Assert.Equal(1L, report.DroppedCounts["GrammarCoverageMeasurements"]);
            Assert.Equal(0, Scalar(upgraded, "SELECT COUNT(*) FROM GrammarCoverageMeasurements;"));
        }
        if (schema == 55)
        {
            // Summaries before 56 cannot be read, so every one is dropped and counted.
            Assert.False(report.Carried.ContainsKey("ProposalDifferences"));
            Assert.Equal(2L, report.DroppedCounts["ProposalDifferences"]);
        }
        if (schema >= 56)
        {
            // Only the decided Proposal's summary is carried; the open one's is dropped and counted.
            Assert.Equal(1, report.Carried["ProposalDifferences"]);
            Assert.Equal(1L, report.DroppedCounts["ProposalDifferences"]);
            Assert.Equal("d-applied", Text(upgraded, "SELECT DifferenceId FROM ProposalDifferences;"));
        }
        // Every dropped table has its rows counted, and none is also carried.
        Assert.All(report.Dropped, table => Assert.False(report.Carried.ContainsKey(table), table));
    }

    // The upgraded store defines the same tables, columns and indexes as a new one.
    private void AssertSchemaMatchesAFreshStore(SqliteConnection upgraded)
    {
        var fresh = Path.Combine(_root, "fresh", "project.motif.db");
        Directory.CreateDirectory(Path.GetDirectoryName(fresh)!);
        using (MotifDatabase.OpenOwned(fresh, Project, MotifSchema.CurrentSchema, new Version(1, 0))) { }
        SqliteConnection.ClearAllPools();
        using var current = Open(fresh);
        Assert.Equal(NormalisedSchema(current), NormalisedSchema(upgraded));
    }

    private static void AssertStepEffects(int schema, SqliteConnection upgraded)
    {
        if (schema != 49)
        {
            // A schema 61 or older Note is folded into a Comment; a newer store's Comment is carried as it was.
            Assert.Equal(1, Scalar(upgraded, "SELECT COUNT(*) FROM ProposalComments;"));
            Assert.Equal(Note, Text(upgraded, "SELECT Text FROM ProposalComments WHERE ProposalId = 'p-open';"));
            Assert.Equal(5000, Scalar(upgraded, "SELECT PerWordParserWorkLimit FROM NamedSelections WHERE SelectionName = 'sel';"));
        }
        Assert.Equal(0, Scalar(upgraded, "SELECT COUNT(*) FROM Proposals WHERE AnchorJson IS NOT NULL;"));
    }

    private static string[] Columns(SqliteConnection db, string table)
    {
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT name FROM pragma_table_info('{table}');";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return [.. names];
    }

    private static long Scalar(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static string Text(SqliteConnection db, string sql) => Hex(db, sql);

    private static string Hex(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return (string)command.ExecuteScalar()!;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
