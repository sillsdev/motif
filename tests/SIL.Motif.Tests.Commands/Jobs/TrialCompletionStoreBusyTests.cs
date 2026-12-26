using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Jobs;

/// <summary>A runner that still holds the store's write lock when a Trial ends must not fail the waiting command's final read.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class TrialCompletionStoreBusyTests(PristineProjectFixture pristine)
{
    [Fact]
    public async Task TheReportReadAfterATrialEndsOutlastsAWriteLockHeldPastTheBusyTimeout()
    {
        using var projectFiles = new WalkthroughProject(pristine);
        var (proposalId, jobId, databasePath) = await SeedCompletedTrialAsync(projectFiles);

        // The runner's write lock outlasts the store's busy timeout and is released once the read has been refused.
        var release = new ManualResetEventSlim();
        var busySeen = 0;
        using var busyObserver = Contention.ObserveStoreBusy(() => { Interlocked.Increment(ref busySeen); release.Set(); });
        using var shortTimeout = TestPoints.ShortBusyTimeout.Set(databasePath);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = Task.Run(() =>
        {
            using var connection = new SqliteConnection("Data Source=" + databasePath + ";Pooling=False");
            connection.Open();
            using var begin = connection.CreateCommand();
            begin.CommandText = "BEGIN IMMEDIATE";
            begin.ExecuteNonQuery();
            held.SetResult();
            Wait.Bound(release, "the SQLite write-lock holder to be released", TimeSpan.FromSeconds(60));
        });
        await held.Task;
        try
        {
            var read = await Task.Run(() => TrialReviewReads.ReadJobAfterWait(projectFiles.FwDataPath,
                MotifProductVersion.CurrentText, proposalId, jobId, TimeSpan.FromSeconds(50)));

            Assert.True(busySeen >= 1, "the final read never met the held write lock");
            Assert.True(read.Succeeded, read.Refusal?.Message);
            Assert.IsType<AvailableTrialResult>(read.Value);
        }
        finally
        {
            release.Set();
            await holder;
        }
    }

    [Fact]
    public async Task AStoreBusyTimeoutOnReadJobAfterWaitAdvisesJobsWaitInsteadOfRepeating()
    {
        using var projectFiles = new WalkthroughProject(pristine);
        var (proposalId, jobId, databasePath) = await SeedCompletedTrialAsync(projectFiles);

        var release = new ManualResetEventSlim();
        using var shortTimeout = TestPoints.ShortBusyTimeout.Set(databasePath);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = Task.Run(() =>
        {
            using var connection = new SqliteConnection("Data Source=" + databasePath + ";Pooling=False");
            connection.Open();
            using var begin = connection.CreateCommand();
            begin.CommandText = "BEGIN IMMEDIATE";
            begin.ExecuteNonQuery();
            held.SetResult();
            Wait.Bound(release, "the SQLite write-lock holder to be released", TimeSpan.FromSeconds(60));
        });
        await held.Task;
        try
        {
            var read = await Task.Run(() => TrialReviewReads.ReadJobAfterWait(projectFiles.FwDataPath,
                MotifProductVersion.CurrentText, proposalId, jobId, TimeSpan.Zero));

            Assert.False(read.Succeeded);
            var refusal = read.Refusal!;
            Assert.Equal(RefusalCodes.JobWaitTimeout, refusal.Code);
            Assert.Equal("true", refusal.Facts.GetValueOrDefault("startsJob"));
            var step = RefusalCatalog.NextStepFor(refusal);
            Assert.NotNull(step);
            Assert.Equal("jobs wait", step!.Command);
            Assert.Equal(jobId, step.Args["job_id"].Resolve(refusal.Facts, new Dictionary<string, string>()));
        }
        finally
        {
            release.Set();
            await holder;
        }
    }

    private static async Task<(string ProposalId, string JobId, string DatabasePath)> SeedCompletedTrialAsync(
        WalkthroughProject projectFiles)
    {
        var parserPath = FakeParser.CopyRecordingInvocations(Path.Combine(projectFiles.ManagedRoot, "parser"));
        Assert.True(BaselineCaptureCommand.Capture(
            new BaselineCaptureRequest(projectFiles.FwDataPath), projectFiles.ManagedRoot).Succeeded);
        const string draftName = "busy-completion";
        var created = ProposalCommands.New(new(projectFiles.FwDataPath, MotifProductVersion.CurrentText,
            draftName, "A Trial whose report is read while the runner holds the store."), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var edited = ProposalCommands.AddSetGloss(new AddSetGlossRequest(projectFiles.FwDataPath,
            MotifProductVersion.CurrentText, draftName,
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(projectFiles.Seed.FirstSenseId).Value,
            "en", "measured gloss"), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        var queued = TrialWorkflow.Enqueue(new EnqueueTrialRequest(projectFiles.FwDataPath,
            MotifProductVersion.CurrentText, created.Value!.ProposalId, Words: [SeededProject.FirstForm]),
            projectFiles.ManagedRoot, parserPath, BaselineMode.Required, CancellationToken.None);
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        var project = new ProjectLocator(Path.GetFullPath(projectFiles.FwDataPath),
            Path.GetFileNameWithoutExtension(projectFiles.FwDataPath));
        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        var databasePath = ProjectDatabaseCatalog.DatabasePathFor(project);
        using (var database = ProjectMotifDatabase.Open(projectFiles.FwDataPath))
        {
            var baselines = new BaselineRepository(database);
            using var lanes = new ProjectLaneRegistry(key => baselines.GetCurrent(key)!.Token);
            using var invoker = new PanGlossInvoker(parserPath);
            var loop = ProjectJobHandlers.CreateLoop(database, baselines, workspaceKey, project,
                new RunnerOptions { Root = Path.Combine(projectFiles.ManagedRoot, "runner"), ParserPath = parserPath },
                invoker, "busy-completion-runner", lanes);
            await loop.RunUntilIdleAsync(CancellationToken.None);
            Assert.Equal(JobStatus.Completed, new JobRepository(database).Get(queued.Value!.Job.JobId)!.Status);
        }
        return (created.Value.ProposalId, queued.Value!.Job.JobId, databasePath);
    }
}
