using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Installation;
using System.Threading;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Pins <see cref="BaselineCaptureCommand"/> over a real, file-backed seeded project: a first capture,
/// idempotent recapture of unchanged bytes, a genuinely new capture after a save, the lock-file
/// observation, and both renderings of the typed response.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class BaselineCaptureCommandTests : IClassFixture<BaselineCaptureCommandTests.SharedBaselineFixture>, IDisposable
{
    public sealed class SharedBaselineFixture : IDisposable
    {
        private readonly TestTempDirectory _snapshotRoot = TestTempDirectory.Create("motif-baseline-capture-snapshots-");
        private readonly string _workDir;
        private readonly string _snapshotDir;
        private string? _fwDataPath;
        private string? _managedRoot;
        private BaselineCaptureResponse? _response;
        private bool _built;

        public SharedBaselineFixture()
        {
            try
            {
                _workDir = _snapshotRoot.Combine("work");
                _snapshotDir = _snapshotRoot.Combine("default-captured");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal (string FwDataPath, string ManagedRoot, BaselineCaptureResponse Response) RestoreDefaultCaptured(
            PristineProjectFixture pristine)
        {
            EnsureBuilt(pristine);
            RestoreDirectory(_snapshotDir, _workDir);
            return (_fwDataPath!, _managedRoot!, _response!);
        }

        private void EnsureBuilt(PristineProjectFixture pristine)
        {
            if (_built) return;
            try
            {
                var copied = pristine.CopyProjectFile();
                var sourceDir = Path.GetDirectoryName(copied)!;
                var fwDataName = Path.GetFileName(copied);
                var projectDir = Path.Combine(_workDir, "project");
                var managedRoot = Path.Combine(_workDir, "managed");
                ResetWorkDir(_workDir);
                CopyDirectory(sourceDir, projectDir);
                Directory.CreateDirectory(managedRoot);
                var fwDataPath = Path.Combine(projectDir, fwDataName);
                var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
                Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
                SnapshotDirectoryAtomic(_workDir, _snapshotDir);
                _fwDataPath = fwDataPath;
                _managedRoot = managedRoot;
                _response = outcome.Value!;
                _built = true;
            }
            catch
            {
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_snapshotDir);
                _fwDataPath = null;
                _managedRoot = null;
                _response = null;
                _built = false;
                throw;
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
            TryDeleteDirectory(stagingDir);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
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

        private static void RestoreDirectory(string snapshotDir, string workDir)
        {
            var stores = CollectStorePaths(snapshotDir, workDir);
            QuiesceAllDatabases(workDir, stores);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            foreach (var store in stores)
                StoreFiles.DeleteOrphanSidecars(store);
            CopyDirectory(snapshotDir, workDir);
        }

        private static void ResetWorkDir(string workDir)
        {
            var stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            QuiesceAllDatabases(workDir, stores);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            foreach (var store in stores)
                StoreFiles.DeleteOrphanSidecars(store);
        }

        private static HashSet<string> CollectStorePaths(string snapshotDir, string workDir)
        {
            var stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pattern in new[] { "*.fwdata", "*.motif.db", "motif.db" })
            {
                foreach (var file in Directory.GetFiles(snapshotDir, pattern, SearchOption.AllDirectories))
                {
                    var projected = Path.Combine(workDir, Path.GetRelativePath(snapshotDir, file));
                    stores.Add(pattern == "*.fwdata" ? StorePathFor(projected) : projected);
                }
            }
            return stores;
        }

        private static void QuiesceAndCheckpoint(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
            {
                foreach (var databasePath in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                {
                    StoreFiles.Quiesce(databasePath);
                    if (!File.Exists(databasePath)) continue;
                    if (databasePath.EndsWith(".motif.db", StringComparison.OrdinalIgnoreCase))
                    {
                        MotifDatabase.CheckpointHeldExclusively(databasePath);
                        StoreFiles.Quiesce(databasePath);
                    }
                    else
                    {
                        CheckpointMachineDatabase(databasePath);
                    }
                }
            }
        }

        private static void CheckpointMachineDatabase(string databasePath)
        {
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                   {
                       DataSource = databasePath,
                       Mode = SqliteOpenMode.ReadWrite,
                       Pooling = false,
                       DefaultTimeout = 30,
                   }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                using var reader = command.ExecuteReader();
                // Columns: busy, log frames, checkpointed frames; the last two are -1 outside WAL mode.
                if (!reader.Read() || reader.GetInt64(0) != 0 || reader.GetInt64(1) > 0)
                    throw new IOException($"SQLite checkpoint remained busy for {databasePath}.");
            }
            StoreFiles.Quiesce(databasePath);
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (IsSkippedCopyFile(file)) continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
                File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(file));
            }
        }

        private static bool IsSkippedCopyFile(string file) =>
            file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-journal", StringComparison.OrdinalIgnoreCase);

        internal static void QuiesceAllDatabases(string root, HashSet<string>? collected = null)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
            {
                string[] paths;
                try { paths = Directory.GetFiles(root, pattern, SearchOption.AllDirectories); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (var databasePath in paths)
                {
                    collected?.Add(databasePath);
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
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
            QuiesceAllDatabases(_snapshotRoot.FullName);
            _snapshotRoot.Dispose();
        }
    }

    private readonly PristineProjectFixture _pristine;
    private readonly SharedBaselineFixture _shared;
    private readonly TestTempDirectory _managedRootsParent =
        TestTempDirectory.Create("motif-baseline-capture-roots-");

    public BaselineCaptureCommandTests(PristineProjectFixture pristine, SharedBaselineFixture shared)
    {
        _pristine = pristine;
        _shared = shared;
    }

    public void Dispose()
    {
        SharedBaselineFixture.QuiesceAllDatabases(_managedRootsParent.FullName);
        _managedRootsParent.Dispose();
    }

    private static bool HasPublishedBaseline(string path)
    {
        var published = false;
        ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText, (database, project) =>
        {
            published = new BaselineRepository(database)
                .GetCurrentPublished(ProjectWorkspaceKey.Compute(project)) is not null;
            return CommandOutcome<string>.Success(string.Empty);
        });
        return published;
    }

    [Theory]
    [InlineData("Trial")]
    [InlineData("Dry Run")]
    public void ACancellationDuringTheCommandsBaselineCaptureIsAnsweredAndPublishesNothing(string command)
    {
        var path = _pristine.CopyProjectFile();
        var root = _managedRootsParent.Combine("cancelled");
        using var cancel = new CancellationTokenSource();
        BaselineCaptureCommand.StartingForTests.Value = cancel.Cancel;

        var refusal = command == "Trial"
            ? TrialWorkflow.Enqueue(new EnqueueTrialRequest(path, MotifProductVersion.CurrentText, "proposal/one"),
                root, "unused", BaselineMode.BestEffort, cancel.Token).Refusal
            : InCommandJobs.DryRun(new EnqueueDryRunRequest(path, MotifProductVersion.CurrentText, "proposal/one"),
                new InCommandRun(root, null), cancel.Token).Refusal;

        Assert.True(cancel.IsCancellationRequested);
        Assert.Equal(RefusalCodes.AssessmentCancelled, refusal!.Code);
        Assert.Equal($"The {command} was cancelled while it captured a Baseline. Run it again.", refusal.Message);
        Assert.False(HasPublishedBaseline(path));
    }

    [Fact]
    public void TheBeforeSideStartsItsSlotWaitAfterTheBaselineCapture()
    {
        var path = _pristine.CopyProjectFile();
        using var outer = PanGlossSlotWait.Begin("trial before-assess", path, TimeSpan.FromHours(1));
        long? atCapture = null;
        PanGlossSlotWait.Scope? before = null;
        BaselineCaptureCommand.StartingForTests.Value = () => atCapture = System.Diagnostics.Stopwatch.GetTimestamp();
        TrialWorkflow.BeforeSideForTests.Value = () => before = PanGlossSlotWait.Current;

        TrialWorkflow.Enqueue(new EnqueueTrialRequest(path, MotifProductVersion.CurrentText, "proposal/one"),
            _managedRootsParent.Combine("renewed"), "unused", BaselineMode.BestEffort, CancellationToken.None);

        var hour = (long)TimeSpan.FromHours(1).TotalSeconds * System.Diagnostics.Stopwatch.Frequency;
        Assert.True(before!.DeadlineTimestamp >= atCapture + hour);
        Assert.Equal(TimeSpan.FromHours(1), before.Timeout);
    }

    [Fact]
    public void FirstCaptureRecordsANewBaselineFromTheSavedFile()
    {
        var fwDataPath = _pristine.CopyProjectFile();

        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), NewManagedRoot());

        Assert.True(outcome.Succeeded);
        var response = outcome.Value!;
        Assert.False(response.ReusedExistingBytes);
        Assert.False(response.FieldWorksHeldProject);
        Assert.True(File.Exists(response.FwDataPath));
        Assert.NotEqual(fwDataPath, response.FwDataPath);
        Assert.Equal(File.GetLastWriteTimeUtc(fwDataPath), response.SourceLastWriteUtc.UtcDateTime);
    }

    [RequiresSymbolicLinkFact]
    public void ABaselineRootThatIsALinkIsRefusedAsAnOwnedRootViolation()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var root = NewManagedRoot();
        var elsewhere = _managedRootsParent.Combine("elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateSymbolicLink(Path.Combine(root, "baselines"), elsewhere);

        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), root);

        Assert.False(outcome.Succeeded);
        Assert.Equal("baseline.owned-root-violation", outcome.Refusal!.Code);
    }

    // No wait for the summary: one small job, once per Baseline, and only with a parser.
    [Fact]
    public void ACaptureQueuesOnlyTheSmallSummaryJobAndOnce()
    {
        var (fwDataPath, _, _) = _shared.RestoreDefaultCaptured(_pristine);

        Assert.False(BaselineSummaryPrebuild.QueueAfterCapture(fwDataPath, parserPath: null));
        Assert.True(BaselineSummaryPrebuild.QueueAfterCapture(fwDataPath, "/parser/pangloss"));
        Assert.False(BaselineSummaryPrebuild.QueueAfterCapture(fwDataPath, "/parser/pangloss"));

        var queued = ProjectStoreCommand.Run(fwDataPath, MotifProductVersion.CurrentText, (database, project) =>
            SIL.Motif.Contract.Commands.CommandOutcome<string>.Success(string.Join(",",
                new JobRepository(database).ListActive(ProjectWorkspaceKey.Compute(project))
                    .Select(job => job.Kind).Where(kind => kind.StartsWith("parsimony", StringComparison.Ordinal)))));
        Assert.Equal("parsimony-summary", queued.Value);
    }

    // The window lists Known projects from the same store the CLI fills, so capture itself must fill it.
    [Fact]
    public void ASuccessfulCaptureRecordsTheProjectAsKnownUnderTheManagedRoot()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        Assert.Empty(KnownProjectsQuery.List(managedRoot));

        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(outcome.Succeeded);
        var known = Assert.Single(KnownProjectsQuery.List(managedRoot));
        Assert.Equal(Path.GetFullPath(fwDataPath), known.FullFwDataPath);
        Assert.Equal(outcome.Value!.Token.ProjectIdentity, known.ProjectIdentity);
        Assert.NotNull(known.WordformCount);
        Assert.Equal("Not parsed yet", known.StateText);
    }

    [Fact]
    public void AReplacedProjectKeepsItsSavedIdentityAndDoesNotShowThePreviousBaselineCounts()
    {
        var (fwDataPath, managedRoot, _) = _shared.RestoreDefaultCaptured(_pristine);
        var replacementIdentity = Guid.NewGuid();
        var document = XDocument.Load(fwDataPath);
        var languageProject = document.Descendants("rt").Single(element =>
            element.Attribute("class")?.Value == "LangProject");
        languageProject.SetAttributeValue("guid", replacementIdentity.ToString("D"));
        document.Save(fwDataPath);

        var known = Assert.Single(KnownProjectsQuery.List(managedRoot));

        Assert.Equal(replacementIdentity.ToString("D"), known.ProjectIdentity);
        Assert.Null(known.WordformCount);
        Assert.Null(known.StateText);
    }

    [Fact]
    public void ACorruptBaselineTimestampLeavesRecentMetadataEmpty()
    {
        var (fwDataPath, managedRoot, first) = _shared.RestoreDefaultCaptured(_pristine);
        var locator = new ProjectLocator(Path.GetFullPath(fwDataPath), Path.GetFileNameWithoutExtension(fwDataPath));
        var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, MotifProductVersion.Current);
        using (var database = catalog.OpenOwned(locator))
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE Baselines SET PublishedUtc = 'invalid timestamp';";
            command.ExecuteNonQuery();
        }

        var known = Assert.Single(KnownProjectsQuery.List(managedRoot));

        Assert.Equal(first.Token.ProjectIdentity, known.ProjectIdentity);
        Assert.Null(known.WordformCount);
        Assert.Null(known.StateText);
    }

    [Fact]
    public void KnownProjectStateShowsChangesNotAppliedYetWhenTheProjectStoreHasOperations()
    {
        var (fwDataPath, managedRoot, _) = _shared.RestoreDefaultCaptured(_pristine);
        var fullPath = Path.GetFullPath(fwDataPath);
        var project = new ProjectLocator(fullPath, Path.GetFileNameWithoutExtension(fullPath));
        var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, MotifProductVersion.Current);
        using (var database = catalog.OpenOwned(project))
        {
            var proposalId = CanonicalId.FromGuid(Guid.NewGuid());
            var draft = new DraftDocument
            {
                ProposalId = proposalId.Value,
                Operations = [new DraftOperation { OperationId = "operation-1", Kind = "lexical/setGloss" }],
            };
            new ProposalRepository(database).CreateDraft(PendingChanges.DraftName, proposalId,
                JsonSerializer.Serialize(draft), TestActors.Person.Identity, ProposalRoles.PendingChanges);
        }

        var known = Assert.Single(KnownProjectsQuery.List(managedRoot));

        Assert.Equal("Changes not applied yet", known.StateText);
    }

    [Fact]
    public void ARecentProjectWithASaveAfterItsBaselineNeedsRefreshDespiteAnAssessmentPointer()
    {
        var (path, root, first) = _shared.RestoreDefaultCaptured(_pristine);
        var locator = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        using (var database = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, MotifProductVersion.Current)
                   .OpenOwned(locator))
        {
            var assessments = new AssessmentRepository(database);
            assessments.Record(new NewAssessmentRecord("recent-results", null, null, "pangloss", "parse-time",
                "{}", "sha256:scope", new SIL.Motif.Host.Assess.AssessmentSubject.Words(
                    SIL.Motif.Host.Corpus.Selection.Create("Default", ["one"]), "whitespace", "1"),
                JsonSerializer.Serialize(first.Token), null, null, "sha256:grammar",
                null, null, null, new AssessmentRecordMaterial.Words([])));
            assessments.PromoteToCurrent("recent-results");
        }
        Assert.Equal("Results available", Assert.Single(KnownProjectsQuery.List(root)).StateText);
        File.SetLastWriteTimeUtc(path, first.SourceLastWriteUtc.UtcDateTime.AddMinutes(1));

        var recent = Assert.Single(KnownProjectsQuery.List(root));

        Assert.Equal("Refresh needed", recent.StateText);
        Assert.NotNull(recent.WordformCount);
    }

    [Fact]
    public void RecapturingTheSameSavedBytesReusesTheExistingPublication()
    {
        var (fwDataPath, managedRoot, first) = _shared.RestoreDefaultCaptured(_pristine);

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(second.Succeeded);
        Assert.True(second.Value!.ReusedExistingBytes);
        Assert.Equal(first.Token.BundleDigest, second.Value.Token.BundleDigest);
        Assert.Equal(first.Token.SemanticSnapshotDigest, second.Value.Token.SemanticSnapshotDigest);
    }

    // The window holds whatever token a capture answers with, and an Assessment records the stored one.
    [Fact]
    public void RecapturingTheSameSavedBytesAnswersWithTheBaselineTheStoreKeepsCurrent()
    {
        var (fwDataPath, managedRoot, first) = _shared.RestoreDefaultCaptured(_pristine);

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(second.Succeeded);
        var current = CurrentBaselineQuery.Query(new CurrentBaselineRequest(fwDataPath));
        Assert.True(current.Succeeded);
        Assert.Equal(current.Value!.Token, second.Value!.Token);
        Assert.Equal(first.Token, second.Value.Token);
    }

    [Fact]
    public void RecapturingAfterTheProjectIsSavedAgainProducesANewCapture()
    {
        var (fwDataPath, managedRoot, first) = _shared.RestoreDefaultCaptured(_pristine);
        using var cache = new FwDataProjectLoader().LoadPrivateCache(fwDataPath);

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
            () => cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create());
        new FwDataProjectLoader().SavePrivate(cache);

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(second.Succeeded);
        Assert.False(second.Value!.ReusedExistingBytes);
        Assert.NotEqual(first.Token.BundleDigest, second.Value.Token.BundleDigest);
        Assert.NotEqual(first.Token.SemanticSnapshotDigest, second.Value.Token.SemanticSnapshotDigest);
    }

    // A file where the copy would be made proves that no copy, and so no model load, was needed.
    [Fact]
    public void AnUnchangedProjectReusesItsBaselineWithoutCopyingIt()
    {
        var (fwDataPath, managedRoot, first) = _shared.RestoreDefaultCaptured(_pristine);
        BlockStaging(managedRoot);

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.True(second.Value!.ReusedExistingBytes);
        Assert.Equal(first.Token, second.Value.Token);
    }

    [Fact]
    public void TheParsimonySummaryKeptBesideABaselineDoesNotMakeItLookDamaged()
    {
        var (fwDataPath, managedRoot, _) = _shared.RestoreDefaultCaptured(_pristine);
        var copy = Assert.Single(Directory.GetFiles(managedRoot, "*.fwdata", SearchOption.AllDirectories));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(copy)!, "parsimony-summary.json"), "{}");
        BlockStaging(managedRoot);

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.True(second.Value!.ReusedExistingBytes);
    }

    [Fact]
    public void ANewerBaselineLayoutRefusesCleanlyWithoutCallingItDamagedOrChangingAnything()
    {
        var (fwDataPath, managedRoot, _) = _shared.RestoreDefaultCaptured(_pristine);
        var copy = Assert.Single(Directory.GetFiles(managedRoot, "*.fwdata", SearchOption.AllDirectories));
        var folder = Path.GetDirectoryName(copy)!;
        var layoutPath = Path.Combine(folder, BaselineCapturePublisher.LayoutFileName);
        var futureFile = Path.Combine(folder, "future-file.json");
        File.WriteAllText(layoutPath, "{\"layoutVersion\":2}");
        File.WriteAllText(futureFile, "{}");

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.False(second.Succeeded);
        Assert.Equal("baseline.newer-layout", second.Refusal!.Code);
        Assert.Contains("made by a newer Motif; use that version or later", second.Refusal.Message);
        Assert.DoesNotContain("damaged", second.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(second.Refusal.Facts.ContainsKey("next"));
        Assert.Equal("{\"layoutVersion\":2}", File.ReadAllText(layoutPath));
        Assert.True(File.Exists(futureFile));
    }

    [Fact]
    public void AnUnexplainedFileAtTheCurrentLayoutVersionStillRefusesWithOwnedRootViolation()
    {
        var (fwDataPath, managedRoot, _) = _shared.RestoreDefaultCaptured(_pristine);
        var copy = Assert.Single(Directory.GetFiles(managedRoot, "*.fwdata", SearchOption.AllDirectories));
        var folder = Path.GetDirectoryName(copy)!;
        File.WriteAllText(Path.Combine(folder, "stray.txt"), "stray");

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.False(second.Succeeded);
        Assert.Equal("baseline.owned-root-violation", second.Refusal!.Code);
    }

    [Fact]
    public void TheSameBytesSavedAgainReuseTheBaselineAndRecordTheNewSaveTime()
    {
        var (fwDataPath, managedRoot, _) = _shared.RestoreDefaultCaptured(_pristine);
        var savedAgain = File.GetLastWriteTimeUtc(fwDataPath).AddMinutes(-5);
        File.SetLastWriteTimeUtc(fwDataPath, savedAgain);
        BlockStaging(managedRoot);

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.Equal(savedAgain, second.Value!.SourceLastWriteUtc.UtcDateTime);
        var stored = ProjectStoreCommand.Run(fwDataPath, MotifProductVersion.CurrentText, (database, project) =>
            SIL.Motif.Contract.Commands.CommandOutcome<string>.Success(new BaselineRepository(database)
                .GetCurrent(ProjectWorkspaceKey.Compute(project))!.SourceLastWriteUtc.UtcDateTime.ToString("O")));
        Assert.Equal(savedAgain.ToString("O"), stored.Value);
    }

    [Theory]
    [InlineData("writing system")]
    [InlineData("shared settings")]
    [InlineData("removed writing system")]
    public void AChangedCapturedFileBesideTheModelIsCapturedAgain(string changed)
    {
        var (fwDataPath, managedRoot, first) = _shared.RestoreDefaultCaptured(_pristine);
        var folder = Path.GetDirectoryName(fwDataPath)!;
        if (changed == "writing system")
        {
            var ldml = Directory.GetFiles(Path.Combine(folder, "WritingSystemStore"), "*.ldml").First();
            var written = File.GetLastWriteTimeUtc(ldml);
            File.AppendAllText(ldml, "<!-- edited -->");
            File.SetLastWriteTimeUtc(ldml, written);
        }
        else if (changed == "removed writing system")
        {
            File.Delete(Directory.GetFiles(Path.Combine(folder, "WritingSystemStore"), "*.ldml").First());
        }
        else
        {
            var settings = Directory.CreateDirectory(Path.Combine(folder, "SharedSettings")).FullName;
            File.WriteAllText(Path.Combine(settings, Environment.UserName + ".ulsx"), "<settings/>");
        }

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.False(second.Value!.ReusedExistingBytes);
        Assert.NotEqual(first.Token.BundleDigest, second.Value.Token.BundleDigest);
    }

    [Fact]
    public void ADamagedPublicationIsCapturedAgain()
    {
        var (fwDataPath, managedRoot, first) = _shared.RestoreDefaultCaptured(_pristine);
        File.WriteAllText(first.FwDataPath, "");

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.Equal(File.ReadAllBytes(fwDataPath), File.ReadAllBytes(second.Value!.FwDataPath));
    }

    [Fact]
    public void ABaselineAnotherBuildRecordedIsCapturedInFull()
    {
        var (fwDataPath, managedRoot, _) = _shared.RestoreDefaultCaptured(_pristine);
        ExecuteSql(fwDataPath, "UPDATE BaselineSummaries SET SummaryJson = " +
            "json_set(SummaryJson, '$.capturedBy', 'another build');");
        BlockStaging(managedRoot);

        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.False(outcome.Succeeded);
    }

    [Theory]
    [InlineData("UPDATE BaselineSummaries SET SummaryJson = 'not json';")]
    [InlineData("UPDATE BaselineSummaries SET SummaryJson = json_set(SummaryJson, '$.WordCount', -1);")]
    [InlineData("UPDATE Baselines SET ProjectionVersion = 'an older projection';")]
    public void ARowTheShortcutCannotUseIsRepairedByAFullCapture(string damage)
    {
        var (fwDataPath, managedRoot, first) = _shared.RestoreDefaultCaptured(_pristine);
        var summary = ExecuteSql(fwDataPath, "SELECT SummaryJson FROM BaselineSummaries;");
        ExecuteSql(fwDataPath, damage);

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.Equal(summary, ExecuteSql(fwDataPath, "SELECT SummaryJson FROM BaselineSummaries;"));
        BlockStaging(managedRoot);
        var third = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(third.Succeeded, third.Refusal?.Message);
        Assert.Equal(first.Token.ProjectionVersion, third.Value!.Token.ProjectionVersion);
    }

    private static string? ExecuteSql(string fwDataPath, string sql) =>
        ProjectStoreCommand.Run(fwDataPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return SIL.Motif.Contract.Commands.CommandOutcome<string>.Success(command.ExecuteScalar() as string ?? "");
        }).Value;

    [Fact]
    public void AnUnchangedRecaptureQueuesTheSourceIndexOnlyWhileItIsMissing()
    {
        var (waiting, managedRoot, _) = _shared.RestoreDefaultCaptured(_pristine);
        var built = _pristine.CopyProjectFile();

        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(waiting), managedRoot).Succeeded);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(built, NoBackground: true), managedRoot)
            .Succeeded);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(built), managedRoot).Succeeded);

        Assert.Equal(["source-index"], ActiveJobs(waiting));
        Assert.Empty(ActiveJobs(built));
    }

    private static void BlockStaging(string managedRoot) =>
        File.WriteAllText(BaselineCapturePublisher.StagingRootIn(Path.Combine(managedRoot, "baselines")), "");

    [Fact]
    public void ReportsFieldWorksHoldsTheProjectWhenALockFileIsPresent()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        using var lockHandle = new FileStream(
            fwDataPath + ".lock", FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), NewManagedRoot());

        Assert.True(outcome.Succeeded);
        Assert.True(outcome.Value!.FieldWorksHeldProject);
    }

    [Fact]
    public void ReportsFieldWorksDoesNotHoldTheProjectWhenNoLockFileExists()
    {
        var fwDataPath = _pristine.CopyProjectFile();

        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), NewManagedRoot());

        Assert.True(outcome.Succeeded);
        Assert.False(outcome.Value!.FieldWorksHeldProject);
    }

    [WindowsFileLockFact]
    public void PublishedCaptureSucceedsWhenMachineRegistrationCannotOpen()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        using var machineDb = new FileStream(
            Path.Combine(managedRoot, "motif.db"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);

        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(outcome.Succeeded);
        Assert.NotNull(outcome.Value!.Token);
        Assert.NotNull(outcome.Value.RegistrationFailure);
        Assert.Contains("capture succeeded", outcome.Value.RegistrationFailure!.Message, StringComparison.Ordinal);
        Assert.Contains("motif.db", outcome.Value.RegistrationFailure!.Message, StringComparison.Ordinal);
        var rendered = CommandTextRenderer.Render(outcome, asJson: false);
        Assert.Contains("Warning:", rendered.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void HumanRenderingNamesTheFreshnessAsOfFieldWorksLastSave()
    {
        var (_, _, first) = _shared.RestoreDefaultCaptured(_pristine);
        var outcome = CommandOutcome<BaselineCaptureResponse>.Success(first);

        var rendered = CommandTextRenderer.Render(outcome, asJson: false);

        Assert.Equal(0, rendered.ExitCode);
        Assert.Contains("as of FieldWorks' last save", rendered.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void JsonRendersAndBindsBackToTheTypedResponse()
    {
        var (_, _, first) = _shared.RestoreDefaultCaptured(_pristine);
        var outcome = CommandOutcome<BaselineCaptureResponse>.Success(first);

        var rendered = CommandTextRenderer.Render(outcome, asJson: true);

        Assert.Equal(0, rendered.ExitCode);
        var bound = ProjectionJson.Deserialize<BaselineCaptureResponse>(rendered.Output);
        Assert.NotNull(bound);
        Assert.Equal(outcome.Value!.Token.BundleDigest, bound!.Token.BundleDigest);
        Assert.Equal(outcome.Value.FwDataPath, bound.FwDataPath);
        Assert.Equal(outcome.Value.ReusedExistingBytes, bound.ReusedExistingBytes);
    }

    // Issue 296: an admitted workflow's gate lock ends when the command returns, so nothing may commit after it.
    [Fact]
    public void ANoBackgroundCaptureLeavesNoJobAfterFreshReuseAndRecapture()
    {
        using var cache = _pristine.NewScratch();
        var fwDataPath = cache.ProjectId.Path;
        var managedRoot = NewManagedRoot();
        var request = new BaselineCaptureRequest(fwDataPath, NoBackground: true);

        var fresh = BaselineCaptureCommand.Capture(request, managedRoot);
        Assert.True(fresh.Succeeded, fresh.Refusal?.Message);
        Assert.False(fresh.Value!.ReusedExistingBytes);
        Assert.Empty(ActiveJobs(fwDataPath));

        var reused = BaselineCaptureCommand.Capture(request, managedRoot);
        Assert.True(reused.Succeeded, reused.Refusal?.Message);
        Assert.True(reused.Value!.ReusedExistingBytes);
        Assert.Empty(ActiveJobs(fwDataPath));

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
            () => cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create());
        new FwDataProjectLoader().SavePrivate(cache);
        var recaptured = BaselineCaptureCommand.Capture(request, managedRoot);
        Assert.True(recaptured.Succeeded, recaptured.Refusal?.Message);
        Assert.False(recaptured.Value!.ReusedExistingBytes);
        Assert.Empty(ActiveJobs(fwDataPath));
        Assert.Equal(recaptured.Value.Token, CurrentBaselineQuery.Query(new CurrentBaselineRequest(fwDataPath)).Value!.Token);
    }

    // The default capture still queues the Source index refresh, so the foreground-only mode is the difference.
    [Fact]
    public void ADefaultCaptureStillQueuesTheSourceIndexRefresh()
    {
        var (fwDataPath, _, _) = _shared.RestoreDefaultCaptured(_pristine);

        Assert.Contains("source-index", ActiveJobs(fwDataPath));
    }

    [Fact]
    public void CaptureRecordsEntryOwnerMarkerForPublishedBaseline()
    {
        var (first, managedRoot, one) = _shared.RestoreDefaultCaptured(_pristine);
        var second = _pristine.CopyProjectFile();

        var two = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(second, NoBackground: true), managedRoot);

        Assert.True(two.Succeeded, two.Refusal?.Message);
        var digest = one.Token.BundleDigest["sha256:".Length..];
        var marker = Path.Combine(managedRoot, "entry-owners", "baselines", digest);
        Assert.True(File.Exists(marker));
        var owners = File.ReadAllLines(marker);
        Assert.Contains(Path.GetFullPath(Path.ChangeExtension(first, ".motif.db")), owners);
        Assert.Contains(Path.GetFullPath(Path.ChangeExtension(second, ".motif.db")), owners);
    }

    private static string[] ActiveJobs(string fwDataPath) =>
        ProjectStoreCommand.Run(fwDataPath, MotifProductVersion.CurrentText, (database, project) =>
            SIL.Motif.Contract.Commands.CommandOutcome<string[]>.Success(
                new JobRepository(database).ListActive(ProjectWorkspaceKey.Compute(project))
                    .Select(job => job.Kind).ToArray())).Value!;

    private string NewManagedRoot()
    {
        var root = _managedRootsParent.Combine(Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
}
