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
        // The store's own short test timeout stands in for the 15 s one; the lock outlasts it.
        var hold = TimeSpan.FromSeconds(3);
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
                Thread.Sleep(hold);
            });
            held.Task.GetAwaiter().GetResult();
        });
        await holder!;
        Environment.SetEnvironmentVariable("MOTIF_TEST_SQLITE_SHORT_TIMEOUT_FOR", null);

        Assert.True(waited.Succeeded, waited.Refusal?.Message);
        Assert.True(waited.Value!.EvidenceCurrent);
    }

    [Fact]
    public async Task AStoreStillBusyAtTheWaitTimeoutIsTheWaitTimeout()
    {
        var calls = 0;
        var outcome = await JobWait.RunStoreWithinAsync<string>(() =>
        {
            calls++;
            throw new SqliteException("database is locked", 5);
        }, "job-1", TimeSpan.FromMilliseconds(700));

        Assert.True(calls > 1);
        Assert.Equal(RefusalCodes.JobWaitTimeout, outcome.Refusal!.Code);
    }

    [Fact]
    public void TheStallNoticeSaysHowLongTheRunnerHasBeenUp()
    {
        var now = DateTimeOffset.UtcNow;
        var text = new QueueBlocker(0, null, 4242, RunnerStarted: now.AddSeconds(-95)).Describe(now);

        Assert.Contains("pid 4242, started 95 seconds ago", text);
    }
}
