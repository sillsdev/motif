using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class PendingChangesTests : IClassFixture<PendingChangesTests.SharedPendingChangesFixture>, IDisposable
{
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();
    private readonly PristineProjectFixture _pristine;
    private readonly SharedPendingChangesFixture _shared;
    private readonly MainSnapshot _main;
    private readonly string _path;
    private readonly string _managed;

    public PendingChangesTests(PristineProjectFixture pristine, SharedPendingChangesFixture shared)
    {
        _pristine = pristine;
        _shared = shared;
        _main = shared.RestoreMain(pristine);
        _path = _main.ProjectPath;
        _managed = _main.ManagedPath;
    }

    public void Dispose() => _parser?.Dispose();

    public sealed record MainSnapshot(
        string ProjectPath,
        string ManagedPath,
        Guid SameSaveId,
        Guid ReviewWordId,
        Guid ChosenWordId,
        Guid ChosenAnalysisId,
        Guid OpinionWordId,
        Guid OpinionAnalysisId,
        Guid ChangedWordId,
        Guid PendingWordId,
        Guid PendingReadingId,
        Guid MisspelledId,
        Guid StaleWordId,
        Guid UnicodeWordId,
        Guid PreflightSpellingId);

    public sealed class SharedPendingChangesFixture : IDisposable
    {
        private readonly TestTempDirectory _root;
        private readonly string _workDir;
        private readonly string _snapshotDir;
        private MainSnapshot? _main;

        public SharedPendingChangesFixture()
        {
            _root = TestTempDirectory.Create("motif-pending-changes-shared-");
            try
            {
                _workDir = _root.Combine("main-work");
                _snapshotDir = _root.Combine("main-snapshot");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal MainSnapshot RestoreMain(PristineProjectFixture pristine)
        {
            if (_main is null)
                _main = BuildMainSnapshot(pristine);
            RestoreDirectory(_snapshotDir, _workDir);
            return _main;
        }

        private MainSnapshot BuildMainSnapshot(PristineProjectFixture pristine)
        {
            QuiesceAllDatabases(_workDir, swallowErrors: false);
            if (Directory.Exists(_workDir))
                Directory.Delete(_workDir, recursive: true);

            var copiedPath = pristine.CopyProjectFile();
            var copiedDir = Path.GetDirectoryName(copiedPath)!;
            try
            {
                CopyDirectory(copiedDir, _workDir);
            }
            finally
            {
                TryDeleteDirectory(copiedDir);
            }

            var path = Path.Combine(_workDir, Path.GetFileName(copiedPath));
            var managed = Path.Combine(_workDir, "managed");
            var seed = pristine.Seed;
            Guid sameSaveId = Guid.Empty;
            Guid reviewWordId = Guid.Empty;
            Guid chosenWordId = Guid.Empty;
            Guid chosenAnalysisId = Guid.Empty;
            Guid opinionWordId = Guid.Empty;
            Guid opinionAnalysisId = Guid.Empty;
            Guid changedWordId = Guid.Empty;
            Guid pendingWordId = Guid.Empty;
            Guid pendingReadingId = Guid.Empty;
            Guid misspelledId = Guid.Empty;
            Guid staleWordId = Guid.Empty;
            Guid unicodeWordId = Guid.Empty;
            Guid preflightSpellingId = Guid.Empty;

            var loader = new FwDataProjectLoader();
            using (var cacheLease = ProjectApplyLease.TryAcquire(path)!)
            using (var cache = loader.LoadCacheForWrite(path, cacheLease))
            {
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    var factory = cache.ServiceLocator.GetInstance<IWfiWordformFactory>();
                    var ws = cache.DefaultVernWs;
                    var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.FirstEntryId);
                    var msa = entry.MorphoSyntaxAnalysesOC.First();
                    var analyses = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>();
                    var bundles = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>();

                    (Guid WordId, Guid AnalysisId) CreateWordWithAnalysis(string form, bool approve)
                    {
                        var wordform = factory.Create(TsStringUtils.MakeString(form, ws));
                        var analysis = analyses.Create();
                        wordform.AnalysesOC.Add(analysis);
                        var bundle = bundles.Create();
                        analysis.MorphBundlesOS.Add(bundle);
                        bundle.MorphRA = entry.LexemeFormOA;
                        bundle.MsaRA = msa;
                        if (approve)
                            cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.approves);
                        return (wordform.Guid, analysis.Guid);
                    }

                    sameSaveId = factory.Create(TsStringUtils.MakeString("same-save", ws)).Guid;
                    reviewWordId = factory.Create(TsStringUtils.MakeString("review-word", ws)).Guid;
                    (chosenWordId, chosenAnalysisId) = CreateWordWithAnalysis("chosen-word", approve: false);
                    (opinionWordId, opinionAnalysisId) = CreateWordWithAnalysis("opinion-word", approve: true);
                    changedWordId = factory.Create(TsStringUtils.MakeString("changed-word", ws)).Guid;
                    pendingWordId = factory.Create(TsStringUtils.MakeString("pending-word", ws)).Guid;
                    factory.Create(TsStringUtils.MakeString("same-form", ws));
                    factory.Create(TsStringUtils.MakeString("same-form", ws));
                    pendingReadingId = factory.Create(TsStringUtils.MakeString("pending-reading", ws)).Guid;
                    misspelledId = factory.Create(TsStringUtils.MakeString("misspelled", ws)).Guid;
                    staleWordId = factory.Create(TsStringUtils.MakeString("stale-word", ws)).Guid;
                    unicodeWordId = factory.Create(TsStringUtils.MakeString("a\u0301", ws)).Guid;
                    preflightSpellingId = factory.Create(TsStringUtils.MakeString("preflight-spelling", ws)).Guid;
                });
                loader.Save(cache);
            }

            try
            {
                var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), managed);
                Assert.True(captured.Succeeded, captured.Refusal?.Message);
                SnapshotDirectoryAtomic(_workDir, path, _snapshotDir);
            }
            catch
            {
                TryDeleteDirectory(_snapshotDir);
                QuiesceAllDatabases(_workDir, swallowErrors: true);
                TryDeleteDirectory(_workDir);
                throw;
            }

            return new MainSnapshot(
                path, managed, sameSaveId, reviewWordId, chosenWordId, chosenAnalysisId,
                opinionWordId, opinionAnalysisId, changedWordId, pendingWordId,
                pendingReadingId, misspelledId, staleWordId, unicodeWordId, preflightSpellingId);
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
            CheckpointAllDatabases(sourceDir);
            StoreFiles.Quiesce(storePath);
            var stagingDir = targetDir + ".staging";
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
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
            var fwDataName = Path.GetFileName(Directory.GetFiles(snapshotDir, "*.fwdata").Single());
            var workFwDataPath = Path.Combine(workDir, fwDataName);
            var workStorePath = StorePathFor(workFwDataPath);
            QuiesceAllDatabases(workDir, swallowErrors: false);
            StoreFiles.Quiesce(workStorePath);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            StoreFiles.DeleteOrphanSidecars(workStorePath);
            CopyDirectory(snapshotDir, workDir);
        }

        private static void CheckpointAllDatabases(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var dbPath in Directory.EnumerateFiles(root, "*.motif.db", SearchOption.AllDirectories))
            {
                StoreFiles.Quiesce(dbPath);
                MotifDatabase.CheckpointHeldExclusively(dbPath);
                StoreFiles.Quiesce(dbPath);
            }
            foreach (var dbPath in Directory.EnumerateFiles(root, "motif.db", SearchOption.AllDirectories))
            {
                StoreFiles.Quiesce(dbPath);
                CheckpointMachineDb(dbPath);
                StoreFiles.Quiesce(dbPath);
            }
        }

        private static void CheckpointMachineDb(string path)
        {
            var fullPath = Path.GetFullPath(path);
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
            if (!reader.Read() || reader.GetInt64(0) != 0 || reader.GetInt64(1) > 0)
                throw new IOException("The machine store's write-ahead log could not be fully checkpointed.");
        }

        internal static void QuiesceAllDatabases(string root, bool swallowErrors)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
            {
                IEnumerable<string> paths;
                try
                {
                    paths = Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories).ToArray();
                }
                catch (Exception exception) when (swallowErrors && exception is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var databasePath in paths)
                {
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception exception) when (swallowErrors && exception is IOException or UnauthorizedAccessException) { }
                }
            }
        }

        private static bool IsSkippedCopyFile(string file) =>
            file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-journal", StringComparison.OrdinalIgnoreCase);

        internal static void CopyDirectory(string sourceDir, string destDir)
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

        private static void TryDeleteDirectory(string path)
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
            QuiesceAllDatabases(_workDir, swallowErrors: true);
            QuiesceAllDatabases(_snapshotDir, swallowErrors: true);
            _root.Dispose();
        }
    }

    [Fact]
    public void RecapturingAnUnchangedProjectKeepsPendingChangeFitting()
    {
        var wordformId = _main.SameSaveId;
        var managed = _managed;
        var first = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var pending = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", pending.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "same-save")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);

        File.SetLastWriteTimeUtc(_path, File.GetLastWriteTimeUtc(_path).AddMinutes(1));
        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed);
        var reloaded = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.True(first.Value!.Token.HasSameSemanticIdentity(second.Value!.Token));
        Assert.Equal(first.Value.Token.BundleDigest, second.Value.Token.BundleDigest);
        using var database = ProjectMotifDatabase.Open(_path);
        var project = new ProjectLocator(
            Path.GetFullPath(_path), Path.GetFileNameWithoutExtension(_path));
        var current = new BaselineRepository(database)
            .GetCurrent(SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(project));
        Assert.Equal(second.Value.Token, current!.Token);
        Assert.True(Assert.Single(reloaded.Value!.FitSummary).StillFits);
    }

    [Fact]
    public void DefaultTrialQueuesTheTouchedWordAndTheCanaryFromOutsideIt()
    {
        // Needs a project with only these two words so the canary assertion sees no other wordform.
        using var trialScratch = TestTempDirectory.Create("motif-pending-trial-");
        var copiedPath = _pristine.CopyProjectFile();
        var copiedDir = Path.GetDirectoryName(copiedPath)!;
        var trialDir = trialScratch.Combine("work");
        var path = Path.Combine(trialDir, Path.GetFileName(copiedPath));
        try
        {
            try
            {
                SharedPendingChangesFixture.CopyDirectory(copiedDir, trialDir);
            }
            finally
            {
                if (Directory.Exists(copiedDir)) Directory.Delete(copiedDir, recursive: true);
            }
            var loader = new FwDataProjectLoader();
            Guid changedId = Guid.Empty;
            using (var cacheLease = ProjectApplyLease.TryAcquire(path)!)
            using (var cache = loader.LoadCacheForWrite(path, cacheLease))
            {
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    var factory = cache.ServiceLocator.GetInstance<IWfiWordformFactory>();
                    changedId = factory.Create(TsStringUtils.MakeString("trial-changed", cache.DefaultVernWs)).Guid;
                    factory.Create(TsStringUtils.MakeString("trial-untouched", cache.DefaultVernWs));
                });
                loader.Save(cache);
            }
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path),
                Path.Combine(Path.GetDirectoryName(path)!, "trial-managed")).Succeeded);
            var pending = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
            var changed = PendingChanges.Put(new PutPendingChangeRequest(path, "1.0", pending.Value!.Revision,
                new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                    CanonicalId.FromGuid(changedId).Value, "trial-changed")), TestActors.Person);
            Assert.True(changed.Succeeded, changed.Refusal?.Message);

            var queued = JobCommands.EnqueueTrial(new EnqueueTrialRequest(path, "1.0", changed.Value!.DraftId!));

            Assert.True(queued.Succeeded, queued.Refusal?.Message);
            using var database = ProjectMotifDatabase.Open(path);
            var input = TrialJobInput.Parse(new JobRepository(database).Get(queued.Value!.JobId)!.InputJson);
            // The Affected Set is the touched word; the canary is the one word outside it.
            Assert.Equal(["trial-changed", "trial-untouched"], input.Words!.Order(StringComparer.Ordinal));
        }
        finally
        {
            SharedPendingChangesFixture.QuiesceAllDatabases(trialDir, swallowErrors: true);
        }
    }

    [Fact]
    public void ApplyingTheReviewedPendingChangeRecordsAReceiptAndClearsTheList()
    {
        var wordformId = _main.ReviewWordId;
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), _managed);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", initial.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "review-word")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        Assert.True(ProposalCommands.Label(new LabelRequest(_path, "1.0", PendingChanges.DraftName,
            "Correct word spelling")).Succeeded);
        Assert.True(DraftRationale.Write(_path, "1.0", PendingChanges.DraftName,
            "The project's spelling status needs correction.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_path, "1.0", PendingChanges.DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposalId = finalized.Value!.ProposalId;
        Assert.All(ProposalCommands.Preflight(new PreflightRequest(_path, "1.0", proposalId)).Value!.Changes,
            fit => Assert.True(fit.StillFits, fit.Reason));
        var dryRun = DryRunJobRunner.Run(_path, "1.0", proposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        var assessmentId = CanonicalId.Mint("assessment/").Value;
        using (var database = ProjectMotifDatabase.Open(_path))
        {
            new AssessmentRepository(database).Record(new NewAssessmentRecord(
            AssessmentId: assessmentId,
            ProposalId: CanonicalId.Parse(proposalId),
            ProposalIntentDigest: finalized.Value.IntentDigest,
            Assessor: "pangloss",
            Kind: "Correctness",
            ScopeJson: """{"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
            ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(SIL.Motif.Host.Corpus.Selection.Create("review", ["review-word"]), "none", "1"),
            BaselineToken: JsonSerializer.Serialize(captured.Value!.Token),
            OutcomeDigest: "sha256:outcome",
            SemanticDigest: "sha256:semantic",
            GrammarSourceSha256: "sha256:grammar",
            ModelFingerprint: "model",
            Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words([CorrectnessFixture.Word("review-word", true)])
        ));
        }
        StoredTrialJob.Record(_path, proposalId, assessmentId);

        var applied = ProposalCommands.Apply(new ApplyRequest(_path, "1.0", proposalId, TestActors.Person));

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.Empty(PendingChanges.Load(new PendingChangesRequest(_path, "1.0")).Value!.Changes);
        using var stored = ProjectMotifDatabase.Open(_path);
        using var connection = stored.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Receipts WHERE ProposalId = $proposal;";
        command.Parameters.AddWithValue("$proposal", proposalId);
        Assert.Equal(1L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void LaterChoiceForSameStoredReadingReplacesEarlierChoiceAndBumpsRevision()
    {
        var wordformId = _main.ChosenWordId;
        var analysisId = _main.ChosenAnalysisId;
        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var firstId = CanonicalId.Mint().Value;
        var secondId = CanonicalId.Mint().Value;
        var wordId = CanonicalId.FromGuid(wordformId).Value;
        var storedId = CanonicalId.FromGuid(analysisId).Value;
        var first = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", initial.Value!.Revision,
            new ChangeIntent(firstId, "approve", wordId, "chosen-word", StoredAnalysisId: storedId)), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);

        var second = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", first.Value!.Revision,
            new ChangeIntent(secondId, "reject", wordId, "chosen-word", StoredAnalysisId: storedId)), TestActors.Person);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.NotEqual(first.Value.Revision, second.Value!.Revision);
        Assert.Equal(secondId, Assert.Single(second.Value.Changes).ChangeId);
        using var database = ProjectMotifDatabase.Open(_path);
        var draft = JsonNode.Parse(new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalJson!)!;
        Assert.Single(draft["operations"]!.AsArray());
        Assert.Equal("defaultUserDisapproves", draft["operations"]![0]!["after"]!["member"]!.GetValue<string>());

        var returned = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", second.Value.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "candidate", wordId, "chosen-word",
                StoredAnalysisId: storedId)), TestActors.Person);
        Assert.True(returned.Succeeded, returned.Refusal?.Message);
        Assert.NotEqual(second.Value.Revision, returned.Value!.Revision);
        Assert.Empty(returned.Value.Changes);
    }

    [Fact]
    public void PreflightFlagsStoredAnalysisWhoseHumanOpinionChanged()
    {
        var loader = new FwDataProjectLoader();
        var wordformId = _main.OpinionWordId;
        var analysisId = _main.OpinionAnalysisId;
        var pending = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", pending.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "candidate",
                CanonicalId.FromGuid(wordformId).Value, "opinion-word",
                StoredAnalysisId: CanonicalId.FromGuid(analysisId).Value)), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisRepository>().GetObject(analysisId);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.disapproves));
            loader.Save(cache);
        }

        var refreshed = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));

        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        Assert.All(refreshed.Value!.FitSummary, fit =>
        {
            Assert.False(fit.StillFits);
            Assert.Contains(fit.Reasons, reason => reason.Contains("opinion", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public void ApplyRefusesAssessmentThatDidNotMeasureChangedWord()
    {
        var wordformId = _main.ChangedWordId;
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), _managed);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var pending = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", pending.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "changed-word")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        Assert.True(ProposalCommands.Label(new LabelRequest(_path, "1.0", PendingChanges.DraftName,
            "Correct spelling")).Succeeded);
        Assert.True(DraftRationale.Write(_path, "1.0", PendingChanges.DraftName,
            "Mark the chosen word's spelling as incorrect.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_path, "1.0", PendingChanges.DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposalId = finalized.Value!.ProposalId;
        Assert.True(DryRunJobRunner.Run(_path, "1.0", proposalId).Succeeded);
        var assessmentId = CanonicalId.Mint("assessment/").Value;
        using (var database = ProjectMotifDatabase.Open(_path))
        {
            new AssessmentRepository(database).Record(new NewAssessmentRecord(
            AssessmentId: assessmentId,
            ProposalId: CanonicalId.Parse(proposalId),
            ProposalIntentDigest: finalized.Value.IntentDigest,
            Assessor: "pangloss",
            Kind: "Correctness",
            ScopeJson: """{"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
            ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(SIL.Motif.Host.Corpus.Selection.Create("other", ["other-word"]), "none", "1"),
            BaselineToken: JsonSerializer.Serialize(captured.Value!.Token),
            OutcomeDigest: "sha256:outcome",
            SemanticDigest: "sha256:semantic",
            GrammarSourceSha256: "sha256:grammar",
            ModelFingerprint: "model",
            Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words([CorrectnessFixture.Word("other-word", true)])
        ));
        }

        var applied = ProposalCommands.Apply(new ApplyRequest(_path, "1.0", proposalId, TestActors.Person));

        Assert.Equal("apply.not-ready", applied.Refusal?.Code);
        Assert.Contains("changed-word", applied.Refusal!.Message, StringComparison.Ordinal);
        using var stored = ProjectMotifDatabase.Open(_path);
        Assert.Equal("proposed", new ProposalRepository(stored).Get(CanonicalId.Parse(proposalId)).Status);
    }

    [Fact]
    public void AnAgentCannotReplaceAPersonsPendingChange()
    {
        var wordId = CanonicalId.FromGuid(_main.ChosenWordId).Value;
        var analysisId = CanonicalId.FromGuid(_main.ChosenAnalysisId).Value;
        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var first = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", initial.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, AnalysisChangeKinds.Reject, wordId, "chosen-word",
                StoredAnalysisId: analysisId)), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);

        var over = PendingChanges.RemoveAnalysis(new RemoveAnalysisRequest(_path, "1.0", first.Value!.Revision,
            ChangeId: CanonicalId.Mint().Value, WordformId: wordId, Word: "chosen-word", AnalysisId: analysisId), TestActors.Agent);

        Assert.Equal(RefusalCodes.AgentHumanOnly, over.Refusal?.Code);
        Assert.Equal(first.Value.Revision, PendingChanges.Load(new PendingChangesRequest(_path, "1.0")).Value!.Revision);
    }

    [Fact]
    public void ASecondChangeForTheSameSlotIsRefusedWithoutLosingTheFirst()
    {
        var loader = new FwDataProjectLoader();
        var wordformId = _main.PendingWordId;

        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        Assert.True(initial.Succeeded, initial.Refusal?.Message);
        var wordId = CanonicalId.FromGuid(wordformId).Value;
        var firstId = CanonicalId.Mint().Value;
        var secondId = CanonicalId.Mint().Value;
        var first = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0",
            initial.Value!.Revision, new ChangeIntent(firstId, "incorrect-spelling", wordId, "pending-word")), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var second = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0",
            first.Value!.Revision, new ChangeIntent(secondId, "incorrect-spelling", wordId, "pending-word")), TestActors.Person);
        Assert.Equal("change.slot-occupied", second.Refusal?.Code);
        Assert.Equal(secondId, second.Refusal?.Facts["changeId"]);
        Assert.Equal(firstId, second.Refusal?.Facts["existingChangeId"]);
        Assert.All(first.Value.FitSummary, fit => Assert.True(fit.StillFits,
            string.Join(" ", fit.Reasons)));
        Assert.Single(PendingChanges.Load(new PendingChangesRequest(_path, "1.0")).Value!.Changes);

        var stale = PendingChanges.Remove(new RemovePendingChangeRequest(_path, "1.0",
            initial.Value.Revision, firstId), TestActors.Person);
        Assert.Equal("change.revision-conflict", stale.Refusal?.Code);
        Assert.Equal(firstId, stale.Refusal?.Facts["changeId"]);
        Assert.Single(PendingChanges.Load(new PendingChangesRequest(_path, "1.0")).Value!.Changes);

        var json = JsonSerializer.Serialize(first.Value);
        Assert.Equal(json, JsonSerializer.Serialize(JsonSerializer.Deserialize<PendingChangesSnapshot>(json)));

        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().GetObject(wordformId);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => wordform.Delete());
            loader.Save(cache);
        }
        var afterDeletion = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        Assert.True(afterDeletion.Succeeded, afterDeletion.Refusal?.Message);
        Assert.All(afterDeletion.Value!.FitSummary, fit =>
        {
            Assert.False(fit.StillFits);
            Assert.Contains(fit.Reasons, reason => reason.Contains("deleted", StringComparison.Ordinal));
        });

        using (var database = ProjectMotifDatabase.Open(_path))
        {
            var repository = new ProposalRepository(database);
            var stored = JsonNode.Parse(repository.GetDraft(PendingChanges.DraftName).ProposalJson!)!;
            stored["composerProvenance"]!.AsArray().Clear();
            stored["operations"]![0]!["extensions"]!["changeFit"] = null;
            repository.SaveDraft(PendingChanges.DraftName, stored.ToJsonString());
        }
        var unmapped = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        Assert.True(unmapped.Succeeded, unmapped.Refusal?.Message);
        Assert.Single(unmapped.Value!.Changes);
        Assert.All(unmapped.Value.FitSummary, fit =>
            Assert.Contains(fit.Reasons, reason => reason.Contains("mapping or fingerprint", StringComparison.Ordinal)));

        using (var database = ProjectMotifDatabase.Open(_path))
        {
            var repository = new ProposalRepository(database);
            var stored = JsonNode.Parse(repository.GetDraft(PendingChanges.DraftName).ProposalJson!)!;
            stored["composerProvenance"]!.AsArray().Add(new JsonObject
            {
                ["changeId"] = firstId, ["wordformId"] = wordId,
                ["word"] = "pending-word", ["kind"] = "incorrect-spelling",
                ["operationIds"] = new JsonArray(stored["operations"]![0]!["operationId"]!.GetValue<string>()),
            });
            stored["operations"]![0]!["extensions"]!.AsObject().Remove("changeId");
            repository.SaveDraft(PendingChanges.DraftName, stored.ToJsonString());
        }
        var orphaned = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        Assert.Single(orphaned.Value!.Changes);
        var removedOrphan = PendingChanges.Remove(new RemovePendingChangeRequest(_path, "1.0",
            orphaned.Value.Revision, firstId), TestActors.Person);
        Assert.True(removedOrphan.Succeeded, removedOrphan.Refusal?.Message);
        Assert.Empty(removedOrphan.Value!.Changes);
    }

    [Fact]
    public void AWordWithoutUniqueWordformIdentityIsRefusedWithFacts()
    {
        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var changeId = CanonicalId.Mint().Value;

        var outcome = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0",
            initial.Value!.Revision, new ChangeIntent(changeId, "incorrect-spelling", "", "same-form")), TestActors.Person);

        Assert.Equal("change.wordform-ambiguous", outcome.Refusal?.Code);
        Assert.Equal(changeId, outcome.Refusal?.Facts["changeId"]);
        Assert.Equal("same-form", outcome.Refusal?.Facts["word"]);
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    [InlineData("candidate")]
    public void OpinionRequiresAnExplicitAnalysisIdentity(string kind)
    {
        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var outcome = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0",
            initial.Value!.Revision, new ChangeIntent(CanonicalId.Mint().Value, kind, "", "word",
                Reading: new ParseAnalysis([new ParseMorph(null, null, null, "word")]))), TestActors.Person);

        Assert.Equal("change.analysis-identity-required", outcome.Refusal?.Code);
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    [InlineData("add-candidate")]
    public void AParserReadingWithoutAssessmentIsRefused(string kind)
    {
        var wordformId = _main.PendingReadingId;
        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var firstId = CanonicalId.Mint().Value;
        var wordId = CanonicalId.FromGuid(wordformId).Value;
        var reading = new ParseAnalysis([new ParseMorph(null, null, null, "pending-reading")]);
        var result = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", initial.Value!.Revision,
            new ChangeIntent(firstId, kind, wordId, "pending-reading", Reading: reading,
                ReadingIndex: 0)), TestActors.Person);

        Assert.Equal("change.assessment-required", result.Refusal?.Code);
        Assert.Empty(PendingChanges.Load(new PendingChangesRequest(_path, "1.0")).Value!.Changes);
    }

    [Fact]
    public void AnIncorrectSpellingFromAParsedWordIsAcceptedWithItsAssessment()
    {
        var wordformId = _main.MisspelledId;
        const string assessmentId = "spelling-assessment";
        RecordParseAssessment(_path, assessmentId, "misspelled");
        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));

        var put = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", initial.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling", CanonicalId.FromGuid(wordformId).Value,
                "misspelled", assessmentId, OriginPage: "Texts")), TestActors.Person);

        Assert.True(put.Succeeded, put.Refusal?.Message);
        Assert.Equal("incorrect-spelling", Assert.Single(put.Value!.Changes).Kind);
    }

    [Fact]
    public void AnAssessmentFromAnOlderBaselineIsRefusedNamingItAndBothCaptureTimes()
    {
        var loader = new FwDataProjectLoader();
        var wordformId = _main.StaleWordId;
        var managed = _managed;
        var older = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed);
        Assert.True(older.Succeeded, older.Refusal?.Message);
        const string assessmentId = "stale-assessment";
        RecordParseAssessment(_path, assessmentId, "stale-word");
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("another-word", cache.DefaultVernWs)));
            loader.Save(cache);
        }
        var newer = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed);
        Assert.True(newer.Succeeded, newer.Refusal?.Message);
        Assert.NotEqual(older.Value!.Token.CapturedUtc, newer.Value!.Token.CapturedUtc);
        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));

        var put = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", initial.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling", CanonicalId.FromGuid(wordformId).Value,
                "stale-word", assessmentId, OriginPage: "Texts")), TestActors.Person);

        Assert.Equal("change.assessment-stale", put.Refusal?.Code);
        Assert.Contains(assessmentId, put.Refusal!.Message, StringComparison.Ordinal);
        Assert.Contains(older.Value.Token.CapturedUtc, put.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains(newer.Value.Token.CapturedUtc, put.Refusal.Message, StringComparison.Ordinal);
    }

    private static void RecordParseAssessment(string path, string assessmentId, string word)
    {
        var fullPath = Path.GetFullPath(path);
        var project = new ProjectLocator(fullPath, Path.GetFileNameWithoutExtension(fullPath));
        using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!;
        var reading = new ParseAnalysis([new ParseMorph(null, null, null, word)]);
        var assessedWord = new AssessedWord(word, "analysed", [])
        {
            Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, 0, false, false, false, [reading], []),
        };
        new AssessmentRepository(database).Record(new NewAssessmentRecord(
            AssessmentId: assessmentId,
            ProposalId: null,
            ProposalIntentDigest: null,
            Assessor: "test",
            Kind: AssessmentKind.Coverage.ToStoredKind(),
            ScopeJson: "{}",
            ScopeDigest: "sha256:spelling-scope",
            Subject: new AssessmentSubject.Words(Selection.Create("Spelling", [word]), "whitespace-and-punctuation", "1"),
            BaselineToken: JsonSerializer.Serialize(baseline.Token),
            OutcomeDigest: "sha256:spelling-outcome",
            SemanticDigest: "sha256:spelling-semantic",
            GrammarSourceSha256: "sha256:spelling-grammar",
            ModelFingerprint: "spelling-test",
            Pipeline: "spelling-test",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words([assessedWord]),
            SavedUtc: "2026-09-30T12:00:00Z"
        ));
    }

    [Fact]
    public void WordformLookupAcceptsCanonicallyEquivalentUnicode()
    {
        var current = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));

        var put = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", current.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling", "", "\u00e1")), TestActors.Person);

        Assert.True(put.Succeeded, put.Refusal?.Message);
        Assert.True(Assert.Single(put.Value!.FitSummary).StillFits);
    }
    [Fact]
    public void PreflightRefusesAChangedSpellingStatus()
    {
        var loader = new FwDataProjectLoader();
        var wordformId = _main.PreflightSpellingId;
        var managed = _managed;
        var pending = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", pending.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "preflight-spelling")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_path, "1.0", PendingChanges.DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().GetObject(wordformId);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => wordform.SpellingStatus = 1);
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed).Succeeded);

        var preflight = ProposalCommands.Preflight(new PreflightRequest(_path, "1.0",
            finalized.Value!.ProposalId));

        Assert.True(preflight.Succeeded, preflight.Refusal?.Message);
        var fit = Assert.Single(preflight.Value!.Changes);
        Assert.False(fit.StillFits);
        Assert.Contains("spelling status", fit.Reason, StringComparison.OrdinalIgnoreCase);
    }

}
