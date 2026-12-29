using SIL.Motif.Host.Platform;
using System.Diagnostics;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class PendingChangesWorkflowTests(
    PristineProjectFixture pristine,
    PendingChangesWorkflowTests.PendingTemplateFixture template,
    ITestOutputHelper output) : IClassFixture<PendingChangesWorkflowTests.PendingTemplateFixture>
{
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();
    /// <summary>Pre-built project with one wordform and a captured Baseline, restored per test that calls PendingChanges.Put.</summary>
    public sealed class PendingTemplateFixture(PristineProjectFixture pristine) : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-pending-template-");
        private string? _workDir;
        private string? _snapshotDir;
        private Guid _wordformId;

        internal (string Path, Guid WordformId) Restore()
        {
            if (_snapshotDir is null)
            {
                var workDir = Path.Combine(_root, "work");
                var snapshotDir = Path.Combine(_root, "snapshot");
                if (Directory.Exists(workDir))
                {
                    var existingStorePath = StorePathFor(Path.Combine(workDir, NewLangProjFixture.ProjectName + ".fwdata"));
                    StoreFiles.Quiesce(existingStorePath);
                    StoreFiles.DeleteOrphanSidecars(existingStorePath);
                    Directory.Delete(workDir, recursive: true);
                }
                string scratchDir;
                Guid wordformId = Guid.Empty;
                using (var scratch = pristine.NewScratch())
                {
                    scratchDir = Path.GetDirectoryName(scratch.ProjectId.Path)!;
                    NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
                        wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                            .Create(TsStringUtils.MakeString("template-word", scratch.DefaultVernWs)).Guid);
                    new FwDataProjectLoader().SavePrivate(scratch);
                }
                CopyDirectory(scratchDir, workDir);
                var path = Path.Combine(workDir, NewLangProjFixture.ProjectName + ".fwdata");
                Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), NewManagedRoot(path)).Succeeded);
                SnapshotDirectoryAtomic(workDir, path, snapshotDir);
                _wordformId = wordformId;
                _workDir = workDir;
                _snapshotDir = snapshotDir;
                return (path, _wordformId);
            }
            var restoredPath = RestoreDirectory(_snapshotDir, _workDir!);
            return (restoredPath, _wordformId);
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
            try
            {
                if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true);
                CopyDirectory(sourceDir, stagingDir);
                if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                throw;
            }
        }

        private static string RestoreDirectory(string snapshotDir, string workDir)
        {
            var workFwDataPath = Path.Combine(workDir, NewLangProjFixture.ProjectName + ".fwdata");
            var workStorePath = StorePathFor(workFwDataPath);
            StoreFiles.Quiesce(workStorePath);
            if (Directory.Exists(workDir))
            {
                StoreFiles.DeleteOrphanSidecars(workStorePath);
                Directory.Delete(workDir, recursive: true);
            }
            CopyDirectory(snapshotDir, workDir);
            StoreFiles.DeleteOrphanSidecars(workStorePath);
            return workFwDataPath;
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.EnumerateFiles(source))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
            }
            foreach (var dir in Directory.EnumerateDirectories(source))
                CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }

        public void Dispose()
        {
            try
            {
                var workDir = _workDir ?? Path.Combine(_root, "work");
                if (Directory.Exists(workDir))
                    StoreFiles.Quiesce(StorePathFor(Path.Combine(workDir, NewLangProjFixture.ProjectName + ".fwdata")));
                if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
    [Fact]
    public async Task ApplyingAnalysisOpinionChangesSummarizesDisapprovedAndUnknownInFieldWorksTerms()
    {
        using var scratch = pristine.NewScratch();
        var text = SeededProject.SeedText(scratch, pristine.Seed);
        Guid disapprovedAnalysisId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
        {
            var wordform = scratch.ServiceLocator.GetInstance<IWfiWordformRepository>()
                .GetObject(text.AnalysedWordformId);
            var unknownAnalysis = scratch.ServiceLocator.GetInstance<IWfiAnalysisRepository>()
                .GetObject(text.ApprovedAnalysisId);
            scratch.LangProject.DefaultUserAgent.SetEvaluation(unknownAnalysis, Opinions.noopinion);

            var disapprovedAnalysis = scratch.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(disapprovedAnalysis);
            var entry = scratch.ServiceLocator.GetInstance<ILexEntryRepository>()
                .GetObject(pristine.Seed.FirstEntryId);
            var bundle = scratch.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
            disapprovedAnalysis.MorphBundlesOS.Add(bundle);
            bundle.MorphRA = entry.LexemeFormOA;
            bundle.MsaRA = entry.MorphoSyntaxAnalysesOC.First();
            bundle.SenseRA = entry.SensesOS.First();
            scratch.LangProject.DefaultUserAgent.SetEvaluation(disapprovedAnalysis, Opinions.disapproves);
            disapprovedAnalysisId = disapprovedAnalysis.Guid;
        });
        new FwDataProjectLoader().Save(scratch);
        var path = scratch.ProjectId.Path;
        var root = NewManagedRoot(path);
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root));
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);

        var pending = LoadPending(path);
        var wordformId = CanonicalId.FromGuid(text.AnalysedWordformId).Value;
        var disapprove = PendingChanges.Put(new PutPendingChangeRequest(path, ProductVersion, pending.Revision,
            new ChangeIntent("disapprove-unknown-analysis", AnalysisChangeKinds.Reject, wordformId,
                SeededProject.AnalysedWordForm,
                StoredAnalysisId: CanonicalId.FromGuid(text.ApprovedAnalysisId).Value)), TestActors.Person);
        Assert.True(disapprove.Succeeded, disapprove.Refusal?.Message);
        var makeUnknown = PendingChanges.Put(new PutPendingChangeRequest(path, ProductVersion,
            disapprove.Value!.Revision,
            new ChangeIntent("make-disapproved-analysis-unknown", AnalysisChangeKinds.Candidate, wordformId,
                SeededProject.AnalysedWordForm,
                StoredAnalysisId: CanonicalId.FromGuid(disapprovedAnalysisId).Value)), TestActors.Person);
        Assert.True(makeUnknown.Succeeded, makeUnknown.Refusal?.Message);

        await DraftTrials.RunAsync(path, makeUnknown.Value!.DraftId!, [SeededProject.AnalysedWordForm], runner);

        var applied = await ApplyStepAsync("the opinion vocabulary Apply", new ApplyPendingRequest(path,
            makeUnknown.Value.DraftId!, makeUnknown.Value.Revision, TestActors.Person), runner);

        Assert.True(applied.Succeeded, "the opinion vocabulary Apply: " + applied.Refusal?.Message);
        using var response = JsonDocument.Parse(ProjectionJson.Serialize(applied.Value!));
        Assert.Equal("Disapproved 1 analysis, Set 1 analysis to Unknown.",
            response.RootElement.GetProperty("summary").GetString());
    }

    [Fact]
    public void PendingChangeWorkflowsAreCataloguedForBothFrontEnds()
    {
        Assert.Contains(CommandCatalog.All, command => command.Name == "apply --all-pending");
        Assert.Contains(CommandCatalog.All, command => command.Name == "trial");
    }

    [Fact]
    public async Task ASeededTrialFlowsThroughReviewApplyWithoutRewritingTheDraft()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        Guid secondWordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
        {
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("review-word", scratch.DefaultVernWs)).Guid;
            secondWordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("review-second", scratch.DefaultVernWs)).Guid;
        });
        new FwDataProjectLoader().Save(scratch);
        var root = NewManagedRoot(path);
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root));
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);

        var initial = LoadPending(path);
        var added = PutChange(path, initial.Revision, wordformId, "review-word");
        Assert.Equal("Texts", Assert.Single(added.Changes).OriginPage);
        Assert.True(ProposalCommands.Label(new LabelRequest(path, ProductVersion, PendingChanges.DraftName,
            "Correct word spelling")).Succeeded);
        Assert.True(DraftRationale.Write(path, ProductVersion, PendingChanges.DraftName,
            "Correct the spelling status of the selected word.").Succeeded);
        var pending = LoadPending(path);

        var jobId = await DraftTrials.RunAsync(path, pending.DraftId!, ["review-word"], runner);

        using (var alreadyCancelled = new CancellationTokenSource())
        {
            alreadyCancelled.Cancel();
            var completed = await JobWait.WaitAsync(path, jobId, null,
                alreadyCancelled.Token, JobCommands.DefaultWaitTimeout, ProductVersion);
            Assert.True(completed.Succeeded);
            Assert.Equal(JobStatus.Completed, completed.Value!.Status);
        }
        Assert.Equal(pending.Revision, LoadPending(path).Revision);
        var applied = await ApplyStepAsync("the first Apply", new ApplyPendingRequest(path, pending.DraftId!,
            pending.Revision, TestActors.Person), runner);

        Assert.True(applied.Succeeded, "the first Apply: " + applied.Refusal?.Message);
        Assert.True(applied.Value!.Applied);
        Assert.Equal(pending.DraftId, applied.Value.Receipt!.ProposalId);
        using (var response = JsonDocument.Parse(ProjectionJson.Serialize(applied.Value)))
        {
            var summary = response.RootElement.GetProperty("summary").GetString();
            Assert.Equal("Marked 1 word as incorrectly spelled.", summary);
        }
        Assert.Empty(LoadPending(path).Changes);
        using var database = ProjectMotifDatabase.Open(path);
        var proposal = new ProposalRepository(database).Get(CanonicalId.Parse(pending.DraftId!));
        Assert.Equal("Correct word spelling", proposal.Label);
        Assert.Equal("Correct the spelling status of the selected word.", proposal.Rationale);
        Assert.Equal(1L, CountReceipts(database, pending.DraftId!));

        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var empty = LoadPending(path);
        var second = PutChange(path, empty.Revision, secondWordformId, "review-second");
        var stale = await ApplyStepAsync("the stale Apply", new ApplyPendingRequest(path, second.DraftId!,
            "stale-revision", TestActors.Person), runner);
        Assert.Equal("apply.changes-changed", stale.Refusal?.Code);
        var withoutTrial = await ApplyStepAsync("the Apply without a Trial", new ApplyPendingRequest(path,
            second.DraftId!, second.Revision, TestActors.Person), runner);
        ReportUnexpectedApplyRefusal("apply.not-ready", withoutTrial, path, runner);
        Assert.Equal("apply.not-ready", withoutTrial.Refusal?.Code);
        var reopened = LoadPending(path);
        Assert.Equal(second.DraftId, reopened.DraftId);
        Assert.Single(reopened.Changes);

        await DraftTrials.RunAsync(path, reopened.DraftId!, ["review-second"], runner);
        var secondApply = await ApplyStepAsync("the second Apply", new ApplyPendingRequest(path,
            reopened.DraftId!, reopened.Revision, TestActors.Person), runner);
        Assert.True(secondApply.Succeeded, "the second Apply: " + secondApply.Refusal?.Message);
        var secondProposal = new ProposalRepository(database).Get(CanonicalId.Parse(reopened.DraftId!));
        Assert.Equal("Your changes", secondProposal.Label);
        Assert.Equal("Changes you made in Motif.", secondProposal.Rationale);
    }

    [Fact]
    public async Task ARefusalAfterFinalizeReopensTheDraft()
    {
        var (path, wordformId) = template.Restore();
        var root = NewManagedRoot(path);
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root));
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, TemplateWord);

        var outcome = await ApplyStepAsync("the Apply without a Trial", new ApplyPendingRequest(path,
            pending.DraftId!, pending.Revision, TestActors.Person), runner);

        Assert.Equal("apply.not-ready", outcome.Refusal?.Code);
        var reopened = LoadPending(path);
        Assert.Equal(pending.DraftId, reopened.DraftId);
        Assert.Single(reopened.Changes);
    }

    [Fact]
    public async Task AnApplyThatStartsWhileAnotherIsUnderWayIsBusyAndTheFirstAppliesOnce()
    {
        var (path, wordformId) = template.Restore();
        var root = NewManagedRoot(path);
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root));
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, TemplateWord);
        Assert.True(ProposalCommands.Label(new LabelRequest(path, ProductVersion, PendingChanges.DraftName,
            "Correct word spelling")).Succeeded);
        Assert.True(DraftRationale.Write(path, ProductVersion, PendingChanges.DraftName,
            "Correct the spelling status of the selected word.").Succeeded);
        await DraftTrials.RunAsync(path, pending.DraftId!, [TemplateWord], runner);

        CommandOutcome<ApplyPendingResult>? overlapping = null;
        PendingChangesWorkflow.BeforeFinalizeForTests.Value = () =>
        {
            PendingChangesWorkflow.BeforeFinalizeForTests.Value = null;
            overlapping = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
                runnerLauncher: runner);
        };
        var first = await ApplyStepAsync("the first Apply", new ApplyPendingRequest(path, null, null, TestActors.Person), runner);

        Assert.NotNull(overlapping);
        Assert.True(first.Succeeded, "the first Apply: " + first.Refusal?.Code + " " + first.Refusal?.Message);
        Assert.True(first.Value!.Applied);
        Assert.Equal(pending.DraftId, first.Value.Receipt!.ProposalId);
        Assert.Equal("apply.in-progress", overlapping!.Refusal?.Code);
        Assert.Equal(3, FailureEnvelope.ExitCodeFor(overlapping.Refusal!.Reason));
    }

    [Fact]
    public async Task AnApplyKilledWhileItHoldsTheLeaseLeavesNoLockForTheNextApply()
    {
        var (path, wordformId) = template.Restore();
        var root = NewManagedRoot(path);
        PutChange(path, LoadPending(path).Revision, wordformId, TemplateWord);
        var held = ProjectApplyLease.PathFor(path) + ".held";
        var start = CliProcess.Start(IsolatedRunner.Options(root), "apply", "--all-pending", "--project", path, "--json");
        CliProcess.UnderFaultHost(start, "--hold-apply-lease", path);

        using (var child = TestChildren.Start(start))
        {
            await Wait.UntilAsync(() => File.Exists(held) || child.HasExited,
                "The Apply takes the lease", timeout: TimeSpan.FromSeconds(90));
            if (child.HasExited)
            {
                await Wait.Bound(child.Exited, "the exited Apply to finish draining");
                Assert.Fail($"The Apply exited with {child.ExitCode} before it held the lease: " +
                    await ReadWithinAsync(child.Error, Wait.Scaled(Wait.Default)));
            }
            Assert.True(File.Exists(held));
            using var competing = ProjectApplyLease.TryAcquire(path);
            Assert.Null(competing);
            Assert.True(child.Stop(), $"The killed Apply (process {child.Id}) did not stop cleanly.");
        }

        await Wait.UntilAsync(() =>
        {
            using var lease = ProjectApplyLease.TryAcquire(path);
            return lease is not null;
        }, "The killed Apply releases its lease");
        var next = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
            runnerLauncher: IsolatedRunner.None(root));
        Assert.NotEqual("apply.in-progress", next.Refusal?.Code);
    }

    [Fact]
    public async Task ALockWaitRefusesNamingTheHolderThenTakesTheLeaseOnceTheHolderProcessIsGone()
    {
        var (path, wordformId) = template.Restore();
        var root = NewManagedRoot(path);
        PutChange(path, LoadPending(path).Revision, wordformId, TemplateWord);
        var held = ProjectApplyLease.PathFor(path) + ".held";
        var start = CliProcess.Start(IsolatedRunner.Options(root), "apply", "--all-pending", "--project", path, "--json");
        CliProcess.UnderFaultHost(start, "--hold-apply-lease", path);

        using (var child = TestChildren.Start(start))
        {
            await Wait.UntilAsync(() => File.Exists(held) || child.HasExited,
                "The Apply takes the lease", timeout: TimeSpan.FromSeconds(90));
            if (child.HasExited)
            {
                await Wait.Bound(child.Exited, "the exited Apply to finish draining");
                Assert.Fail($"The Apply exited with {child.ExitCode} before it held the lease: " +
                    await ReadWithinAsync(child.Error, Wait.Scaled(Wait.Default)));
            }

            var waited = Stopwatch.StartNew();
            var refused = PendingChangesWorkflow.Apply(
                new ApplyPendingRequest(path, null, null, TestActors.Person, LockWait: TimeSpan.FromMilliseconds(400)),
                runnerLauncher: IsolatedRunner.None(root));
            Assert.True(waited.Elapsed >= TimeSpan.FromMilliseconds(350), "The second Apply waited for the holder.");
            Assert.Equal("apply.in-progress", refused.Refusal?.Code);
            Assert.Equal(3, FailureEnvelope.ExitCodeFor(refused.Refusal!.Reason));
            Assert.StartsWith(child.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) + " ",
                refused.Refusal.Facts!["holder"], StringComparison.Ordinal);
            Assert.Contains("--lock-wait-timeout-ms", refused.Refusal.Message, StringComparison.Ordinal);
            Assert.True(child.Stop(), $"The killed Apply (process {child.Id}) did not stop cleanly.");
        }

        using var taken = ProjectApplyLease.TryAcquire(path, TimeSpan.FromSeconds(30));
        Assert.NotNull(taken);
    }

    [Fact]
    public void ACancelledLockWaitEndsAtOnceAndAReleasedLeaseLeavesNoHolderFile()
    {
        var path = MachineScope.UniqueScratch("motif-lease-", ".fwdata");
        try
        {
            var holder = ProjectApplyLease.TryAcquire(path);
            Assert.NotNull(holder);
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            var waited = Stopwatch.StartNew();
            Assert.Throws<OperationCanceledException>(() =>
                ProjectApplyLease.TryAcquire(path, TimeSpan.FromMinutes(5), cancel.Token));
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30));
            holder!.Dispose();
            Assert.False(File.Exists(ProjectApplyLease.PathFor(path) + ".holder"));
        }
        finally
        {
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*"))
                File.Delete(file);
        }
    }

    [Fact]
    public async Task ALockWaitTakesTheLeaseAsSoonAsTheHolderReleasesIt()
    {
        var path = MachineScope.UniqueScratch("motif-lease-", ".fwdata");
        try
        {
            var holder = ProjectApplyLease.TryAcquire(path);
            Assert.NotNull(holder);
            Assert.Null(ProjectApplyLease.TryAcquire(path));
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var hook = ProjectApplyLease.WaitAttemptHook.Set(() => waiting.TrySetResult());

            var secondTask = Task.Run(() => ProjectApplyLease.TryAcquire(path, TimeSpan.FromSeconds(30)));
            await Wait.Bound(waiting.Task, "second caller attempted the held apply lease and began waiting");
            Assert.False(secondTask.IsCompleted);
            holder!.Dispose();

            using var second = await Wait.Bound(secondTask, "second caller acquired the apply lease after release");

            Assert.NotNull(second);
        }
        finally
        {
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*"))
                File.Delete(file);
        }
    }

    [Fact]
    public void ApplyAllPendingWhileTheProjectIsHeldIsBusyAndReopensTheChanges()
    {
        var (path, wordformId) = template.Restore();
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.None(root);
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, TemplateWord);

        CommandOutcome<ApplyPendingResult> outcome;
        using (new FileStream(path + ".lock", FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            outcome = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
                runnerLauncher: runner);

        Assert.Equal(FailureReason.Busy, outcome.Refusal?.Reason);
        Assert.Equal(3, FailureEnvelope.ExitCodeFor(outcome.Refusal!.Reason));
        var reopened = LoadPending(path);
        Assert.Equal(pending.DraftId, reopened.DraftId);
        Assert.Single(reopened.Changes);
    }

    [Fact]
    public void ASharingViolationAnywhereInTheExceptionChainMeansTheFileIsHeld()
    {
        var sharingViolation = new IOException("held", unchecked((int)0x80070020));
        var lockViolation = new IOException("locked", unchecked((int)0x80070021));

        Assert.True(ProjectFileHeldException.IsSharingViolation(sharingViolation));
        Assert.True(ProjectFileHeldException.IsSharingViolation(lockViolation));
        Assert.True(ProjectFileHeldException.IsSharingViolation(
            new InvalidOperationException("outer", sharingViolation)));
        Assert.False(ProjectFileHeldException.IsSharingViolation(
            new IOException("missing", unchecked((int)0x80070002))));
        Assert.False(ProjectFileHeldException.IsSharingViolation(new InvalidOperationException("no inner")));
    }

    [Fact]
    public void TheUnixWouldBlockErrnoMeansHeldOnlyOnThePlatformThatUsesThatNumber()
    {
        Assert.Equal(HostPlatform.IsLinux, ProjectFileHeldException.IsSharingViolation(new IOException("flock", 11)));
        Assert.Equal(HostPlatform.IsMacOS, ProjectFileHeldException.IsSharingViolation(new IOException("flock", 35)));
    }

    [Fact]
    public void AHeldFileThatIsNotTheProjectKeepsItsIoRefusalInsteadOfProjectInUse()
    {
        var outcome = ProjectStoreCommand.RunOperation<ApplyPendingResult>("/p/project.fwdata",
            () => throw new IOException("words file held", unchecked((int)0x80070020)));

        Assert.Equal("project.operation-io", outcome.Refusal?.Code);
        Assert.NotEqual(FailureReason.Busy, outcome.Refusal!.Reason);
    }

    [Fact]
    public void AProjectFileHeldWhenItIsOpenedIsBusyAsProjectInUse()
    {
        var outcome = ProjectStoreCommand.RunOperation<ApplyPendingResult>("/p/project.fwdata",
            () => throw new ProjectFileHeldException("/p/project.fwdata"));

        Assert.Equal(FailureReason.Busy, outcome.Refusal?.Reason);
        Assert.Equal("project.in-use", outcome.Refusal!.Code);
    }

    [Fact]
    public void ApplyWhenOpeningTheProjectFindsItHeldIsBusyAndReopensTheChanges()
    {
        var (path, wordformId) = template.Restore();
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.None(root);
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, TemplateWord);

        CommandOutcome<ApplyPendingResult> outcome;
        using (TestPoints.HoldProjectFileFor.Set(path))
        {
            outcome = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
                runnerLauncher: runner);
        }

        Assert.Equal(FailureReason.Busy, outcome.Refusal?.Reason);
        Assert.Equal("project.in-use", outcome.Refusal!.Code);
        var reopened = LoadPending(path);
        Assert.Equal(pending.DraftId, reopened.DraftId);
        Assert.Single(reopened.Changes);
    }

    [Fact]
    public void ApplyWhileAnotherProcessHasTheProjectFileOpenIsBusyAndReopensTheChanges()
    {
        var (path, wordformId) = template.Restore();
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.None(root);
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, TemplateWord);

        CommandOutcome<ApplyPendingResult> outcome;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            outcome = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
                runnerLauncher: runner);

        Assert.Equal(FailureReason.Busy, outcome.Refusal?.Reason);
        Assert.Equal("project.in-use", outcome.Refusal!.Code);
        var reopened = LoadPending(path);
        Assert.Equal(pending.DraftId, reopened.DraftId);
        Assert.Single(reopened.Changes);
    }

    [Fact]
    public void ApplyNeverReportsNothingPendingWhileThePendingDraftHoldsAnOperation()
    {
        var (path, _) = template.Restore();
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.None(root);
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, ProductVersion, PendingChanges.DraftName,
            "a label"), TestActors.Person).Succeeded);
        var added = ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, ProductVersion,
            PendingChanges.DraftName, CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, "en", "a gloss without a change id"), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);

        var outcome = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
            runnerLauncher: runner);

        Assert.False(outcome.Succeeded && !outcome.Value!.Applied,
            "The save boundary reported nothing to apply while the Draft held an operation.");
    }

    [Fact]
    public void ApplyingWhenNoChangesArePendingReturnsTheNoWorkOutcome()
    {
        using var fixture = new SqliteProjectFixture();
        var path = fixture.Project;
        SeedSqliteBaseline(path);

        var outcome = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.False(outcome.Value!.Applied);
        Assert.Null(outcome.Value.Receipt);
        using var database = ProjectMotifDatabase.Open(path);
        Assert.Equal(0L, CountAllReceipts(database));
    }

    [Fact]
    public void AnApplyCancelledAtItsDryRunReopensTheDraft()
    {
        var (path, wordformId) = template.Restore();
        var root = NewManagedRoot(path);
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, TemplateWord);
        using var cancellation = new CancellationTokenSource();
        PendingChangesWorkflow.BeforeFinalizeForTests.Value = cancellation.Cancel;

        var outcome = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, pending.DraftId!, pending.Revision,
            TestActors.Person), cancellation.Token, IsolatedRunner.None(root));

        Assert.Equal(FailureReason.Cancelled, outcome.Refusal?.Reason);
        var reopened = LoadPending(path);
        Assert.Equal(pending.DraftId, reopened.DraftId);
        Assert.Single(reopened.Changes);
    }

    [Fact]
    public async Task ApplyRunsItsDryRunItselfSoNoWaitLimitCancelsIt()
    {
        var (path, wordformId) = template.Restore();
        var root = NewManagedRoot(path);
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, TemplateWord);
        await using (var trialRunner = new InProcessRunnerLauncher(IsolatedRunner.Options(root)))
            await DraftTrials.RunAsync(path, pending.DraftId!, [TemplateWord], trialRunner);

        // No runner ever claims a job, so only a Dry Run run by Apply itself can finish.
        var applied = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
            runnerLauncher: IsolatedRunner.None(root));

        Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
        Assert.True(applied.Value!.Applied);
    }

    [Fact]
    public async Task AnUnboundedWaitKeepsPollingUntilTheCallerCancels()
    {
        using var fixture = new SqliteProjectFixture();
        var path = fixture.Project;
        var queuedId = JobProgress.QueueJob(path);
        using var cancellation = new CancellationTokenSource();
        var secondPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var polls = 0;
        var progress = new ActionProgress<JobStatusResponse>(_ =>
        {
            if (Interlocked.Increment(ref polls) == 2) secondPoll.TrySetResult();
        });

        var waiting = JobWait.WaitAsync(path, queuedId, progress,
            cancellation.Token, null, ProductVersion);
        await Wait.Bound(secondPoll.Task, "JobWait reaches its second poll");
        cancellation.Cancel();
        var outcome = await Wait.Bound(waiting, "JobWait returns its cancelled refusal");

        Assert.Equal("job.wait-cancelled", outcome.Refusal?.Code);
        Assert.Equal("true", outcome.Refusal?.Facts?["jobCancelled"]);
        Assert.Equal(JobStatus.Cancelled, JobCommands.Show(new ShowJobRequest(path, queuedId,
            ProductVersion)).Value!.Status);
    }

    [Fact]
    public async Task AJobThatFinishesAsTheWaitIsCancelledReturnsItsTerminalResult()
    {
        using var fixture = new SqliteProjectFixture();
        var path = fixture.Project;
        var jobId = QueueJobThatFinishesOnFirstPoll(path, out var finishOnFirstPoll);
        using var cancellation = new CancellationTokenSource();
        var progress = new ActionProgress<JobStatusResponse>(_ =>
        {
            if (finishOnFirstPoll()) cancellation.Cancel();
        });

        var outcome = await Wait.Bound(JobWait.WaitAsync(path, jobId, progress, cancellation.Token, null, ProductVersion),
            "JobWait returns the terminal result when cancelled at completion");

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(JobStatus.Completed, outcome.Value!.Status);
    }

    [Fact]
    public async Task AJobThatFinishesAsTheWaitTimesOutReturnsItsTerminalResult()
    {
        using var fixture = new SqliteProjectFixture();
        var path = fixture.Project;
        var jobId = QueueJobThatFinishesOnFirstPoll(path, out var finishOnFirstPoll);
        var progress = new ActionProgress<JobStatusResponse>(_ => finishOnFirstPoll());

        var outcome = await Wait.Bound(JobWait.WaitAsync(path, jobId, progress, CancellationToken.None, TimeSpan.Zero,
            ProductVersion, cancelOnTimeout: true), "JobWait returns the terminal result on zero-timeout completion");

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(JobStatus.Completed, outcome.Value!.Status);
    }

    [Fact]
    public async Task ATimeoutThatOnlyRequestsCancellationOfARunningJobSaysSo()
    {
        using var fixture = new SqliteProjectFixture();
        var path = fixture.Project;
        var queuedId = JobProgress.QueueJob(path);
        using (var database = ProjectMotifDatabase.Open(path))
            new JobRepository(database).Transition(queuedId, JobStatus.Running);

        var outcome = await Wait.Bound(JobWait.WaitAsync(path, queuedId, null, CancellationToken.None,
            TimeSpan.Zero, ProductVersion, cancelOnTimeout: true), "JobWait returns the timeout refusal");

        Assert.Equal("job.wait-timeout", outcome.Refusal?.Code);
        Assert.Equal("true", outcome.Refusal!.Facts!["jobCancelled"]);
        Assert.Contains("requested cancellation", outcome.Refusal.Message, StringComparison.Ordinal);
        // A caller that cancels on timeout may have no wait option, so the refusal names none.
        Assert.DoesNotContain("--wait-timeout-ms", outcome.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CancellingDuringTheDryRunWaitCancelsTheJobAndLeavesTheDraftOpen()
    {
        var (path, wordformId) = template.Restore();
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.None(root);
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, TemplateWord);
        using var cancellation = new CancellationTokenSource();
        string? jobId = null;
        InCommandJobs.BeforeExecuteForTests.Value = id =>
        {
            jobId = id;
            cancellation.Cancel();
        };
        CommandOutcome<ApplyPendingResult> outcome;
        try
        {
            outcome = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path,
                pending.DraftId!, pending.Revision, TestActors.Person), cancellation.Token, runnerLauncher: runner);
        }
        finally
        {
            InCommandJobs.BeforeExecuteForTests.Value = null;
        }

        Assert.NotNull(jobId);
        Assert.False(outcome.Succeeded);
        Assert.Equal(FailureReason.Cancelled, outcome.Refusal!.Reason);
        Assert.Equal(RefusalCodes.AssessmentCancelled, outcome.Refusal.Code);
        Assert.Equal(JobStatus.Cancelled, JobCommands.Show(new ShowJobRequest(path, jobId, ProductVersion))
            .Value!.Status);
        var reopened = LoadPending(path);
        Assert.Equal(pending.DraftId, reopened.DraftId);
        Assert.Single(reopened.Changes);
    }

    [Fact]
    public void AReopenedDraftStoreBusyTimeoutDoesNotAdviseJobsWait()
    {
        var busy = new Refusal(RefusalCodes.JobWaitTimeout, FailureReason.Busy,
            "Timed out after 00:30:00 waiting for job 'job/1': the project store stayed busy. " +
            "This is a wait timeout, not a failed job, and whether the job is still running is unknown. " +
            JobWait.ResumeWaitAdvice("job/1"),
            new Dictionary<string, string>(StringComparer.Ordinal) { ["jobId"] = "job/1", ["storeBusy"] = "true" });

        var rewritten = PendingChangesWorkflow.WithoutJobsWaitAdvice(busy);

        Assert.DoesNotContain("jobs wait", rewritten.Message, StringComparison.Ordinal);
        Assert.Contains("Draft was reopened", rewritten.Message, StringComparison.Ordinal);
    }

    private void ReportUnexpectedApplyRefusal(string expectedCode, CommandOutcome<ApplyPendingResult> outcome,
        string path, IJobRunnerLauncher runner)
    {
        if (outcome.Refusal?.Code == expectedCode) return;
        try
        {
            var facts = outcome.Refusal?.Facts?.Where(pair =>
                pair.Key is "jobId" or "status" or "jobCancelled" or "jobStatus")
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            output.WriteLine("Unexpected Apply refusal: " + (outcome.Refusal?.Code ?? "(none)"));
            output.WriteLine("Job facts: " + JsonSerializer.Serialize(facts));
            output.WriteLine("Runner root: " + runner.Options.Root);
            output.WriteLine("Runner namespace: " + (runner.Options.OwnerNamespace ?? "(environment)"));
            output.WriteLine("Runner executable: " + (runner.Options.WorkerExecutable ?? "(sibling)"));
            output.WriteLine("Last job: " + LastJob(path));
        }
        catch (Exception exception)
        {
            output.WriteLine("Apply diagnostic failed: " + exception.GetType().Name + ": " + exception.Message);
        }
    }

    private static string ProductVersion => MotifProductVersion.CurrentText;

    // A step that drives a real runner fails naming itself rather than hanging the whole run.
    private static readonly TimeSpan StepBound = TimeSpan.FromMinutes(5);

    private static Task<CommandOutcome<ApplyPendingResult>> ApplyStepAsync(string step,
        ApplyPendingRequest request, IJobRunnerLauncher runner) =>
        WithinStepBoundAsync(step, request.ProjectPath, Task.Run(() => PendingChangesWorkflow.Apply(request,
            runnerLauncher: runner)));

    // The workflow's own wait gives up at the bound; this margin catches a hang anywhere else in the step.
    private static async Task<T> WithinStepBoundAsync<T>(string step, string path, Task<T> running)
    {
        try
        {
            return await running.WaitAsync(StepBound + TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(
                step + " did not finish within " + StepBound + "; last job: " + LastJob(path));
        }
    }

    private static string NewManagedRoot(string projectPath)
    {
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "pending-workflow-root");
        Directory.CreateDirectory(root);
        return root;
    }

    private static void SeedSqliteBaseline(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        ProposalCompareExports.RecordCurrentBaseline(database, database.Project);
    }

    private static PendingChangesSnapshot LoadPending(string path) => PendingChanges.Load(
        new PendingChangesRequest(path, ProductVersion)).Value!;

    // A descendant that inherited the pipe can keep it open after the child exits, so the read is bounded.
    private static async Task<string> ReadWithinAsync(Task<string> error, TimeSpan bound)
    {
        try
        {
            return await error.WaitAsync(bound);
        }
        catch (TimeoutException)
        {
            return $"(standard error was still open after {bound.TotalSeconds:0} s)";
        }
    }

    private const string TemplateWord = "template-word";

    private static PendingChangesSnapshot PutChange(string path, string revision, Guid wordformId, string word)
    {
        var put = PendingChanges.Put(new PutPendingChangeRequest(path, ProductVersion, revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, word, OriginPage: "Texts")), TestActors.Person);
        Assert.True(put.Succeeded, put.Refusal?.Code + ": " + put.Refusal?.Message);
        return put.Value!;
    }

    private static long CountReceipts(SIL.Motif.Host.Store.MotifDatabase database, string proposalId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Receipts WHERE ProposalId = $proposal;";
        command.Parameters.AddWithValue("$proposal", proposalId);
        return (long)command.ExecuteScalar()!;
    }

    private static long CountAllReceipts(SIL.Motif.Host.Store.MotifDatabase database)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Receipts;";
        return (long)command.ExecuteScalar()!;
    }

    private static long CountJobs(string path, string kind)
    {
        using var database = ProjectMotifDatabase.Open(path);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Jobs WHERE Kind = $kind;";
        command.Parameters.AddWithValue("$kind", kind);
        return (long)command.ExecuteScalar()!;
    }

    // Completes the job inside the first progress report, after the poll read it as queued.
    private static string QueueJobThatFinishesOnFirstPoll(string path, out Func<bool> finishOnFirstPoll)
    {
        var queuedId = JobProgress.QueueJob(path);
        var jobId = queuedId;
        var finished = false;
        finishOnFirstPoll = () =>
        {
            if (finished) return false;
            finished = true;
            using var database = ProjectMotifDatabase.Open(path);
            var jobs = new JobRepository(database);
            jobs.Transition(jobId, JobStatus.Running);
            jobs.Transition(jobId, JobStatus.Completed, "{}");
            return true;
        };
        return jobId;
    }

    private sealed class ActionProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class StartSignalNoRunnerLauncher(
        JobRunnerLaunchOptions options, TaskCompletionSource started) : IJobRunnerLauncher
    {
        public JobRunnerLaunchOptions Options { get; } = options;

        public void Start(string projectPath, Action<string>? reportWarning = null) => started.TrySetResult();
    }

    private static string LastJob(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Status || ': ' || COALESCE(ResultJson, '') FROM Jobs ORDER BY rowid DESC LIMIT 1;";
        return command.ExecuteScalar()?.ToString() ?? "no job";
    }
}
