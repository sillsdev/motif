using System.Text.Json.Nodes;
using SIL.Motif.Host;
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

    private async Task<JsonNode> CliWithEnvironment(string project, IReadOnlyDictionary<string, string?> environment, params string[] arguments)
    {
        var start = CliProcess.CreateStartInfo(Path.Combine(_root, "worker"), null, false,
            ["selection", "regression", .. arguments, "--project", project, "--json"]);
        start.Environment.Remove(CallLog.AgentVariable);
        start.Environment.Remove(CallLog.LaneVariable);
        foreach (var (name, value) in environment)
            if (value is null) start.Environment.Remove(name); else start.Environment[name] = value;
        var result = await CliProcess.RunAsync(start);
        var text = result.Output.Length > 0 ? result.Output : result.Error;
        Assert.True(text.Length > 0, result.Error);
        return JsonNode.Parse(text)!;
    }

    [Fact]
    public async Task TheCliRecordsALaneWhenTheEnvironmentNamesOneAndAPersonOtherwise()
    {
        var none = new Dictionary<string, string?>();
        var person = await CliWithEnvironment(_cliProject, none, "add", "alfa", "--reason", "by hand", "--by", "ana");
        Assert.Equal(("person", "ana"), (person["source"]!.GetValue<string>(), person["by"]!.GetValue<string>()));

        var agent = await CliWithEnvironment(_cliProject, new Dictionary<string, string?> { [CallLog.AgentVariable] = "swh-agent", [CallLog.LaneVariable] = "swh" },
            "add", "beta", "--reason", "agent run");
        Assert.Equal(("lane", "swh-agent"), (agent["source"]!.GetValue<string>(), agent["by"]!.GetValue<string>()));

        var lane = await CliWithEnvironment(_cliProject, new Dictionary<string, string?> { [CallLog.LaneVariable] = "tam" },
            "add", "gamma", "--reason", "lane run");
        Assert.Equal(("lane", "tam"), (lane["source"]!.GetValue<string>(), lane["by"]!.GetValue<string>()));

        var named = await CliWithEnvironment(_cliProject, new Dictionary<string, string?> { [CallLog.LaneVariable] = "tam" },
            "add", "delta", "--reason", "explicit name", "--by", "me");
        Assert.Equal(("lane", "me"), (named["source"]!.GetValue<string>(), named["by"]!.GetValue<string>()));

        var autonomous = await CliWithEnvironment(_cliProject, none, "add", "epsilon", "--reason", "unattended", "--autonomous");
        Assert.Equal("lane", autonomous["source"]!.GetValue<string>());

        var history = await CliWithEnvironment(_cliProject, none, "show", "--history");
        Assert.Equal(["person ana", "lane swh-agent", "lane tam", "lane me", "lane " + Environment.UserName],
            history["history"]!.AsArray().Select(row => row!["kind"] + " " + row["editedBy"]).ToArray());
    }

    [Fact]
    public async Task AMissingReasonIsTheSayWhyRefusalNotAUsageError()
    {
        foreach (var verb in new[] { "add", "set-aside", "remove" })
        {
            var refused = await CliWithEnvironment(_cliProject, new Dictionary<string, string?>(), verb, "alfa");
            Assert.Contains("Say why", refused.ToJsonString(), StringComparison.Ordinal);
            Assert.DoesNotContain("Usage", refused.ToJsonString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AReasonOrNameWithANewlineIsRefusedOverTheCliAndMcp()
    {
        var cli = await CliWithEnvironment(_cliProject, new Dictionary<string, string?>(), "add", "alfa", "--reason", "one\nforged line");
        Assert.Contains("one line", cli.ToJsonString(), StringComparison.Ordinal);

        var tool = AgentTools.All.Single(t => t.Name == "motif_selection_regression_add");
        var context = new ServerContext(_mcpProject, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(_root, null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null);
        var refused = await tool.Run(context, new ToolArgs(
            new JsonObject { ["words"] = new JsonArray("alfa"), ["reason"] = "fine", ["by"] = "me\nforged" }, tool.ArgumentNames), CancellationToken.None);
        Assert.Equal("selection.invalid", refused.Refusal!.Code);
        Assert.Contains("one line", refused.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheHistoryIsTheSameDocumentOverTheCliAndMcp()
    {
        var steps = new (string Verb, string[] CliArguments, JsonObject McpArguments)[]
        {
            ("add", ["add", "kitabu", "mtoto", "--reason", "kept"],
                new JsonObject { ["words"] = new JsonArray("kitabu", "mtoto"), ["reason"] = "kept" }),
            ("set-aside", ["set-aside", "kitabu", "--reason", "rare"],
                new JsonObject { ["words"] = new JsonArray("kitabu"), ["reason"] = "rare" }),
            ("restore", ["restore", "kitabu"], new JsonObject { ["words"] = new JsonArray("kitabu") }),
            ("remove", ["remove", "mtoto", "--reason", "typo"],
                new JsonObject { ["words"] = new JsonArray("mtoto"), ["reason"] = "typo" }),
        };
        foreach (var (verb, cliArguments, mcpArguments) in steps)
        {
            await Cli(_cliProject, cliArguments);
            await Mcp(verb, mcpArguments);
        }

        var cliAll = await Cli(_cliProject, "show", "--history");
        var mcpAll = await Mcp("show", new JsonObject { ["history"] = true });
        Assert.True(JsonNode.DeepEquals(WithoutTimes(cliAll), WithoutTimes(mcpAll)), cliAll.ToJsonString());
        Assert.Equal(["add kitabu", "add mtoto", "set-aside kitabu", "restore kitabu", "remove mtoto"],
            cliAll["history"]!.AsArray().Select(row => row!["operation"] + " " + row["word"]).ToArray());
        Assert.Equal("typo", cliAll["history"]!.AsArray()[^1]!["reason"]!.GetValue<string>());

        var cliOne = await Cli(_cliProject, "show", "--history", "mtoto");
        var mcpOne = await Mcp("show", new JsonObject { ["history"] = true, ["word"] = "mtoto" });
        Assert.True(JsonNode.DeepEquals(WithoutTimes(cliOne), WithoutTimes(mcpOne)));
        Assert.Equal(2, cliOne["history"]!.AsArray().Count);

        var without = await Cli(_cliProject, "show");
        Assert.Null(without["history"]);
    }

    private async Task<JsonNode> CliPlain(string project, params string[] arguments)
    {
        var result = await CliProcess.RunAsync(Path.Combine(_root, "worker"), null, false,
            ["selection", "regression", .. arguments, "--project", project, "--autonomous", "--by", "swh", "--json"]);
        var text = result.Output.Length > 0 ? result.Output : result.Error;
        Assert.True(text.Length > 0, result.FailureDetails);
        return JsonNode.Parse(text)!;
    }

    private async Task<ToolOutcome> McpOutcome(string tool, JsonObject arguments)
    {
        var found = AgentTools.All.Single(t => t.Name == tool);
        var context = new ServerContext(_mcpProject, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(_root, null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null);
        arguments["by"] = "swh";
        return await found.Run(context, new ToolArgs(arguments, found.ArgumentNames), CancellationToken.None);
    }

    [Fact]
    public async Task TheWordLimitIsShownSetAndEnforcedIdenticallyOverTheCliAndMcp()
    {
        var cliSet = await CliPlain(_cliProject, "limit", "--set", "2", "--reason", "small");
        var mcpSet = await McpOutcome("motif_selection_regression_limit", new JsonObject { ["set"] = 2, ["reason"] = "small" });
        Assert.Null(mcpSet.Refusal);
        Assert.True(JsonNode.DeepEquals(WithoutTimes(cliSet), WithoutTimes(mcpSet.Value!["result"] ?? mcpSet.Value!)), cliSet.ToJsonString());
        Assert.Equal(2, cliSet["limit"]!.GetValue<int>());

        await CliPlain(_cliProject, "add", "a", "b", "--reason", "kept");
        await McpOutcome("motif_selection_regression_add", new JsonObject { ["words"] = new JsonArray("a", "b"), ["reason"] = "kept" });

        var cliOver = await CliPlain(_cliProject, "add", "c", "--reason", "more");
        var mcpOver = await McpOutcome("motif_selection_regression_add", new JsonObject { ["words"] = new JsonArray("c"), ["reason"] = "more" });
        Assert.Equal("selection.regression-over-limit", mcpOver.Refusal!.Code);
        Assert.Contains("selection.regression-over-limit", cliOver.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains(mcpOver.Refusal.Message[..60], cliOver.ToJsonString(), StringComparison.Ordinal);

        var cliSetAside = await CliPlain(_cliProject, "add", "c", "--reason", "more", "--set-aside", "a");
        var mcpSetAside = await McpOutcome("motif_selection_regression_add",
            new JsonObject { ["words"] = new JsonArray("c"), ["reason"] = "more", ["set_aside"] = new JsonArray("a") });
        Assert.Null(mcpSetAside.Refusal);
        Assert.True(JsonNode.DeepEquals(WithoutTimes(cliSetAside), WithoutTimes(mcpSetAside.Value!["result"] ?? mcpSetAside.Value!)), cliSetAside.ToJsonString());
        Assert.Equal("a", cliSetAside["setAside"]![0]!.GetValue<string>());
    }
}
