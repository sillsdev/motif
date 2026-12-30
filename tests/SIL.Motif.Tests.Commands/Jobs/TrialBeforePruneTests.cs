using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>A Trial measures its Before side once per writing-system partition; a later partition's prune must not delete an earlier one's.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class TrialBeforePruneTests : IClassFixture<TrialBeforePruneTests.SharedFixture>
{
    public sealed class SharedFixture : IDisposable
    {
        private readonly WalkthroughProject _source;
        private readonly string _root;
        private readonly string _parserDir;
        private readonly string _workDir;
        private readonly string _baselineSnapshotDir;
        private readonly string _beforeFirstSnapshotDir;
        private readonly string _fwDataFileName;
        private bool _baselineBuilt;
        private IReadOnlyList<string>? _beforeFirstIds;

        public SharedFixture(PristineProjectFixture pristine)
        {
            _source = new WalkthroughProject(pristine);
            _root = MachineScope.UniqueScratch("motif-trial-before-prune-shared-");
            try
            {
                Directory.CreateDirectory(_root);
                _parserDir = Path.Combine(_root, "parser");
                ParserPath = FakeParser.CopyRecordingInvocations(_parserDir);
                _workDir = Path.Combine(_root, "work");
                _baselineSnapshotDir = Path.Combine(_root, "baseline-snapshot");
                _beforeFirstSnapshotDir = Path.Combine(_root, "before-first-snapshot");
                _fwDataFileName = Path.GetFileName(_source.FwDataPath);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal SeededProject Seed => _source.Seed;
        internal string ParserPath { get; }
        private string WorkProjectDir => Path.Combine(_workDir, "project");
        private string WorkFwDataPath => Path.Combine(WorkProjectDir, _fwDataFileName);
        private string WorkManagedRoot => Path.Combine(_workDir, "managed");

        internal (string FwDataPath, string ManagedRoot) RestoreFreshProject()
        {
            ResetParserLogs();
            ResetTargetDirectory(_workDir);
            PristineProjectFixture.CopyFieldWorksProjectFiles(Path.GetDirectoryName(_source.FwDataPath)!, WorkProjectDir);
            Directory.CreateDirectory(WorkManagedRoot);
            return (WorkFwDataPath, WorkManagedRoot);
        }

        internal (string FwDataPath, string ManagedRoot) RestoreBaseline()
        {
            if (!_baselineBuilt)
            {
                BuildBaselineSnapshot();
                _baselineBuilt = true;
            }
            ResetParserLogs();
            RestoreDirectory(_baselineSnapshotDir, _workDir);
            return (WorkFwDataPath, WorkManagedRoot);
        }

        internal (string FwDataPath, string ManagedRoot, IReadOnlyList<string> FirstIds) RestoreBeforeFirst()
        {
            if (_beforeFirstIds is null)
            {
                var (fwDataPath, managedRoot) = RestoreBaseline();
                var assess = TrialBaselines.Assess(fwDataPath, [SeededProject.FirstForm], managedRoot, ParserPath,
                    CancellationToken.None, null, alsoProtect: []);
                Assert.True(assess.Succeeded, assess.Refusal?.Message);
                SnapshotDirectoryAtomic(_workDir, _beforeFirstSnapshotDir);
                _beforeFirstIds = assess.Value!.AssessmentIds.ToArray();
            }
            ResetParserLogs();
            RestoreDirectory(_beforeFirstSnapshotDir, _workDir);
            return (WorkFwDataPath, WorkManagedRoot, _beforeFirstIds);
        }

        private void BuildBaselineSnapshot()
        {
            ResetTargetDirectory(_workDir);
            PristineProjectFixture.CopyFieldWorksProjectFiles(Path.GetDirectoryName(_source.FwDataPath)!, WorkProjectDir);
            Directory.CreateDirectory(WorkManagedRoot);
            var request = new EnqueueTrialRequest(WorkFwDataPath, "1.0", "proposal/init", Words: [SeededProject.FirstForm]);
            Assert.True(TrialBaselines.EnsureCurrentBaseline(request, WorkManagedRoot).Succeeded);
            SnapshotDirectoryAtomic(_workDir, _baselineSnapshotDir);
        }

        private void ResetParserLogs()
        {
            foreach (var name in new[] { "_pangloss-invocations.log", "_pangloss-stored-analyses.log" })
            {
                var path = Path.Combine(_parserDir, name);
                if (File.Exists(path)) File.Delete(path);
            }
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string targetDir)
        {
            QuiesceAndCheckpoint(sourceDir);
            var stagingDir = targetDir + ".staging";
            ResetTargetDirectory(stagingDir);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                ResetTargetDirectory(targetDir);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static void RestoreDirectory(string snapshotDir, string targetDir)
        {
            ResetTargetDirectory(targetDir);
            CopyDirectory(snapshotDir, targetDir);
        }

        private static void ResetTargetDirectory(string targetDir)
        {
            var stores = CollectMotifStores(targetDir);
            QuiesceAllDatabases(targetDir);
            if (Directory.Exists(targetDir))
                Directory.Delete(targetDir, recursive: true);
            foreach (var store in stores)
                StoreFiles.DeleteOrphanSidecars(store);
        }

        private static HashSet<string> CollectMotifStores(string root)
        {
            var stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!Directory.Exists(root)) return stores;
            foreach (var fwData in Directory.EnumerateFiles(root, "*.fwdata", SearchOption.AllDirectories))
                stores.Add(StorePathFor(fwData));
            foreach (var db in Directory.EnumerateFiles(root, "*.motif.db", SearchOption.AllDirectories))
                stores.Add(db);
            foreach (var db in Directory.EnumerateFiles(root, "motif.db", SearchOption.AllDirectories))
                stores.Add(db);
            return stores;
        }

        private static void QuiesceAndCheckpoint(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var db in Directory.EnumerateFiles(root, "*.motif.db", SearchOption.AllDirectories))
            {
                StoreFiles.Quiesce(db);
                if (File.Exists(db)) MotifDatabase.CheckpointHeldExclusively(db);
                StoreFiles.Quiesce(db);
            }
            foreach (var db in Directory.EnumerateFiles(root, "motif.db", SearchOption.AllDirectories))
            {
                StoreFiles.Quiesce(db);
                if (File.Exists(db)) CheckpointMachineDb(db);
                StoreFiles.Quiesce(db);
            }
        }

        private static void CheckpointMachineDb(string path)
        {
            var fullPath = MachineScope.FullPath(path);
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = fullPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = 30,
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            using var reader = command.ExecuteReader();
            if (reader.Read() && (reader.GetInt64(0) != 0 || reader.GetInt64(1) > 0))
                throw new IOException("The machine store's write-ahead log could not be fully checkpointed.");
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith("-shm", StringComparison.OrdinalIgnoreCase))
                    continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
                File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(file));
            }
        }

        private static void QuiesceAllDatabases(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var db in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                {
                    try { StoreFiles.Quiesce(db); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            if (_root is not null)
            {
                QuiesceAllDatabases(_root);
                TryDeleteDirectory(_root);
            }
            _source.Dispose();
        }
    }

    private readonly SharedFixture _shared;
    private readonly string _parser;
    private string _fwDataPath = "";
    private string _managedRoot = "";

    public TrialBeforePruneTests(SharedFixture shared)
    {
        _shared = shared;
        _parser = shared.ParserPath;
    }

    private void UseFreshProject() => (_fwDataPath, _managedRoot) = _shared.RestoreFreshProject();

    private void UseBaseline() => (_fwDataPath, _managedRoot) = _shared.RestoreBaseline();

    private IReadOnlyList<string> UseBeforeFirst()
    {
        IReadOnlyList<string> first;
        (_fwDataPath, _managedRoot, first) = _shared.RestoreBeforeFirst();
        return first;
    }

    [Fact]
    public void ALaterPartitionsPruneOverTheCountCapKeepsTheEarlierPartitionsBeforeAssessments()
    {
        var first = UseBeforeFirst();
        SeedNewerStandalone(first, 22);
        var second = Before(SeededProject.SecondForm, first);

        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var repository = new AssessmentRepository(database);
        Assert.All(first, id => Assert.NotNull(repository.GetHeader(id)));
        Assert.All(second, id => Assert.NotNull(repository.GetHeader(id)));
    }

    [Fact]
    public void WithoutTheEarlierIdsTheCountCapPruneDeletesThem()
    {
        var first = UseBeforeFirst();
        SeedNewerStandalone(first, 22);
        Before(SeededProject.SecondForm, []);

        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        Assert.All(first, id => Assert.Null(new AssessmentRepository(database).GetHeader(id)));
    }

    // Newer standalone Assessments of each reference's kind push the references past the cap.
    private void SeedNewerStandalone(IReadOnlyList<string> referenceIds, int count)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var kinds = new SortedSet<string>(StringComparer.Ordinal);
        var saved = DateTimeOffset.MinValue;
        using (var connection = database.OpenConnection())
            foreach (var id in referenceIds)
            {
                using var read = connection.CreateCommand();
                read.CommandText = "SELECT Kind, SavedUtc FROM Assessments WHERE AssessmentId = $id;";
                read.Parameters.AddWithValue("$id", id);
                using var reader = read.ExecuteReader();
                Assert.True(reader.Read());
                kinds.Add(reader.GetString(0));
                var when = DateTimeOffset.Parse(reader.GetString(1), System.Globalization.CultureInfo.InvariantCulture);
                if (when > saved) saved = when;
            }
        var repository = new AssessmentRepository(database);
        foreach (var kind in kinds)
            for (var i = 0; i < count; i++)
                repository.Record(new NewAssessmentRecord($"seeded-{kind}-{i:D2}", null, null, "pangloss", kind, "{}", "scope",
                    new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"), "{}", "outcome",
                    "semantic", "grammar", "model", "pipeline", 0,
                    new AssessmentRecordMaterial.Words([new AssessedWord("seeded" + i, "analysed", [])]),
                    saved.AddMilliseconds(i + 1).ToString("O")));
    }

    [Fact]
    public void ABusySecondPartitionRetriesWithTheFirstPartitionsAssessmentsStillProtectedAndKept()
    {
        UseBaseline();
        var created = ProposalCommands.New(new NewDraftRequest(_fwDataPath, "1.0", "busy-prune", null), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var edited = ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, "1.0", "busy-prune",
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(_shared.Seed.FirstSenseId).Value, "en", "changed gloss"), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        var request = new EnqueueTrialRequest(_fwDataPath, "1.0", created.Value!.ProposalId,
            Words: [SeededProject.FirstForm, SeededProject.SecondForm]);
        Assert.True(TrialBaselines.EnsureCurrentBaseline(request, _managedRoot).Succeeded);
        var seen = new List<string[]>();
        var firstIds = new List<string>();
        using var backoff = Contention.OverrideBackoff(Contention.Budgets.TrialBeforeAssessName, TimeSpan.FromMilliseconds(10));
        TrialBaselines.PartitionsForTests.Value =
        [
            new ReviewParsePartition("one", [SeededProject.FirstForm], []),
            new ReviewParsePartition("two", [SeededProject.SecondForm], []),
        ];
        try
        {
            var queued = TrialBaselines.EnqueueWithBaseline(request, (words, limits, writingSystem, onPartial, earlier, _) =>
            {
                seen.Add(earlier.ToArray());
                if (seen.Count == 2) throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5);
                var assess = TrialBaselines.Assess(_fwDataPath, words, _managedRoot, _parser,
                    CancellationToken.None, limits, writingSystemId: null, onPartial: onPartial, alsoProtect: earlier);
                if (assess.Succeeded && seen.Count == 1) firstIds.AddRange(assess.Value!.AssessmentIds);
                return assess;
            });

            Assert.True(queued.Succeeded, queued.Refusal?.Message);
            Assert.Equal(3, seen.Count);
            Assert.NotEmpty(firstIds);
            Assert.Equal(firstIds, seen[1]);
            Assert.Equal(firstIds, seen[2]);
            using var database = ProjectMotifDatabase.Open(_fwDataPath);
            Assert.All(firstIds, id => Assert.NotNull(new AssessmentRepository(database).GetHeader(id)));
        }
        finally
        {
            TrialBaselines.PartitionsForTests.Value = null;
        }
    }

    [Fact]
    public void TheTrialsPartitionLoopHandsEachPartitionTheIdsMeasuredBeforeIt()
    {
        UseBaseline();
        var created = ProposalCommands.New(new NewDraftRequest(_fwDataPath, "1.0", "prune", null), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var edited = ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, "1.0", "prune",
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(_shared.Seed.FirstSenseId).Value, "en", "changed gloss"), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        var request = new EnqueueTrialRequest(_fwDataPath, "1.0", created.Value!.ProposalId,
            Words: [SeededProject.FirstForm, SeededProject.SecondForm]);
        Assert.True(TrialBaselines.EnsureCurrentBaseline(request, _managedRoot).Succeeded);
        var seen = new List<string[]>();
        var measured = new List<string>();
        TrialBaselines.PartitionsForTests.Value =
        [
            new ReviewParsePartition("one", [SeededProject.FirstForm], []),
            new ReviewParsePartition("two", [SeededProject.SecondForm], []),
        ];
        try
        {
            var queued = TrialBaselines.EnqueueWithBaseline(request, (words, limits, writingSystem, onPartial, earlier, _) =>
            {
                seen.Add(earlier.ToArray());
                var assess = TrialBaselines.Assess(_fwDataPath, words, _managedRoot, _parser,
                    CancellationToken.None, limits, writingSystemId: null, onPartial: onPartial, alsoProtect: earlier);
                if (assess.Succeeded) measured.AddRange(assess.Value!.AssessmentIds);
                return assess;
            });

            Assert.True(queued.Succeeded, queued.Refusal?.Message);
            Assert.Equal(2, seen.Count);
            Assert.Empty(seen[0]);
            Assert.NotEmpty(seen[1]);
            Assert.All(seen[1], id => Assert.Contains(id, measured));
        }
        finally
        {
            TrialBaselines.PartitionsForTests.Value = null;
        }
    }

    [Fact]
    public void InterruptedBeforeCountsOnlyTheBatchTheParserReceived()
    {
        UseBaseline();
        const string observed = "observed";
        const string dispatchedOnly = "dispatched";
        const string neverDispatched = "undispatched";
        var proposal = ProposalCommands.New(new NewDraftRequest(_fwDataPath, "1.0", "before-dispatch", null), TestActors.Person);
        Assert.True(proposal.Succeeded, proposal.Refusal?.Message);
        var request = new EnqueueTrialRequest(_fwDataPath, "1.0", proposal.Value!.ProposalId,
            Words: [observed, dispatchedOnly, neverDispatched]);
        Assert.True(TrialBaselines.EnsureCurrentBaseline(request, _managedRoot).Succeeded);
        var job = TrialBaselines.EnqueueWithBaseline(request, (_, _, _, onPartial, _, onDispatched) =>
        {
            onDispatched([observed, dispatchedOnly], "sha256:" + new string('a', 64));
            onPartial([new("pangloss.parse-analysis", 0, observed, 0, false, false, false, [], [])]);
            return SIL.Motif.Contract.Commands.CommandOutcome<SIL.Motif.Contract.Responses.AssessCommandResponse>.Refused(
                new(SIL.Motif.Contract.Commands.RefusalCodes.AssessmentStoppedByBudget,
                    SIL.Motif.Contract.Responses.FailureReason.StoppedByBudget, "Stopped"));
        });
        Assert.True(job.Succeeded, job.Refusal?.Message);
        using var db = ProjectMotifDatabase.Open(_fwDataPath);
        var reportInfo = new SIL.Motif.Worker.Store.ReviewReportRepository(db).ReadLatestForTrial(job.Value!.JobId);
        Assert.NotNull(reportInfo);
        var manifest = new SIL.Motif.Worker.Store.ReviewReportRepository(db).ReadManifest(
            new SIL.Motif.Contract.Review.ReviewReportId(reportInfo!.Value.ReportId))!;
        Assert.Equal(2, manifest.Provenance!.BeforeDispatchedCount);
        Assert.Equal(1, manifest.Provenance.BeforeFinishedCount);
        var reader = SIL.Motif.Commands.Review.TrialWitnessReader.TryOpen(db, job.Value.JobId,
            reportInfo.Value.ReportId, reportInfo.Value.ManifestDigest);
        Assert.NotNull(reader);
        var rows = reader!.ReadPage(0, 200).Words.ToDictionary(
            row => row.SubmittedForm,
            row => row.ExpandedForms[0].Before);
        Assert.True(rows[observed].Complete);
        Assert.True(rows[dispatchedOnly].Dispatched);
        Assert.False(rows[dispatchedOnly].Complete);
        Assert.False(rows[neverDispatched].Dispatched);
    }

    private string Refusal(IReadOnlyList<string> ids) =>
        TrialBaselines.EnqueueWithBaseline(new EnqueueTrialRequest(_fwDataPath, "1.0", "proposal/x",
            Words: [SeededProject.FirstForm], BaselineAssessmentIds: ids.ToArray()),
            (_, _, _, _, _, _) => throw new InvalidOperationException("must not assess")).Refusal?.Code ?? "";

    private void SetStoredToken(Func<SIL.Motif.Contract.Baselines.BaselineToken?, string> token)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var current = new SIL.Motif.Worker.Baselines.BaselineRepository(database)
            .GetCurrentEvidence(SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(new SIL.Motif.Contract.Projects.ProjectLocator(Path.GetFullPath(_fwDataPath), Path.GetFileNameWithoutExtension(_fwDataPath))))?.Baseline.Token;
        using var connection = database.OpenConnection();
        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE Assessments SET BaselineToken = $token";
        update.Parameters.AddWithValue("$token", token(current));
        Assert.True(update.ExecuteNonQuery() > 0);
    }

    private static string Json(SIL.Motif.Contract.Baselines.BaselineToken token) =>
        System.Text.Json.JsonSerializer.Serialize(token, SIL.Motif.Contract.MotifJson.CreateOptions());

    [Fact]
    public void SuppliedAssessmentsFromARecapturedBaselineWithTheSameSemanticsAreAccepted()
    {
        var ids = UseBeforeFirst();
        SetStoredToken(token => Json(new(token!.ProjectIdentity, token.SemanticSnapshotDigest, token.ProjectionVersion,
            "2030-01-01T00:00:00Z", "sha256:" + new string('b', 64))));
        Assert.NotEqual(SIL.Motif.Contract.Commands.RefusalCodes.JobBaselineAssessmentMismatch, Refusal(ids));
    }

    [Fact]
    public void SuppliedAssessmentsMeasuredOnADifferentGrammarRefuseTheTrial()
    {
        var ids = UseBeforeFirst();
        SetStoredToken(token => Json(new(token!.ProjectIdentity, "sha256:" + new string('c', 64), token.ProjectionVersion,
            token.CapturedUtc, token.BundleDigest)));
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.JobBaselineAssessmentMismatch, Refusal(ids));
    }

    [Fact]
    public void SuppliedAssessmentsWithAnUnreadableTokenRefuseTheTrial()
    {
        var ids = UseBeforeFirst();
        SetStoredToken(_ => "other");
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.JobBaselineAssessmentMismatch, Refusal(ids));
    }

    [Fact]
    public void ABusyRetryResetsMeasuredAnySoAStoppedRetryWithNoWordsIsNotStarted()
    {
        UseBaseline();
        var proposal = ProposalCommands.New(new NewDraftRequest(_fwDataPath, "1.0", "retry-measured-reset", null), TestActors.Person);
        Assert.True(proposal.Succeeded, proposal.Refusal?.Message);
        var request = new EnqueueTrialRequest(_fwDataPath, "1.0", proposal.Value!.ProposalId,
            Words: [SeededProject.FirstForm]);
        Assert.True(TrialBaselines.EnsureCurrentBaseline(request, _managedRoot).Succeeded);
        using var backoff = Contention.OverrideBackoff(Contention.Budgets.TrialBeforeAssessName, TimeSpan.FromMilliseconds(10));
        var attempts = 0;

        var queued = TrialBaselines.EnqueueWithBaseline(request, (_, _, _, onPartial, _, _) =>
        {
            attempts++;
            if (attempts == 1)
            {
                onPartial([new("pangloss.parse-analysis", 0, SeededProject.FirstForm, 0, false, false, false, [], [])]);
                throw new SqliteException("database is locked", 5);
            }
            return SIL.Motif.Contract.Commands.CommandOutcome<SIL.Motif.Contract.Responses.AssessCommandResponse>.Refused(
                new(SIL.Motif.Contract.Commands.RefusalCodes.AssessmentStoppedByBudget,
                    SIL.Motif.Contract.Responses.FailureReason.StoppedByBudget, "Stopped",
                    new Dictionary<string, string> { ["wordsDone"] = "0" }));
        });

        Assert.Equal(2, attempts);
        Assert.False(queued.Succeeded);
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.AssessmentStoppedByBudget, queued.Refusal?.Code);
        Assert.StartsWith("Trial not started: no usable Baseline.", queued.Refusal?.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("none")]
    [InlineData("-1")]
    public void NonPositiveOrNonNumericWordsDoneDoesNotCountAsMeasured(string wordsDone)
    {
        UseBaseline();
        var proposal = ProposalCommands.New(new NewDraftRequest(_fwDataPath, "1.0", "bad-words-done", null), TestActors.Person);
        Assert.True(proposal.Succeeded, proposal.Refusal?.Message);
        var request = new EnqueueTrialRequest(_fwDataPath, "1.0", proposal.Value!.ProposalId,
            Words: [SeededProject.FirstForm]);
        Assert.True(TrialBaselines.EnsureCurrentBaseline(request, _managedRoot).Succeeded);

        var queued = TrialBaselines.EnqueueWithBaseline(request, (_, _, _, _, _, _) =>
            SIL.Motif.Contract.Commands.CommandOutcome<SIL.Motif.Contract.Responses.AssessCommandResponse>.Refused(
                new(SIL.Motif.Contract.Commands.RefusalCodes.AssessmentStoppedByBudget,
                    SIL.Motif.Contract.Responses.FailureReason.StoppedByBudget, "Stopped",
                    new Dictionary<string, string> { ["wordsDone"] = wordsDone })));

        Assert.False(queued.Succeeded);
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.AssessmentStoppedByBudget, queued.Refusal?.Code);
        Assert.StartsWith("Trial not started: no usable Baseline.", queued.Refusal?.Message);
    }

    [Fact]
    public void SuppliedAssessmentsRefuseTheTrialWhenTheProjectHasNoBaseline()
    {
        UseFreshProject();
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        using (var connection = database.OpenConnection())
        using (var delete = connection.CreateCommand())
        {
            delete.CommandText = "DELETE FROM Baselines";
            delete.ExecuteNonQuery();
        }
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.JobBaselineAssessmentMismatch, Refusal(["assessment/none"]));
    }

    private IReadOnlyList<string> Before(string word, IReadOnlyCollection<string> earlier)
    {
        var assess = TrialBaselines.Assess(_fwDataPath, [word], _managedRoot, _parser,
            CancellationToken.None, null, alsoProtect: earlier);
        Assert.True(assess.Succeeded, assess.Refusal?.Message);
        return assess.Value!.AssessmentIds;
    }
}
