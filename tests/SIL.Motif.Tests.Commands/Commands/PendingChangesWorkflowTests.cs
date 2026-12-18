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
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class PendingChangesWorkflowTests(PristineProjectFixture pristine, ITestOutputHelper output)
{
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
        var runner = IsolatedRunner.Process(root);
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

        var measured = await MeasureStepAsync("the opinion vocabulary Trial", new MeasurePendingRequest(path,
            makeUnknown.Value!.DraftId, makeUnknown.Value.Revision, [SeededProject.AnalysedWordForm]), runner);
        Assert.True(measured.Succeeded, "the opinion vocabulary Trial: " + measured.Refusal?.Message);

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
        Assert.Contains(CommandCatalog.All, command => command.Name == "trial --pending");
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
        var runner = IsolatedRunner.Process(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);

        var initial = LoadPending(path);
        var added = PutChange(path, initial.Revision, wordformId, "review-word");
        Assert.Equal("Texts", Assert.Single(added.Changes).OriginPage);
        Assert.True(ProposalCommands.Label(new LabelRequest(path, ProductVersion, PendingChanges.DraftName,
            "Correct word spelling")).Succeeded);
        Assert.True(DraftRationale.Write(path, ProductVersion, PendingChanges.DraftName,
            "Correct the spelling status of the selected word.").Succeeded);
        var pending = LoadPending(path);

        var measured = await MeasureStepAsync("the first Trial", new MeasurePendingRequest(path, null, null,
            ["review-word"]), runner);

        Assert.True(measured.Succeeded, "the first Trial: " + measured.Refusal?.Message + " " + LastJob(path));
        Assert.True(measured.Value!.EvidenceComplete);
        Assert.Equal(measured.Value.JobId, measured.Value.Trial.JobId);
        Assert.Equal(TrialFreshness.Current, measured.Value.Trial.Freshness);
        Assert.Equal(pending.Revision, measured.Value.Revision);
        Assert.Equal(JobStatus.Completed, JobCommands.Show(new ShowJobRequest(path,
            measured.Value.JobId, ProductVersion)).Value!.Status);
        using (var alreadyCancelled = new CancellationTokenSource())
        {
            alreadyCancelled.Cancel();
            var completed = await JobWait.WaitAsync(path, measured.Value.JobId, null,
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

        var refreshed = AssessCommand.Assess(new AssessRequest(path,
            new SelectionRequest(false, [], ["review-second"], false, null)), root, runner.Options.ParserPath,
            null, CancellationToken.None);
        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        var assessments = new AssessmentRepository(database);
        var currentAssessmentId = refreshed.Value!.AssessmentIds.Select(assessments.Get)
            .Single(record => record.Kind == AssessmentKinds.Correctness).AssessmentId;
        var secondTrial = await MeasureStepAsync("the second Trial", new MeasurePendingRequest(path,
            reopened.DraftId!, reopened.Revision, ["review-second"], currentAssessmentId), runner);
        Assert.True(secondTrial.Succeeded,
            "the second Trial: " + secondTrial.Refusal?.Message + " " + LastJob(path));
        Assert.True(secondTrial.Value!.EvidenceComplete);
        Assert.Equal(JobStatus.Completed, JobCommands.Show(new ShowJobRequest(path,
            secondTrial.Value.JobId, ProductVersion)).Value!.Status);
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
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("unmeasured-word", scratch.DefaultVernWs)).Guid);
        new FwDataProjectLoader().Save(scratch);
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.Process(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, "unmeasured-word");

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
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("overlap-word", scratch.DefaultVernWs)).Guid);
        new FwDataProjectLoader().Save(scratch);
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.Process(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, "overlap-word");
        Assert.True(ProposalCommands.Label(new LabelRequest(path, ProductVersion, PendingChanges.DraftName,
            "Correct word spelling")).Succeeded);
        Assert.True(DraftRationale.Write(path, ProductVersion, PendingChanges.DraftName,
            "Correct the spelling status of the selected word.").Succeeded);
        var measured = await MeasureStepAsync("the Trial", new MeasurePendingRequest(path, null, null,
            ["overlap-word"]), runner);
        Assert.True(measured.Succeeded, "the Trial: " + measured.Refusal?.Message + " " + LastJob(path));

        CommandOutcome<ApplyPendingResult>? overlapping = null;
        PendingChangesWorkflow.BeforeFinalizeForTests.Value = () =>
        {
            PendingChangesWorkflow.BeforeFinalizeForTests.Value = null;
            overlapping = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
                dryRunTimeout: StepBound, runnerLauncher: runner);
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
        string path;
        Guid wordformId = Guid.Empty;
        using (var scratch = pristine.NewScratch())
        {
            NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
                wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("killed-apply", scratch.DefaultVernWs)).Guid);
            new FwDataProjectLoader().Save(scratch);
            path = scratch.ProjectId.Path;
        }
        var root = NewManagedRoot(path);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        PutChange(path, LoadPending(path).Revision, wordformId, "killed-apply");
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
            dryRunTimeout: TimeSpan.FromSeconds(5), runnerLauncher: IsolatedRunner.None(root));
        Assert.NotEqual("apply.in-progress", next.Refusal?.Code);
    }

    [Fact]
    public async Task ALockWaitRefusesNamingTheHolderThenTakesTheLeaseOnceTheHolderProcessIsGone()
    {
        string path;
        Guid wordformId = Guid.Empty;
        using (var scratch = pristine.NewScratch())
        {
            NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
                wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("lock-wait", scratch.DefaultVernWs)).Guid);
            new FwDataProjectLoader().Save(scratch);
            path = scratch.ProjectId.Path;
        }
        var root = NewManagedRoot(path);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        PutChange(path, LoadPending(path).Revision, wordformId, "lock-wait");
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
        string path;
        Guid wordformId = Guid.Empty;
        using (var scratch = pristine.NewScratch())
        {
            NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
                wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("held-apply", scratch.DefaultVernWs)).Guid);
            new FwDataProjectLoader().Save(scratch);
            path = scratch.ProjectId.Path;
        }
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.None(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, "held-apply");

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
        string path;
        Guid wordformId = Guid.Empty;
        using (var scratch = pristine.NewScratch())
        {
            NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
                wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("held-open", scratch.DefaultVernWs)).Guid);
            new FwDataProjectLoader().Save(scratch);
            path = scratch.ProjectId.Path;
        }
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.None(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, "held-open");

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
        string path;
        Guid wordformId = Guid.Empty;
        using (var scratch = pristine.NewScratch())
        {
            NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
                wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("open-file", scratch.DefaultVernWs)).Guid);
            new FwDataProjectLoader().Save(scratch);
            path = scratch.ProjectId.Path;
        }
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.None(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, "open-file");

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
        string path;
        using (var scratch = pristine.NewScratch())
            path = scratch.ProjectId.Path;
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.None(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, ProductVersion, PendingChanges.DraftName,
            "a label"), TestActors.Person).Succeeded);
        var added = ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, ProductVersion,
            PendingChanges.DraftName, CanonicalId.Mint().Value, "en", "a gloss without a change id"), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);

        var outcome = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
            runnerLauncher: runner);

        Assert.False(outcome.Succeeded && !outcome.Value!.Applied,
            "The save boundary reported nothing to apply while the Draft held an operation.");
    }

    [Fact]
    public void ApplyingWhenNoChangesArePendingReturnsTheNoWorkOutcome()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        var root = NewManagedRoot(path);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);

        var outcome = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.False(outcome.Value!.Applied);
        Assert.Null(outcome.Value.Receipt);
        using var database = ProjectMotifDatabase.Open(path);
        Assert.Equal(0L, CountAllReceipts(database));
    }

    [Fact]
    public async Task MeasureRefusesAStaleRevisionBeforeQueueingATrial()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("stale-measure", scratch.DefaultVernWs)).Guid);
        new FwDataProjectLoader().Save(scratch);
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.None(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, "stale-measure");
        using var cancellation = new CancellationTokenSource();

        var measuring = PendingChangesWorkflow.Measure(new MeasurePendingRequest(path, pending.DraftId!,
            "sha256:stale", ["stale-measure"]), new Progress<MeasureProgress>(), cancellation.Token,
                runnerLauncher: runner);
        var outcome = await Wait.Bound(measuring, "the stale revision is refused before any trial is queued");

        Assert.Equal("trial.changes-changed", outcome.Refusal?.Code);
        Assert.Equal(0L, CountJobs(path, JobCommands.TrialKind));
    }

    [Fact]
    public async Task MeasureWithNoIdentitiesQueuesTheCurrentDraftWithoutOpeningTheProject()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("identity-measure", scratch.DefaultVernWs)).Guid);
        new FwDataProjectLoader().Save(scratch);
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.None(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, "identity-measure");
        CommandOutcome<MeasurePendingResult> outcome;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            outcome = await Wait.Bound(PendingChangesWorkflow.Measure(new MeasurePendingRequest(path, null, null,
                ["identity-measure"]), new Progress<MeasureProgress>(), CancellationToken.None,
                TimeSpan.FromMilliseconds(1), runnerLauncher: runner), "Measure times out when the project file is locked");
        }

        Assert.Equal("job.wait-timeout", outcome.Refusal?.Code);
        using var database = ProjectMotifDatabase.Open(path);
        var job = new JobRepository(database).Get(outcome.Refusal!.Facts!["jobId"]);
        var input = TrialJobInput.Parse(Assert.IsType<JobRecord>(job).InputJson);
        using var proposal = System.Text.Json.JsonDocument.Parse(input.ProposalJson);
        Assert.Equal(pending.DraftId, proposal.RootElement.GetProperty("proposalId").GetString());
        Assert.DoesNotContain('\r', input.ProposalJson);
    }

    [Fact]
    public async Task MeasureCountsTwoSpellingsOfOneWordAsOneWord()
    {
        // The count is reported before any store work, so cancelling at that report leaves nothing to wait on.
        using var cancellation = new CancellationTokenSource();
        var totals = new List<int>();
        var progress = new ImmediateProgress(report =>
        {
            totals.Add(report.Total);
            cancellation.Cancel();
        });
        const string composed = "caf\u00E9";

        await Wait.Bound(PendingChangesWorkflow.Measure(new MeasurePendingRequest(
            MachineScope.Scratch("motif-no-such-project.fwdata"), null, null,
            [composed, composed.Normalize(System.Text.NormalizationForm.FormD)]), progress, cancellation.Token,
            TimeSpan.FromMilliseconds(1)), "Measure returns once its first report cancels it");

        Assert.Equal([1], totals);
    }

    private sealed class ImmediateProgress(Action<MeasureProgress> onReport) : IProgress<MeasureProgress>
    {
        public void Report(MeasureProgress value) => onReport(value);
    }

    [Fact]
    public async Task MeasuringANamedDraftQueuesTheSameTrialAsTrialWithItsId()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        scratch.Dispose();
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.None(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var created = ProposalCommands.New(new NewDraftRequest(path, ProductVersion, "review/lens", "Lens"), TestActors.Person);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, ProductVersion, "review/lens",
            CanonicalId.Mint().Value, "en", "a gloss"), TestActors.Person).Succeeded);

        var outcome = await Wait.Bound(PendingChangesWorkflow.Measure(new MeasurePendingRequest(path,
            created.Value!.ProposalId, null, ["a gloss"]), new Progress<MeasureProgress>(), CancellationToken.None,
            TimeSpan.FromMilliseconds(1), runnerLauncher: runner), "Measure times out for a named draft");

        Assert.Equal("job.wait-timeout", outcome.Refusal?.Code);
        using var database = ProjectMotifDatabase.Open(path);
        var job = new JobRepository(database).Get(outcome.Refusal!.Facts!["jobId"]);
        var input = TrialJobInput.Parse(Assert.IsType<JobRecord>(job).InputJson);
        using var proposal = System.Text.Json.JsonDocument.Parse(input.ProposalJson);
        Assert.Equal(created.Value.ProposalId, proposal.RootElement.GetProperty("proposalId").GetString());
    }

    [Fact]
    public async Task MeasureAgainstAnEarlierAssessmentQueuesATrialWithThatAssessmentsLimits()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("limits-measure", scratch.DefaultVernWs)).Guid);
        new FwDataProjectLoader().Save(scratch);
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.None(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        PutChange(path, LoadPending(path).Revision, wordformId, "limits-measure");
        var earlierLimit = TimeSpan.FromSeconds(5);
        var earlierSteps = new ParserWorkLimit(2_000_000);
        using (var database = ProjectMotifDatabase.Open(path))
            new AssessmentRepository(database).Record(new NewAssessmentRecord(
            AssessmentId: "assessment-earlier",
            ProposalId: null,
            ProposalIntentDigest: null,
            Assessor: "test",
            Kind: RegressionChecker.RequiredKind,
            ScopeJson: ScopeCodec.Write(new StoredScope.Trial("words", ["limits-measure"], [AssessmentKind.Correctness],
                    earlierLimit, earlierSteps)),
            ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(SIL.Motif.Host.Corpus.Selection.Create("words", ["limits-measure"]), "whitespace-and-punctuation", "1"),
            BaselineToken: "{}",
            OutcomeDigest: "sha256:outcome",
            SemanticDigest: "sha256:semantic",
            GrammarSourceSha256: "sha256:grammar",
            ModelFingerprint: "test-model",
            Pipeline: "test",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words([]),
            SavedUtc: "2026-09-28T12:00:00Z"
        ));

        var outcome = await Wait.Bound(PendingChangesWorkflow.Measure(new MeasurePendingRequest(path, null, null,
            ["limits-measure"], "assessment-earlier"), new Progress<MeasureProgress>(), CancellationToken.None,
            TimeSpan.FromMilliseconds(1), runnerLauncher: runner), "Measure times out when reusing earlier limits");

        Assert.Equal("job.wait-timeout", outcome.Refusal?.Code);
        using var stored = ProjectMotifDatabase.Open(path);
        var job = new JobRepository(stored).Get(outcome.Refusal!.Facts!["jobId"]);
        var input = TrialJobInput.Parse(Assert.IsType<JobRecord>(job).InputJson);
        Assert.Equal(new TrialLimits(earlierLimit, earlierSteps), input.Limits);
    }

    [Fact]
    public async Task MeasureWithNoPendingDraftIsARefusalWithoutEnqueueingATrial()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.None(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);

        var outcome = await PendingChangesWorkflow.Measure(new MeasurePendingRequest(path, null, null, []),
            new Progress<MeasureProgress>(), CancellationToken.None, runnerLauncher: runner);

        Assert.Equal("trial.nothing-pending", outcome.Refusal?.Code);
        Assert.Equal(0L, CountJobs(path, JobCommands.TrialKind));
    }

    [Fact]
    public async Task ATimedOutDryRunIsCancelledBeforeItsDraftIsReopened()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("timed-out-dry-run", scratch.DefaultVernWs)).Guid);
        new FwDataProjectLoader().Save(scratch);
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.None(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, "timed-out-dry-run");

        var applying = Task.Run(() => PendingChangesWorkflow.Apply(new ApplyPendingRequest(path,
            pending.DraftId!, pending.Revision, TestActors.Person), dryRunTimeout: TimeSpan.FromMilliseconds(1),
                runnerLauncher: runner));
        var jobId = await WaitForLatestJobAsync(path, JobCommands.DryRunKind);
        var outcome = await Wait.Bound(applying, "Apply times out during dry-run");

        Assert.Equal("job.wait-timeout", outcome.Refusal?.Code);
        Assert.Equal("true", outcome.Refusal!.Facts!["jobCancelled"]);
        Assert.DoesNotContain("jobs show", outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(JobStatus.Cancelled, JobCommands.Show(new ShowJobRequest(path, jobId, ProductVersion))
            .Value!.Status);
        var reopened = LoadPending(path);
        Assert.Equal(pending.DraftId, reopened.DraftId);
        Assert.Single(reopened.Changes);
    }

    [Fact]
    public async Task CancellingAMeasurementCancelsTheTrialJob()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("cancelled-trial", scratch.DefaultVernWs)).Guid);
        new FwDataProjectLoader().Save(scratch);
        var root = NewManagedRoot(path);
        var runnerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new StartSignalNoRunnerLauncher(IsolatedRunner.Options(root), runnerStarted);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, "cancelled-trial");
        using var cancellation = new CancellationTokenSource();
        var measuring = PendingChangesWorkflow.Measure(new MeasurePendingRequest(path, pending.DraftId!,
            pending.Revision, ["cancelled-trial"]), new Progress<MeasureProgress>(), cancellation.Token,
                runnerLauncher: runner);
        // Enqueue runs before the runner start and is as slow as the machine; the signal, not a clock, ends the wait.
        var first = await Wait.Bound(Task.WhenAny(runnerStarted.Task, measuring),
            "Measure starts the runner or finishes");
        if (first != runnerStarted.Task)
        {
            var ended = await measuring;
            Assert.Fail("The measure ended before it queued a Trial: " + ended.Refusal?.Message);
        }
        var jobId = await WaitForLatestJobAsync(path, JobCommands.TrialKind, Wait.Default);
        cancellation.Cancel();
        var outcome = await Wait.Bound(measuring, "Measure returns its cancelled refusal");

        Assert.Equal("job.wait-cancelled", outcome.Refusal?.Code);
        Assert.Equal(JobStatus.Cancelled, JobCommands.Show(new ShowJobRequest(path, jobId, ProductVersion))
            .Value!.Status);
    }

    [Fact]
    public async Task AnUnboundedWaitKeepsPollingUntilTheCallerCancels()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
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
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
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
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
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
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        var queuedId = JobProgress.QueueJob(path);
        using (var database = ProjectMotifDatabase.Open(path))
            new JobRepository(database).Transition(queuedId, JobStatus.Running);

        var outcome = await Wait.Bound(JobWait.WaitAsync(path, queuedId, null, CancellationToken.None,
            TimeSpan.Zero, ProductVersion, cancelOnTimeout: true), "JobWait returns the timeout refusal");

        Assert.Equal("job.wait-timeout", outcome.Refusal?.Code);
        Assert.Equal("true", outcome.Refusal!.Facts!["jobCancelled"]);
        Assert.Contains("requested cancellation", outcome.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellingDuringTheDryRunWaitCancelsTheJobAndLeavesTheDraftOpen()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("cancelled-word", scratch.DefaultVernWs)).Guid);
        new FwDataProjectLoader().Save(scratch);
        var root = NewManagedRoot(path);
        var runner = IsolatedRunner.None(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var pending = PutChange(path, LoadPending(path).Revision, wordformId, "cancelled-word");
        using var cancellation = new CancellationTokenSource();
        var applying = Task.Run(() => PendingChangesWorkflow.Apply(new ApplyPendingRequest(path,
            pending.DraftId!, pending.Revision, TestActors.Person), cancellation.Token, runnerLauncher: runner));
        var jobId = await WaitForLatestJobAsync(path, JobCommands.DryRunKind);
        cancellation.Cancel();
        var outcome = await Wait.Bound(applying, "Apply returns the cancelled dry-run refusal");

        Assert.False(outcome.Succeeded);
        Assert.Equal(FailureReason.Cancelled, outcome.Refusal!.Reason);
        Assert.Equal("job.wait-cancelled", outcome.Refusal.Code);
        Assert.Equal(JobStatus.Cancelled, JobCommands.Show(new ShowJobRequest(path, jobId, ProductVersion))
            .Value!.Status);
        var reopened = LoadPending(path);
        Assert.Equal(pending.DraftId, reopened.DraftId);
        Assert.Single(reopened.Changes);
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

    private static Task<CommandOutcome<MeasurePendingResult>> MeasureStepAsync(string step,
        MeasurePendingRequest request, IJobRunnerLauncher runner) =>
        WithinStepBoundAsync(step, request.ProjectPath, PendingChangesWorkflow.Measure(request,
            new Progress<MeasureProgress>(), CancellationToken.None, StepBound, runner));

    private static Task<CommandOutcome<ApplyPendingResult>> ApplyStepAsync(string step,
        ApplyPendingRequest request, IJobRunnerLauncher runner) =>
        WithinStepBoundAsync(step, request.ProjectPath, Task.Run(() => PendingChangesWorkflow.Apply(request,
            dryRunTimeout: StepBound, runnerLauncher: runner)));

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

    private static PendingChangesSnapshot PutChange(string path, string revision, Guid wordformId, string word) =>
        PendingChanges.Put(new PutPendingChangeRequest(path, ProductVersion, revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, word, OriginPage: "Texts")), TestActors.Person).Value!;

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

    private static async Task<string> WaitForLatestJobAsync(string path, string kind, TimeSpan? timeout = null)
    {
        string? found = null;
        await Wait.UntilAsync(() =>
        {
            using var database = ProjectMotifDatabase.Open(path);
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT JobId FROM Jobs WHERE Kind = $kind ORDER BY rowid DESC LIMIT 1;";
            command.Parameters.AddWithValue("$kind", kind);
            found = command.ExecuteScalar()?.ToString();
            return found is { Length: > 0 };
        }, "The workflow did not enqueue its job.", timeout ?? TimeSpan.FromSeconds(10));
        return found!;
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
