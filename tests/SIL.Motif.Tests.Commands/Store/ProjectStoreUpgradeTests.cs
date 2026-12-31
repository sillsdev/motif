using System.Globalization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Commands.OlderStoreFixture;

namespace SIL.Motif.Tests.Commands;

/// <summary>An older project store is replaced by a fresh one that keeps what people wrote, and the old store is kept beside it.</summary>
public sealed class ProjectStoreUpgradeTests : IDisposable
{
    // These tests are about what an upgrade does, so each asks for one the way `open` does.
    private readonly IDisposable _upgrade = StoreUpgradeRequest.Allow(deleteSavedResults: true);
    private readonly string _root = MachineScope.Scratch("motif-project-upgrade", Guid.NewGuid().ToString("N"));
    private string Store => Path.Combine(_root, "project.motif.db");
    private ProjectLocator Project => new(Path.Combine(_root, "project.fwdata"), "project");

    public ProjectStoreUpgradeTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _upgrade.Dispose();
        StoreFiles.Quiesce(Store);
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private void OpenCurrent() => MotifDatabase.OpenOwned(Store, Project, MotifSchema.CurrentSchema, new Version(1, 0)).Dispose();

    [Fact]
    public void UpgradeKeepsEverythingAPersonOrAgentWroteAndDropsWhatMotifRecomputes()
    {
        Create(Store, Project);
        byte[] revision;
        using (var old = Open(Store))
        {
            using var command = old.CreateCommand();
            command.CommandText = "SELECT ProposalJson FROM ProposalRevisions WHERE ProposalId = 'p-open';";
            revision = (byte[])command.ExecuteScalar()!;
        }
        using var notices = StoreUpgradeNotices.Begin();

        OpenCurrent();

        using var db = Open(Store);
        Assert.Equal(MotifSchema.CurrentSchema, Scalar(db, "PRAGMA user_version;"));
        Assert.Equal(2, Scalar(db, "SELECT COUNT(*) FROM Proposals;"));
        Assert.Equal(2, Scalar(db, "SELECT COUNT(*) FROM ProposalRevisions;"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM Receipts WHERE ReceiptId = 'r1' AND ProposalId = 'p-applied' AND ReceiptJson = '{\"applied\":true}';"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM Proposals WHERE ProposalId = 'p-open' AND DraftName = 'my-draft' AND " +
            "DraftJson = '{\"edits\":[1,2]}' AND Role = 'pending-changes' AND RequestId = 'req-1' AND CreatedBy = 'agent' AND Label = 'second';"));
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT ProposalJson FROM ProposalRevisions WHERE ProposalId = 'p-open';";
            Assert.Equal(revision, (byte[])command.ExecuteScalar()!);
        }
        foreach (var dropped in new[] { "Jobs", "JobPayloads", "Baselines" })
            Assert.Equal(0, Scalar(db, $"SELECT COUNT(*) FROM {dropped};"));
        foreach (var gone in new[]
        {
            "ParsimonyBundles", "ParsimonyFrozenViews", "ParsimonyBundleReferences", "ParsimonyReaderLeases",
            "ParsimonyBuildClaims", "CurrentParsimonyBundles",
            "ProposalDifferences", "ProposalDifferenceCases", "ProposalDifferenceOccurrences", "ProposalDifferenceBuckets",
            "Hypotheses", "HypothesisProposals", "HypothesisTests",
        })
            Assert.Equal(0, Scalar(db, $"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='{gone}';"));
        Assert.Equal(2, Scalar(db, "SELECT COUNT(*) FROM ProposalComments WHERE CommentId IN (7, 8) AND Text IN ('Please look again', 'recorded');"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM ProposalPictures WHERE PictureId = 3 AND CommentId = 7 AND length(Bytes) = 4;"));
        Assert.Equal(2, Scalar(db, "SELECT COUNT(*) FROM ProposalRationaleRevisions;"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM BacklogItems WHERE ItemId = 'b1' AND Title = 'Plan the plural';"));
        Assert.Equal(3, Scalar(db, "SELECT (SELECT COUNT(*) FROM BacklogLabels) + (SELECT COUNT(*) FROM BacklogOwnerLabels) + (SELECT COUNT(*) FROM BacklogLinks);"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM CorpusWordOpinions WHERE ReceiptId = 'r1' AND ProposalId = 'p-applied' AND Decision = 'approve';"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM ReviewMarks;"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM WordTypeDispositions WHERE Form = 'Maria';"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM Requests WHERE RequestId = 'req-1';"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM StoreRelocations WHERE NewFwDataPath = '/new/p.fwdata';"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM DefaultSelection WHERE SelectionName = 'sel';"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM PhonologyExampleSetRevisions WHERE ProposalId = 'p-open';"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM PhonologyExamples;"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM MotifStoreIdentity WHERE StoreId = 'store-id-from-the-old-store';"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM MotifMetadata WHERE SetupSkippedUtc = '2020-06-01' AND CurrentAssessmentId IS NULL;"));
        var notice = Assert.Single(notices.Notices);
        Assert.StartsWith("Motif store upgraded: kept 2 Proposals and 1 Receipts, and ", notice.Message, StringComparison.Ordinal);
        Assert.Contains("BacklogItems (1)", notice.Message, StringComparison.Ordinal);
        Assert.Contains("Baselines (1)", notice.Message, StringComparison.Ordinal);
        Assert.Contains("Jobs (1)", notice.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Store + ".rebuilding"));
    }

    [Fact]
    public void AProposalWhoseTrialIsGoneStillReadsAndHasNoTrial()
    {
        Create(Store, Project);
        OpenCurrent();

        using var database = MotifDatabase.OpenOwned(Store, Project, MotifSchema.CurrentSchema, new Version(1, 0));
        using var db = database.OpenConnection();
        Assert.Equal(0, Scalar(db, "SELECT COUNT(*) FROM Jobs WHERE Kind = 'trial';"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM Proposals WHERE ProposalId = 'p-open' AND Status = 'proposed';"));
    }

    [Fact]
    public void ASecondOpenDoesNothing()
    {
        Create(Store, Project);
        OpenCurrent();
        using var notices = StoreUpgradeNotices.Begin();

        OpenCurrent();

        Assert.Empty(notices.Notices);
        using var db = Open(Store);
        Assert.Equal(2, Scalar(db, "SELECT COUNT(*) FROM Proposals;"));
    }

    [Fact]
    public void AnInterruptedUpgradeLeavesTheOldStoreUsableAndTheNextOpenFinishesIt()
    {
        Create(Store, Project);
        StoreFiles.Quiesce(Store);
        var before = File.ReadAllBytes(Store);
        using (MotifSqliteStore.StepHook.Set(step => { if (step == "carried") throw new IOException("killed between build and swap"); }))
        { Assert.Throws<MotifStoreUpgradeFailedException>(OpenCurrent); }

        Assert.Equal(before, File.ReadAllBytes(Store));
        Assert.False(File.Exists(Store + ".rebuilding"));
        using (var old = Open(Store)) Assert.Equal(Schema, Scalar(old, "PRAGMA user_version;"));

        OpenCurrent();

        using var db = Open(Store);
        Assert.Equal(2, Scalar(db, "SELECT COUNT(*) FROM Proposals;"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM Receipts;"));
    }

    [Fact]
    public void ACrashAfterTheOldStoreWasRemovedIsFinishedByTheNextOpen()
    {
        Create(Store, Project);
        StoreFiles.Quiesce(Store);
        using (MotifSqliteStore.StepHook.Set(step => { if (step == "old-removed") throw new InvalidOperationException("crash"); }))
        { Assert.Throws<InvalidOperationException>(OpenCurrent); }
        Assert.False(File.Exists(Store));

        OpenCurrent();

        using var db = Open(Store);
        Assert.Equal(2, Scalar(db, "SELECT COUNT(*) FROM Proposals;"));
    }

    [Fact]
    public void ARemovedTableAndRemovedColumnsOfTheOldStoreAreGoneAfterTheOpen()
    {
        Create(Store, Project);
        using (var old = Open(Store))
        {
            Execute(old, """
                INSERT INTO Assessments (AssessmentId, SelectionName, SelectionWordsJson, SelectionSha256, GrammarSourceSha256, SavedUtc,
                    Assessor, Kind, ScopeJson, ScopeDigest, TokeniserName, TokeniserVersion, BaselineToken, CachePath, CacheDigest, SubjectKind)
                    VALUES ('a-old', 's', '[]', 'sha', 'g', '2020', 'pangloss', 'Coverage', '{}', 'd', 't', '1', '{}', '/cache', 'cd', 'words');
                INSERT INTO AssessedWords (AssessmentId, OrdinalIndex, Word, Outcome, ElapsedNs, Passes)
                    VALUES ('a-old', 0, 'kitabu', 'parsed', 12345, 3);
                INSERT INTO AssessmentObjectTimings (AssessmentId, Detail) VALUES ('a-old', X'0102');
                """);
            Assert.Equal(1, Scalar(old, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'AssessmentObjectTimings';"));
            Assert.Equal(2, Scalar(old, "SELECT COUNT(*) FROM pragma_table_info('AssessedWords') WHERE name IN ('ElapsedNs', 'Passes');"));
        }

        OpenCurrent();

        using var db = Open(Store);
        Assert.Equal(0, Scalar(db, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'AssessmentObjectTimings';"));
        Assert.Equal(0, Scalar(db, "SELECT COUNT(*) FROM pragma_table_info('AssessedWords') WHERE name IN ('ElapsedNs', 'Passes');"));
    }

    [Fact]
    public void AColumnTheOldStoreLacksTakesItsDefault()
    {
        Create(Store, Project, withoutDraftColumns: true);

        OpenCurrent();

        using var db = Open(Store);
        Assert.Equal(2, Scalar(db, "SELECT COUNT(*) FROM Proposals WHERE DraftName IS NULL AND DraftJson IS NULL AND Role IS NULL;"));
    }

    [Fact]
    public void AStoreWithoutProposalTablesKeepsNothingAndSaysSo()
    {
        using (var old = Open(Store))
        {
            Execute(old, $"PRAGMA application_id = {MotifSchema.ApplicationId}; PRAGMA user_version = 49; CREATE TABLE Jobs (Id INTEGER NOT NULL); INSERT INTO Jobs VALUES (1);" +
                "CREATE TABLE MotifMetadata (Id INTEGER PRIMARY KEY, FullFwDataPath TEXT NOT NULL, FieldWorksProjectIdentity TEXT NOT NULL, " +
                "MinimumWorkerVersion TEXT NOT NULL, CreatedUtc TEXT NOT NULL);" +
                "INSERT INTO MotifMetadata VALUES (1, $path, $identity, '0.1', '2020');".Replace("$path", "'" + Project.FullFwDataPath + "'").Replace("$identity", "'" + Project.FieldWorksProjectIdentity + "'"));
        }
        using var notices = StoreUpgradeNotices.Begin();

        OpenCurrent();

        using var db = Open(Store);
        Assert.Equal(MotifSchema.CurrentSchema, Scalar(db, "PRAGMA user_version;"));
        Assert.Equal(0, Scalar(db, "SELECT COUNT(*) FROM Proposals;"));
        Assert.StartsWith("Motif store upgraded: kept 0 Proposals and 0 Receipts;", Assert.Single(notices.Notices).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUpgradeNeedsNoPerSchemaStepOrFixture()
    {
        // Copying by column name means a schema bump changes nothing here.
        Assert.NotEqual(Schema, MotifSchema.CurrentSchema);
        Create(Store, Project);
        OpenCurrent();
        using var db = Open(Store);
        Assert.Equal(MotifSchema.CurrentSchema, Scalar(db, "PRAGMA user_version;"));
    }

    [Fact]
    public void EveryTableOfTheCurrentSchemaIsCarriedOrRecomputable()
    {
        MotifDatabase.OpenOwned(Store, Project, MotifSchema.CurrentSchema, new Version(1, 0)).Dispose();
        using var db = Open(Store);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';";
        var tables = new List<string>();
        using (var reader = command.ExecuteReader()) while (reader.Read()) tables.Add(reader.GetString(0));

        var classified = StoreCarry.Classified.ToList();
        Assert.Equal(classified.Count, classified.Distinct(StringComparer.Ordinal).Count());
        Assert.Empty(tables.Except(classified, StringComparer.Ordinal));
        Assert.Empty(classified.Except(tables, StringComparer.Ordinal));
        Assert.All(StoreCarry.Recomputable, pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value), pair.Key + " names nothing that rebuilds it"));
    }

    [Fact]
    public void ReadMarksAreCarried()
    {
        Create(Store, Project);
        using (var old = Open(Store))
            Execute(old, "INSERT INTO ReadOccurrences (TextId, ParagraphId, SegmentId, WordIndex, FingerprintJson) VALUES ('t1', 'p1', 's1', 2, '{}');");

        OpenCurrent();

        using var db = Open(Store);
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM ReadOccurrences WHERE TextId = 't1' AND WordIndex = 2 AND FingerprintJson = '{}';"));
    }

    [Fact]
    public void CoverageAndScreenHistoryIsCarried()
    {
        Create(Store, Project);
        using (var old = Open(Store))
            Execute(old, """
                INSERT INTO GrammarCoverageSegmentations (Id, Payload) VALUES ('seg', '{"inventory":1}');
                INSERT INTO GrammarCoverageMeasurements (StampId, Payload) VALUES ('stamp', '{"summary":1}');
                INSERT INTO GrammarCoverageNoAnalysisRank (StampId, NegativeWeight, WordformId, WritingSystemId, FormNfd)
                    VALUES ('stamp', -7, 'w1', 'qaa', 'mutu');
                INSERT INTO CorpusScreenSummaries (GrammarKind, GrammarDigest, CorpusDigest, Backend, ParserIdentity, BaselineDigest,
                    TakenUtc, SummaryJson) VALUES ('k', 'g', 'c', 'b', 'p', 'gone', '2026-01-01', '{"may":3}');
                """);

        OpenCurrent();

        using var db = Open(Store);
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM GrammarCoverageSegmentations WHERE Id = 'seg' AND Payload = '{\"inventory\":1}';"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM GrammarCoverageMeasurements m JOIN GrammarCoverageNoAnalysisRank r " +
            "USING (StampId) WHERE m.StampId = 'stamp' AND m.Payload = '{\"summary\":1}' AND r.NegativeWeight = -7 AND r.FormNfd = 'mutu';"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM CorpusScreenSummaries WHERE BaselineDigest = 'gone' AND SummaryJson = '{\"may\":3}';"));
    }

    [Fact]
    public void ALargeValueIsCarriedWithoutPassingThroughManagedMemory()
    {
        const int Size = 32 * 1024 * 1024;
        Create(Store, Project);
        using (var old = Open(Store))
            Execute(old, "UPDATE Receipts SET ReceiptJson = printf('%.*c', $size, 'x') WHERE ReceiptId = 'r1';", ("$size", Size));
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();

        OpenCurrent();

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - allocatedBefore, 0, Size / 2);
        using var db = Open(Store);
        Assert.Equal(Size, Scalar(db, "SELECT length(ReceiptJson) FROM Receipts WHERE ReceiptId = 'r1' AND ReceiptJson NOT GLOB '*[^x]*';"));
    }

    [Fact]
    public void AnUpgradeThatDoesNotFitOnTheDiskIsRefusedBeforeItStarts()
    {
        Create(Store, Project);
        StoreFiles.Quiesce(Store);
        var before = File.ReadAllBytes(Store);
        MotifStoreUpgradeFailedException refused;
        using (MotifSqliteStore.FreeSpaceHook.Set(() => 1024))
            refused = Assert.Throws<MotifStoreUpgradeFailedException>(OpenCurrent);

        Assert.Equal(MotifStoreUpgradeFailedException.SpaceStep, refused.Step);
        Assert.Contains("MB free", refused.Message, StringComparison.Ordinal);
        Assert.Contains("motif open", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(Store));
        Assert.False(File.Exists(Store + ".rebuilding"));
        Assert.Empty(CopyFolders());
    }

    [Fact]
    public void ATableIsDroppedOnlyAfterSomeoneDecidedWhetherAPersonWritesIt()
    {
        // Listing a table here is that decision; a person's writing is otherwise deleted by the next schema change.
        string[] motifMakesThem =
        [
            "IndexedCorpusGenerations", "IndexedCorpusHeads", "IndexedCorpusShards", "IndexedCorpusDocuments", "IndexedCorpusForms",
            "IndexedCorpusOccurrences", "IndexedCorpusShardWeights", "IndexedCorpusWeights",
            "SourceIndexState", "SourcePassages", "SourceWordforms", "SourceWordPlaces",
            "ParserRefusals",
            "AssessmentInvocations", "Assessments", "AssessmentWordPayloads", "ResultLayers", "Morphs", "Judgements", "WordResults", "AssessmentPins", "BeforeAssessmentBinding", "PhonologyAssessmentBindings", "PhonologyAssessmentRows",
            "PhonologyAssessmentDependencies", "GrammarChecks", "PendingChangeFits", "Reports",
            "Baselines", "BaselineSummaries", "BaselineTextWords", "BaselineTextWordforms", "BaselineTextReadIndex",
            "ProgressState", "ProgressTexts", "RetainedInvocations", "RetainedInvocationMembers",
            "query_snapshot", "query_forms", "query_stems", "query_uses", "query_objects",
        ];
        // These hold Trial declarations; the upgrade notes them on open Proposals.
        string[] holdWhatAPersonDeclared =
            ["Jobs", "JobPayloads", "ReviewReports", "ReviewReportCases", "ReviewReportMemberships", "ReviewReportEvents"];

        Assert.Equal(motifMakesThem.Concat(holdWhatAPersonDeclared).Order(StringComparer.Ordinal),
            StoreCarry.Recomputable.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ANewRequiredColumnWithoutADefaultOnACarriedTableIsCaughtHereNotInAnUpgrade()
    {
        Create(Store, Project);
        using var old = Open(Store);
        MotifDatabase.OpenOwned(Path.Combine(_root, "fresh.motif.db"), Project, MotifSchema.CurrentSchema, new Version(1, 0)).Dispose();
        using var fresh = Open(Path.Combine(_root, "fresh.motif.db"));
        var missing = new List<string>();
        foreach (var table in StoreCarry.Carried)
        {
            var oldColumns = Names(old, table);
            if (oldColumns.Count == 0) continue;
            foreach (var column in Required(fresh, table).Where(column => !oldColumns.Contains(column)))
                missing.Add(table + "." + column);
        }
        Assert.Empty(missing);
    }

    [Fact]
    public void AColumnOnlyTheOldStoreHasRefusesTheUpgradeWhenItHoldsAValue()
    {
        Create(Store, Project);
        using (var old = Open(Store))
            Execute(old, "ALTER TABLE BacklogItems ADD COLUMN Legacy TEXT; UPDATE BacklogItems SET Legacy = 'keep me';");
        var before = File.ReadAllBytes(Store);

        var refused = Assert.Throws<MotifStoreUpgradeFailedException>(OpenCurrent);

        Assert.Contains("BacklogItems", refused.ToString(), StringComparison.Ordinal);
        Assert.Contains("Legacy", refused.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(Store));
    }

    [Fact]
    public void AColumnOnlyTheOldStoreHasIsDroppedWhenItIsEmpty()
    {
        Create(Store, Project);
        using (var old = Open(Store)) Execute(old, "ALTER TABLE BacklogItems ADD COLUMN Legacy TEXT;");

        OpenCurrent();

        using var db = Open(Store);
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM BacklogItems WHERE ItemId = 'b1';"));
    }

    [Fact]
    public void ACrashAfterTheMainFileWasRemovedButBeforeItsLogFinishesWithTheLogRowsCarried()
    {
        Create(Store, Project);
        using (var old = Open(Store))
        {
            Execute(old, "PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0;");
            Execute(old, "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status, AnchorJson) VALUES ('p-wal', 'sha256:c', 'proposed', 'computed');");
            Assert.True(new FileInfo(Store + "-wal").Length > 0);
            var copy = Path.Combine(_root, "crash.motif.db");
            File.Copy(Store, copy);
            File.Copy(Store + "-wal", copy + "-wal");
            using (MotifSqliteStore.StepHook.Set(step => { if (step == "main-removed") throw new InvalidOperationException("crash"); }))
            { Assert.Throws<InvalidOperationException>(() => MotifDatabase.OpenOwned(copy, Project, MotifSchema.CurrentSchema, new Version(1, 0))); }
            Assert.False(File.Exists(copy));

            using var database = MotifDatabase.OpenOwned(copy, Project, MotifSchema.CurrentSchema, new Version(1, 0));
            using var db = database.OpenConnection();
            Assert.Equal(3, Scalar(db, "SELECT COUNT(*) FROM Proposals;"));
            Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM Proposals WHERE ProposalId = 'p-wal';"));
        }
    }

    private static List<string> Names(SqliteConnection db, string table)
    {
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT name FROM pragma_table_info('{table}');";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    private static List<string> Required(SqliteConnection db, string table)
    {
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT name FROM pragma_table_info('{table}') WHERE \"notnull\" = 1 AND dflt_value IS NULL AND pk = 0;";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    [Fact]
    public void ARowThatCannotBeCarriedRefusesTheUpgradeAndLeavesTheOldStoreUntouched()
    {
        Create(Store, Project);
        using (var old = Open(Store))
            Execute(old, "DROP INDEX IX_Proposals_DraftName; DROP INDEX IX_Proposals_OpenRole; " +
                "UPDATE Proposals SET DraftName = 'my-draft', Role = NULL WHERE ProposalId = 'p-applied';");
        var before = File.ReadAllBytes(Store);

        var refused = Assert.Throws<MotifStoreUpgradeFailedException>(OpenCurrent);

        Assert.Contains("Proposals", refused.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(Store));
        Assert.False(File.Exists(Store + ".rebuilding"));
    }

    [Fact]
    public void ARowPointingAtAMissingParentRefusesTheUpgradeAndNamesTheTable()
    {
        Create(Store, Project);
        using (var old = Open(Store))
            Execute(old, "PRAGMA foreign_keys = OFF; INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc) VALUES ('r9', 'p-missing', 'd', '{}', '2020');");
        var before = File.ReadAllBytes(Store);

        var refused = Assert.Throws<MotifStoreUpgradeFailedException>(OpenCurrent);

        Assert.Contains("Receipts", refused.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(Store));
    }

    [Fact]
    public void ANewerStoreIsRefusedAndLeftAlone()
    {
        Create(Store, Project);
        using (var old = Open(Store)) Execute(old, $"PRAGMA user_version = {MotifSchema.CurrentSchema + 1};");
        var before = File.ReadAllBytes(Store);

        var refused = Assert.Throws<MotifStoreVersionException>(OpenCurrent);

        Assert.True(refused.Newer);
        Assert.Equal(before, File.ReadAllBytes(Store));
    }

    [Fact]
    public void ACorruptStoreIsNotReplaced()
    {
        File.WriteAllBytes(Store, [.. "not a database at all, just text that is long enough to look like a file"u8.ToArray()]);
        var before = File.ReadAllBytes(Store);

        Assert.ThrowsAny<Exception>(OpenCurrent);

        Assert.Equal(before, File.ReadAllBytes(Store));
        Assert.False(File.Exists(Store + ".rebuilding"));
    }

    [Fact]
    public void RowsStillInTheWriteAheadLogOfTheOldStoreAreCarried()
    {
        Create(Store, Project);
        var copy = Path.Combine(_root, "copy.motif.db");
        using (var old = Open(Store))
        {
            Execute(old, "PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0;");
            Execute(old, "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status, AnchorJson) VALUES ('p-wal', 'sha256:c', 'proposed', 'computed');");
            Assert.True(new FileInfo(Store + "-wal").Length > 0);
            File.Copy(Store, copy);
            File.Copy(Store + "-wal", copy + "-wal");
        }
        using var database = MotifDatabase.OpenOwned(copy, Project, MotifSchema.CurrentSchema, new Version(1, 0));
        using var db = database.OpenConnection();
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM Proposals WHERE ProposalId = 'p-wal';"));
        Assert.Equal(3, Scalar(db, "SELECT COUNT(*) FROM Proposals;"));
    }

    [Fact]
    public async Task TwoOpensAtOnceUpgradeOnceAndBothSeeTheCarriedRows()
    {
        Create(Store, Project);
        var counts = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            using var database = MotifDatabase.OpenOwned(Store, Project, MotifSchema.CurrentSchema, new Version(1, 0));
            using var db = database.OpenConnection();
            return Scalar(db, "SELECT COUNT(*) FROM Proposals;");
        })));

        Assert.Equal([2L, 2L], counts);
        Assert.False(File.Exists(Store + ".rebuilding"));
    }

    [Fact]
    public async Task TwoSeparateProcessesOpeningAtOnceUpgradeOnceAndBothSeeTheCarriedRows()
    {
        Create(Store, Project);
        StoreFiles.Quiesce(Store);
        var helper = BuildOutput.TestHelper;
        Assert.True(File.Exists(helper), "The test helper was not built beside the tests: " + helper);
        var readyFiles = Enumerable.Range(0, 2).Select(index => Path.Combine(_root, $"ready-{index}")).ToArray();
        var resultFiles = Enumerable.Range(0, 2).Select(index => Path.Combine(_root, $"result-{index}")).ToArray();
        var goFile = Path.Combine(_root, "go");
        var barrierTimeout = TimeSpan.FromMinutes(2);
        var helperTimeoutSeconds = ((int)Math.Ceiling(Wait.Scaled(barrierTimeout).TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        var children = new List<TestChild>(2);
        try
        {
            for (var index = 0; index < 2; index++)
            {
                var start = new System.Diagnostics.ProcessStartInfo(helper)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                start.ArgumentList.Add("open-store");
                start.ArgumentList.Add(Store);
                start.ArgumentList.Add(Project.FullFwDataPath);
                start.ArgumentList.Add(Project.FieldWorksProjectIdentity);
                start.ArgumentList.Add(readyFiles[index]);
                start.ArgumentList.Add(goFile);
                start.ArgumentList.Add(resultFiles[index]);
                start.ArgumentList.Add(helperTimeoutSeconds);
                children.Add(TestChildren.Start(start));
            }
            await Wait.ForAsync(
                () => readyFiles.All(File.Exists) || children.Any(child => child.HasExited),
                barrierTimeout);
            if (children.Any(child => child.HasExited) || !readyFiles.All(File.Exists))
            {
                var details = new List<string>();
                for (var index = 0; index < children.Count; index++)
                {
                    var child = children[index];
                    if (child.HasExited)
                        details.Add($"child {index} exited early with code {child.ExitCode}: {await child.Error}");
                    else
                        details.Add($"child {index} ready={File.Exists(readyFiles[index])}");
                }
                Assert.Fail("Both store opener processes did not reach the barrier. " + string.Join("; ", details));
            }

            File.WriteAllText(goFile, string.Empty);

            var results = new List<(long Count, long Schema, int Upgraded)>();
            for (var index = 0; index < children.Count; index++)
            {
                var child = children[index];
                await Wait.Bound(child.Exited, $"store opener process {index} to exit", barrierTimeout);
                var output = File.Exists(resultFiles[index]) ? File.ReadAllText(resultFiles[index]).Trim() : string.Empty;
                var error = await child.Error;
                Assert.True(child.ExitCode == 0, $"child {index} exited with {child.ExitCode}. result='{output}' stderr='{error}'");
                var parts = output.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                Assert.True(parts.Length == 3, $"child {index} wrote unexpected result '{output}' (stderr: '{error}')");
                results.Add((
                    long.Parse(parts[0], CultureInfo.InvariantCulture),
                    long.Parse(parts[1], CultureInfo.InvariantCulture),
                    int.Parse(parts[2], CultureInfo.InvariantCulture)));
            }

            Assert.All(results, result =>
            {
                Assert.Equal(2L, result.Count);
                Assert.Equal(MotifSchema.CurrentSchema, result.Schema);
            });
            Assert.Equal(1, results.Sum(result => result.Upgraded));
            Assert.Single(CopyFolders());
            Assert.False(File.Exists(Store + ".rebuilding"));
            using var db = Open(Store);
            Assert.Equal(2L, Scalar(db, "SELECT COUNT(*) FROM Proposals;"));
            Assert.Equal(1L, Scalar(db, "SELECT COUNT(*) FROM Receipts;"));
            using var check = db.CreateCommand();
            check.CommandText = "PRAGMA integrity_check;";
            Assert.Equal("ok", (string?)check.ExecuteScalar());
        }
        finally
        {
            foreach (var child in children) child.Dispose();
        }
    }

    private static string Copies(string store) => Path.Combine(Path.GetDirectoryName(store)!, "project.motif-backups");

    private string[] CopyFolders() => Directory.Exists(Copies(Store)) ? Directory.GetDirectories(Copies(Store)) : [];

    private static long Jobs(string store)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        return Scalar(db, "SELECT COUNT(*) FROM Jobs WHERE JobId = 'j1';");
    }

    [Fact]
    public void TheOldStoreIsKeptAndRestoringItBringsBackARowOfADroppedTable()
    {
        Create(Store, Project);
        File.WriteAllText(Project.FullFwDataPath, "<languageproject />");
        using var notices = StoreUpgradeNotices.Begin();

        OpenCurrent();

        var notice = Assert.Single(notices.Notices);
        var folder = Assert.Single(CopyFolders());
        Assert.Equal(folder, notice.BackupDirectory);
        Assert.Contains(folder, notice.Message, StringComparison.Ordinal);
        Assert.StartsWith("pre-upgrade-schema" + Schema + "-", Path.GetFileName(folder), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(folder, "motif-backup.json")));
        Assert.Equal(1, Jobs(Path.Combine(folder, "store.sqlite")));
        using (var db = Open(Store)) Assert.Equal(0, Scalar(db, "SELECT COUNT(*) FROM Jobs;"));
        StoreFiles.Quiesce(Store);

        var restored = StoreBackupCommand.Restore(new StoreRestoreRequest(Project.FullFwDataPath, folder));

        Assert.True(restored.Succeeded, restored.Refusal?.Message);
        Assert.Equal(1, Jobs(Store));
        using var again = Open(Store);
        Assert.Equal(Schema, Scalar(again, "PRAGMA user_version;"));
    }

    [Theory]
    [InlineData("carried")]
    [InlineData("main-removed")]
    [InlineData("old-removed")]
    public void ACrashAtAnyStepLeavesTheOldStoreOrTheNewStoreWithTheCopy(string step)
    {
        Create(Store, Project);
        using (MotifSqliteStore.StepHook.Set(name => { if (name == step) throw new InvalidOperationException("crash"); }))
        { Assert.Throws<InvalidOperationException>(OpenCurrent); }

        var oldStillThere = File.Exists(Store);
        var newWithCopy = File.Exists(Store + ".rebuilding") && CopyFolders().Length == 1;
        Assert.True(oldStillThere ^ newWithCopy, "neither the old store nor the new one with its copy was left");

        OpenCurrent();

        using var db = Open(Store);
        Assert.Equal(MotifSchema.CurrentSchema, Scalar(db, "PRAGMA user_version;"));
        Assert.Equal(2, Scalar(db, "SELECT COUNT(*) FROM Proposals;"));
        var folder = Assert.Single(CopyFolders());
        Assert.Equal(1, Jobs(Path.Combine(folder, "store.sqlite")));
        Assert.True(File.Exists(Path.Combine(folder, "motif-backup.json")));
    }

    private string OlderBackup(string name)
    {
        var folder = Path.Combine(Copies(Store), name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "motif-backup.json"), "{\"schemaVersion\":70}");
        return folder;
    }

    [Fact]
    public void ACrashRightAfterTheMoveGetsItsReceiptOnTheNextOpenEvenWithAHigherSchemaFolderThatHasOne()
    {
        Create(Store, Project);
        var higher = OlderBackup("pre-upgrade-schema95-20250101T000000000Z");
        using (MotifSqliteStore.StepHook.Set(name => { if (name == "main-removed") throw new InvalidOperationException("crash"); }))
        { Assert.Throws<InvalidOperationException>(OpenCurrent); }
        var moved = Assert.Single(CopyFolders(), folder => folder != higher);
        var receipt = Path.Combine(moved, "motif-backup.json");
        File.Delete(receipt);

        OpenCurrent();

        Assert.True(File.Exists(receipt));
    }

    [Fact]
    public void AnUpgradeKeepsTheOlderBackupAndNeverTouchesAPreRestoreFolder()
    {
        Create(Store, Project);
        var older = new[] { "pre-upgrade-schema70-20260101T000000000Z" }.Select(OlderBackup).ToArray();
        var manual = OlderBackup("pre-restore-20250101T000000000Z");

        OpenCurrent();

        var kept = CopyFolders();
        Assert.Equal(3, kept.Length);
        Assert.All(older, folder => Assert.Contains(folder, kept));
        Assert.Contains(manual, kept);
    }

    [Fact]
    public void TheOldestBackupGoesOnlyAfterTheNewStoreWasOpenedAndRead()
    {
        Create(Store, Project);
        var older = new[] { "pre-upgrade-schema70-20260101T000000000Z", "pre-upgrade-schema70-20260102T000000000Z" }
            .Select(OlderBackup).ToArray();
        var seenAtRebuilt = -1;
        using (MotifSqliteStore.StepHook.Set(name => { if (name == "rebuilt") seenAtRebuilt = CopyFolders().Length; }))
        { OpenCurrent(); }

        Assert.Equal(3, seenAtRebuilt);
        Assert.Equal(2, CopyFolders().Length);
        Assert.False(Directory.Exists(older[0]));
    }

    [Fact]
    public void TheProjectsRetentionSettingDecidesHowManyOlderBackupsStay()
    {
        Create(Store, Project);
        File.WriteAllText(Path.ChangeExtension(Project.FullFwDataPath, ".motif.toml"), "[retention]\nbackups = 4\n");
        var older = new[] { "pre-upgrade-schema70-20260101T000000000Z", "pre-upgrade-schema70-20260102T000000000Z",
            "pre-upgrade-schema70-20260103T000000000Z" }.Select(OlderBackup).ToArray();

        OpenCurrent();

        var kept = CopyFolders();
        Assert.Equal(4, kept.Length);
        Assert.All(older, folder => Assert.Contains(folder, kept));
    }

    [Fact]
    public void AMalformedRetentionFileKeepsEveryBackupInsteadOfFallingBackToTheDefault()
    {
        Create(Store, Project);
        File.WriteAllText(Path.ChangeExtension(Project.FullFwDataPath, ".motif.toml"), "[retention]\nbackups = zero\n");
        var older = new[] { "pre-upgrade-schema70-20260101T000000000Z", "pre-upgrade-schema70-20260102T000000000Z",
            "pre-upgrade-schema70-20260103T000000000Z" }.Select(OlderBackup).ToArray();

        OpenCurrent();

        var kept = CopyFolders();
        Assert.Equal(4, kept.Length);
        Assert.All(older, folder => Assert.Contains(folder, kept));
    }

    [Fact]
    public void ARefusedSecondUpgradeLeavesEveryBackupAndASuccessfulOneAddsToThem()
    {
        Create(Store, Project);
        OpenCurrent();
        var first = Assert.Single(CopyFolders());
        StoreFiles.Quiesce(Store);
        using (var db = Open(Store)) Execute(db, $"PRAGMA user_version = {MotifSchema.CurrentSchema - 1};");
        StoreFiles.Quiesce(Store);
        using (MotifSqliteStore.StepHook.Set(name => { if (name == "carried") throw new IOException("injected"); }))
        { Assert.Throws<MotifStoreUpgradeFailedException>(OpenCurrent); }
        Assert.Equal([first], CopyFolders());

        OpenCurrent();

        Assert.Equal(2, CopyFolders().Length);
        Assert.Contains(first, CopyFolders());
    }

    [Fact]
    public void RestoringTwiceFromOneBackupWorksAndTheNextUpgradeKeepsIt()
    {
        Create(Store, Project);
        File.WriteAllText(Project.FullFwDataPath, "<languageproject />");
        File.WriteAllText(Project.FullFwDataPath,
            $"<languageproject>\n<rt class=\"LangProject\" guid=\"{Guid.NewGuid()}\">\n</rt>\n</languageproject>");
        OpenCurrent();
        var folder = Assert.Single(CopyFolders());
        StoreFiles.Quiesce(Store);

        for (var n = 0; n < 2; n++)
        {
            var restored = StoreBackupCommand.Restore(new StoreRestoreRequest(Project.FullFwDataPath, folder));
            Assert.True(restored.Succeeded, restored.Refusal?.Message);
            Assert.Equal(1, Jobs(Store));
        }
        OpenCurrent();

        Assert.True(File.Exists(Path.Combine(folder, "store.sqlite")));
        Assert.Contains(folder, CopyFolders());
    }

    [Fact]
    public void AReceiptLessFolderGetsItsReceiptOnAnyLaterOpenNotOnlyTheFirst()
    {
        Create(Store, Project);
        OpenCurrent();
        var folder = Assert.Single(CopyFolders());
        var receipt = Path.Combine(folder, "motif-backup.json");
        StoreFiles.Quiesce(Store);
        File.Delete(receipt);

        OpenCurrent();

        Assert.True(File.Exists(receipt));
    }

    [Fact]
    public void AReopenThatFailsAfterTheRebuildNamesTheKeptStoreAndPrunesNothing()
    {
        Create(Store, Project);
        var older = new[] { "pre-upgrade-schema70-20260101T000000000Z", "pre-upgrade-schema70-20260102T000000000Z",
            "pre-upgrade-schema70-20260103T000000000Z" }.Select(OlderBackup).ToArray();
        MotifStoreUpgradeFailedException failure;
        using (MotifSqliteStore.StepHook.Set(name => { if (name == "opened") throw new IOException("injected"); }))
            failure = Assert.Throws<MotifStoreUpgradeFailedException>(OpenCurrent);

        var moved = Assert.Single(CopyFolders(), folder => !older.Contains(folder));
        Assert.Equal(4, CopyFolders().Length);
        Assert.Equal(moved, failure.Backup?.Directory);
        Assert.Contains(moved, failure.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(moved, "store.sqlite")));
        Assert.True(File.Exists(Path.Combine(moved, "motif-backup.json")));
    }

    [Fact]
    public void AnUpgradeThatCannotKeepTheOldStoreIsRefusedAndLeavesItAsItWas()
    {
        Create(Store, Project);
        File.WriteAllText(Copies(Store), "a file where the copy's folder must go");
        var before = File.ReadAllBytes(Store);

        Assert.Throws<MotifStoreUpgradeFailedException>(OpenCurrent);

        Assert.Equal(before, File.ReadAllBytes(Store));
        Assert.False(File.Exists(Store + ".rebuilding"));
    }
}
