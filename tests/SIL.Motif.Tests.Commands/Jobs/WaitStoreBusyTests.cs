using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Tests.Jobs;

/// <summary>A runner that holds the store's write lock past the busy timeout must not end a Dry Run wait.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class WaitStoreBusyTests(PristineProjectFixture pristine)
{
    private static string Version => MotifProductVersion.CurrentText;

    [Fact]
    public async Task StoreAccessOutlastsAWriteLockHeldPastTheBusyTimeout()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, Version, "busy", "busy"), TestActors.Person).Succeeded);
        var project = new ProjectLocator(Path.GetFullPath(path), Path.GetFileNameWithoutExtension(path));
        var databasePath = ProjectDatabaseCatalog.DatabasePathFor(project);

        // The clock stays put, so the wait's timeout cannot fire; only releasing the lock lets access through.
        var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        using var release = new ManualResetEventSlim();
        using var waitCancel = new CancellationTokenSource();
        var busySeen = 0;
        JobWait.StoreBusyObserved = () => { Interlocked.Increment(ref busySeen); release.Set(); };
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
            // Exit before the outer 30 s Wait.Bound so holder cleanup never masks an outer timeout failure.
            release.Wait(Wait.Scaled(TimeSpan.FromSeconds(10)));
        });
        CommandOutcome<string> outcome;
        try
        {
            await Wait.Bound(held.Task, "the test took the write lock");
            outcome = await Wait.Bound(JobWait.RunStoreWithinAsync(() => ProjectStoreCommand.Run(path, Version, (database, _) =>
            {
                using var connection = database.OpenConnection();
                using var write = connection.CreateCommand();
                write.CommandText = "BEGIN IMMEDIATE; COMMIT;";
                write.ExecuteNonQuery();
                return CommandOutcome<string>.Success("done");
            }), "job-1", TimeSpan.FromSeconds(5), waitCancel.Token, clock), "the store access finished after the lock was released");
        }
        finally
        {
            waitCancel.Cancel();
            JobWait.StoreBusyObserved = null;
            release.Set();
            await Wait.Bound(holder, "the lock holder released the lock", TimeSpan.FromSeconds(5));
        }

        Assert.True(busySeen >= 1, "the access never found the store busy, so nothing was waited out");
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
    }

    [Fact]
    public async Task DryRunResultReadOutlastsAWriteLockHeldPastTheBusyTimeout()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, Version, "busy", "busy"), TestActors.Person).Succeeded);
        var composed = ProposalCommands.ComposeBatch(new ComposeBatchRequest(path, Version, "busy",
            """{"intents":[{"verb":"compose-author-phoneme","intent":{"name":"zz","representations":["zz"]}}]}"""), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        DraftRationale.Author(path, "busy", "busy", "One verb made this.");
        var finalized = ProposalCommands.Finalize(new FinalizeRequest(path, Version, "busy"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var drained = DryRunJobRunner.Run(path, Version, finalized.Value!.ProposalId);
        Assert.True(drained.Succeeded, drained.Refusal?.Message);

        var project = new ProjectLocator(Path.GetFullPath(path), Path.GetFileNameWithoutExtension(path));
        var databasePath = ProjectDatabaseCatalog.DatabasePathFor(project);
        string jobId;
        using (var database = ProjectMotifDatabase.Open(path))
            jobId = new JobRepository(database)
                .ListByProjectAndKind(ProjectWorkspaceKey.Compute(project), JobCommands.DryRunKind)
                .Single().JobId;

        using var release = new ManualResetEventSlim();
        using var waitCancel = new CancellationTokenSource();
        var busySeen = 0;
        JobWait.StoreBusyObserved = () => { Interlocked.Increment(ref busySeen); release.Set(); };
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
            release.Wait(Wait.Scaled(TimeSpan.FromSeconds(10)));
        });
        CommandOutcome<DryRunProjection> waited;
        try
        {
            await Wait.Bound(held.Task, "the test took the write lock");
            waited = await Wait.Bound(
                Task.Run(() => JobCommands.WaitForDryRun(
                    new WaitForDryRunRequest(path, Version, finalized.Value.ProposalId, jobId, Wait.Scaled(Wait.Default)),
                    waitCancel.Token)),
                "the Dry Run wait finished after the lock was released");
        }
        finally
        {
            waitCancel.Cancel();
            JobWait.StoreBusyObserved = null;
            release.Set();
            await Wait.Bound(holder, "the lock holder released the lock", TimeSpan.FromSeconds(5));
        }

        Assert.True(busySeen >= 1, "the Dry Run wait never found the store busy, so nothing was waited out");
        Assert.True(waited.Succeeded, waited.Refusal?.Message);
        Assert.True(waited.Value!.EvidenceCurrent);
    }

    [Fact]
    public async Task AStoreStillBusyAtTheWaitTimeoutIsTheWaitTimeout()
    {
        var calls = 0;
        // A clock that advances only when read, so the timeout does not depend on how fast a loaded machine runs.
        var outcome = await JobWait.RunStoreWithinAsync<string>(() =>
        {
            calls++;
            throw new SqliteException("database is locked", 5);
        }, "job-1", TimeSpan.FromMilliseconds(700), CancellationToken.None, new SteppedClock(DateTimeOffset.UnixEpoch, readStep: TimeSpan.FromMilliseconds(300)));

        Assert.Equal(3, calls);
        Assert.Equal(RefusalCodes.JobWaitTimeout, outcome.Refusal!.Code);
    }

    [Fact]
    public async Task CancellingTheWaitEndsTheBusyRetry()
    {
        using var cancel = new CancellationTokenSource();
        var calls = 0;
        var outcome = await JobWait.RunStoreWithinAsync<string>(() =>
        {
            if (++calls == 2) cancel.Cancel();
            throw new SqliteException("database is locked", 5);
        }, "job-1", TimeSpan.FromMinutes(5), cancel.Token);

        Assert.Equal(RefusalCodes.JobWaitCancelled, outcome.Refusal!.Code);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void TheStallNoticeSaysHowLongTheRunnerHasBeenUp()
    {
        var now = DateTimeOffset.UtcNow;
        var text = new QueueBlocker(0, null, 4242, RunnerStarted: now.AddSeconds(-95)).Describe(now);

        Assert.Contains("pid 4242, started 95 seconds ago", text);
    }
}
