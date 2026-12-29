using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Tests.Scripture;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Worker.Jobs;
using System.Text.Json;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// <c>project copy</c> makes a scratch copy that reads at once, has its own store, and runs beside its source.
/// </summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class ProjectCopyCommandTests : IClassFixture<ProjectCopyCommandTests.SharedProjectCopyTemplates>, IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-project-copy-");
    private readonly string _managedRoot;
    private readonly PristineProjectFixture _pristine;
    private readonly SharedProjectCopyTemplates _shared;
    private string? _sourcePath;
    private int _nextProjectIndex;

    public ProjectCopyCommandTests(PristineProjectFixture pristine, SharedProjectCopyTemplates shared)
    {
        _pristine = pristine;
        _shared = shared;
        _managedRoot = Path.Combine(_root, "managed");
        Directory.CreateDirectory(_managedRoot);
    }

    private string Source => _sourcePath ??=
        _shared.CopyPristineProject(_pristine, Path.Combine(_root, "source"));

    private string NextProjectDir() => Path.Combine(_root, "p" + _nextProjectIndex++);

    private string Destination => Path.Combine(_root, "scratch", "copy", "copy.fwdata");

    private CommandOutcome<ProjectCopiedResponse> CopyWithStore(string source) =>
        ProjectCopyCommand.Copy(new ProjectCopyRequest(source, Destination, WithStore: true), TestActors.Person, _managedRoot);

    private static string StoreOf(string fwData) => Path.ChangeExtension(fwData, ".motif.db");

    // A store with a Baseline, a Proposal bound to a Dry Run, and one job in each state a copy must treat.
    private string SourceWithStore() => _shared.RestoreSourceWithStore(_pristine);

    public sealed class SharedProjectCopyTemplates : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-project-copy-shared-");
        private readonly Dictionary<string, string> _wordListTemplates = new(StringComparer.Ordinal);
        private string? _pristineTemplateDir;
        private string? _storeWorkDir;
        private string? _storeSnapshotDir;
        private string? _storeProjectPath;
        private string? _capturedWorkDir;
        private string? _capturedSnapshotDir;
        private string? _capturedSourcePath;
        private string? _capturedManagedRoot;

        internal string CopyPristineProject(PristineProjectFixture pristine, string targetDir)
        {
            var template = EnsurePristineTemplate(pristine);
            return CopyProjectDir(template, targetDir);
        }

        internal string CopyWordListProject(
            PristineProjectFixture pristine, string sourcePath, bool writeFile, string targetDir)
        {
            var template = EnsureWordListTemplate(pristine, sourcePath);
            var path = CopyProjectDir(template, targetDir);
            var corpora = Path.Combine(targetDir, "corpora");
            Directory.CreateDirectory(corpora);
            if (writeFile) File.WriteAllText(Path.Combine(corpora, "words.tsv"), Listed("aa", "bb"));
            return path;
        }

        internal string RestoreSourceWithStore(PristineProjectFixture pristine)
        {
            EnsureSourceWithStoreSnapshot(pristine);
            RestoreDirectory(_storeSnapshotDir!, _storeWorkDir!);
            return _storeProjectPath!;
        }

        internal (string SourcePath, string ManagedRoot) RestoreCapturedSource(PristineProjectFixture pristine)
        {
            EnsureCapturedSourceSnapshot(pristine);
            RestoreDirectory(_capturedSnapshotDir!, _capturedWorkDir!);
            return (_capturedSourcePath!, _capturedManagedRoot!);
        }

        internal void TryQuiesceWorkDirs()
        {
            if (_storeWorkDir is not null) TryQuiesceAllDatabases(_storeWorkDir);
            if (_capturedWorkDir is not null) TryQuiesceAllDatabases(_capturedWorkDir);
        }

        private string EnsurePristineTemplate(PristineProjectFixture pristine)
        {
            if (_pristineTemplateDir is not null) return _pristineTemplateDir;
            var templateDir = Path.Combine(_root, "pristine-template");
            var staging = templateDir + ".staging";
            if (Directory.Exists(staging))
            {
                TryQuiesceAllDatabases(staging);
                Directory.Delete(staging, recursive: true);
            }
            try
            {
                string sourceDir;
                using (var cache = pristine.NewScratch())
                {
                    new FwDataProjectLoader().SavePrivate(cache);
                    sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
                }
                CopyDirectory(sourceDir, staging);
                if (Directory.Exists(templateDir)) Directory.Delete(templateDir, recursive: true);
                Directory.Move(staging, templateDir);
                _pristineTemplateDir = templateDir;
                return templateDir;
            }
            catch
            {
                TryDeleteDirectory(staging);
                throw;
            }
        }

        private string EnsureWordListTemplate(PristineProjectFixture pristine, string sourcePath)
        {
            if (_wordListTemplates.TryGetValue(sourcePath, out var existing)) return existing;
            var templateDir = Path.Combine(_root, "wl-template-" + _wordListTemplates.Count);
            var staging = templateDir + ".staging";
            if (Directory.Exists(staging))
            {
                TryQuiesceAllDatabases(staging);
                Directory.Delete(staging, recursive: true);
            }
            try
            {
                string sourceDir;
                using (var cache = pristine.NewScratch())
                {
                    SeededSourceList.AddList(cache,
                        new SeededSourceList.Item("W1", "W1", "", "word-list", null, null, sourcePath));
                    new FwDataProjectLoader().SavePrivate(cache);
                    sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
                }
                CopyDirectory(sourceDir, staging);
                if (Directory.Exists(templateDir)) Directory.Delete(templateDir, recursive: true);
                Directory.Move(staging, templateDir);
                _wordListTemplates[sourcePath] = templateDir;
                return templateDir;
            }
            catch
            {
                TryDeleteDirectory(staging);
                throw;
            }
        }

        private void EnsureSourceWithStoreSnapshot(PristineProjectFixture pristine)
        {
            if (_storeSnapshotDir is not null) return;
            var workDir = Path.Combine(_root, "store-work");
            var snapshotDir = Path.Combine(_root, "store-snapshot");
            try
            {
                if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
                var projectDir = Path.Combine(workDir, "project");
                var managedRoot = Path.Combine(workDir, "managed");
                Directory.CreateDirectory(managedRoot);
                var project = CopyWordListProject(pristine, "words.tsv", writeFile: true, projectDir);
                var captured = BaselineCaptureCommand.Capture(
                    new BaselineCaptureRequest(project, NoBackground: true), managedRoot);
                Assert.True(captured.Succeeded, captured.Refusal?.Message);
                SeedStoreRows(project);
                SnapshotDirectoryAtomic(workDir, snapshotDir);
                _storeWorkDir = workDir;
                _storeSnapshotDir = snapshotDir;
                _storeProjectPath = project;
            }
            catch
            {
                TryDeleteDirectory(snapshotDir);
                TryQuiesceAllDatabases(workDir);
                TryDeleteDirectory(workDir);
                throw;
            }
        }

        private void EnsureCapturedSourceSnapshot(PristineProjectFixture pristine)
        {
            if (_capturedSnapshotDir is not null) return;
            var workDir = Path.Combine(_root, "captured-work");
            var snapshotDir = Path.Combine(_root, "captured-snapshot");
            try
            {
                if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
                var projectDir = Path.Combine(workDir, "project");
                var managedRoot = Path.Combine(workDir, "managed");
                Directory.CreateDirectory(managedRoot);
                var source = CopyPristineProject(pristine, projectDir);
                Assert.True(BaselineCaptureCommand.Capture(
                    new BaselineCaptureRequest(source), managedRoot).Succeeded);
                SnapshotDirectoryAtomic(workDir, snapshotDir);
                _capturedWorkDir = workDir;
                _capturedSnapshotDir = snapshotDir;
                _capturedSourcePath = source;
                _capturedManagedRoot = managedRoot;
            }
            catch
            {
                TryDeleteDirectory(snapshotDir);
                TryQuiesceAllDatabases(workDir);
                TryDeleteDirectory(workDir);
                throw;
            }
        }

        private static string CopyProjectDir(string templateDir, string targetDir)
        {
            CopyDirectory(templateDir, targetDir);
            return Directory.EnumerateFiles(targetDir, "*.fwdata").Single();
        }

        private static void SeedStoreRows(string project)
        {
            var key = ProjectWorkspaceKey.Compute(
                new ProjectLocator(project, Path.GetFileNameWithoutExtension(project)));
            // Rows that name shared folders. Their parents are not seeded, so references stay unchecked.
            var sql = "PRAGMA foreign_keys = OFF;" +
                "INSERT INTO RetainedInvocations (InvocationId, ProjectKey, BaselineToken, " +
                "BaselineRootDirectory, BaselineFwDataPath, BaselineSourceLastWriteUtc, " +
                "BaselinePublishedUtc, SavedUtc, SelectionDescriptorJson, SelectionDescriptorSha256, " +
                "ExpectedKindsJson, Assessor, ScopeJson, ScopeDigest, ArtifactInvocationId) VALUES " +
                $"('ri', '{key}', 't', 'r', 'f', '2026', '2026', '2026', '{{}}', 'd', '[]', 'a', " +
                "'{}', 'd', 'i');" +
                "INSERT INTO RetainedInvocationMembers (InvocationId, Kind, AssessmentId) VALUES " +
                "('ri', 'k', 'as');" +
                "INSERT INTO ParsimonyBundles (BundleId, BaselineTokenJson, ProjectKey, BaselineDigest, " +
                "MaterialKey, EvidenceDirectory, GrammarFactsPath, EvidencePath, BaselineRootDirectory, " +
                "InputKind, ModelFingerprint, GrammarFactsSchemaVersion, GrammarFactsSha256, " +
                $"EvidenceSchemaVersion, EvidenceSha256, CreatedUtc) VALUES ('b', '{{}}', '{key}', " +
                "'d', 'm', 'e', 'g', 'p', 'r', 'baseline', 'f', 1, 's', 1, 's', '2026');" +
                "INSERT INTO CurrentParsimonyBundles (ProjectKey, InputKind, BundleId) VALUES " +
                $"('{key}', 'baseline', 'b');" +
                "INSERT INTO ParsimonyBundleReferences VALUES ('b', 'k', 'r', '2026');" +
                "INSERT INTO ParsimonyReaderLeases VALUES ('l', 'b', 'o', '2026', '2026', '2026');" +
                "INSERT INTO ParsimonyBuildClaims (BundleId, ProjectKey, JobId, ClaimToken, " +
                $"BaselineRootDirectory, WorkingDirectory, CreatedUtc) VALUES ('c', '{key}', 'j', 't', " +
                "'r', 'w', '2026');" +
                "INSERT INTO Proposals (ProposalId, Status, AnchorJson) VALUES ('p1', 'proposed', '{}');" +
                "INSERT INTO ProposalComments (ProposalId, PersonName, Text, CreatedUtc) VALUES " +
                "('p1', 'A', 'kept', '2026-01-01T00:00:00Z');";
            foreach (var (id, status, failure) in new[]
            {
                ("queued", "queued", "none"), ("running", "running", "none"),
                ("waiting", "waiting-for-baseline", "none"),
                ("host", "waiting-for-project-host", "none"),
                ("stopped", "interrupted", "infrastructure"), ("done", "completed", "none"),
            })
                sql += "INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, LineageId, CreatedUtc, " +
                    $"UpdatedUtc, FailureCategory) VALUES ('{id}', '{key}', 'trial', '{status}', " +
                    $"'{id}', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', '{failure}');" +
                    $"INSERT INTO JobPayloads (JobId, InputJson) VALUES ('{id}', '{{}}');";
            // A stored terminal Job always records when it was archived.
            sql += "UPDATE Jobs SET ArchivedUtc = UpdatedUtc WHERE Status IN ('completed', 'interrupted');";
            sql += "INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, LineageId, CreatedUtc, " +
                $"UpdatedUtc) VALUES ('dry', '{key}', 'dry-run', 'completed', 'dry', " +
                "'2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');" +
                "UPDATE Jobs SET ArchivedUtc = UpdatedUtc WHERE JobId = 'dry';";
            Execute(StoreOf(project), sql);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string snapshotDir)
        {
            QuiesceAllDatabases(sourceDir, checkpoint: true);
            var staging = snapshotDir + ".staging";
            if (Directory.Exists(staging))
            {
                TryQuiesceAllDatabases(staging);
                Directory.Delete(staging, recursive: true);
            }
            try
            {
                CopyDirectory(sourceDir, staging);
                if (Directory.Exists(snapshotDir)) Directory.Delete(snapshotDir, recursive: true);
                Directory.Move(staging, snapshotDir);
            }
            catch
            {
                TryDeleteDirectory(staging);
                throw;
            }
        }

        private static void RestoreDirectory(string snapshotDir, string targetDir)
        {
            var expectedDbPaths = EnumerateDatabaseFiles(snapshotDir)
                .Select(file => Path.Combine(targetDir, Path.GetRelativePath(snapshotDir, file)))
                .ToArray();
            if (Directory.Exists(targetDir))
            {
                TryQuiesceAllDatabases(targetDir);
                Directory.Delete(targetDir, recursive: true);
            }
            foreach (var dbPath in expectedDbPaths)
            {
                try { StoreFiles.DeleteOrphanSidecars(dbPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            CopyDirectory(snapshotDir, targetDir);
        }

        private static void CopyDirectory(string sourceDir, string destinationDir)
        {
            Directory.CreateDirectory(destinationDir);
            foreach (var dir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destinationDir, Path.GetRelativePath(sourceDir, dir)));
            foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var target = Path.Combine(destinationDir, Path.GetRelativePath(sourceDir, file));
                File.Copy(file, target, overwrite: true);
            }
        }

        internal static void QuiesceAllDatabases(string dir, bool checkpoint)
        {
            foreach (var dbPath in EnumerateDatabaseFiles(dir))
            {
                StoreFiles.Quiesce(dbPath);
                if (checkpoint && dbPath.EndsWith(".motif.db", StringComparison.OrdinalIgnoreCase))
                    MotifDatabase.CheckpointHeldExclusively(dbPath);
            }
        }

        internal static void TryQuiesceAllDatabases(string dir)
        {
            if (!Directory.Exists(dir)) return;
            try { QuiesceAllDatabases(dir, checkpoint: false); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static IEnumerable<string> EnumerateDatabaseFiles(string dir)
        {
            if (!Directory.Exists(dir)) return [];
            return Directory.EnumerateFiles(dir, "*.motif.db", SearchOption.AllDirectories)
                .Concat(Directory.EnumerateFiles(dir, "motif.db", SearchOption.AllDirectories))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private static void TryDeleteDirectory(string dir)
        {
            if (!Directory.Exists(dir)) return;
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            TryQuiesceWorkDirs();
            TryDeleteDirectory(_root);
        }
    }

    private static void Execute(string store, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={store};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // Reading a WAL store leaves an empty log and a shared-memory index beside it, as store backup does.
    private static Dictionary<string, string> Snapshot(string project) =>
        Directory.EnumerateFiles(Path.GetDirectoryName(project)!, "*", SearchOption.AllDirectories)
            .Where(file => !file.EndsWith(".lock", StringComparison.Ordinal) && !file.EndsWith("-shm", StringComparison.Ordinal) &&
                !(file.EndsWith("-wal", StringComparison.Ordinal) && new FileInfo(file).Length == 0))
            .ToDictionary(file => file, file => StoreBackups.Measure(file).Sha256);

    [Fact]
    public void ACopyWithItsStoreCarriesTheRowsAsItsOwnAndLeavesTheOriginalUnchanged()
    {
        var project = SourceWithStore();
        var before = Snapshot(project);
        var storeId = Scalar(StoreOf(project), "SELECT StoreId FROM MotifStoreIdentity;");

        var copied = CopyWithStore(project);

        Assert.True(copied.Succeeded, copied.Refusal?.Message);
        Assert.Equal(before, Snapshot(project));
        var store = StoreOf(Destination);
        Assert.Null(copied.Value!.Baseline);
        Assert.True(copied.Value.CopiedBytes > new FileInfo(store).Length);
        Assert.True(File.Exists(Path.Combine(DestinationFolder, "corpora", "words.tsv")));
        Assert.Equal("kept", Scalar(store, "SELECT Text FROM ProposalComments;"));
        Assert.Equal(Path.GetFullPath(Destination), Scalar(store, "SELECT FullFwDataPath FROM MotifMetadata;"));
        Assert.Equal("copy", Scalar(store, "SELECT FieldWorksProjectIdentity FROM MotifMetadata;"));
        Assert.NotEqual(storeId, Scalar(store, "SELECT StoreId FROM MotifStoreIdentity;"));
        Assert.Equal(1L, Scalar(store, "SELECT COUNT(*) FROM Proposals WHERE AnchorJson IS NULL;"));
        foreach (var table in new[]
        {
            "Baselines", "RetainedInvocations", "RetainedInvocationMembers", "ParsimonyBundles", "CurrentParsimonyBundles",
            "ParsimonyBundleReferences", "ParsimonyReaderLeases", "ParsimonyBuildClaims",
        })
            Assert.Equal(0L, Scalar(store, $"SELECT COUNT(*) FROM {table};"));
        Assert.Equal(1L, MotifDatabase.ReadExisting(store, new ProjectLocator(Path.GetFullPath(Destination), "copy"), (_, _) => 1L));
    }

    [Fact]
    public void NoUnfinishedJobOfTheOriginalRunsFromTheCopy()
    {
        var project = SourceWithStore();

        var copied = CopyWithStore(project);

        Assert.True(copied.Succeeded, copied.Refusal?.Message);
        var store = StoreOf(Destination);
        var key = ProjectWorkspaceKey.Compute(new ProjectLocator(Path.GetFullPath(Destination), "copy"));
        Assert.Equal("done", Scalar(store, "SELECT group_concat(JobId) FROM Jobs;"));
        Assert.Equal(key, Scalar(store, "SELECT ProjectKey FROM Jobs;"));
        Assert.Equal(1L, Scalar(store, "SELECT COUNT(*) FROM JobPayloads;"));
    }

    [Fact]
    public void AStoreAlreadyAtTheDestinationRefusesACopyWithItsStore()
    {
        var project = SourceWithStore();
        Directory.CreateDirectory(DestinationFolder);
        File.WriteAllText(StoreOf(Destination), "someone's store");

        var copied = CopyWithStore(project);

        Assert.Equal(RefusalCodes.ProjectCopyDestinationExists, copied.Refusal?.Code);
        Assert.Equal("someone's store", File.ReadAllText(StoreOf(Destination)));
        Assert.Equal([StoreOf(Path.GetFullPath(Destination))], Directory.EnumerateFileSystemEntries(DestinationFolder));
    }

    [Fact]
    public void AnOlderStoreIsCopiedAsItIsAndUpgradesWhenTheCopyIsOpened()
    {
        var project = ProjectWithWordList("words.tsv", writeFile: true);
        OlderStoreFixture.Create(StoreOf(project),
            new ProjectLocator(project, Path.GetFileNameWithoutExtension(project)));
        File.WriteAllBytes(StoreOf(project) + ".use.lock", []);
        var before = Snapshot(project);

        var copied = CopyWithStore(project);

        Assert.True(copied.Succeeded, copied.Refusal?.Message);
        Assert.Equal(before, Snapshot(project));
        Assert.Equal((long)OlderStoreFixture.Schema, Scalar(StoreOf(Destination), "PRAGMA user_version;"));
        Assert.Equal(0L, Scalar(StoreOf(Destination), "SELECT COUNT(*) FROM Baselines;"));
        using (CopyDatabase()) { }
        Assert.Equal((long)MotifSchema.CurrentSchema, Scalar(StoreOf(Destination), "PRAGMA user_version;"));
        Assert.Equal("Please look again",
            Scalar(StoreOf(Destination), "SELECT Text FROM ProposalComments WHERE CommentId = 7;"));
        Assert.Equal((long)OlderStoreFixture.Schema, Scalar(StoreOf(project), "PRAGMA user_version;"));
    }

    private MotifDatabase CopyDatabase() => MotifDatabase.OpenOwned(StoreOf(Destination),
        new ProjectLocator(Path.GetFullPath(Destination), "copy"), MotifSchema.CurrentSchema, MotifProductVersion.Current);

    [Fact]
    public void WorkOnACopyLeavesTheOriginalsTrialCopyAndRunRecords()
    {
        var project = SourceWithStore();
        var sourceKey = ProjectWorkspaceKey.Compute(new ProjectLocator(project, Path.GetFileNameWithoutExtension(project)));
        var jobId = "job-" + Guid.NewGuid().ToString("N");
        var proposalId = CanonicalId.Mint("proposal/");
        var digest = "sha256:" + new string('0', 64);
        var input = JsonSerializer.Serialize(new TrialJobInput(new ProposalRevisionReference(proposalId.Value, digest, digest), null),
            MotifJson.CreateOptions());
        Execute(StoreOf(project), "INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, LineageId, CreatedUtc, UpdatedUtc, ArchivedUtc) " +
            $"VALUES ('{jobId}', '{sourceKey}', 'trial', 'completed', '{jobId}', '2026-01-01T00:00:00Z', " +
            "'2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');" +
            $"INSERT INTO JobPayloads (JobId, InputJson) VALUES ('{jobId}', '{input}');");
        var folder = TrialScratchPath.ForJob(jobId);
        Directory.CreateDirectory(folder);
        var kept = Path.Combine(folder, "original.fwdata");
        File.WriteAllText(kept, "the original's Trial copy");
        using var relocated = PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "invocations"));
        Directory.CreateDirectory(PanGlossInvocationStore.Directory());
        var records = Path.Combine(PanGlossInvocationStore.Directory(), jobId + ".jsonl");
        File.WriteAllText(records, "{}\n");

        var copied = CopyWithStore(project);

        Assert.True(copied.Succeeded, copied.Refusal?.Message);
        var copyKey = ProjectWorkspaceKey.Compute(new ProjectLocator(Path.GetFullPath(Destination), "copy"));
        Assert.Null(TrialScratchPath.ProjectFileForJob(jobId, copyKey));
        Assert.Equal(kept, TrialScratchPath.ProjectFileForJob(jobId, sourceKey));
        using var copy = CopyDatabase();
        // Discard and delete name the jobs; Apply and purge name the Proposal; a Trial prunes; the runner sweeps.
        TrialScratchRetention.DeleteJobs([jobId], copyKey);
        TrialScratchRetention.DeleteProposal(copy, proposalId);
        TrialScratchRetention.PruneProject(copy, copyKey, jobId);
        TrialScratchRetention.Sweep([(copy, copyKey)], TrialScratchPath.Root);
        new JobRepository(copy).DeleteArchived(jobId);

        Assert.True(File.Exists(kept));
        Assert.True(File.Exists(records));
        TrialScratchRetention.DeleteJobs([jobId], sourceKey);
        PanGlossInvocationStore.Remove(jobId, sourceKey);
        Assert.False(Directory.Exists(folder));
        Assert.False(File.Exists(records));
    }

    [Fact]
    public void ACopyStoppedByAKillSaysWhatToDelete()
    {
        var project = SourceWithStore();
        Directory.CreateDirectory(Path.Combine(DestinationFolder, ".motif-copy-stopped"));
        File.WriteAllText(StoreOf(Destination), "a half copy");

        var copied = CopyWithStore(project);

        Assert.Equal(RefusalCodes.ProjectCopyDestinationExists, copied.Refusal?.Code);
        Assert.Contains(".motif-copy-stopped, " + Path.GetFileName(StoreOf(Destination)) + " in '" +
            Path.GetFullPath(DestinationFolder) + "'", copied.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACopyWithItsStoreThatFailsHalfWayLeavesNothing()
    {
        var project = SourceWithStore();
        var placed = false;
        using var hook = MotifSqliteStore.StepHook.Set(step =>
        {
            if (step != "project-copy-store-placed") return;
            placed = File.Exists(StoreOf(Destination)) && !File.Exists(Destination);
            throw new IOException("stopped");
        });

        var copied = CopyWithStore(project);

        Assert.Equal(RefusalCodes.ProjectCopyFailed, copied.Refusal?.Code);
        Assert.True(placed);
        AssertNothingLeft();
    }

    [Fact]
    public void ADiskWithoutRoomRefusesACopyWithItsStoreBeforeAnythingIsWritten()
    {
        var project = SourceWithStore();
        using var hook = MotifSqliteStore.FreeSpaceHook.Set(() => 0L);

        var copied = CopyWithStore(project);

        Assert.Equal(RefusalCodes.ProjectCopyFailed, copied.Refusal?.Code);
        Assert.False(Directory.Exists(DestinationFolder));
    }

    [Fact]
    public void ASourceWithNoStoreRefusesACopyWithItsStore()
    {
        var copied = CopyWithStore(Source);

        Assert.Equal(RefusalCodes.StoreBackupNoStore, copied.Refusal?.Code);
        Assert.False(Directory.Exists(DestinationFolder));
    }

    [Fact]
    public void ACopiedStoreClearsOriginalWorkerPathsFromEarlierAssessments()
    {
        var project = SourceWithStore();
        var originalRun = Path.Combine(_root, "original-worker", "runs", "inv-1");
        Directory.CreateDirectory(originalRun);
        var evidence = JsonSerializer.Serialize(new
        {
            InvocationId = "inv-1",
            SourcePath = Path.Combine(originalRun, "source.fwdata"),
            SourceBytesSha256 = "sha256:source",
            ExecutableBytesSha256 = "sha256:exe",
            WordsPath = Path.Combine(originalRun, "words.txt"),
            WordsSha256 = "sha256:words",
            TsvPath = Path.Combine(originalRun, "batch.tsv"),
            TsvSha256 = "sha256:tsv",
            StandardErrorPath = Path.Combine(originalRun, "stderr.txt"),
            StandardErrorSha256 = "sha256:err",
            AnalysesPath = Path.Combine(originalRun, "analyses.jsonl"),
            AnalysesSha256 = "sha256:analyses",
            ImportedSnapshotPath = Path.Combine(originalRun, "snapshot.fwdata"),
            ImportedSnapshotSha256 = "sha256:snapshot",
            PerWordTimeoutMs = 1000,
            PerWordParserWorkLimit = 100000,
            Threads = 1,
        });
        File.WriteAllText(Path.Combine(originalRun, "source.fwdata"), "original");
        Execute(StoreOf(project),
            "INSERT INTO AssessmentInvocations (InvocationId, EvidenceJson) VALUES ('inv-1', '" +
            evidence.Replace("'", "''") + "');");

        var copied = CopyWithStore(project);

        Assert.True(copied.Succeeded, copied.Refusal?.Message);
        Directory.Delete(Path.Combine(_root, "original-worker"), recursive: true);
        var copiedJson = (string)Scalar(StoreOf(Destination),
            "SELECT EvidenceJson FROM AssessmentInvocations WHERE InvocationId = 'inv-1';")!;
        Assert.DoesNotContain("original-worker", copiedJson, StringComparison.Ordinal);
        using var parsed = JsonDocument.Parse(copiedJson);
        foreach (var field in new[]
        {
            "SourcePath", "WordsPath", "TsvPath", "StandardErrorPath", "AnalysesPath",
            "ImportedSnapshotPath", "ImportedSnapshotSha256",
        })
            Assert.Equal(JsonValueKind.Null, parsed.RootElement.GetProperty(field).ValueKind);
        Assert.Equal("sha256:source", parsed.RootElement.GetProperty("SourceBytesSha256").GetString());
    }

    [Fact]
    public void ACopyHasItsFilesItsOwnStoreAndABaselineAtOnce()
    {
        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(Source, Destination), TestActors.Person, _managedRoot);

        Assert.True(copied.Succeeded, copied.Refusal?.Message);
        Assert.Equal(Path.GetFullPath(Destination), copied.Value!.FwDataPath);
        Assert.True(File.Exists(Destination));
        Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(Path.GetDirectoryName(Destination)!, "WritingSystemStore"), "*.ldml"));
        var store = Path.Combine(Path.GetDirectoryName(Destination)!, "copy.motif.db");
        Assert.True(File.Exists(store));
        Assert.Equal(1L, Scalar(store, "SELECT COUNT(*) FROM Baselines;"));
        Assert.Equal(Path.GetFullPath(Destination), Scalar(store, "SELECT FullFwDataPath FROM MotifMetadata;"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(Destination)!, ".motif-copy-*"));
    }

    private static string Listed(params string[] forms) => "form\tcount\n" + string.Concat(forms.Select((form, at) => form + "\t" + (at + 1) + "\n"));

    private string ProjectWithWordList(string sourcePath, bool writeFile) =>
        sourcePath is "words.tsv" or "missing.tsv"
            ? _shared.CopyWordListProject(_pristine, sourcePath, writeFile, NextProjectDir())
            : ProjectWith(writeFile, new SeededSourceList.Item("W1", "W1", "", "word-list", null, null, sourcePath));

    private string ProjectWith(bool writeFile, params SeededSourceList.Item[] items)
    {
        using var cache = _pristine.NewScratch();
        SeededSourceList.AddList(cache, items);
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        var corpora = Path.Combine(Path.GetDirectoryName(path)!, "corpora");
        Directory.CreateDirectory(corpora);
        if (writeFile) File.WriteAllText(Path.Combine(corpora, "words.tsv"), Listed("aa", "bb"));
        return path;
    }

    private string DestinationFolder => Path.GetDirectoryName(Destination)!;

    private void AssertNothingLeft()
    {
        Assert.False(File.Exists(Destination));
        Assert.False(Directory.Exists(Path.Combine(DestinationFolder, "corpora")));
        var left = Directory.Exists(DestinationFolder) ? Directory.EnumerateFileSystemEntries(DestinationFolder).ToList() : [];
        Assert.True(left.Count == 0, string.Join(", ", left));
    }

    [Fact]
    public void ARelativeSourcesWordsArePresentInTheCopy()
    {
        var project = ProjectWithWordList("words.tsv", writeFile: true);

        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.True(copied.Succeeded, copied.Refusal?.Message);
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(Destination)!, "corpora", "words.tsv")));
        var forms = CorpusQueryCommand.Forms(new CorpusFormsRequest(null, "form ~ \".*\"", ProjectPath: Destination), TestActors.Person);
        Assert.True(forms.Succeeded, forms.Refusal?.Message);
        Assert.Equal(2, forms.Value!.Matched);
        Assert.StartsWith(Path.GetDirectoryName(Destination)!, forms.Value.Corpus.Source);
    }

    [Fact]
    public void ASourceWhoseFileIsMissingRefusesTheCopyAndLeavesNothing()
    {
        var project = ProjectWithWordList("words.tsv", writeFile: false);

        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.False(copied.Succeeded);
        Assert.Equal(RefusalCodes.ProjectCopySourceMissing, copied.Refusal!.Code);
        AssertNothingLeft();
    }

    [Fact]
    public void EditingAFileInTheCopyLeavesTheOriginalsBytesAlone()
    {
        var project = ProjectWithWordList("words.tsv", writeFile: true);
        var original = Path.Combine(Path.GetDirectoryName(project)!, "corpora", "words.tsv");
        var before = File.ReadAllBytes(original);
        Assert.True(ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot).Succeeded);

        File.WriteAllText(Path.Combine(DestinationFolder, "corpora", "words.tsv"), Listed("changed"));

        Assert.Equal(before, File.ReadAllBytes(original));
    }

    [Fact]
    public void NestedFoldersOfTheCorporaFolderAreCopied()
    {
        var project = ProjectWithWordList("words.tsv", writeFile: true);
        var deep = Path.Combine(Path.GetDirectoryName(project)!, "corpora", "one", "two");
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(deep, "deep.tsv"), Listed("cc"));

        Assert.True(ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot).Succeeded);

        Assert.Equal(Listed("cc"), File.ReadAllText(Path.Combine(DestinationFolder, "corpora", "one", "two", "deep.tsv")));
    }

    [Fact]
    public void AnAbsoluteSourceIsSharedNotCopied()
    {
        var elsewhere = Path.Combine(_root, "elsewhere", "abs.tsv");
        Directory.CreateDirectory(Path.GetDirectoryName(elsewhere)!);
        File.WriteAllText(elsewhere, Listed("dd"));
        var project = ProjectWithWordList(elsewhere, writeFile: false);

        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.True(copied.Succeeded, copied.Refusal?.Message);
        Assert.False(File.Exists(Path.Combine(DestinationFolder, "corpora", "abs.tsv")));
        var forms = CorpusQueryCommand.Forms(new CorpusFormsRequest(null, "form ~ \".*\"", ProjectPath: Destination), TestActors.Person);
        Assert.Equal(elsewhere, forms.Value!.Corpus.Source);
    }

    private string ProjectWithDeclaredSet(bool writeManifest, string manifest = "SharedSettings/gold.jsonl")
    {
        var path = _shared.CopyPristineProject(_pristine, NextProjectDir());
        File.WriteAllText(Path.ChangeExtension(path, ".motif.toml"),
            "[gate]\nword-sets = [\"gold\"]\n[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\nrole = \"regression\"\nmanifest = \"" + manifest + "\"\n");
        if (!writeManifest) return path;
        var manifestFile = Path.Combine(Path.GetDirectoryName(path)!, manifest);
        Directory.CreateDirectory(Path.GetDirectoryName(manifestFile)!);
        File.WriteAllLines(manifestFile,
            ["{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}",
                "{\"caseId\":\"case-a\",\"word\":\"alpha\",\"writingSystemId\":\"qaa\",\"source\":{\"citation\":\"Gold list\"},\"expectationRefs\":[]}"]);
        return path;
    }

    [Fact]
    public void ACopyCarriesTheManifestOfADeclaredReviewWordSetAndTheCopyReadsIt()
    {
        var project = ProjectWithDeclaredSet(writeManifest: true);

        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.True(copied.Succeeded, copied.Refusal?.Message);
        Assert.Contains("SharedSettings/gold.jsonl", copied.Value!.CopiedFiles);
        var locator = new ProjectLocator(Path.GetFullPath(Destination), "copy");
        var set = new ProjectConfigurationReader().Read(locator).ReviewWordSets.Single();
        var manifest = ReviewWordSetManifestReader.Read(set.ResolveManifestPath(ProjectConfigurationReader.PathFor(locator))!, set.Role);
        Assert.Equal("alpha", manifest.Members.Single().Word);
    }

    [Theory]
    [InlineData("SharedSettings/sets/gold.jsonl")]
    [InlineData("corpora/gold.jsonl")]
    public void AManifestInASubfolderOrUnderCorporaIsCopiedOnce(string manifest)
    {
        var project = ProjectWithDeclaredSet(writeManifest: true, manifest);

        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.True(copied.Succeeded, copied.Refusal?.Message);
        Assert.True(File.Exists(Path.Combine(DestinationFolder, manifest)));
    }

    [Fact]
    public void AManifestOutsideTheProjectFolderRefusesTheCopyBeforeAnyWrite()
    {
        var project = ProjectWithDeclaredSet(writeManifest: false, "../outside.jsonl");

        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopyCorporaUnsupported, copied.Refusal?.Code);
        AssertNothingLeft();
    }

    [Fact]
    public void AnInvalidManifestPathRefusesTheCopyBeforeAnyWrite()
    {
        var project = ProjectWithDeclaredSet(writeManifest: false, "bad\\u0000.jsonl");

        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopySourceMissing, copied.Refusal?.Code);
        AssertNothingLeft();
    }

    [Fact]
    public void AnInvalidSettingsFileRefusesTheCopyBeforeAnyWrite()
    {
        var project = ProjectWithDeclaredSet(writeManifest: false);
        File.WriteAllText(Path.ChangeExtension(project, ".motif.toml"), "[[review-word-set]\nnot toml");

        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopyFailed, copied.Refusal?.Code);
        AssertNothingLeft();
    }

    [Fact]
    public void ADeclaredManifestMissingAtTheSourceRefusesTheCopyNamingIt()
    {
        var project = ProjectWithDeclaredSet(writeManifest: false);

        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopySourceMissing, copied.Refusal?.Code);
        Assert.Contains("gold.jsonl", copied.Refusal!.Message);
        AssertNothingLeft();
    }

    [Fact]
    public void ASourcePathThatLeavesTheCorporaFolderRefusesTheCopy()
    {
        var project = ProjectWithWordList("../outside.tsv", writeFile: false);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "outside.tsv"), Listed("ee"));

        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopyCorporaUnsupported, copied.Refusal?.Code);
        AssertNothingLeft();
    }

    [Fact]
    public void ASymbolicLinkInTheCorporaFolderRefusesTheCopy()
    {
        var project = ProjectWithWordList("words.tsv", writeFile: true);
        var corpora = Path.Combine(Path.GetDirectoryName(project)!, "corpora");
        File.CreateSymbolicLink(Path.Combine(corpora, "link.tsv"), Path.Combine(corpora, "words.tsv"));

        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopyCorporaUnsupported, copied.Refusal?.Code);
        AssertNothingLeft();
    }

    [Fact]
    public void ASourceWithAnErrorRefusesTheCopyBecauseItsFileCannotBeChecked()
    {
        var project = ProjectWith(true,
            new SeededSourceList.Item("W1", "W1", "", "word-list", null, null, "words.tsv"),
            new SeededSourceList.Item("W1", "W1 again", "", "word-list", null, null, "words.tsv"));

        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopySourcesUnreadable, copied.Refusal?.Code);
        AssertNothingLeft();
    }

    [Fact]
    public void AFailureHalfWayThroughTheCorporaFolderLeavesNothingBehind()
    {
        var project = ProjectWithWordList("words.tsv", writeFile: true);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "corpora", "more.tsv"), Listed("ff"));
        var seen = 0;
        using var _hook1 = CorpusFolderCopy.FileCopied.Set(_ => { if (++seen == 1) throw new InvalidOperationException("injected"); });
        {
            Assert.Throws<InvalidOperationException>(() => ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot));
        }

        AssertNothingLeft();
    }

    [Fact]
    public void ACorporaFolderThatExistedBeforeTheCopyIsKeptWhenTheCopyRefuses()
    {
        var project = ProjectWithWordList("words.tsv", writeFile: false);
        var existing = Path.Combine(DestinationFolder, "corpora");
        Directory.CreateDirectory(existing);

        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopySourceMissing, copied.Refusal?.Code);
        Assert.True(Directory.Exists(existing));
        Assert.Empty(Directory.EnumerateFileSystemEntries(existing));
    }

    [Fact]
    public void TheCopyOpensAndTakesAnEditWithNoExtraSteps()
    {
        Assert.True(ProjectCopyCommand.Copy(new ProjectCopyRequest(Source, Destination), TestActors.Person, _managedRoot).Succeeded);

        var draft = ProposalCommands.New(new(Destination, "1.0", "on-the-copy", null), TestActors.Person);

        Assert.True(draft.Succeeded, draft.Refusal?.Message);
    }

    [Fact]
    public void ACopyWithStoreCarriesTheContentItsCompletedTrialsNameAndNoOther()
    {
        var project = SourceWithStore();
        var tried = CanonicalId.Mint("proposal/");
        var queued = CanonicalId.Mint("proposal/");
        // The shared source's placeholder Jobs name no Proposal, so no Trial history can be read beside them.
        Execute(StoreOf(project), "DELETE FROM JobPayloads; DELETE FROM Jobs;");
        var seeded = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var jobs = new JobRepository(database);
            void Trial(string jobId, CanonicalId id, bool complete)
            {
                var reference = StoredProposalRevision.Save(database, JsonSerializer.Serialize(new
                {
                    contractVersions = new Dictionary<string, string>(), proposalId = id.Value,
                    operations = Array.Empty<object>(),
                }));
                jobs.Create(jobId, ProjectWorkspaceKey.Compute(locator), TrialJobHandler.TrialKind,
                    JsonSerializer.Serialize(new TrialJobInput(reference, null), MotifJson.CreateOptions()),
                    "2026-09-24T12:00:00Z");
                if (!complete) return;
                jobs.Transition(jobId, JobStatus.Running);
                jobs.Transition(jobId, JobStatus.Completed, JsonSerializer.Serialize(new
                {
                    baselineToken = new BaselineToken("project-id", "sha256:" + new string('1', 64), "1",
                        "2026-09-24T11:00:00Z", "sha256:" + new string('2', 64)),
                    assessmentIds = Array.Empty<string>(), allWords = false,
                }, MotifJson.CreateOptions()));
            }
            Trial("tried", tried, complete: true);
            Trial("waiting", queued, complete: false);
            return CommandOutcome<string>.Success("ok");
        });
        Assert.True(seeded.Succeeded, seeded.Refusal?.Message);
        var original = History(project, tried);

        var copied = CopyWithStore(project);

        Assert.True(copied.Succeeded, copied.Refusal?.Message);
        Assert.Equal(original, History(Destination, tried));
        Assert.Single(Directory.GetFiles(StoreOf(Destination) + ".job-inputs", "*.proposal.json.gz"));
    }

    private static string History(string project, CanonicalId id)
    {
        var read = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, locator) =>
            CommandOutcome<string>.Success(string.Join(";", Trials.ListFor(database, locator, id.Value).Select(trial =>
                $"{trial.JobId} {trial.IntentDigest} {trial.Status} {TrialStanding.Of(trial).Kind} " +
                $"unreadable={trial.Freshness.ToString() == "ContentUnreadable"}"))));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.StartsWith("tried ", read.Value, StringComparison.Ordinal);
        return read.Value!;
    }

    [Fact]
    public async Task TheSourceAndItsCopyAreDifferentProjectsThatRunJobsAtTheSameTime()
    {
        var (source, managedRoot) = _shared.RestoreCapturedSource(_pristine);
        Assert.True(ProjectCopyCommand.Copy(new ProjectCopyRequest(source, Destination), TestActors.Person, managedRoot).Succeeded);

        var onSource = Task.Run(() => ProposalCommands.New(new(source, "1.0", "source-draft", null), TestActors.Person));
        var onCopy = Task.Run(() => ProposalCommands.New(new(Destination, "1.0", "copy-draft", null), TestActors.Person));
        var (sourceResult, copyResult) = (await onSource, await onCopy);

        Assert.True(sourceResult.Succeeded, sourceResult.Refusal?.Message);
        Assert.True(copyResult.Succeeded, copyResult.Refusal?.Message);
        Assert.Equal(Path.GetFullPath(source), Scalar(ProjectDatabaseCatalog.DatabasePathFor(
            new(Path.GetFullPath(source), Path.GetFileNameWithoutExtension(source))), "SELECT FullFwDataPath FROM MotifMetadata;"));
        Assert.Equal(1L, Scalar(Path.Combine(Path.GetDirectoryName(Destination)!, "copy.motif.db"), "SELECT COUNT(*) FROM Proposals;"));
    }

    [Fact]
    public void ADestinationThatExistsIsRefusedAndNothingIsWritten()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Destination)!);
        File.WriteAllText(Destination, "mine");

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(Source, Destination), TestActors.Person, _managedRoot);

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.ProjectCopyDestinationExists, refused.Refusal!.Code);
        Assert.Equal("mine", File.ReadAllText(Destination));
        Assert.Single(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(Destination)!));
    }

    [Fact]
    public void AnAgentsDestinationOutsideTheAllowedRootsIsRefusedAndNothingIsWritten()
    {
        var outside = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "motif-copy-" + Guid.NewGuid().ToString("N"));
        try
        {
        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(Source, Path.Combine(outside, "stolen.fwdata")), TestActors.Mcp, _managedRoot);

            Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, refused.Refusal!.Code);
            Assert.False(Directory.Exists(outside));
        }
        finally { if (Directory.Exists(outside)) Directory.Delete(outside, true); }
    }

    [Fact]
    public void ADestinationInTheSourcesOwnFolderIsRefused()
    {
        var beside = Path.Combine(Path.GetDirectoryName(Source)!, "beside.fwdata");

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(Source, beside), TestActors.Person, _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopySameProject, refused.Refusal!.Code);
        Assert.False(File.Exists(beside));
    }

    [Theory]
    [InlineData("osx", true)]
    [InlineData("linux", false)]
    public void ADestinationInTheSourcesFolderSpelledInAnotherCaseIsTheSameProjectOnlyWhereCaseIsIgnored(string platform, bool refused)
    {
        var folder = Path.GetDirectoryName(Source)!;
        var other = Path.Combine(Path.GetDirectoryName(folder)!, Path.GetFileName(folder).ToUpperInvariant());
        using var _ = SIL.Motif.Host.Platform.HostPaths.Pretend(System.Runtime.InteropServices.OSPlatform.Create(platform.ToUpperInvariant()));

        var outcome = ProjectCopyCommand.Copy(new ProjectCopyRequest(Source, Path.Combine(other, "beside.fwdata")), TestActors.Person, _managedRoot);

        Assert.Equal(refused, outcome.Refusal?.Code == RefusalCodes.ProjectCopySameProject);
    }

    [Fact]
    public void ASourceWithNoWritingSystemStoreIsRefusedAndTheCopyLeavesNothing()
    {
        Directory.Delete(Path.Combine(Path.GetDirectoryName(Source)!, "WritingSystemStore"), recursive: true);

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(Source, Destination), TestActors.Person, _managedRoot);

        Assert.Equal(RefusalCodes.ProjectWritingSystemMissing, refused.Refusal!.Code);
        Assert.False(File.Exists(Destination));
    }

    [Fact]
    public void TheCopyHasItsOwnTagAndKeyAndTheSourceStoreIsNotTouched()
    {
        var (source, managedRoot) = _shared.RestoreCapturedSource(_pristine);
        var sourceStore = ProjectDatabaseCatalog.DatabasePathFor(Locator(source));
        var before = File.ReadAllBytes(sourceStore);

        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(source, Destination), TestActors.Person, managedRoot);

        Assert.True(copied.Succeeded, copied.Refusal?.Message);
        Assert.Equal(before, File.ReadAllBytes(sourceStore));
        var copyStore = Path.Combine(Path.GetDirectoryName(Destination)!, "copy.motif.db");
        var sourceTag = KnownProjectRecorder.ReadTag(managedRoot, Locator(source));
        var copyTag = KnownProjectRecorder.ReadTag(managedRoot, Locator(Destination));
        Assert.NotNull(sourceTag);
        Assert.NotNull(copyTag);
        Assert.NotEqual(sourceTag, copyTag);
        Assert.NotEqual(Scalar(sourceStore, "SELECT ProjectKey FROM Baselines;"), Scalar(copyStore, "SELECT ProjectKey FROM Baselines;"));
        Assert.Equal(1L, Scalar(sourceStore, "SELECT COUNT(*) FROM Baselines;"));
    }

    [Fact]
    public void ATagTheSourceHoldsAndAFolderNameAnotherHoldsGiveTheCopyANumberedTag()
    {
        var (source, managedRoot) = _shared.RestoreCapturedSource(_pristine);
        var sourceTag = KnownProjectRecorder.ReadTag(managedRoot, Locator(source));
        var other = Path.Combine(_root, "other.fwdata");
        File.WriteAllText(other, "held");
        Assert.NotNull(KnownProjectRecorder.SetTag(managedRoot, Locator(other), "taken"));
        var destination = Path.Combine(_root, "scratch", "taken", "copy.fwdata");

        var copied = ProjectCopyCommand.Copy(new ProjectCopyRequest(source, destination), TestActors.Person, managedRoot);

        Assert.True(copied.Succeeded, copied.Refusal?.Message);
        Assert.Equal(sourceTag + "-2", copied.Value!.Tag);
        Assert.Equal(copied.Value.Tag, KnownProjectRecorder.ReadTag(managedRoot, Locator(destination)));
        Assert.Equal(sourceTag, KnownProjectRecorder.ReadTag(managedRoot, Locator(source)));
    }

    [Fact]
    public void ASecondCopyOfTheSameSourceGetsTheNextFreeTag()
    {
        var (source, managedRoot) = _shared.RestoreCapturedSource(_pristine);
        var sourceTag = KnownProjectRecorder.ReadTag(managedRoot, Locator(source));
        var first = Path.Combine(_root, "scratch", sourceTag!, "a.fwdata");

        var one = ProjectCopyCommand.Copy(new ProjectCopyRequest(source, first), TestActors.Person, managedRoot);
        var two = ProjectCopyCommand.Copy(new ProjectCopyRequest(source, Path.Combine(_root, "scratch", "two", "b.fwdata")), TestActors.Person, managedRoot);

        Assert.True(one.Succeeded, one.Refusal?.Message);
        Assert.True(two.Succeeded, two.Refusal?.Message);
        Assert.NotEqual(one.Value!.Tag, two.Value!.Tag);
    }

    [Fact]
    public void AMachineStoreThatCannotBeReadRefusesBeforeAnythingIsCopied()
    {
        File.WriteAllText(Path.Combine(_managedRoot, "motif.db"), "not a database");

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(Source, Destination), TestActors.Person, _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopyNotRegistered, refused.Refusal!.Code);
        AssertNothingLeft();
    }

    [Fact]
    public void ACopyThatFailsAfterItWasRegisteredLeavesNoFilesAndNoTag()
    {
        var project = ProjectWithWordList("missing.tsv", writeFile: false);

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopySourceMissing, refused.Refusal!.Code);
        AssertNothingLeft();
        Assert.Null(KnownProjectRecorder.ReadTag(_managedRoot, Locator(Destination)));
        Assert.DoesNotContain(KnownProjectRegistry.ListExisting(_managedRoot),
            known => known.FullFwDataPath == Path.GetFullPath(Destination));
    }

    [Fact]
    public void ARollbackThatCannotDeleteAFileNamesItInsteadOfClaimingItRemovedEverything()
    {
        var project = ProjectWithWordList("missing.tsv", writeFile: false);
        var destination = Path.GetFullPath(Destination);

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot, path =>
        {
            if (path == destination) throw new IOException("locked");
            File.Delete(path);
        });

        Assert.Equal(RefusalCodes.ProjectCopySourceMissing, refused.Refusal!.Code);
        Assert.Contains(destination, refused.Refusal.Facts["leftover"], StringComparison.Ordinal);
        Assert.Contains("Left behind", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("was removed", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(destination));
        Assert.Null(KnownProjectRecorder.ReadTag(_managedRoot, Locator(Destination)));
    }

    [Fact]
    public void ACleanRollbackSaysEverythingWasRemoved()
    {
        var project = ProjectWithWordList("missing.tsv", writeFile: false);

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.Contains("Everything the copy had written was removed", refused.Refusal!.Message, StringComparison.Ordinal);
        Assert.False(refused.Refusal.Facts.ContainsKey("leftover"));
    }

    [Fact]
    public void ADestinationFolderThatExistedEmptyIsLeftAloneWhenTheCopyRollsBack()
    {
        var project = ProjectWithWordList("missing.tsv", writeFile: false);
        Directory.CreateDirectory(DestinationFolder);

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.False(refused.Succeeded);
        Assert.True(Directory.Exists(DestinationFolder));
        Assert.Empty(Directory.EnumerateFileSystemEntries(DestinationFolder));
    }

    [Fact]
    public void FoldersTheCopyCreatedAreRemovedButItsParentsThatExistedAreKept()
    {
        var project = ProjectWithWordList("missing.tsv", writeFile: false);
        var parent = Path.GetDirectoryName(DestinationFolder)!;
        Directory.CreateDirectory(parent);

        ProjectCopyCommand.Copy(new ProjectCopyRequest(project, Destination), TestActors.Person, _managedRoot);

        Assert.True(Directory.Exists(parent));
        Assert.False(Directory.Exists(DestinationFolder));
    }

    [Fact]
    public void AStrayStoreFileAtTheDestinationRefusesTheCopyAndIsNeverDeleted()
    {
        Directory.CreateDirectory(DestinationFolder);
        var stray = Path.Combine(DestinationFolder, "copy.motif.db-wal");
        File.WriteAllText(stray, "mine");

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(Source, Destination), TestActors.Person, _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopyDestinationExists, refused.Refusal!.Code);
        Assert.Equal("mine", File.ReadAllText(stray));
    }

    [Fact]
    public async Task TwoCopiesOfTheSameSourceAtOnceBothSucceedWithDifferentTags()
    {
        var (source, managedRoot) = _shared.RestoreCapturedSource(_pristine);
        var one = Path.Combine(_root, "scratch", "same", "one.fwdata");
        var two = Path.Combine(_root, "scratch", "same2", "two.fwdata");

        var results = await Task.WhenAll(
            Task.Run(() => ProjectCopyCommand.Copy(new ProjectCopyRequest(source, one), TestActors.Person, managedRoot)),
            Task.Run(() => ProjectCopyCommand.Copy(new ProjectCopyRequest(source, two), TestActors.Person, managedRoot)));

        Assert.All(results, result => Assert.True(result.Succeeded, result.Refusal?.Message));
        Assert.NotEqual(results[0].Value!.Tag, results[1].Value!.Tag);
        Assert.Equal(results[0].Value!.Tag, KnownProjectRecorder.ReadTag(managedRoot, Locator(one)));
        Assert.Equal(results[1].Value!.Tag, KnownProjectRecorder.ReadTag(managedRoot, Locator(two)));
    }

    [Fact]
    public void ACopyAnOlderBuildLeftUnregisteredIsNamedAndCanBeKeptWithProjectTagSet()
    {
        Directory.CreateDirectory(DestinationFolder);
        File.Copy(Source, Destination);

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(Source, Destination), TestActors.Person, _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopyDestinationExists, refused.Refusal!.Code);
        Assert.Contains("unregistered", refused.Refusal.Message, StringComparison.Ordinal);
        var suggested = refused.Refusal.Facts["suggestedTag"];
        Assert.Contains($"motif project tag --set {suggested} --project \"{Path.GetFullPath(Destination)}\"", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("<tag>", refused.Refusal.Message, StringComparison.Ordinal);
        var kept = ProjectTagCommands.Set(new SetProjectTagRequest(Destination, "kept"), _managedRoot);
        Assert.True(kept.Succeeded, kept.Refusal?.Message);
        var again = ProjectCopyCommand.Copy(new ProjectCopyRequest(Source, Destination), TestActors.Person, _managedRoot);
        Assert.DoesNotContain("unregistered", again.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATornSourceIsRefusedAndTheCopyLeavesNothing()
    {
        var bytes = File.ReadAllBytes(Source);
        File.WriteAllBytes(Source, bytes[..(bytes.Length / 2)]);

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(Source, Destination), TestActors.Person, _managedRoot);

        Assert.Equal("baseline.source-incomplete", refused.Refusal!.Code);
        Assert.Empty(Entries(Path.GetDirectoryName(Destination)!));
        Assert.Null(KnownProjectRecorder.ReadTag(_managedRoot, Locator(Destination)));
    }

    [Fact]
    public void AFailedCaptureRemovesWhatTheCopyCreatedSoItCanBeRunAgain()
    {
        var good = File.ReadAllBytes(Source);
        File.WriteAllText(Source, "<?xml version=\"1.0\"?><" + "language" + "project></" + "language" + "project>");

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(Source, Destination), TestActors.Person, _managedRoot);

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.ProjectCopyNotRegistered, refused.Refusal!.Code);
        Assert.Empty(Entries(Path.GetDirectoryName(Destination)!));
        File.WriteAllBytes(Source, good);
        Assert.True(ProjectCopyCommand.Copy(new ProjectCopyRequest(Source, Destination), TestActors.Person, _managedRoot).Succeeded);
    }

    [Theory]
    [InlineData("SharedSettings")]
    [InlineData("copy.motif.toml")]
    public void AnExistingSettingsFolderOrConfigAtTheDestinationIsRefusedBeforeAnythingIsWritten(string inTheWay)
    {
        var folder = Path.GetDirectoryName(Destination)!;
        Directory.CreateDirectory(folder);
        if (inTheWay == "SharedSettings")
        {
            Directory.CreateDirectory(Path.Combine(folder, inTheWay));
            File.WriteAllText(Path.Combine(folder, inTheWay, "LexiconSettings.plsx"), "mine");
        }
        else File.WriteAllText(Path.Combine(folder, inTheWay), "mine");

        var refused = ProjectCopyCommand.Copy(new ProjectCopyRequest(Source, Destination), TestActors.Person, _managedRoot);

        Assert.Equal(RefusalCodes.ProjectCopyDestinationExists, refused.Refusal!.Code);
        Assert.False(File.Exists(Destination));
        Assert.False(Directory.Exists(Path.Combine(folder, "WritingSystemStore")));
    }

    private static ProjectLocator Locator(string fwData) => new(Path.GetFullPath(fwData), Path.GetFileNameWithoutExtension(fwData));

    private static string[] Entries(string folder) =>
        Directory.Exists(folder) ? Directory.EnumerateFileSystemEntries(folder).ToArray() : [];

    private static object? Scalar(string store, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = store, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public void Dispose()
    {
        SharedProjectCopyTemplates.TryQuiesceAllDatabases(_root);
        _shared.TryQuiesceWorkDirs();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
