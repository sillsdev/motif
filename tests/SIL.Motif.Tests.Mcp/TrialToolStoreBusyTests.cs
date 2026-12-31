using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Mcp;

/// <summary>A runner still holding the store's write lock when a Trial ends must not fail the MCP tool's report read.</summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class TrialToolStoreBusyTests(PristineProjectFixture pristine)
{
    [Fact]
    public async Task TheTrialToolReadsItsReportAfterAWriteLockHeldPastTheBusyTimeout()
    {
        using var projectFiles = new WalkthroughProject(pristine);
        var parserPath = FakeParser.CopyRecordingInvocations(Path.Combine(projectFiles.ManagedRoot, "parser"));
        Assert.True(BaselineCaptureCommand.Capture(
            new BaselineCaptureRequest(projectFiles.FwDataPath), projectFiles.ManagedRoot).Succeeded);
        const string draftName = "mcp-busy";
        var created = ProposalCommands.New(new(projectFiles.FwDataPath, MotifProductVersion.CurrentText,
            draftName, "A Trial the MCP tool reads while the runner holds the store."), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(projectFiles.FwDataPath,
            MotifProductVersion.CurrentText, draftName,
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(projectFiles.Seed.FirstSenseId).Value,
            "en", "measured gloss"), TestActors.Person).Succeeded);
        var queued = TrialWorkflow.Enqueue(new EnqueueTrialRequest(projectFiles.FwDataPath,
            MotifProductVersion.CurrentText, created.Value!.ProposalId, Words: [SeededProject.FirstForm]),
            projectFiles.ManagedRoot, parserPath, CancellationToken.None);
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        var project = new ProjectLocator(Path.GetFullPath(projectFiles.FwDataPath),
            Path.GetFileNameWithoutExtension(projectFiles.FwDataPath));
        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        var databasePath = ProjectDatabaseCatalog.DatabasePathFor(project);
        var context = new ServerContext(projectFiles.FwDataPath, MotifProductVersion.CurrentText,
            new NoRunnerLauncher(new JobRunnerLaunchOptions(projectFiles.ManagedRoot, parserPath)), new ActivityLog(),
            ToolProfile.Builtin, TextWriter.Null, parserPath).ForActor(TestActors.Mcp);
        var entry = AgentTools.All.Single(item => item.Name == "motif_trial");
        var args = new JsonObject
        {
            ["proposal"] = created.Value.ProposalId, ["job"] = queued.Value!.Job.JobId,
        };
        var early = await entry.Run(context, new ToolArgs(args.DeepClone().AsObject(), entry.ArgumentNames),
            CancellationToken.None);
        Assert.Null(early.Refusal);
        Assert.Equal("queued", early.Value!["status"]!.GetValue<string>());
        Assert.Contains("Call motif_trial again", early.Next);
        Assert.Contains("motif jobs show", early.Next);

        using (var database = ProjectMotifDatabase.Open(projectFiles.FwDataPath))
        {
            var baselines = new BaselineRepository(database);
            using var lanes = new ProjectLaneRegistry(key => baselines.GetCurrent(key)!.Token);
            using var invoker = new PanGlossInvoker(parserPath);
            var loop = ProjectJobHandlers.CreateLoop(database, baselines, workspaceKey, project,
                new RunnerOptions { Root = Path.Combine(projectFiles.ManagedRoot, "runner"), ParserPath = parserPath },
                invoker, "mcp-busy-runner", lanes);
            await Wait.Bound(loop.RunUntilIdleAsync(CancellationToken.None), "the runner to finish the queued Trial",
                TimeSpan.FromSeconds(120));
        }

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
        await Wait.Bound(held.Task, "the SQLite write lock to be taken", TimeSpan.FromSeconds(60));
        try
        {
            var outcome = await entry.Run(context, new ToolArgs(args, entry.ArgumentNames), CancellationToken.None);

            Assert.True(busySeen >= 1, "the tool's report read never met the held write lock");
            Assert.Null(outcome.Refusal);
        }
        finally
        {
            release.Set();
            await holder;
        }
    }
}
