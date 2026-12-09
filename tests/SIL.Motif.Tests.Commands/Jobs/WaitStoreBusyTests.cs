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

namespace SIL.Motif.Tests.Jobs;

/// <summary>A runner that holds the store's write lock past the busy timeout must not end a Dry Run wait.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class WaitStoreBusyTests(PristineProjectFixture pristine)
{
    private static string Version => MotifProductVersion.CurrentText;

    [Fact]
    public async Task DryRunResultReadOutlastsAWriteLockHeldPastTheBusyTimeout()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, Version, "busy", "busy")).Succeeded);
        var composed = ProposalCommands.ComposeBatch(new ComposeBatchRequest(path, Version, "busy",
            """{"intents":[{"verb":"compose-author-phoneme","intent":{"name":"zz","representations":["zz"]}}]}"""));
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        DraftRationale.Author(path, "busy", "busy", "One verb made this.");
        var finalized = ProposalCommands.Finalize(new FinalizeRequest(path, Version, "busy"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var project = new ProjectLocator(Path.GetFullPath(path), Path.GetFileNameWithoutExtension(path));
        var databasePath = ProjectDatabaseCatalog.DatabasePathFor(project);

        Task? holder = null;
        // The store's own short test timeout stands in for the 15 s one; the lock lasts until a busy retry is seen.
        var release = new ManualResetEventSlim();
        var busySeen = 0;
        JobWait.StoreBusyObserved = () => { Interlocked.Increment(ref busySeen); release.Set(); };
        var waited = DryRunJobRunner.Run(path, Version, finalized.Value!.ProposalId, beforeWait: () =>
        {
            Environment.SetEnvironmentVariable("MOTIF_TEST_SQLITE_SHORT_TIMEOUT_FOR", databasePath);
            SqliteConnection.ClearAllPools();
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            holder = Task.Run(() =>
            {
                using var connection = new SqliteConnection("Data Source=" + databasePath + ";Pooling=False");
                connection.Open();
                using var begin = connection.CreateCommand();
                begin.CommandText = "BEGIN IMMEDIATE";
                begin.ExecuteNonQuery();
                held.SetResult();
                Assert.True(release.Wait(TimeSpan.FromMinutes(2)));
            });
            held.Task.GetAwaiter().GetResult();
        });
        JobWait.StoreBusyObserved = null;
        await holder!;
        Environment.SetEnvironmentVariable("MOTIF_TEST_SQLITE_SHORT_TIMEOUT_FOR", null);

        Assert.True(busySeen >= 1);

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
        }, "job-1", TimeSpan.FromMilliseconds(700), CancellationToken.None, new SteppingClock(TimeSpan.FromMilliseconds(300)));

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

    private sealed class SteppingClock(TimeSpan step) : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            var now = _ticks;
            _ticks += step.Ticks;
            return now;
        }
    }
}
