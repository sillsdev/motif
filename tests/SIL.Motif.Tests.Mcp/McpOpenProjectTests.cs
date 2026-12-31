using SIL.Motif.Host;
using System.IO.Pipelines;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Worker.Store;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Mcp;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class McpOpenProjectTests
{
    [Fact]
    public async Task ExplicitOpenRegistersAnUnknownScratchProjectForProposalAuthoring()
    {
        var root = MachineScope.UniqueScratch("motif-mcp-open-");
        var workerRoot = Path.Combine(root, "worker");
        var projectRoot = Path.Combine(root, "scratch-project");
        Directory.CreateDirectory(workerRoot);
        Directory.CreateDirectory(projectRoot);

        try
        {
            var fwDataPath = CreateBlankProject(projectRoot);
            var sourceHash = HashProject(fwDataPath);
            await using var client = await StartClient(workerRoot);

            var tools = await client.ListToolsAsync();
            Assert.Contains(tools, tool => tool.Name == "motif_open");

            var initiallyKnown = await client.CallToolAsync("motif_list_projects", new Dictionary<string, object?>());
            Assert.True(initiallyKnown.IsError != true, ErrorText(initiallyKnown));
            Assert.Equal(0, initiallyKnown.StructuredContent!.Value.GetProperty("result").GetArrayLength());

            var ordinaryCall = await client.CallToolAsync("motif_proposals", new Dictionary<string, object?>
            {
                ["project"] = fwDataPath,
            });
            Assert.True(ordinaryCall.IsError);
            Assert.Equal("project.unknown", ordinaryCall.StructuredContent!.Value.GetProperty("code").GetString());

            var missingProjectPath = Path.Combine(root, "missing.fwdata");
            var missing = await client.CallToolAsync("motif_open", new Dictionary<string, object?>
            {
                ["path"] = missingProjectPath,
            });
            Assert.True(missing.IsError);
            Assert.Equal("project.not-found", missing.StructuredContent!.Value.GetProperty("code").GetString());

            var stillEmpty = await client.CallToolAsync("motif_list_projects", new Dictionary<string, object?>());
            Assert.True(stillEmpty.IsError != true, ErrorText(stillEmpty));
            Assert.Equal(0, stillEmpty.StructuredContent!.Value.GetProperty("result").GetArrayLength());

            var withProjectSelector = await client.CallToolAsync("motif_open", new Dictionary<string, object?>
            {
                ["path"] = fwDataPath,
                ["project"] = fwDataPath,
            });
            Assert.True(withProjectSelector.IsError);
            Assert.Equal("tool.unknown-argument",
                withProjectSelector.StructuredContent!.Value.GetProperty("code").GetString());

            var opened = await client.CallToolAsync("motif_open", new Dictionary<string, object?>
            {
                ["path"] = fwDataPath,
            });
            Assert.True(opened.IsError != true, ErrorText(opened));
            Assert.Equal(0, opened.StructuredContent!.Value.GetProperty("result")
                .GetProperty("lexicalEntryCount").GetInt32());

            var stillUnregistered = await client.CallToolAsync("motif_list_projects", new Dictionary<string, object?>());
            Assert.Equal(0, stillUnregistered.StructuredContent!.Value.GetProperty("result").GetArrayLength());
            Assert.False(File.Exists(Path.Combine(workerRoot, "motif.db")));

            // A write verb registers the project; capture does so through this same recorder call.
            var fullPath = Path.GetFullPath(fwDataPath);
            Assert.Null(KnownProjectRecorder.TryRecord(workerRoot,
                new ProjectLocator(fullPath, Path.GetFileNameWithoutExtension(fullPath))));

            var registered = await client.CallToolAsync("motif_list_projects", new Dictionary<string, object?>());
            Assert.True(registered.IsError != true, ErrorText(registered));
            Assert.Equal(1, registered.StructuredContent!.Value.GetProperty("result").GetArrayLength());
            Assert.Equal(Path.GetFullPath(fwDataPath), registered.StructuredContent!.Value.GetProperty("result")[0]
                .GetProperty("fullFwDataPath").GetString());
            Assert.Equal("fra", registered.StructuredContent.Value.GetProperty("result")[0]
                .GetProperty("projectTag").GetString());

            var reopened = await client.CallToolAsync("motif_open", new Dictionary<string, object?>
            {
                ["path"] = fwDataPath,
            });
            Assert.True(reopened.IsError != true, ErrorText(reopened));
            var stillOneKnownProject = await client.CallToolAsync("motif_list_projects", new Dictionary<string, object?>());
            Assert.True(stillOneKnownProject.IsError != true, ErrorText(stillOneKnownProject));
            Assert.Equal(1, stillOneKnownProject.StructuredContent!.Value.GetProperty("result").GetArrayLength());

            var started = await client.CallToolAsync("motif_start_proposal", new Dictionary<string, object?>
            {
                ["project"] = fwDataPath,
                ["draft"] = "opened-scratch-project",
                ["label"] = "Start a Proposal in the opened project",
                ["rationale"] = "The project was explicitly opened in this MCP session.",
            });
            Assert.True(started.IsError != true, ErrorText(started));
            Assert.Equal("opened-scratch-project", started.StructuredContent!.Value.GetProperty("result")
                .GetProperty("draftName").GetString());
            Assert.Equal(sourceHash, HashProject(fwDataPath));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task OpenDeletesAnOlderStoresSavedResultsOnlyForTheBooleanTrue()
    {
        var root = MachineScope.UniqueScratch("motif-mcp-upgrade-");
        var workerRoot = Path.Combine(root, "worker");
        var projectRoot = Path.Combine(root, "scratch-project");
        Directory.CreateDirectory(workerRoot);
        Directory.CreateDirectory(projectRoot);

        try
        {
            var fwDataPath = CreateBlankProject(projectRoot);
            var store = OlderStoreWithOneJob(fwDataPath);
            await using var client = await StartClient(workerRoot);
            Task<CallToolResult> Open(params (string Name, object Value)[] extra) => client.CallToolAsync("motif_open",
                extra.ToDictionary(item => item.Name, item => (object?)item.Value)
                    .Append(new("path", fwDataPath)).ToDictionary());
            static string? Code(CallToolResult result) => result.StructuredContent!.Value.GetProperty("code").GetString();

            var absent = await Open();
            Assert.True(absent.IsError);
            Assert.Equal(RefusalCodes.StoreUpgradeDeletesResults, Code(absent));

            var text = await Open(("delete_saved_results", "true"));
            Assert.True(text.IsError);
            Assert.Equal("tool.invalid-argument", Code(text));
            Assert.Equal(MotifSchema.CurrentSchema - 1, StoreVersion(store));

            var consented = await Open(("delete_saved_results", true));
            Assert.True(consented.IsError != true, ErrorText(consented));
            Assert.Equal(MotifSchema.CurrentSchema, StoreVersion(store));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    // A current store marked one schema older, holding one saved job an upgrade would delete.
    private static string OlderStoreWithOneJob(string fwDataPath)
    {
        var store = Path.ChangeExtension(fwDataPath, ".motif.db");
        using var database = ProjectMotifDatabase.Open(fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, LineageId, CreatedUtc, UpdatedUtc) " +
            "VALUES ('j1', 'k', 'trial', 'done', 'l1', '2020', '2020'); " +
            "INSERT INTO JobPayloads (JobId, InputJson) VALUES ('j1', '{}'); " +
            $"PRAGMA user_version = {MotifSchema.CurrentSchema - 1};";
        command.ExecuteNonQuery();
        return store;
    }

    private static long StoreVersion(string store)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = store, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return (long)command.ExecuteScalar()!;
    }

    private static string CreateBlankProject(string projectRoot)
    {
        using var cache = NewLangProjFixture.CreateCache(projectRoot);
        new FwDataProjectLoader().SavePrivate(cache);
        return cache.ProjectId.Path;
    }

    /// <summary>An in-process MCP server over pipes, given the environment a spawned server would get.</summary>
    private sealed class OpenedClient(McpClient client, CancellationTokenSource stop, Task server) : IAsyncDisposable
    {
        public Task<IList<McpClientTool>> ListToolsAsync() => client.ListToolsAsync().AsTask();

        public Task<CallToolResult> CallToolAsync(string name, Dictionary<string, object?> arguments) =>
            client.CallToolAsync(name, arguments).AsTask();

        public async ValueTask DisposeAsync()
        {
            await client.DisposeAsync();
            stop.Cancel();
            try { await server.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException) { }
            stop.Dispose();
        }
    }

    private static async Task<OpenedClient> StartClient(string workerRoot, string? shortTimeoutPath = null)
    {
        var environment = new Dictionary<string, string?>
        {
            [MotifSettings.WorkerRoot] = workerRoot,
        };
        var toServer = new Pipe();
        var fromServer = new Pipe();
        var stop = new CancellationTokenSource();
        var options = new McpLaunchOptions(Environment: environment);
        Task server;
        using (shortTimeoutPath is null ? null : TestPoints.ShortBusyTimeout.Set(shortTimeoutPath))
            server = Task.Run(() => MotifMcpServer.RunAsync(options, toServer.Reader.AsStream(),
                fromServer.Writer.AsStream(), TextWriter.Null, stop.Token));
        var connecting = McpClient.CreateAsync(
            new StreamClientTransport(toServer.Writer.AsStream(), fromServer.Reader.AsStream()));
        if (await Task.WhenAny(connecting, server) == server) await server;
        return new OpenedClient(await connecting, stop, server);
    }

    private static string ErrorText(CallToolResult result) => string.Join(Environment.NewLine,
        result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    private static string HashProject(string path) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
}
