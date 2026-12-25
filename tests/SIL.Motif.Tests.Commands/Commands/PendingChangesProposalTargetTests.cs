using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class PendingChangesProposalTargetTests(
    PristineProjectFixture pristine,
    PendingChangesProposalTargetTests.SharedTargetFixture shared)
    : IClassFixture<PendingChangesProposalTargetTests.SharedTargetFixture>
{
    private string _path => shared.ProjectPath;

    public sealed class SharedTargetFixture : IDisposable
    {
        private readonly TestTempDirectory? _snapshotRoot;
        private readonly string _workDir = "";
        private readonly string _capturedDir = "";
        private readonly string _trialRootDir = "";
        private readonly string _finalizedDir = "";
        private string? _projectPath;
        private (Guid First, Guid Second) _words;
        private (BaselineToken Token, TrialEvidenceExpectation Trial) _trialRoot;
        private string? _finalizedProposalId;
        private bool _capturedBuilt;
        private bool _trialRootBuilt;
        private bool _finalizedBuilt;

        public string ProjectPath => _projectPath ?? throw new InvalidOperationException("Snapshot not initialized.");

        public SharedTargetFixture()
        {
            try
            {
                _snapshotRoot = TestTempDirectory.Create("motif-pending-target-snapshots-");
                _workDir = _snapshotRoot.Combine("work");
                _capturedDir = _snapshotRoot.Combine("captured");
                _trialRootDir = _snapshotRoot.Combine("trial-root");
                _finalizedDir = _snapshotRoot.Combine("finalized");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal (Guid First, Guid Second) RestoreCaptured(PristineProjectFixture pristine)
        {
            EnsureCapturedBuilt(pristine);
            RestoreDirectory(_capturedDir, _workDir);
            return _words;
        }

        internal (Guid First, Guid Second, BaselineToken Token, TrialEvidenceExpectation Trial) RestoreTrialRoot(
            PristineProjectFixture pristine)
        {
            EnsureTrialRootBuilt(pristine);
            RestoreDirectory(_trialRootDir, _workDir);
            return (_words.First, _words.Second, _trialRoot.Token, _trialRoot.Trial);
        }

        internal (Guid First, Guid Second, string ProposalId) RestoreFinalized(PristineProjectFixture pristine)
        {
            EnsureFinalizedBuilt(pristine);
            RestoreDirectory(_finalizedDir, _workDir);
            return (_words.First, _words.Second, _finalizedProposalId!);
        }

        private void EnsureCapturedBuilt(PristineProjectFixture pristine)
        {
            if (_capturedBuilt) return;
            try
            {
                var copied = pristine.CopyProjectFile();
                var sourceDir = Path.GetDirectoryName(copied)!;
                var fwDataName = Path.GetFileName(copied);
                var projectDir = Path.Combine(_workDir, Path.GetFileName(sourceDir));
                ResetWorkDir(_workDir);
                CopyDirectory(sourceDir, projectDir);
                var projectPath = Path.Combine(projectDir, fwDataName);
                Guid first = default, second = default;
                var loader = new FwDataProjectLoader();
                using (var cacheLease = ProjectApplyLease.TryAcquire(projectPath)!)
                using (var cache = loader.LoadCacheForWrite(projectPath, cacheLease))
                {
                    NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                    {
                        var factory = cache.ServiceLocator.GetInstance<IWfiWordformFactory>();
                        first = factory.Create(TsStringUtils.MakeString("alpha-word", cache.DefaultVernWs)).Guid;
                        second = factory.Create(TsStringUtils.MakeString("beta-word", cache.DefaultVernWs)).Guid;
                    });
                    loader.Save(cache);
                }
                var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(projectPath),
                    Path.Combine(Path.GetDirectoryName(projectPath)!, "target-managed"));
                Assert.True(captured.Succeeded, captured.Refusal?.Message);
                SnapshotDirectoryAtomic(_workDir, _capturedDir);
                _projectPath = projectPath;
                _words = (first, second);
                _capturedBuilt = true;
            }
            catch
            {
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_capturedDir);
                _projectPath = null;
                _capturedBuilt = false;
                throw;
            }
        }

        private void EnsureTrialRootBuilt(PristineProjectFixture pristine)
        {
            if (_trialRootBuilt) return;
            EnsureCapturedBuilt(pristine);
            try
            {
                RestoreDirectory(_capturedDir, _workDir);
                var seeded = SeedTrialRootFor(_projectPath!);
                SnapshotDirectoryAtomic(_workDir, _trialRootDir);
                _trialRoot = seeded;
                _trialRootBuilt = true;
            }
            catch
            {
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_trialRootDir);
                _trialRoot = default;
                _trialRootBuilt = false;
                throw;
            }
        }

        private void EnsureFinalizedBuilt(PristineProjectFixture pristine)
        {
            if (_finalizedBuilt) return;
            EnsureCapturedBuilt(pristine);
            try
            {
                RestoreDirectory(_capturedDir, _workDir);
                var path = _projectPath!;
                var proposalId = ProposalCommands.New(
                    new NewDraftRequest(path, "1.0", "proposal-seed", "A Proposal"), TestActors.Person).Value!.ProposalId;
                var loaded = PendingChanges.Load(new PendingChangesRequest(path, "1.0", proposalId));
                Assert.True(PendingChanges.Put(new PutPendingChangeRequest(path, "1.0", loaded.Value!.Revision,
                    Spelling(_words.First, "alpha-word"), proposalId), TestActors.Person).Succeeded);
                Assert.True(DraftRationale.Write(path, "1.0", "proposal-seed", "Why").Succeeded);
                var finalize = DraftRationale.Finalize(new FinalizeRequest(path, "1.0", "proposal-seed"));
                Assert.True(finalize.Succeeded, finalize.Refusal?.Message);
                SnapshotDirectoryAtomic(_workDir, _finalizedDir);
                _finalizedProposalId = proposalId;
                _finalizedBuilt = true;
            }
            catch
            {
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_finalizedDir);
                _finalizedProposalId = null;
                _finalizedBuilt = false;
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

        private static void QuiesceAllDatabases(string root, HashSet<string>? collected = null)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return;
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
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            if (_snapshotRoot is null) return;
            QuiesceAllDatabases(_snapshotRoot.FullName);
            _snapshotRoot.Dispose();
        }
    }

    private (Guid First, Guid Second) CaptureTwoWords() => shared.RestoreCaptured(pristine);

    private (Guid First, Guid Second, BaselineToken Token, TrialEvidenceExpectation Trial) WithTrialRoot() =>
        shared.RestoreTrialRoot(pristine);

    private (Guid First, Guid Second, string ProposalId) WithFinalizedProposal() =>
        shared.RestoreFinalized(pristine);

    private string NewProposal(string name) =>
        ProposalCommands.New(new NewDraftRequest(_path, "1.0", name, "A Proposal"), TestActors.Person).Value!.ProposalId;

    private static ChangeIntent Spelling(Guid wordform, string word) => new(CanonicalId.Mint().Value,
        "incorrect-spelling", CanonicalId.FromGuid(wordform).Value, word);

    [Fact]
    public void PutIntoAProposalLeavesThePendingDraftUnchanged()
    {
        var (first, _) = CaptureTwoWords();
        var proposalId = NewProposal("proposal-a");
        var before = PendingChanges.Load(new PendingChangesRequest(_path, "1.0", proposalId));

        var put = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", before.Value!.Revision,
            Spelling(first, "alpha-word"), proposalId), TestActors.Person);

        Assert.True(put.Succeeded, put.Refusal?.Message);
        Assert.Single(put.Value!.Changes);
        Assert.Empty(PendingChanges.Load(new PendingChangesRequest(_path, "1.0")).Value!.Changes);
        Assert.Single(PendingChanges.Load(new PendingChangesRequest(_path, "1.0", proposalId)).Value!.Changes);
    }

    [Fact]
    public void PutIntoAFinalizedProposalReopensIt()
    {
        var (_, second, proposalId) = WithFinalizedProposal();
        var finalized = PendingChanges.Load(new PendingChangesRequest(_path, "1.0", proposalId));
        Assert.Single(finalized.Value!.Changes);

        var put = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", finalized.Value.Revision,
            Spelling(second, "beta-word"), proposalId), TestActors.Person);

        Assert.True(put.Succeeded, put.Refusal?.Message);
        Assert.Equal(2, put.Value!.Changes.Count);
        using var database = ProjectMotifDatabase.Open(_path);
        Assert.True(new ProposalRepository(database).DraftNameExists("review/" + proposalId));
    }

    [Fact]
    public void APutNamingAnUnknownProposalIsRefused()
    {
        CaptureTwoWords();
        var put = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", "none",
            Spelling(Guid.NewGuid(), "x"), CanonicalId.Mint().Value), TestActors.Person);

        Assert.Equal("proposal.not-found", put.Refusal?.Code);
    }

    [Fact]
    public void AnApprovedReadingThatNamesACreatedAllomorphDependsOnItsCreation()
    {
        var (first, _) = CaptureTwoWords();
        var createdForm = CanonicalId.Mint();
        var creator = CanonicalId.Mint();
        using var cache = new FwDataProjectLoader().LoadCache(_path);
        var reading = new ParseAnalysis([new ParseMorph(createdForm.ToGuid().ToString("D"), null, null, null)]);

        var operations = AnalysisChangeComposer.Build(cache, new AnalysisChangeIntent(
            AnalysisChangeKinds.AddCandidate, CanonicalId.FromGuid(first), reading,
            CreatedInProposal: new Dictionary<CanonicalId, CanonicalId> { [createdForm] = creator }));

        var created = Assert.Single(operations);
        Assert.Equal(WfiAnalysisOperationKinds.CreateAnalysis, created.Kind);
        Assert.Equal(creator, Assert.Single(created.DependsOn).OperationId);
    }

    [Fact]
    public void AReadingNamingAnUnknownAllomorphStillFailsWithoutACreatingOperation()
    {
        var (first, _) = CaptureTwoWords();
        using var cache = new FwDataProjectLoader().LoadCache(_path);
        var reading = new ParseAnalysis([new ParseMorph(Guid.NewGuid().ToString("D"), null, null, null)]);

        var failure = Record.Exception(() => AnalysisChangeComposer.Build(cache, new AnalysisChangeIntent(
            AnalysisChangeKinds.AddCandidate, CanonicalId.FromGuid(first), reading)));

        Assert.NotNull(failure);
    }

    private PutPendingChangeRequest TrialWrite(Guid wordform, TrialEvidenceExpectation trial,
        SIL.Motif.Contract.Baselines.BaselineToken token, string? intoProposal)
    {
        var revision = PendingChanges.Load(new PendingChangesRequest(_path, "1.0", intoProposal)).Value!.Revision;
        return new PutPendingChangeRequest(_path, "1.0", revision, Spelling(wordform, "alpha-word"), intoProposal)
        {
            ExpectedContext = new ExpectedContext(token) { Trial = trial },
        };
    }

    [Fact]
    public void AWriteCarryingTrialEvidenceIsAcceptedAgainstTheSourceBaselineAndTheTrialRoot()
    {
        var (first, _, token, trial) = WithTrialRoot();

        var put = PendingChanges.Put(TrialWrite(first, trial, token, trial.ProposalId), TestActors.Person);

        Assert.True(put.Succeeded, put.Refusal?.Message);
    }

    [Fact]
    public void ATrialOfOneProposalCannotWriteIntoAnother()
    {
        var (first, _, token, trial) = WithTrialRoot();
        var other = NewProposal("proposal-other");

        var put = PendingChanges.Put(TrialWrite(first, trial, token, other), TestActors.Person);

        Assert.Equal("texts.evidence-changed", put.Refusal?.Code);
        Assert.Empty(PendingChanges.Load(new PendingChangesRequest(_path, "1.0", other)).Value!.Changes);
    }

    [Fact]
    public void ATrialContextCannotWriteIntoThePendingDraft()
    {
        var (first, _, token, trial) = WithTrialRoot();

        var put = PendingChanges.Put(TrialWrite(first, trial, token, null), TestActors.Person);

        Assert.Equal("texts.evidence-changed", put.Refusal?.Code);
        Assert.Empty(PendingChanges.Load(new PendingChangesRequest(_path, "1.0")).Value!.Changes);
    }

    [Fact]
    public void AStaleWriteIntoAFinalizedProposalLeavesItFinalized()
    {
        var (_, second, proposalId) = WithFinalizedProposal();
        var finalized = PendingChanges.Load(new PendingChangesRequest(_path, "1.0", proposalId));
        Assert.True(ProposalCommands.New(new NewDraftRequest(_path, "1.0", "review/" + proposalId, "Taken"), TestActors.Person).Succeeded);

        var put = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", finalized.Value!.Revision,
            Spelling(second, "beta-word"), proposalId), TestActors.Person);

        Assert.Equal("change.revision-conflict", put.Refusal?.Code);
        using var database = ProjectMotifDatabase.Open(_path);
        Assert.Null(new ProposalRepository(database).Get(CanonicalId.Parse(proposalId)).DraftName);
    }

    [Fact]
    public void LoadNamingAnUnknownProposalIsRefused()
    {
        CaptureTwoWords();

        var loaded = PendingChanges.Load(new PendingChangesRequest(_path, "1.0", CanonicalId.Mint().Value));

        Assert.Equal("proposal.not-found", loaded.Refusal?.Code);
    }

    [Theory]
    [InlineData("applied", "proposal.already-applied")]
    [InlineData("rejected", "proposal.not-editable")]
    [InlineData("superseded", "proposal.not-editable")]
    public void AFinalizedProposalThatIsNotWantedCannotBeLoadedOrEdited(string status, string code)
    {
        var (_, _, proposalId) = WithFinalizedProposal();
        using (var database = ProjectMotifDatabase.Open(_path))
            new ProposalRepository(database).SetStatus(CanonicalId.Parse(proposalId), status, null);

        var read = PendingChanges.Load(new PendingChangesRequest(_path, "1.0", proposalId));

        Assert.Equal(code, read.Refusal?.Code);
    }

    [Fact]
    public void TheTrialFitIsComputedOnceAndAgainWhenTheDraftOrTheCopyChanges()
    {
        var calls = 0;
        IReadOnlyList<ChangeFit> Compute() { calls++; return []; }

        TrialFitMemo.GetOrCompute("p", "r1", "job", true, Compute);
        TrialFitMemo.GetOrCompute("p", "r1", "job", true, Compute);
        Assert.Equal(1, calls);
        TrialFitMemo.GetOrCompute("p", "r2", "job", true, Compute);
        TrialFitMemo.GetOrCompute("p", "r1", "job", false, Compute);
        Assert.Equal(3, calls);
    }

    [Fact]
    public void AWriteNamingATrialRootAsCurrentEvidenceIsRefused()
    {
        var (first, _, token, trial) = WithTrialRoot();
        var asCurrent = new SelectionEvidenceExpectation("explicit", "", [], [], "sha256:x",
            trial.RootAssessmentId, [], [], []);
        var put = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0",
            PendingChanges.Load(new PendingChangesRequest(_path, "1.0")).Value!.Revision,
            Spelling(first, "alpha-word"))
        {
            ExpectedContext = new ExpectedContext(token) { SelectionEvidence = asCurrent },
        }, TestActors.Person);

        Assert.Equal("texts.evidence-changed", put.Refusal?.Code);
    }

    [Fact]
    public void AWriteNamingAMissingTrialRootIsRefused()
    {
        var (first, _, token, trial) = WithTrialRoot();
        var put = PendingChanges.Put(TrialWrite(first, trial with { RootAssessmentId = "missing" }, token,
            trial.ProposalId), TestActors.Person);

        Assert.Equal("texts.evidence-changed", put.Refusal?.Code);
    }

    private static (BaselineToken Token, TrialEvidenceExpectation Trial) SeedTrialRootFor(string path)
    {
        var proposalId = CanonicalId.Parse(ProposalCommands.New(
            new NewDraftRequest(path, "1.0", "trial-owner", "A Proposal"), TestActors.Person).Value!.ProposalId);
        var assessmentId = CanonicalId.Mint().Value;
        using var database = ProjectMotifDatabase.Open(path);
        var project = new ProjectLocator(Path.GetFullPath(path),
            Path.GetFileNameWithoutExtension(path));
        var token = new BaselineRepository(database).GetCurrent(
            ProjectWorkspaceKey.Compute(project))!.Token;
        var selection = Selection.Create("trial", ["alpha-word"]);
        new AssessmentRepository(database).Record(new NewAssessmentRecord(
            AssessmentId: assessmentId,
            ProposalId: proposalId,
            ProposalIntentDigest: "sha256:digest",
            Assessor: "test",
            Kind: "Coverage",
            ScopeJson: "{}",
            ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(selection, "whitespace-and-punctuation", "1"),
            BaselineToken: JsonSerializer.Serialize(token, MotifJson.CreateOptions()),
            OutcomeDigest: "sha256:outcome",
            SemanticDigest: "sha256:semantic",
            GrammarSourceSha256: "sha256:grammar",
            ModelFingerprint: "model",
            Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words([])
        ));
        return (token, new TrialEvidenceExpectation(proposalId.Value, "sha256:digest", assessmentId));
    }
}
