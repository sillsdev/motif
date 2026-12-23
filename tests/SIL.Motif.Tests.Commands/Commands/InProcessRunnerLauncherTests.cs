using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class InProcessRunnerLauncherTests(PristineProjectFixture pristine)
{
    [Fact]
    public async Task CancellingATrialWaitWhileTheParserIsHeldEndsTheWaitAndTheTrial()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("held-trial", scratch.DefaultVernWs)).Guid);
        new FwDataProjectLoader().SavePrivate(scratch);
        var directory = Path.GetDirectoryName(path)!;
        var root = Path.Combine(directory, "in-process-root");
        var heartbeat = Path.Combine(directory, "held-trial-heartbeat");
        var parser = FakeParser.Copy(Path.Combine(directory, "held-parser"));
        FakeParser.BehaveInPhasesBesideExecutable(parser, "batch", new { mode = "succeed" },
            new { heartbeatPath = heartbeat });
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var version = MotifProductVersion.CurrentText;
        var initial = PendingChanges.Load(new PendingChangesRequest(path, version)).Value!;
        var pending = PendingChanges.Put(new PutPendingChangeRequest(path, version, initial.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "held-trial")), TestActors.Person).Value!;
        await using var runner = new InProcessRunnerLauncher(
            new JobRunnerLaunchOptions(root, parser) { Lease = TimeSpan.FromSeconds(3) });
        using var cancellation = new CancellationTokenSource();

        var queued = TrialWorkflow.Enqueue(new EnqueueTrialRequest(path, version, pending.DraftId!,
            Words: ["held-trial"]), root, parser, BaselineMode.BestEffort, cancellation.Token);
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        var jobId = queued.Value!.Job.JobId;
        runner.Start(path);
        var waiting = JobWait.WaitAsync(path, jobId, null, cancellation.Token, TimeSpan.FromMinutes(2), version,
            cancelOnTimeout: true, wakeRunner: () => runner.Start(path));
        await Wait.ForAsync(() => File.Exists(heartbeat), TimeSpan.FromSeconds(30));
        Assert.True(File.Exists(heartbeat), "The Trial never reached the held parser.");
        Assert.False(waiting.IsCompleted, "The wait finished while the parser was still held.");
        cancellation.Cancel();
        var outcome = await Wait.Bound(waiting, "the Trial wait to return its cancellation refusal", TimeSpan.FromSeconds(10));
        await Wait.Bound(runner.WhenIdleAsync(), "the in-process runner to go idle after cancellation");

        Assert.Equal("job.wait-cancelled", outcome.Refusal?.Code);
        Assert.Equal(JobStatus.Cancelled,
            JobCommands.Show(new ShowJobRequest(path, jobId, version)).Value!.Status);
    }
}
