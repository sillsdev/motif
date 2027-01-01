using SIL.Motif.Host;
using System.Diagnostics;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Sources;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class PendingApplyArgvTests(
    PristineProjectFixture pristine,
    PendingApplyArgvTests.SharedPendingApplyFixture shared)
    : IClassFixture<PendingApplyArgvTests.SharedPendingApplyFixture>
{
    public sealed class SharedPendingApplyFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-pending-apply-shared-");
        private readonly string _capturedWorkDir;
        private readonly string _capturedSnapshotDir;
        private readonly string _applyReopenWorkDir;
        private readonly string _applyReopenSnapshotDir;
        private readonly string _reconciliationWorkDir;
        private readonly string _reconciliationSnapshotDir;
        private string? _capturedProjectPath;
        private (string ProjectPath, string WorkerRoot, Guid SenseId, string ProposalId, string Gloss)? _applyReopen;
        private (string ProjectPath, string WorkerRoot, string ParserPath, string DraftId)? _reconciliation;

        public SharedPendingApplyFixture()
        {
            _capturedWorkDir = Path.Combine(_root, "captured-work");
            _capturedSnapshotDir = Path.Combine(_root, "captured-snapshot");
            _applyReopenWorkDir = Path.Combine(_root, "apply-reopen-work");
            _applyReopenSnapshotDir = Path.Combine(_root, "apply-reopen-snapshot");
            _reconciliationWorkDir = Path.Combine(_root, "reconciliation-work");
            _reconciliationSnapshotDir = Path.Combine(_root, "reconciliation-snapshot");
        }

        internal (string ProjectPath, string WorkerRoot) RestoreCapturedBase(PristineProjectFixture pristine)
        {
            if (_capturedProjectPath is null)
            {
                var path = SeedReleasedProjectWithWord(pristine, _capturedWorkDir, "unchanged-word", out _, out _);
                var workerRoot = Path.Combine(_capturedWorkDir, "captured-worker");
                try
                {
                    var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), workerRoot);
                    Assert.True(captured.Succeeded, captured.Refusal?.Message);
                    SnapshotDirectoryAtomic(_capturedWorkDir, path, _capturedSnapshotDir);
                    _capturedProjectPath = path;
                }
                catch
                {
                    TryDeleteDirectory(_capturedSnapshotDir);
                    QuiesceAllDatabases(_capturedWorkDir);
                    TryDeleteDirectory(_capturedWorkDir);
                    throw;
                }
            }

            RestoreDirectory(_capturedSnapshotDir, _capturedWorkDir);
            return (_capturedProjectPath, Path.Combine(_capturedWorkDir, "captured-worker"));
        }

        internal async Task<(string ProjectPath, string WorkerRoot, Guid SenseId, string ProposalId, string Gloss)>
            RestoreApplyReopenAsync(PristineProjectFixture pristine)
        {
            const string gloss = "Gloss saved before Source indexing";
            var workerRoot = Path.Combine(_root, "apply-reopen-worker");
            if (_applyReopen is null)
            {
                var path = SeedReleasedProjectWithWord(pristine, _applyReopenWorkDir, "apply-reopen", out _, out var senseId);
                try
                {
                    var created = ProposalCommands.New(new NewDraftRequest(path, "1.0", "edit", "Edit a gloss"), TestActors.Person);
                    Assert.True(created.Succeeded, created.Refusal?.Message);
                    var edit = ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", "edit",
                        CanonicalId.FromGuid(senseId).Value, "en", gloss), TestActors.Person);
                    Assert.True(edit.Succeeded, edit.Refusal?.Message);
                    DraftRationale.Author(path, "edit", "Edit a gloss", "Clarify the intended lexical meaning.");
                    var finalized = DraftRationale.Finalize(new FinalizeRequest(path, "1.0", "edit"));
                    Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
                    var dryRun = DryRunJobRunner.Run(path, "1.0", finalized.Value!.ProposalId);
                    Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
                    SnapshotDirectoryAtomic(_applyReopenWorkDir, path, _applyReopenSnapshotDir);
                    _applyReopen = (path, workerRoot, senseId, finalized.Value.ProposalId, gloss);
                }
                catch
                {
                    TryDeleteDirectory(_applyReopenSnapshotDir);
                    QuiesceAllDatabases(_applyReopenWorkDir);
                    TryDeleteDirectory(_applyReopenWorkDir);
                    throw;
                }
            }

            if (Directory.Exists(workerRoot))
            {
                IsolatedRunner.TryWaitUntilExited(workerRoot);
                TryDeleteDirectory(workerRoot);
            }
            RestoreDirectory(_applyReopenSnapshotDir, _applyReopenWorkDir);
            return await Task.FromResult(_applyReopen.Value);
        }

        internal async Task<(string ProjectPath, string WorkerRoot, string ParserPath, string DraftId)>
            RestoreReconciliationAsync(PristineProjectFixture pristine)
        {
            if (_reconciliation is null)
            {
                var path = SeedReleasedProjectWithWord(pristine, _reconciliationWorkDir, "reconciliation-word", out var wordformId, out _);
                var workerRoot = Path.Combine(_reconciliationWorkDir, "reconciliation-pending-worker");
                try
                {
                    var parser = FakeParser.Copy(workerRoot);
                    FakeParser.WriteGrammarDigest(parser, new string('b', 64));
                    var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), workerRoot);
                    Assert.True(captured.Succeeded, captured.Refusal?.Message);
                    var initial = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
                    var added = PendingChanges.Put(new PutPendingChangeRequest(path, "1.0", initial.Value!.Revision,
                        new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                            CanonicalId.FromGuid(wordformId).Value, "reconciliation-word", OriginPage: "Texts")), TestActors.Person);
                    Assert.True(added.Succeeded, added.Refusal?.Message);
                    await using (var setupRunner = NewInProcessRunner(workerRoot, parser))
                        await DraftTrials.RunAsync(path, added.Value!.DraftId!, ["reconciliation-word"], setupRunner);
                    SnapshotDirectoryAtomic(_reconciliationWorkDir, path, _reconciliationSnapshotDir);
                    _reconciliation = (path, workerRoot, parser, added.Value.DraftId!);
                }
                catch
                {
                    TryDeleteDirectory(_reconciliationSnapshotDir);
                    QuiesceAllDatabases(_reconciliationWorkDir);
                    TryDeleteDirectory(_reconciliationWorkDir);
                    throw;
                }
            }

            if (Directory.Exists(_reconciliation.Value.WorkerRoot))
                IsolatedRunner.TryWaitUntilExited(_reconciliation.Value.WorkerRoot);
            RestoreDirectory(_reconciliationSnapshotDir, _reconciliationWorkDir);
            return _reconciliation.Value;
        }

        private static string SeedReleasedProjectWithWord(
            PristineProjectFixture pristine, string workDir, string word, out Guid wordformId, out Guid senseId)
        {
            QuiesceAllDatabases(workDir);
            TryDeleteDirectory(workDir);
            var copiedPath = pristine.CopyProjectFile();
            var copiedDir = Path.GetDirectoryName(copiedPath)!;
            try
            {
                CopyDirectory(copiedDir, workDir);
            }
            finally
            {
                TryDeleteDirectory(copiedDir);
            }

            var path = Path.Combine(workDir, Path.GetFileName(copiedPath));
            using var cacheLease = ProjectApplyLease.TryAcquire(path)!;
            using var cache = new FwDataProjectLoader().LoadCacheForWrite(path, cacheLease);
            Guid createdWordform = Guid.Empty, createdSense = Guid.Empty;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                createdWordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString(word, cache.DefaultVernWs)).Guid;
                var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                var lexSense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(lexSense);
                createdSense = lexSense.Guid;
            });
            wordformId = createdWordform;
            senseId = createdSense;
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, path, word);
            new FwDataProjectLoader().Save(cache);
            return path;
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new SIL.Motif.Contract.Projects.ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
            StoreFiles.Quiesce(storePath);
            if (File.Exists(storePath))
                MotifDatabase.CheckpointHeldExclusively(storePath);
            var stagingDir = targetDir + ".staging";
            TryDeleteDirectory(stagingDir);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                TryDeleteDirectory(targetDir);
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
            StoreFiles.Quiesce(workStorePath);
            QuiesceAllDatabases(workDir);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            StoreFiles.DeleteOrphanSidecars(workStorePath);
            CopyDirectory(snapshotDir, workDir);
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

        private static void QuiesceAllDatabases(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var databasePath in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                {
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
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
            var reopenWorker = Path.Combine(_root, "apply-reopen-worker");
            if (Directory.Exists(reopenWorker)) IsolatedRunner.TryWaitUntilExited(reopenWorker);
            if (_reconciliation is { } reconciliation && Directory.Exists(reconciliation.WorkerRoot))
                IsolatedRunner.TryWaitUntilExited(reconciliation.WorkerRoot);
            QuiesceAllDatabases(_root);
            TryDeleteDirectory(_root);
        }
    }

    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();
    [Theory]
    [InlineData("dry-run", true)]
    [InlineData("dry-run", false)]
    public async Task EffectsSwitchKeepsTheProposalPositionalBeforeOrAfterIt(string verb, bool before)
    {
        var (path, root) = shared.RestoreCapturedBase(pristine);
        var id = CanonicalId.Mint().Value;
        var arguments = new List<string> { verb };
        if (before) arguments.Add("--effects");
        arguments.Add(id);
        if (!before) arguments.Add("--effects");
        arguments.AddRange(["--project", path, "--json"]);

        var result = await CliInProcess.RunAsync(root, null, true, arguments.ToArray());

        Assert.NotEqual(0, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.DoesNotContain("Usage:", result.Error);
        using var failure = JsonDocument.Parse(result.Error);
        Assert.Equal("proposal.not-found", failure.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task PendingWordApprovalRefusesBothCliAndEngineApply()
    {
        var (path, wordformId) = ReleasedProjectWithWord("pending-approval");
        Guid analysisId = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().GetObject(wordformId);
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(analysis);
                var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                analysis.MorphBundlesOS.Add(bundle);
                bundle.MorphRA = entry.LexemeFormOA;
                bundle.MsaRA = entry.MorphoSyntaxAnalysesOC.First();
                analysisId = analysis.Guid;
            });
            new FwDataProjectLoader().Save(cache);
        }
        var root = Path.Combine(Path.GetDirectoryName(path)!, "pending-refusal");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var draft = ProposalCommands.New(new NewDraftRequest(path, "1.0", "other", "Other changes"), TestActors.Person);
        Assert.True(draft.Succeeded, draft.Refusal?.Message);
        var pending = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
        var staged = PendingChanges.Put(new PutPendingChangeRequest(path, "1.0", pending.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "approve", CanonicalId.FromGuid(wordformId).Value,
                "pending-approval", StoredAnalysisId: CanonicalId.FromGuid(analysisId).Value)), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var id = draft.Value!.ProposalId;
        var engine = PendingChangesWorkflow.Apply(new ApplyProposalRequest(path, id, null, TestActors.Person));
        var cli = await CliInProcess.RunAsync(root, null, false,
            "apply", "--proposal", id, "--project", path, "--json");
        Assert.Equal(RefusalCodes.ApplyPendingChanges, engine.Refusal?.Code);
        Assert.Contains("pending-approval", engine.Refusal!.Message);
        Assert.True(cli.ExitCode != 0, cli.Error);
        var failure = ProjectionJson.Deserialize<FailureEnvelope>(cli.Error)!;
        Assert.Equal(engine.Refusal.Code, failure.Code);
        Assert.Contains("pending-approval", cli.Error);
    }

    [Fact]
    public async Task EmptyPendingDraftAllowsCliApplyOfARealProposal()
    {
        var (path, _) = ReleasedProjectWithWord("empty-pending", out var senseId);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "empty-pending-apply");
        var target = CanonicalId.FromGuid(senseId).Value;
        var created = ProposalCommands.New(new NewDraftRequest(path, "1.0", "other", "Other changes"), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", "other", target, "en", "new gloss"), TestActors.Person).Succeeded);
        DraftRationale.Author(path, "other", "Edit a gloss", "Clarify the intended lexical meaning.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, "1.0", "other"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.True(DryRunJobRunner.Run(path, "1.0", finalized.Value!.ProposalId).Succeeded);
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, "1.0", PendingChanges.DraftName, "Pending"), TestActors.Person).Succeeded);
        await using var launcher = NewInProcessRunner(root);
        var outcome = await RunInProcessAsync(launcher.Options,
            ["apply", "--proposal", finalized.Value.ProposalId, "--project", path, "--force", "--json"], launcher);
        Assert.True(outcome.ExitCode == 0, outcome.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CliApplyCanReopenWhileItsWorkerStartsIndexing(bool stallWorker)
    {
        var (path, root, senseId, proposalId, gloss) = await shared.RestoreApplyReopenAsync(pristine);

        var marker = Path.Combine(root, "source-index-reading");
        var timeout = TimeSpan.FromMinutes(2);
        var apply = CliProcess.Start(IsolatedRunner.Options(root), "apply", "--proposal", proposalId,
            "--project", path, "--force", "--json");
        CliProcess.RunnerUnderFaultHost(apply, "--source-index-read-marker", marker);
        // The startup gate's mutex lives under the native TMPDIR on macOS, so the child shares this process's.
        ShareStartupGate(apply);

        try
        {
            var result = await CliProcess.RunAsync(apply);
            Assert.True(result.ExitCode == 0, result.Error);
            await Wait.UntilAsync(() => File.Exists(marker), "The worker did not open the saved project for indexing.",
                timeout);

            if (stallWorker)
            {
                var open = CliProcess.Start(IsolatedRunner.Options(root), "project", "word-forming",
                    "--project", path, "--add", "7", "--json");
                open.Environment[MotifSettings.DeveloperCommands] = "1";
                ShareStartupGate(open);
                var opening = CliProcess.RunAsync(open);
                try
                {
                    Assert.True(await Wait.ForAsync(() => opening.IsCompleted, TimeSpan.FromSeconds(20)),
                        "The CLI did not refuse while the Source index worker held the project.");
                    var refusal = await opening;
                    Assert.True(refusal.ExitCode == FailureEnvelope.ExitCodeFor(FailureReason.Busy), refusal.Error);
                    using var json = JsonDocument.Parse(refusal.Error);
                    Assert.Equal("project.startup-busy", json.RootElement.GetProperty("code").GetString());
                    Assert.Contains("Source index worker", json.RootElement.GetProperty("message").GetString());
                    Assert.False(File.Exists(marker + ".release"));
                }
                finally
                {
                    File.WriteAllText(marker + ".release", "");
                    await opening;
                }
                return;
            }

            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ProjectStartupGate.WaitingForWorkerRead.Value = () => waiting.TrySetResult();
            Task<string> reopened;
            try
            {
                reopened = Task.Run(() =>
                {
                    using var cache = new FwDataProjectLoader().LoadCache(path);
                    var sense = cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(senseId);
                    return sense.Gloss.get_String(cache.DefaultAnalWs).Text;
                });
            }
            finally { ProjectStartupGate.WaitingForWorkerRead.Value = null; }

            if (await Task.WhenAny(reopened, waiting.Task).WaitAsync(Wait.Scaled(timeout)) == waiting.Task)
                File.WriteAllText(marker + ".release", "");
            Assert.Equal(gloss, await Wait.Bound(reopened, "the reopened project read to return the saved gloss", timeout));
            Assert.True(waiting.Task.IsCompletedSuccessfully, "The opener did not wait for the worker's read.");

            IsolatedRunner.WaitUntilExited(root);
            using var database = ProjectMotifDatabase.Open(path);
            var jobs = new JobRepository(database).ListByProjectAndKind(ProjectWorkspaceKey.Compute(database.Project),
                SourceIndexRefresh.JobKind);
            Assert.Contains(jobs, job => job.Status == JobStatus.Completed);
        }
        finally
        {
            if (!File.Exists(marker + ".release")) File.WriteAllText(marker + ".release", "");
            IsolatedRunner.TryWaitUntilExited(root);
        }
    }

    [Fact]
    public async Task APersonsApplyOfThePendingChangesAndTheirReviewSayNoGateWasJudged()
    {
        var (path, wordformId) = ReleasedProjectWithWord("review-word", out _);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "no-gate-worker");
        var parser = FakeParser.Copy(root);
        FakeParser.WriteGrammarDigest(parser, new string('b', 64));
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var added = PendingChanges.Put(new PutPendingChangeRequest(path, "1.0",
            PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "review-word", OriginPage: "Texts")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        await using var runner = NewInProcessRunner(root, parser);
        await DraftTrials.RunAsync(path, added.Value!.DraftId!, ["review-word"], runner);
        File.WriteAllText(Path.ChangeExtension(path, ".motif.toml"),
            "[gate]\nword-sets = [\"gold\"]\n[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\n" +
            "role = \"regression\"\nmanifest = \"gold.jsonl\"\n");
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var review = SIL.Motif.Commands.Review.ProposalReview.Read(database, database.Project,
                added.Value.DraftId!, TestActors.Person, parser);
            Assert.True(review.Succeeded, review.Refusal?.Message);
            Assert.Contains("No gate was judged", JsonSerializer.Serialize(review.Value), StringComparison.Ordinal);
        }

        var applied = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
            runnerLauncher: runner);

        Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
        Assert.Contains("No gate was judged", applied.Value!.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AfterMotifsOwnApplyTheCliDryRunAndTrialRecaptureByThemselvesButAnOutsideSaveIsRefused()
    {
        var (path, wordformId) = ReleasedProjectWithWord("review-word", out var senseId);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "recapture-worker");
        var parser = FakeParser.Copy(root);
        FakeParser.WriteGrammarDigest(parser, new string('b', 64));
        var runner = IsolatedRunner.Process(root, parser);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var added = PendingChanges.Put(new PutPendingChangeRequest(path, "1.0",
            PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "review-word", OriginPage: "Texts")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        await using (var setupRunner = NewInProcessRunner(root, parser))
            await DraftTrials.RunAsync(path, added.Value!.DraftId!, ["review-word"], setupRunner);
        var later = ProposalCommands.New(new NewDraftRequest(path, "1.0", "later", "A later gloss"), TestActors.Person);
        Assert.True(later.Succeeded, later.Refusal?.Message);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", "later",
            CanonicalId.FromGuid(senseId).Value, "en", "a later gloss"), TestActors.Person).Succeeded);
        var laterId = later.Value!.ProposalId;

        // Real daemon: apply --all-pending spawns ProcessRunnerLauncher.FromEnvironment().
        async Task<(int ExitCode, string Output, string Error)> ApplyCli(params string[] arguments)
        {
            var start = CliProcess.Start(runner.Options, arguments);
            return await CliProcess.RunAsync(start);
        }
        Task<(int ExitCode, string Output, string Error)> Cli(params string[] arguments) =>
            CliInProcess.RunDrainingAsync(CliProcess.Start(runner.Options, arguments));
        Task<(int ExitCode, string Output, string Error)> ReadCli(params string[] arguments) =>
            CliInProcess.RunAsync(CliProcess.CreateStartInfo(runner.Options.Root, runner.Options.ParserPath, false, arguments));

        var apply = await ApplyCli("apply", "--all-pending", "--project", path, "--revision", added.Value.Revision, "--json");
        Assert.True(apply.ExitCode == 0, apply.Error + apply.Output);
        ApplyAllPendingContract.Match("applied", apply.ExitCode, apply.Output, apply.Error);
        IsolatedRunner.WaitUntilExited(root);
        using (var database = ProjectMotifDatabase.Open(path))
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM Receipts WHERE ProposalId = $proposal;";
            command.Parameters.AddWithValue("$proposal", added.Value.DraftId);
            Assert.Equal(1L, (long)command.ExecuteScalar()!);
        }
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
            Assert.Contains("review-word", ApprovedMorphologyReader.ReadIncorrectSpellings(cache));
        using (var applied = JsonDocument.Parse(apply.Output))
        {
            Assert.True(applied.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(applied.RootElement.GetProperty("applied").GetBoolean());
            Assert.Equal("Marked 1 word as incorrectly spelled.", applied.RootElement.GetProperty("summary").GetString());
            var receipt = applied.RootElement.GetProperty("receipt");
            Assert.Equal(added.Value.DraftId, receipt.GetProperty("proposalId").GetString());
            Assert.True(receipt.GetProperty("effectsSummary").GetProperty("operationCount").GetInt32() > 0);
            Assert.True(File.Exists(receipt.GetProperty("effectsSummary").GetProperty("effectsFile").GetString()));
            Assert.True(receipt.GetProperty("effects").GetArrayLength() > 0);
        }

        var dryRun = await Cli("dry-run", "--project", path, laterId, "--json");
        Assert.True(dryRun.ExitCode == 0, dryRun.Error + dryRun.Output);
        using (var dryRunResult = JsonDocument.Parse(dryRun.Output))
        {
            var projection = dryRunResult.RootElement;
            Assert.True(projection.GetProperty("effectsSummary").GetProperty("operationCount").GetInt32() > 0);
            Assert.True(File.Exists(projection.GetProperty("effectsSummary").GetProperty("effectsFile").GetString()));
            Assert.True(projection.GetProperty("operations").GetArrayLength() > 0);
            Assert.True(projection.GetProperty("effects").GetArrayLength() > 0);
        }
        var trial = await Cli("trial", "--project", path, laterId, "--json");
        Assert.True(trial.ExitCode == 0, trial.Error + trial.Output);
        // A waited Trial prints its review summary with the gate, not the job's status.
        using (var summary = System.Text.Json.JsonDocument.Parse(trial.Output))
        {
            Assert.Equal("report", summary.RootElement.GetProperty("state").GetString());
            Assert.Equal("green", summary.RootElement.GetProperty("gate").GetProperty("state").GetString());
        }
        await AssertTheFourOutputsCarryTheAffectedAndCanaryRecords(ReadCli, path, laterId, trial.Output);
        // The first Trial's job went with its applied Proposal at Apply; the Dry Run and Trial after it stay.
        Assert.Equal(3, CompletedMeasureJobs(path).Length);
        Assert.All(CompletedMeasureJobs(path), status => Assert.StartsWith("completed", status));

        // A save made outside Motif: `dry-run` is refused until a capture.
        new FieldWorksSimulator(path).AddWordform("outside-word");
        var refusedDryRun = await ReadCli("dry-run", "--project", path, laterId, "--json");
        Assert.NotEqual(0, refusedDryRun.ExitCode);
        Assert.Contains("change.refresh-required", refusedDryRun.Error);
        var capture = await ReadCli("baseline", "capture", "--project", path, "--json");
        Assert.True(capture.ExitCode == 0, capture.Error + capture.Output);
        var accepted = await Cli("dry-run", "--project", path, laterId, "--json");
        Assert.True(accepted.ExitCode == 0, accepted.Error + accepted.Output);

        // `trial` measures the Baseline before it queues, so it recaptures a saved project by itself.
        new FieldWorksSimulator(path).AddWordform("another-outside-word");
        var recaptured = await Cli("trial", "--project", path, laterId, "--json");
        Assert.True(recaptured.ExitCode == 0, recaptured.Error + recaptured.Output);
    }

    [Fact]
    public async Task AWaitedTrialThatLosesAWordExitsWithTheLossCodeEvenWithNoReviewSets()
    {
        var (path, _) = ReleasedProjectWithWord("lost-word", out var senseId);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "loss-worker");
        var parser = FakeParser.Copy(root);
        var runnerOptions = IsolatedRunner.Options(root, parser);
        var analysis = JsonDocument.Parse(
            "{\"morphs\":[{\"form\":\"11111111-1111-1111-1111-111111111111\",\"msa\":\"33333333-3333-3333-3333-333333333333\",\"inflType\":null,\"guessedString\":null}]}").RootElement;
        object Phase(bool analysed) => new
        {
            words = new object[] { analysed
                ? new { word = "lost-word", outcome = "complete", analyses = new[] { analysis } }
                : new { word = "lost-word", outcome = "complete", signature = "-" } },
        };
        FakeParser.BehaveInPhasesBesideExecutable(parser, "batch", Phase(true), Phase(false));
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var later = ProposalCommands.New(new NewDraftRequest(path, "1.0", "later", "A later gloss"), TestActors.Person);
        Assert.True(later.Succeeded, later.Refusal?.Message);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", "later",
            CanonicalId.FromGuid(senseId).Value, "en", "a later gloss"), TestActors.Person).Succeeded);

        await using var inProcess = new InProcessRunnerLauncher(runnerOptions);
        var trial = await RunInProcessAsync(runnerOptions, ["trial", "--project", path, later.Value!.ProposalId,
            "--json"], inProcess);

        Assert.True(trial.ExitCode == SIL.Motif.Contract.Responses.FailureEnvelope.TrialLossExitCode, trial.Error + trial.Output);
        using var summary = JsonDocument.Parse(trial.Output);
        Assert.Equal("loss", summary.RootElement.GetProperty("gate").GetProperty("state").GetString());
    }

    [Fact]
    public async Task ApplyAllPendingRefusesWhileTheProjectCarriesAReconciliationWarning()
    {
        var (path, root) = shared.RestoreCapturedBase(pristine);
        ProjectReconciliationMarker.Mark(path);
        var projectBytes = File.ReadAllBytes(path);

        using var noKick = TestPoints.SuppressKick.Set(true);
        var (exitCode, output, error) = await CliInProcess.RunAsync(
            CliProcess.CreateStartInfo(root, null, false, "apply", "--all-pending", "--project", path, "--json"));

        Assert.Equal(4, exitCode);
        Assert.Empty(output);
        using var failure = JsonDocument.Parse(error);
        Assert.Equal("apply.reconciliation-needed", failure.RootElement.GetProperty("code").GetString());
        Assert.Equal("StoreInconsistent", failure.RootElement.GetProperty("reason").GetString());
        Assert.Contains("Open Motif", failure.RootElement.GetProperty("message").GetString());
        Assert.Equal(projectBytes, File.ReadAllBytes(path));
        Assert.True(ProjectReconciliationMarker.Exists(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyAllPendingWithNothingPendingSucceedsWithoutWritingAReceipt(bool asJson)
    {
        var (path, root) = shared.RestoreCapturedBase(pristine);
        var projectBytes = File.ReadAllBytes(path);

        var arguments = asJson
            ? new[] { "apply", "--all-pending", "--project", path, "--json" }
            : new[] { "apply", "--all-pending", "--project", path };
        using var noKick = TestPoints.SuppressKick.Set(true);
        var (exitCode, output, error) = await CliInProcess.RunAsync(
            CliProcess.CreateStartInfo(root, null, false, arguments));

        Assert.Equal(0, exitCode);
        Assert.Empty(error);
        Assert.Equal(projectBytes, File.ReadAllBytes(path));
        if (asJson)
        {
            ApplyAllPendingContract.Match("empty", exitCode, output, error);
            using var response = JsonDocument.Parse(output);
            Assert.True(response.RootElement.GetProperty("ok").GetBoolean());
            Assert.False(response.RootElement.GetProperty("applied").GetBoolean());
            Assert.Equal("Nothing to apply.", response.RootElement.GetProperty("summary").GetString());
            Assert.DoesNotContain("code", response.RootElement.EnumerateObject().Select(property => property.Name));
        }
        else
        {
            Assert.Equal("Nothing to apply.", output.Trim());
        }
        using var database = ProjectMotifDatabase.Open(path);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Receipts;";
        Assert.Equal(0L, (long)command.ExecuteScalar()!);
        command.CommandText = "SELECT COUNT(*) FROM Proposals;";
        Assert.Equal(0L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public async Task ApplyAllPendingReturnsBusyExitWhenFieldWorksHoldsTheProject()
    {
        var (path, wordformId) = ReleasedProjectWithWord("busy-apply-word");
        var root = Path.Combine(Path.GetDirectoryName(path)!, "busy-pending-apply-worker");
        var parser = FakeParser.Copy(root);
        await using var runner = NewInProcessRunner(root, parser);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var initial = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(path, "1.0", initial.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "busy-apply-word", OriginPage: "Texts")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        await DraftTrials.RunAsync(path, added.Value!.DraftId!, ["busy-apply-word"], runner);

        using var held = new FieldWorksSimulator(path).Hold();
        using var noKick = TestPoints.SuppressKick.Set(true);
        var (exitCode, output, error) = await CliInProcess.RunAsync(
            CliProcess.CreateStartInfo(root, parser, false, "apply", "--all-pending", "--project", path, "--json"));

        Assert.Equal(3, exitCode);
        ApplyAllPendingContract.Match("project-in-use", exitCode, output, error);
        Assert.Empty(output);
        using var failure = JsonDocument.Parse(error);
        Assert.Equal("project.in-use", failure.RootElement.GetProperty("code").GetString());
        Assert.Equal("Busy", failure.RootElement.GetProperty("reason").GetString());
        var unchanged = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
        Assert.True(unchanged.Succeeded, unchanged.Refusal?.Message);
        Assert.Single(unchanged.Value!.Changes);
        // The lock is refused first: the Draft was never finalized and no Dry Run was queued.
        Assert.False(HasDryRunJob(path));
        Assert.Equal(0L, CountRows(path, "ProposalRevisions"));
    }

    private static long CountRows(string projectPath, string table)
    {
        using var database = ProjectMotifDatabase.Open(projectPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public async Task ApplyAllPendingReturnsRefusedExitAndCodeForAnUncertainOccurrence()
    {
        string path;
        SeededText text;
        using (var cache = pristine.NewScratch())
        {
            text = SeededProject.SeedText(cache, pristine.Seed);
            var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaRepository>()
                .GetObject(text.FirstParagraphId);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var contextWordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("context-word", cache.DefaultVernWs));
                paragraph.SegmentsOS[0].AnalysesRS.Insert(1, contextWordform);
                paragraph.Contents = TsStringUtils.MakeString(
                    $"{SeededProject.AnalysedWordForm} context-word{SeededProject.PunctuationForm}",
                    cache.DefaultVernWs);
                paragraph.ParseIsCurrent = true;
            });
            new FwDataProjectLoader().Save(cache);
            path = cache.ProjectId.Path;
        }
        var root = Path.Combine(Path.GetDirectoryName(path)!, "uncertain-pending-apply-worker");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var initial = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
        Assert.True(initial.Succeeded, initial.Refusal?.Message);
        var added = PendingChanges.Put(new PutPendingChangeRequest(path, "1.0", initial.Value!.Revision,
            new ChangeIntent("uncertain-apply-change", AnalysisChangeKinds.Reject,
                CanonicalId.FromGuid(text.AnalysedWordformId).Value, SeededProject.AnalysedWordForm,
                StoredAnalysisId: CanonicalId.FromGuid(text.ApprovedAnalysisId).Value,
                Occurrence: new OccurrenceAnchor(text.TextId, text.FirstParagraphId, text.FirstSegmentId, 0))), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);

        using (var editCache = new FwDataProjectLoader().LoadScratchCopy(path))
        {
            var editParagraph = editCache.ServiceLocator.GetInstance<IStTxtParaRepository>()
                .GetObject(text.FirstParagraphId);
            var segment = editCache.ServiceLocator.GetInstance<ISegmentRepository>().GetObject(text.FirstSegmentId);
            NonUndoableUnitOfWorkHelper.Do(editCache.ActionHandlerAccessor, () =>
            {
                var replacement = editCache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("changed-context-word", editCache.DefaultVernWs));
                segment.AnalysesRS.RemoveAt(1);
                segment.AnalysesRS.Insert(1, replacement);
                editParagraph.Contents = TsStringUtils.MakeString(
                    $"{SeededProject.AnalysedWordForm} changed-context-word{SeededProject.PunctuationForm}",
                    editCache.DefaultVernWs);
                editParagraph.ParseIsCurrent = true;
            });
            new FwDataProjectLoader().SavePrivate(editCache);
        }
        using var noKick = TestPoints.SuppressKick.Set(true);
        var (exitCode, output, error) = await CliInProcess.RunAsync(
            CliProcess.CreateStartInfo(root, null, false, "apply", "--all-pending", "--project", path, "--json"));

        Assert.Equal(2, exitCode);
        Assert.Empty(output);
        using var failure = JsonDocument.Parse(error);
        Assert.Equal("apply.change-uncertain", failure.RootElement.GetProperty("code").GetString());
        Assert.Equal("Refused", failure.RootElement.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleasedPendingApplyReportsReceiptBoundaryOutcome(bool failAfterReceipt)
    {
        var (path, root, parser, draftId) = await shared.RestoreReconciliationAsync(pristine);
        var runner = IsolatedRunner.Process(root, parser);

        string databasePath;
        using (var database = ProjectMotifDatabase.Open(path))
            databasePath = database.FullPath;
        var apply = CliProcess.Start(runner.Options, "apply", "--all-pending", "--project", path, "--json");
        CliProcess.UnderFaultHost(apply, "--no-runner",
            failAfterReceipt ? "--fail-after-receipt" : "--fail-receipt-write", path);
        using var process = TestChildren.Start(apply);
        TestChild? worker = null;
        try
        {
            // Started as the CLI's own kick would be, so a runner still retiring from Measure hands the job over.
            await WaitForDryRunJobAsync(path, process);
            worker = StartWorker(runner.Options with { IdleTimeout = TimeSpan.FromMinutes(5) }, path);
            await WaitForPendingProposalAnchorAsync(path, draftId, process);
            await Wait.Bound(process.Exited, "the pending apply CLI to exit", TimeSpan.FromMinutes(30));
            var output = await process.Output;
            var error = await process.Error;

            if (failAfterReceipt)
            {
                Assert.True(process.ExitCode == 0,
                    $"Expected successful Apply exit 0, got {process.ExitCode}. stderr: {error} stdout: {output}");
                ApplyAllPendingContract.Match("applied", process.ExitCode, output, error);
                using var success = JsonDocument.Parse(output);
                Assert.True(success.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(success.RootElement.GetProperty("applied").GetBoolean());
                Assert.Equal(draftId,
                    success.RootElement.GetProperty("receipt").GetProperty("proposalId").GetString());
                Assert.Equal("Marked 1 word as incorrectly spelled.",
                    success.RootElement.GetProperty("summary").GetString());
                Assert.Empty(error);
            }
            else
            {
                Assert.True(process.ExitCode == 4,
                    $"Expected reconciliation exit 4, got {process.ExitCode}. stderr: {error} stdout: {output}");
                ApplyAllPendingContract.Match("reconciliation-needed", process.ExitCode, output, error);
                Assert.Empty(output);
                using var failure = JsonDocument.Parse(error);
                Assert.Equal("apply.reconciliation-needed", failure.RootElement.GetProperty("code").GetString());
                Assert.Equal("StoreInconsistent", failure.RootElement.GetProperty("reason").GetString());
                Assert.Contains("applied and saved to the project", failure.RootElement.GetProperty("message").GetString());
                Assert.Contains("recording that in the proposal store failed",
                    failure.RootElement.GetProperty("message").GetString());
            }

            using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
                Assert.Contains("reconciliation-word", ApprovedMorphologyReader.ReadIncorrectSpellings(cache));
            using var store = ProjectMotifDatabase.Open(path);
            using var connection = store.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM Receipts WHERE ProposalId = $proposal;";
            command.Parameters.AddWithValue("$proposal", draftId);
            Assert.Equal(failAfterReceipt ? 1L : 0L, (long)command.ExecuteScalar()!);
            Assert.Equal(!failAfterReceipt, ProjectReconciliationMarker.Exists(path));
            Assert.Empty(PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes);
            if (failAfterReceipt)
                Assert.Equal("applied",
                    new ProposalRepository(store).Get(CanonicalId.Parse(draftId)).Status);
            if (!failAfterReceipt) Assert.True(ProjectReconciliationMarker.Clear(path));
        }
        finally
        {
            worker?.Dispose();
        }
    }

    private static InProcessRunnerLauncher NewInProcessRunner(string root, string? parserPath = null) =>
        new(IsolatedRunner.Options(root, parserPath));

    private static async Task<(int ExitCode, string Output, string Error)> RunInProcessAsync(
        JobRunnerLaunchOptions options, string[] arguments, InProcessRunnerLauncher launcher,
        bool developerCommands = false)
    {
        var start = CliProcess.CreateStartInfo(options.Root, options.ParserPath, developerCommands);
        start.Environment[RunnerOptions.NamespaceVariable] = options.OwnerNamespace;
        start.Environment[RunnerOptions.IdleVariable] = "1";
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in start.Environment) environment[entry.Key] = entry.Value;
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await Task.Run(() =>
        {
            using var noKick = TestPoints.SuppressKick.Set(true);
            return global::SIL.Motif.Cli.Program.Run(
                arguments, output, error, environment, (project, warn) => launcher.Start(project, warn));
        });
        await launcher.WhenIdleAsync();
        return (exitCode, output.ToString(), error.ToString());
    }

    private static TestChild StartWorker(JobRunnerLaunchOptions options, string wakeProjectPath)
    {
        var start = new ProcessStartInfo(options.WorkerExecutable!) { UseShellExecute = false };
        foreach (var argument in ProcessRunnerLauncher.LaunchArguments(options))
            start.ArgumentList.Add(argument);
        start.ArgumentList.Add(RunnerOptions.WakeProjectArgument);
        start.ArgumentList.Add(wakeProjectPath);
        return TestChildren.Start(start);
    }

    // Any state counts: a runner still alive from an earlier job may already have taken it.
    private static async Task WaitForDryRunJobAsync(string projectPath, TestChild process)
    {
        if (await Wait.ForAsync(() => HasDryRunJob(projectPath) || process.HasExited, TimeSpan.FromSeconds(60)) &&
            HasDryRunJob(projectPath)) return;
        if (process.HasExited)
        {
            await Wait.Bound(process.Exited, "the exited CLI to finish draining");
            throw new InvalidOperationException(
                $"The CLI exited with code {process.ExitCode} before queueing its Dry Run. stderr: {await process.Error}");
        }
        throw new TimeoutException("The CLI never queued its Dry Run.");
    }

    private static string[] CompletedMeasureJobs(string projectPath)
    {
        using var database = ProjectMotifDatabase.Open(projectPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Status FROM Jobs WHERE Kind IN ('dry-run', 'trial') ORDER BY CreatedUtc;";
        using var reader = command.ExecuteReader();
        var statuses = new List<string>();
        while (reader.Read()) statuses.Add(reader.GetString(0));
        return [.. statuses];
    }

    private static bool HasDryRunJob(string projectPath)
    {
        using var database = ProjectMotifDatabase.Open(projectPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Jobs WHERE Kind = 'dry-run';";
        return (long)command.ExecuteScalar()! > 0;
    }

    private static async Task WaitForPendingProposalAnchorAsync(
        string projectPath, string proposalId, TestChild process)
    {
        if (await Wait.ForAsync(() => PendingProposalHasAnchor(projectPath, proposalId) || process.HasExited,
                TimeSpan.FromSeconds(60)) && PendingProposalHasAnchor(projectPath, proposalId)) return;
        if (process.HasExited)
        {
            await Wait.Bound(process.Exited, "the exited CLI to finish draining");
            throw new InvalidOperationException(
                $"The CLI exited with code {process.ExitCode} before writing the pending Proposal's Dry Run " +
                $"anchor. stderr: {await process.Error}");
        }
        throw new TimeoutException("The CLI never wrote the pending Proposal's Dry Run anchor.");
    }

    private static bool PendingProposalHasAnchor(string projectPath, string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(projectPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT AnchorJson FROM Proposals WHERE ProposalId = $proposalId;";
        command.Parameters.AddWithValue("$proposalId", proposalId);
        return command.ExecuteScalar() is string { Length: > 0 };
    }

    // The save-boundary contract has FieldWorks release the project before it calls the verb.
    private static void ShareStartupGate(ProcessStartInfo start)
    {
        foreach (var name in new[] { "TMPDIR", "TMP", "TEMP" })
            start.Environment[name] = TestTempDirectory.OriginalTempPath;
    }

    private (string Path, Guid WordformId) ReleasedProjectWithWord(string word) =>
        ReleasedProjectWithWord(word, out _);

    private (string Path, Guid WordformId) ReleasedProjectWithWord(string word, out Guid senseId)
    {
        using var cache = pristine.NewScratch();
        Guid wordformId = Guid.Empty, sense = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(word, cache.DefaultVernWs)).Guid;
            var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var lexSense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(lexSense);
            sense = lexSense.Guid;
        });
        senseId = sense;
        SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path, word);
        new FwDataProjectLoader().Save(cache);
        return (cache.ProjectId.Path, wordformId);
    }

    // One record shape in the waited Trial, the summary, --latest, and the --out report row.
    private static async Task AssertTheFourOutputsCarryTheAffectedAndCanaryRecords(
        Func<string[], Task<(int ExitCode, string Output, string Error)>> cli, string path, string proposal, string waitedOutput)
    {
        var waited = System.Text.Json.Nodes.JsonNode.Parse(waitedOutput)!.AsObject();
        var jobId = waited["report"]!["pins"]!["trialJobId"]!.GetValue<string>();
        var rows = Path.Combine(Path.GetDirectoryName(path)!, "records.jsonl");
        var summary = await cli(["proposal", "trial", "--project", path, proposal, "--job", jobId, "--json"]);
        var latest = await cli(["proposal", "trial", "--project", path, proposal, "--latest", "--json"]);
        var written = await cli(["proposal", "trial", "--project", path, proposal, "--job", jobId, "--out", rows, "--select", "report", "--json"]);
        Assert.True(summary.ExitCode == 0 && latest.ExitCode == 0 && written.ExitCode == 0,
            summary.Error + latest.Error + written.Error + written.Output);
        var reportRow = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllLines(rows)[0])!["row"]!;
        var latestWhole = System.Text.Json.Nodes.JsonNode.Parse(latest.Output)!;
        var latestNode = latestWhole;
        var waitedReport = waited["report"]!;
        var expected = waitedReport["affected"]!.ToJsonString();
        var canary = waitedReport["canary"]!.ToJsonString();
        var summaryNode = System.Text.Json.Nodes.JsonNode.Parse(summary.Output)!;
        // Whole results hold them in their report; the summary and --latest hold them at top level.
        var carriers = new (string Name, System.Text.Json.Nodes.JsonNode Node)[] { ("waited", waitedReport),
            ("out", reportRow["report"] ?? reportRow), ("latest", latestNode) };
        foreach (var (name, carrier) in carriers)
        {
            Assert.True(carrier["affected"] is not null && carrier["canary"] is not null, name + ": " + carrier.ToJsonString()[..Math.Min(1500, carrier.ToJsonString().Length)]);
            Assert.Equal(expected, carrier["affected"]!.ToJsonString());
            Assert.Equal(canary, carrier["canary"]!.ToJsonString());
        }
        var summaryAffected = summaryNode["affected"]!.AsObject();
        var affected = waitedReport["affected"]!.AsObject();
        Assert.Equal(canary, summaryNode["canary"]!.ToJsonString());
        Assert.False(summaryAffected.ContainsKey("fallbacks"));
        Assert.Equal(affected["fallbacks"]!.AsArray().Count, summaryAffected["fallbackCount"]!.GetValue<int>());
        Assert.Equal(affected["fallbacks"]!.AsArray().Count, summaryAffected["fallbacksOmitted"]!.GetValue<int>());
        Assert.NotNull(summaryAffected["fallbacksByCode"]);
        foreach (var field in new[] { "universe", "count", "universeWords", "digest", "gateWords", "scope", "marks", "screen" })
            Assert.Equal(affected[field]!.ToJsonString(), summaryAffected[field]!.ToJsonString());
        foreach (var field in new[] { "universe", "count", "universeWords", "digest", "fallbacks", "gateWords", "scope", "marks", "screen" })
            Assert.True(affected.ContainsKey(field), field);
        var drawn = waitedReport["canary"]!.AsObject();
        foreach (var field in new[] { "size", "seed", "digest", "method", "requested" })
            Assert.True(drawn.ContainsKey(field), field);
    }

    [Fact]
    public async Task RenderProposalPreservesJsonAndEffectsFlags()
    {
        var (path, root, _, proposalId, _) = await shared.RestoreApplyReopenAsync(pristine);

        var shown = await CliInProcess.RunAsync(root, null, false, "show", "--project", path, proposalId, "--json");
        Assert.True(shown.ExitCode == 0, shown.Error + shown.Output);
        using (var document = JsonDocument.Parse(shown.Output))
            Assert.Equal(proposalId, document.RootElement.GetProperty("proposalId").GetString());

        var applied = await CliInProcess.RunAsync(root, null, false,
            "apply", "--proposal", proposalId, "--project", path, "--no-background", "--force", "--effects");
        Assert.True(applied.ExitCode == 0, applied.Error + applied.Output);
        Assert.Contains("  effects (", applied.Output, StringComparison.Ordinal);
    }

}
