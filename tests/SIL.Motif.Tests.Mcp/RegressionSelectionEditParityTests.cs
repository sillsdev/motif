using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

public sealed class RegressionSelectionEditParityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-regression-edit-parity", Guid.NewGuid().ToString("N"));
    private readonly string _cliProject;
    private readonly string _mcpProject;

    public RegressionSelectionEditParityTests()
    {
        Directory.CreateDirectory(_root);
        _cliProject = Path.Combine(_root, "cli.fwdata");
        _mcpProject = Path.Combine(_root, "mcp.fwdata");
        File.WriteAllText(_cliProject, "marker");
        File.WriteAllText(_mcpProject, "marker");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static readonly string[] Verbs = ["add", "set-aside", "restore", "remove"];

    private async Task<JsonNode> Cli(string project, params string[] arguments)
    {
        var result = await CliProcess.RunAsync(Path.Combine(_root, "worker"), null, false,
            ["selection", "regression", .. arguments, "--project", project, "--autonomous", .. (arguments[0] == "show" ? [] : new[] { "--by", "swh" }), "--json"]);
        var text = result.Output.Length > 0 ? result.Output : result.Error;
        Assert.True(text.Length > 0, result.FailureDetails);
        return JsonNode.Parse(text)!;
    }

    private async Task<JsonNode> Mcp(string verb, JsonObject arguments)
    {
        var tool = AgentTools.All.Single(t => t.Name == "motif_selection_regression_" + verb.Replace('-', '_'));
        var context = new ServerContext(_mcpProject, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(_root, null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null);
        if (verb != "show") arguments["by"] = "swh";
        var result = await tool.Run(context, new ToolArgs(arguments, tool.ArgumentNames), CancellationToken.None);
        Assert.Null(result.Refusal);
        return result.Value!["result"] ?? result.Value!;
    }

    private static JsonNode WithoutTimes(JsonNode node)
    {
        var copy = node.DeepClone();
        void Strip(JsonNode? value)
        {
            if (value is JsonObject obj)
            {
                foreach (var name in obj.Select(pair => pair.Key).Where(key => key.EndsWith("Utc", StringComparison.Ordinal) || key == "utc").ToArray())
                    obj.Remove(name);
                foreach (var child in obj.Select(pair => pair.Value).ToArray()) Strip(child);
            }
            else if (value is JsonArray array)
                foreach (var child in array) Strip(child);
        }
        Strip(copy);
        return copy;
    }

    [Fact]
    public async Task EveryEditReturnsTheSameDocumentOverTheCliAndMcpAndLeavesTheSameSet()
    {
        var steps = new (string Verb, string[] CliArguments, JsonObject McpArguments)[]
        {
            ("add", ["add", "kitabu", "café", "--reason", "kept"],
                new JsonObject { ["words"] = new JsonArray("kitabu", "café"), ["reason"] = "kept" }),
            ("add", ["add", "kitabu", "mtoto", "--reason", "again"],
                new JsonObject { ["words"] = new JsonArray("kitabu", "mtoto"), ["reason"] = "again" }),
            ("set-aside", ["set-aside", "kitabu", "--reason", "rare"],
                new JsonObject { ["words"] = new JsonArray("kitabu"), ["reason"] = "rare" }),
            ("restore", ["restore", "kitabu"], new JsonObject { ["words"] = new JsonArray("kitabu") }),
            ("remove", ["remove", "mtoto", "--reason", "typo"],
                new JsonObject { ["words"] = new JsonArray("mtoto"), ["reason"] = "typo" }),
        };
        foreach (var (verb, cliArguments, mcpArguments) in steps)
        {
            var cli = await Cli(_cliProject, cliArguments);
            Assert.True(JsonNode.DeepEquals(WithoutTimes(cli), WithoutTimes(await Mcp(verb, mcpArguments))), verb + ": " + cli.ToJsonString());
            Assert.Equal(verb, cli["action"]!.GetValue<string>());
        }
        var shownByCli = await Cli(_cliProject, "show");
        var shown = await Mcp("show", []);
        Assert.True(JsonNode.DeepEquals(WithoutTimes(shownByCli), WithoutTimes(shown)));
        Assert.Equal(2, shownByCli["words"]!.AsArray().Count);
    }

    [Fact]
    public async Task ARefusedEditIsTheSameRefusalOverTheCliAndMcp()
    {
        await Cli(_cliProject, "add", "kitabu", "--reason", "kept");
        var cli = await Cli(_cliProject, "restore", "kitabu");
        Assert.Contains("selection.regression-word-state", cli.ToJsonString(), StringComparison.Ordinal);

        var tool = AgentTools.All.Single(t => t.Name == "motif_selection_regression_add");
        var context = new ServerContext(_mcpProject, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(_root, null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null);
        await tool.Run(context, new ToolArgs(new JsonObject { ["words"] = new JsonArray("kitabu"), ["reason"] = "kept" }, tool.ArgumentNames), CancellationToken.None);
        var restore = AgentTools.All.Single(t => t.Name == "motif_selection_regression_restore");
        var refused = await restore.Run(context, new ToolArgs(new JsonObject { ["words"] = new JsonArray("kitabu") }, restore.ArgumentNames), CancellationToken.None);
        Assert.Equal("selection.regression-word-state", refused.Refusal!.Code);
    }

    [Fact]
    public void TheFourToolsAreListedAreWritesAndNeverSayApply()
    {
        var all = new ToolProfile("all", null, null, "concise", [], AllTools: true);
        var exposed = MotifMcpServer.Expose(all).Select(tool => tool.Name).ToHashSet();
        foreach (var verb in Verbs)
        {
            var tool = AgentTools.All.Single(t => t.Name == "motif_selection_regression_" + verb.Replace('-', '_'));
            Assert.DoesNotContain("apply", tool.Description, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("Use only when", tool.Description[(tool.Description.IndexOf(". ", StringComparison.Ordinal) + 2)..], StringComparison.Ordinal);
            Assert.Contains(tool.Name, exposed);
            Assert.False(tool.ReadOnly);
        }
        Assert.Equal(AgentClass.Draft, CommandCatalog.All.Single(c => c.Name == "selection regression add").Agent);
    }
}
