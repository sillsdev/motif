using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

public sealed class RegressionSelectionParityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-regression-parity", Guid.NewGuid().ToString("N"));
    private readonly string _project;

    public RegressionSelectionParityTests()
    {
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "project.fwdata");
        File.WriteAllText(_project, "marker");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private void Seed()
    {
        var outcome = ProjectStoreCommand.Run(_project, "1.0", (database, _) =>
        {
            var repository = new RegressionSelectionRepository(database);
            repository.Create(50);
            repository.Add(new("kitabu", "Active", "person", "ana", "2026-01-02T00:00:00Z", "kept", null, null, [], null));
            repository.Add(new("café", "Dormant", "lane", "swh", "2026-01-03T00:00:00Z", "kept", "2026-02-01T00:00:00Z", "rare", [], null));
            return CommandOutcome<string>.Success("ok");
        });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
    }

    private async Task<JsonNode> Cli(params string[] more)
    {
        var result = await CliProcess.RunAsync(Path.Combine(_root, "worker"), null, false,
            ["selection", "regression", "show", "--project", _project, .. more, "--json"]);
        Assert.True(result.ExitCode == 0, result.FailureDetails);
        return JsonNode.Parse(result.Output)!;
    }

    private async Task<JsonNode> Mcp(params (string Name, JsonNode Value)[] more)
    {
        var tool = AgentTools.All.Single(t => t.Name == "motif_selection_regression_show");
        var context = new ServerContext(_project, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(_root, null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null);
        var args = new JsonObject();
        foreach (var (name, value) in more) args[name] = value;
        var result = await tool.Run(context, new ToolArgs(args, tool.ArgumentNames), CancellationToken.None);
        Assert.Null(result.Refusal);
        return result.Value!["result"] ?? result.Value!;
    }

    [Fact]
    public async Task CliAndMcpReturnTheSameDocument()
    {
        Seed();
        var cli = await Cli();
        Assert.Equal(2, cli["words"]!.AsArray().Count);
        Assert.True(JsonNode.DeepEquals(cli, await Mcp()));
        Assert.True(JsonNode.DeepEquals(await Cli("--state", "dormant"), await Mcp(("state", JsonValue.Create("dormant")))));
    }

    [Fact]
    public async Task CliAndMcpAgreeOnTheObjectsOfEachWord()
    {
        Seed();
        var cli = await Cli("--objects");
        Assert.NotNull(cli["unavailableKinds"]);
        Assert.NotNull(cli["words"]![0]!["grammarObjects"]);
        Assert.True(JsonNode.DeepEquals(cli, await Mcp(("objects", JsonValue.Create(true)))));
    }

    [Fact]
    public async Task CliAndMcpAgreeOnAProjectWithNoRegressionSelection()
    {
        var cli = await Cli();
        Assert.False(cli["exists"]!.GetValue<bool>());
        Assert.True(JsonNode.DeepEquals(cli, await Mcp()));
    }

    [Fact]
    public void TheToolIsListedAndItsDescriptionNeverSaysApply()
    {
        var tool = AgentTools.All.Single(t => t.Name == "motif_selection_regression_show");
        Assert.DoesNotContain("apply", tool.Description, StringComparison.OrdinalIgnoreCase);
        var all = new ToolProfile("all", null, null, "concise", [], AllTools: true);
        Assert.Contains(MotifMcpServer.Expose(all), exposed => exposed.Name == tool.Name);
    }
}
