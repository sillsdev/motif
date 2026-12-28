using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Phonology;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>What the runner's loop and a Trial's enqueue do about a parser wait.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ParserWaitWiringTests(PristineProjectFixture pristine)
{
    [Fact]
    public async Task ARunnersJobsSayTheyWaitAndFailWithNothingRecordedWhenTheSlotsStayBusy()
    {
        var projectPath = pristine.CopyProjectFile();
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "wiring-root");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(projectPath), root).Succeeded);
        var saved = PhonologyExampleCommands.Save(new SavePhonologyExamplesRequest(projectPath, "Set",
            [new PhonologyExample("front", "a-ku", ["e-ki"], new PhonologyGenerationContext.HcXmlEntry("entry-17"))]));
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        var check = PhonologyExampleCommands.Check(new PhonologyCheckRequest(projectPath,
            saved.Value!.ExampleSet.Revision.RevisionId));
        Assert.True(check.Succeeded, check.Refusal?.Message);

        var project = new ProjectLocator(Path.GetFullPath(projectPath), Path.GetFileNameWithoutExtension(projectPath));
        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        using var database = ProjectMotifDatabase.Open(projectPath);
        var baselines = new BaselineRepository(database);
        var parser = FakeParser.ExecutablePath;
        var summaryJob = BaselineSummaryJob.Enqueue(database, workspaceKey, baselines.GetCurrentPublished(workspaceKey)!.Token, parser)!;
        using var lanes = new ProjectLaneRegistry(key => baselines.GetCurrent(key)!.Token);
        var jobs = new JobRepository(database);
        var said = new Dictionary<string, bool>();
        var invoker = new FakeInvoker
        {
            Respond = request =>
            {
                var observer = PanGlossSlotWait.CurrentWaitObserver;
                observer?.Invoke(true);
                said[request.GetType().Name] = jobs.ListActive(workspaceKey).Any(job =>
                    job.ProgressJson?.Contains("waiting-for-parser-slot", StringComparison.Ordinal) == true);
                observer?.Invoke(false);
                return new PanGlossOutcome.Unavailable("The slots stayed busy.") { SlotsBusy = true };
            },
        };
        var loop = ProjectJobHandlers.CreateLoop(database, baselines, workspaceKey, project,
            new RunnerOptions { Root = Path.Combine(root, "runner"), ParserPath = parser }, invoker, "wiring", lanes);

        await loop.RunUntilIdleAsync(CancellationToken.None);

        Assert.True(said[nameof(PanGlossRequest.PhonologyExamples)]);
        Assert.True(said[nameof(PanGlossRequest.GrammarHealth)]);
        var summary = jobs.Get(summaryJob)!;
        Assert.Equal((JobStatus.Failed, JobFailureCategory.SlotsBusy), (summary.Status, summary.FailureCategory));
        var checkJob = jobs.Get(check.Value!.JobId)!;
        Assert.Equal((JobStatus.Failed, JobFailureCategory.SlotsBusy), (checkJob.Status, checkJob.FailureCategory));
        Assert.Contains("The slots stayed busy.", checkJob.ResultJson);
        Assert.DoesNotContain("A Trial reuses words", checkJob.ResultJson);
        Assert.DoesNotContain("assessmentId", checkJob.ResultJson);
    }

    [Theory]
    [InlineData(true, PanGlossWaiter.McpCall)]
    [InlineData(false, PanGlossWaiter.Job)]
    public void ATrialsBeforeSideWaitsAsAJobDoesUnlessAnMcpCallStartedIt(bool fromMcp, object expected)
    {
        using var projectFiles = new WalkthroughProject(pristine);
        Assert.True(BaselineCaptureCommand.Capture(
            new BaselineCaptureRequest(projectFiles.FwDataPath), projectFiles.ManagedRoot).Succeeded);
        var created = ProposalCommands.New(new(projectFiles.FwDataPath, MotifProductVersion.CurrentText,
            "before-side", "A Trial for its before side."), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var edited = ProposalCommands.AddSetGloss(new AddSetGlossRequest(projectFiles.FwDataPath,
            MotifProductVersion.CurrentText, "before-side",
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(projectFiles.Seed.FirstSenseId).Value,
            "en", "measured gloss"), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        PanGlossWaiter? seen = null;

        using var call = fromMcp ? PanGlossSlotWait.WaitAsMcpCall() : null;
        var queued = TrialWorkflow.Enqueue(new EnqueueTrialRequest(projectFiles.FwDataPath,
            MotifProductVersion.CurrentText, created.Value!.ProposalId, Words: [SeededProject.FirstForm]), _ =>
        {
            seen = PanGlossSlotWait.Waiter;
            return CommandOutcome<AssessCommandResponse>.Refused(
                new Refusal("test.stop", FailureReason.Refused, "Not measured."));
        }, BaselineMode.Required);

        Assert.True(seen == (PanGlossWaiter)expected, $"The before side waited as {seen}: {queued.Refusal?.Message}");
    }
}
