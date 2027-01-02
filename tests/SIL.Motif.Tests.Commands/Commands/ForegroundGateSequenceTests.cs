using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Issue 296: the grammar gate runs capture, assess, dry-run, trial, apply and assess under a lock that ends as each
/// command returns, so with <c>--no-background</c> no job may be created, queued or committed after any of them does.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class ForegroundGateSequenceTests(PristineProjectFixture pristine)
{
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();
    private static readonly TimeSpan StepBound = TimeSpan.FromMinutes(5);
    private static string Version => MotifProductVersion.CurrentText;

    [Fact]
    public async Task TheGateSequenceInForegroundModeLeavesNoJobBehindAfterAnyCommandReturns()
    {
        const string word = "gate-foreground";
        var (path, pending) = NewPendingChange(word);
        var root = RootFor(path);
        var parser = FakeParser.ExecutablePath;
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root));
        var steps = new List<(string Step, string[] Jobs)>();
        async Task Settled(string step)
        {
            await Wait.Bound(runner.WhenIdleAsync(), $"the runner went idle after {step}", StepBound);
            steps.Add((step, JobRows(path)));
        }

        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path, NoBackground: true), root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        await Settled("capture");
        Assert.Equal("ready", SourceIndexStatuses(path).Distinct().Single());

        var before = AssessCommand.AssessWithLimits(new AssessRequest(path,
            new SelectionRequest(false, [], [word], false, null), NoBackground: true), root, parser, null,
            CancellationToken.None, null);
        Assert.True(before.Succeeded, before.Refusal?.Message);
        await Settled("assess before");

        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, Version, PendingChanges.DraftName, pending.Revision));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposalId = finalized.Value!.ProposalId;
        await Settled("finalize");

        var dryRun = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(path, Version, proposalId, NoBackground: true));
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        runner.Start(path);
        var dryRunWaited = JobCommands.WaitForDryRun(new WaitForDryRunRequest(path, Version, proposalId,
            dryRun.Value!.JobId, StepBound), wakeRunner: () => runner.Start(path));
        Assert.True(dryRunWaited.Succeeded, dryRunWaited.Refusal?.Message);
        await Settled("dry-run");

        var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(path, Version, proposalId, Words: [word],
            NoBackground: true), root, parser, 
            CancellationToken.None);
        Assert.True(trial.Succeeded, trial.Refusal?.Message);
        runner.Start(path);
        var trialWaited = JobCommands.WaitForJob(new WaitForJobRequest(path, trial.Value!.Job.JobId, Version, StepBound),
            () => runner.Start(path));
        Assert.True(trialWaited.Succeeded, trialWaited.Refusal?.Message);
        Assert.Equal(JobStatus.Completed, trialWaited.Value!.Status);
        await Settled("trial");

        var applied = PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, proposalId, null, TestActors.Person, NoBackground: true), parserPath: parser);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        await Settled("apply");
        Assert.Equal("ready", SourceIndexStatuses(path).Distinct().Single());

        // No capture between Apply and the last Assess: it recaptures inline.
        var after = AssessCommand.AssessWithLimits(new AssessRequest(path,
            new SelectionRequest(false, [], [word], false, null), NoBackground: true), root, parser, null,
            CancellationToken.None, null);
        Assert.True(after.Succeeded, after.Refusal?.Message);
        await Settled("assess after");

        var kinds = steps.SelectMany(step => step.Jobs).Select(row => row.Split(':')[0]).Distinct().Order().ToArray();
        Assert.Equal(["dry-run", "trial"], kinds);
        Assert.DoesNotContain(steps.SelectMany(step => step.Jobs), row => row.StartsWith("source-index", StringComparison.Ordinal));
        Assert.Equal("ready", SourceIndexStatuses(path).Distinct().Single());
    }

    [Fact]
    public void ARunningRunnerSweepDoesNotReconcileTheSourceIndexAFlagForegroundCommandLeftPending()
    {
        const string word = "gate-sweep";
        var (path, _) = NewPendingChange(word);
        using (var marked = ProjectMotifDatabase.Open(path)) SIL.Motif.Worker.Sources.SourceIndexRefresh.MarkPending(marked);
        Assert.Equal("pending-foreground", SourceIndexStatuses(path).Distinct().Single());

        // A long-lived runner reconciles every known project on each sweep (Worker Program.cs SweepCoreAsync).
        using var store = ProjectMotifDatabase.Open(path);
        var queued = SIL.Motif.Worker.Sources.SourceIndexRefresh.Reconcile(store);

        Assert.False(queued);
        Assert.DoesNotContain(JobRows(path), row => row.StartsWith("source-index:", StringComparison.Ordinal));

        var next = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(next.Succeeded, next.Refusal?.Message);
        Assert.Contains(JobRows(path), row => row.StartsWith("source-index:", StringComparison.Ordinal));
        Assert.DoesNotContain("pending-foreground", SourceIndexStatuses(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AForegroundCaptureWhoseIndexBuildFailsStillSucceedsAndLeavesTheIndexPendingWithNoRetryJob(bool throws)
    {
        var (path, _) = NewPendingChange("gate-capture-fail");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        SIL.Motif.Worker.Sources.SourceIndexRefresh.ForegroundBuildForTest.Value = () => throws
            ? throw new InvalidOperationException("injected build failure")
            : new JobOutcome(JobStatus.Failed, JobFailureCategory.Infrastructure, "{\"reason\":\"Busy\"}");
        try
        {
            var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path, NoBackground: true), RootFor(path));

            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            Assert.Contains("Source index", captured.Value!.SourceIndexNote);
            Assert.Null(captured.Value.RegistrationFailure);
            Assert.Equal("pending-foreground", SourceIndexStatuses(path).Distinct().Single());
            Assert.DoesNotContain(JobRows(path), row => row.StartsWith("source-index:", StringComparison.Ordinal));
        }
        finally { SIL.Motif.Worker.Sources.SourceIndexRefresh.ForegroundBuildForTest.Value = null; }
    }

    [Fact]
    public async Task AForegroundApplyWhoseIndexBuildFailsStillAppliesNamesTheStageAndLeavesTheIndexPending()
    {
        const string word = "gate-apply-fail";
        var (path, pending) = NewPendingChange(word);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, Version, PendingChanges.DraftName, pending.Revision));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var root = RootFor(path);
        var parser = FakeParser.ExecutablePath;
        var proposalId = finalized.Value!.ProposalId;
        await using (var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root)))
        {
            var dryRun = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(path, Version, proposalId, NoBackground: true));
            Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
            runner.Start(path);
            Assert.True(JobCommands.WaitForDryRun(new WaitForDryRunRequest(path, Version, proposalId, dryRun.Value!.JobId,
                StepBound), wakeRunner: () => runner.Start(path)).Succeeded);
            var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(path, Version, proposalId, Words: [word],
                NoBackground: true), root, parser, CancellationToken.None);
            Assert.True(trial.Succeeded, trial.Refusal?.Message);
            runner.Start(path);
            var waited = JobCommands.WaitForJob(new WaitForJobRequest(path, trial.Value!.Job.JobId, Version, StepBound),
                () => runner.Start(path));
            Assert.Equal(JobStatus.Completed, waited.Value!.Status);
            await Wait.Bound(runner.WhenIdleAsync(), "the runner went idle after trial", StepBound);
        }
        SIL.Motif.Worker.Sources.SourceIndexRefresh.ForegroundBuildForTest.Value =
            () => new JobOutcome(JobStatus.Failed, JobFailureCategory.Infrastructure, "{\"reason\":\"Timeout\"}");
        try
        {
            var applied = PendingChangesWorkflow.Apply(
                new ApplyProposalRequest(path, proposalId, null, TestActors.Person, NoBackground: true), parserPath: parser);

            Assert.True(applied.Succeeded, applied.Refusal?.Message);
            Assert.Contains("Source index", applied.Value!.Receipt!.ResultNote);
            Assert.Contains("baseline capture", applied.Value.Receipt.ResultNote);
            Assert.Equal("pending-foreground", SourceIndexStatuses(path).Distinct().Single());
            Assert.DoesNotContain(JobRows(path), row => row.StartsWith("source-index:", StringComparison.Ordinal));
        }
        finally { SIL.Motif.Worker.Sources.SourceIndexRefresh.ForegroundBuildForTest.Value = null; }
    }

    [Fact]
    public async Task AForegroundApplyReusesTheLoadedProjectForTheSourceIndexWithoutLoadingAgain()
    {
        const string word = "gate-apply-one-load";
        var (path, pending) = NewPendingChange(word);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, Version, PendingChanges.DraftName, pending.Revision));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var root = RootFor(path);
        var parser = FakeParser.ExecutablePath;
        var proposalId = finalized.Value!.ProposalId;
        await using (var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root)))
        {
            var dryRun = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(path, Version, proposalId, NoBackground: true));
            Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
            runner.Start(path);
            Assert.True(JobCommands.WaitForDryRun(new WaitForDryRunRequest(path, Version, proposalId, dryRun.Value!.JobId,
                StepBound), wakeRunner: () => runner.Start(path)).Succeeded);
            var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(path, Version, proposalId, Words: [word],
                NoBackground: true), root, parser, CancellationToken.None);
            Assert.True(trial.Succeeded, trial.Refusal?.Message);
            runner.Start(path);
            var waited = JobCommands.WaitForJob(new WaitForJobRequest(path, trial.Value!.Job.JobId, Version, StepBound),
                () => runner.Start(path));
            Assert.Equal(JobStatus.Completed, waited.Value!.Status);
            await Wait.Bound(runner.WhenIdleAsync(), "the runner went idle after trial", StepBound);
        }

        // Force the Source index to be stale so Apply cannot take TryKeep and must actually rebuild it.
        using (var staleDb = ProjectMotifDatabase.Open(path))
            SIL.Motif.Worker.Sources.SourceIndexRefresh.MarkPending(staleDb);

        var (applied, applyCost) = await CommandCost.OfAsync(() => Wait.Bound(Task.Run(() =>
            PendingChangesWorkflow.Apply(new ApplyProposalRequest(path, proposalId, null, TestActors.Person,
                NoBackground: true), parserPath: parser)), "foreground apply finished", StepBound),
            () => [Path.GetDirectoryName(path)!]);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.Equal(1, applied.Value!.Timings!.ProjectLoads);
        Assert.Equal(1, applyCost.ProjectLoads);
        Assert.False(applied.Value.Timings.Stages.ContainsKey("file-copy"));
        Assert.Equal("ready", SourceIndexStatuses(path).Distinct().Single());
        Assert.DoesNotContain(JobRows(path), row => row.StartsWith("source-index:", StringComparison.Ordinal));
        using var database = ProjectMotifDatabase.Open(path);
        Assert.True(SIL.Motif.Worker.Sources.SourceIndexRefresh.IsCurrent(database));
    }

    [Fact]
    public async Task ApplyClosesAnAutoFiledTrackerIssueWithItsReceiptNoteAndLeavesManualIssuesOpen()
    {
        const string word = "gate-apply-tracker";
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        SIL.Motif.LiveHost.Issues.MotifIssueSchema.Create(scratch);
        new FwDataProjectLoader().SavePrivate(scratch);
        var root = RootFor(path);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path, NoBackground: true), root).Succeeded);

        // Auto-filed tracker Proposal (no --resolves link).
        var autoDraft = "auto-tracker";
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, Version, autoDraft, "Auto tracked change"), TestActors.Person).Succeeded);
        var senseId = CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value;
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, Version, autoDraft, senseId, "en", "tracked"), TestActors.Person).Succeeded);
        var autoId = ProposalCommands.Show(new ShowProposalRequest(path, Version, autoDraft), TestActors.Person).Value!.ProposalId;
        Assert.True(ProposalTexts.SetRationale(new SetRationaleRequest(path, Version, autoId, "Changes a gloss.")).Succeeded);
        Assert.True(ProposalCommands.SetBlackRecord(new SetBlackRecordRequest(path, Version, autoDraft,
            NotApplicable: "glosses", Reason: "Test gloss"), TestActors.Person).Succeeded);
        var finalizedAuto = ProposalCommands.Finalize(new FinalizeRequest(path, Version, autoDraft), TestActors.Person);
        Assert.True(finalizedAuto.Succeeded, finalizedAuto.Refusal?.Message);
        Assert.True(finalizedAuto.Value!.ItemFiled);
        var autoIssueId = finalizedAuto.Value.TrackedBy!;

        // Manual issue linked via --resolves to the same Proposal (must stay open).
        var manualAdded = IssueCommands.Add(new AddIssueRequest(path, Version, "Manual backlog item"), TestActors.Person);
        Assert.True(manualAdded.Succeeded, manualAdded.Refusal?.Message);
        var manualIssueId = manualAdded.Value!.Item.Id;
        Assert.True(IssueCommands.Link(new LinkIssueRequest(path, Version, manualIssueId, ResolvedBy: autoId), TestActors.Person).Succeeded);

        var parser = FakeParser.ExecutablePath;
        await using (var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root)))
        {
            var dryRun = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(path, Version, autoId, NoBackground: true));
            Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
            runner.Start(path);
            Assert.True(JobCommands.WaitForDryRun(new WaitForDryRunRequest(path, Version, autoId, dryRun.Value!.JobId,
                StepBound), wakeRunner: () => runner.Start(path)).Succeeded);
            var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(path, Version, autoId, Words: [word],
                NoBackground: true), root, parser, CancellationToken.None);
            Assert.True(trial.Succeeded, trial.Refusal?.Message);
            runner.Start(path);
            var waited = JobCommands.WaitForJob(new WaitForJobRequest(path, trial.Value!.Job.JobId, Version, StepBound),
                () => runner.Start(path));
            Assert.Equal(JobStatus.Completed, waited.Value!.Status);
            await Wait.Bound(runner.WhenIdleAsync(), "the runner went idle after trial", StepBound);
        }

        var (applied, applyCost) = await CommandCost.OfAsync(() => Wait.Bound(Task.Run(() =>
            PendingChangesWorkflow.Apply(new ApplyProposalRequest(path, autoId, null, TestActors.Person,
                NoBackground: true), parserPath: parser)), "apply finished", StepBound),
            () => [Path.GetDirectoryName(path)!]);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.Equal(1, applied.Value!.Timings!.ProjectLoads);
        Assert.Equal(1, applyCost.ProjectLoads);

        var autoIssue = IssueCommands.Show(new ShowIssueRequest(path, Version, autoIssueId)).Value!.Item;
        Assert.Equal("closed", autoIssue.Status);
        Assert.Equal("done", autoIssue.Outcome);
        // ClosingNote is FieldWorks Markdown, so a mark such as _ in an id comes with a backslash before it.
        var closingNote = (autoIssue.ClosingNote ?? "").Replace("\\", "", StringComparison.Ordinal);
        Assert.Contains(autoId, closingNote, StringComparison.Ordinal);
        Assert.Contains("receipt", closingNote, StringComparison.Ordinal);

        var manualIssue = IssueCommands.Show(new ShowIssueRequest(path, Version, manualIssueId)).Value!.Item;
        Assert.Equal("open", manualIssue.Status);
    }

    [Fact]
    public async Task ADefaultAssessAfterASaveStillQueuesTheSourceIndexRefresh()
    {
        const string word = "gate-default";
        var (path, _) = NewPendingChange(word);
        var root = RootFor(path);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        var request = new AssessRequest(path, new SelectionRequest(false, [], [word], false, null));

        var assessed = await Wait.Bound(Task.Run(() => AssessCommand.AssessWithLimits(request, root, FakeParser.ExecutablePath, null,
            CancellationToken.None, null)), "the default assess completed", StepBound);

        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        Assert.Contains(JobRows(path), row => row.StartsWith("source-index:", StringComparison.Ordinal));
    }

    private (string Path, PendingChangesSnapshot Pending) NewPendingChange(string word)
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(word, scratch.DefaultVernWs)).Guid);
        new FwDataProjectLoader().SavePrivate(scratch);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path, NoBackground: true), RootFor(path)).Succeeded);
        var put = PendingChanges.Put(new PutPendingChangeRequest(path, Version,
            PendingChanges.Load(new PendingChangesRequest(path, Version)).Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling", CanonicalId.FromGuid(wordformId).Value,
                word, OriginPage: "Texts")), TestActors.Person);
        Assert.True(put.Succeeded, put.Refusal?.Code + ": " + put.Refusal?.Message);
        var pending = put.Value!;
        return (path, pending);
    }

    private static string[] JobRows(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Kind, JobId, Status FROM Jobs ORDER BY Kind, JobId;";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add($"{reader.GetString(0)}:{reader.GetString(1)}:{reader.GetString(2)}");
        return [.. rows];
    }

    private static string[] SourceIndexStatuses(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Status FROM SourceIndexState;";
        using var reader = command.ExecuteReader();
        var statuses = new List<string>();
        while (reader.Read()) statuses.Add(reader.GetString(0));
        return [.. statuses];
    }

    private static string RootFor(string projectPath)
    {
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "foreground-gate-root");
        Directory.CreateDirectory(root);
        return root;
    }
}
