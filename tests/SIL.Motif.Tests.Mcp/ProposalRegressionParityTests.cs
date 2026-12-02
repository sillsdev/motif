using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Mcp;
using SIL.Motif.Worker.Store;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

public sealed class ProposalRegressionParityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-proposal-regression-parity", Guid.NewGuid().ToString("N"));
    private readonly string _cliProject;
    private readonly string _mcpProject;
    private readonly string _proposalId;

    public ProposalRegressionParityTests()
    {
        Directory.CreateDirectory(_root);
        _cliProject = Path.Combine(_root, "cli.fwdata");
        _mcpProject = Path.Combine(_root, "mcp.fwdata");
        File.WriteAllText(_cliProject, "marker");
        File.WriteAllText(_mcpProject, "marker");
        var proposalId = CanonicalId.Mint();
        _proposalId = proposalId.Value;
        var json = "{\"contractVersions\":{\"analysis\":\"1.0\"},\"proposalId\":\"" + _proposalId +
            "\",\"requires\":[],\"operations\":[{\"operationId\":\"" + CanonicalId.Mint().Value +
            "\",\"kind\":\"analysis/decisionEvidence/record\",\"target\":\"" + CanonicalId.Mint().Value +
            "\",\"after\":{},\"provenance\":[{\"type\":\"decisionEvidence\",\"tier\":\"undecided\"," +
            "\"sources\":[],\"detail\":{\"violatedRule\":\"class prefix\"}}]}]}";
        var proposal = ProposalJsonParser.Parse(json);
        foreach (var project in new[] { _cliProject, _mcpProject })
        {
            var outcome = ProjectStoreCommand.Run(project, "1.0", (database, _) =>
            {
                new ProposalRepository(database).SaveRevision(new ProposalRevisionRecord(
                    proposalId, IntentDigest.Compute(proposal), json, "proposed", null, null, null));
                return CommandOutcome<string>.Success("seeded");
            });
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private async Task<JsonNode> Cli(string id, params string[] arguments)
    {
        var result = await CliProcess.RunAsync(Path.Combine(_root, "worker"), null, false,
            ["proposal", "regression", id, .. arguments, "--project", _cliProject, "--by", "swh", "--json"]);
        var text = result.Output.Length > 0 ? result.Output : result.Error;
        Assert.True(text.Length > 0, result.FailureDetails);
        return JsonNode.Parse(text)!;
    }

    private async Task<(JsonNode? Value, string? Refusal)> Mcp(JsonObject arguments)
    {
        var tool = AgentTools.All.Single(t => t.Name == "motif_proposal_regression");
        var context = new ServerContext(_mcpProject, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(_root, null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null);
        arguments["by"] = "swh";
        var result = await tool.Run(context, new ToolArgs(arguments, tool.ArgumentNames), CancellationToken.None);
        return (result.Value?["result"] ?? result.Value, result.Refusal?.Code);
    }

    private static JsonNode WithoutTimes(JsonNode node)
    {
        var copy = node.DeepClone();
        void Strip(JsonNode? value)
        {
            if (value is JsonObject obj)
            {
                foreach (var name in obj.Select(pair => pair.Key).Where(key => key.EndsWith("Utc", StringComparison.Ordinal)).ToArray())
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
    public async Task EveryEditReturnsTheSameDocumentOverTheCliAndMcp()
    {
        var steps = new (string[] Cli, JsonObject Mcp)[]
        {
            (["--add", "kitabu,café", "--reason", "kept"],
                new JsonObject { ["add"] = new JsonArray("kitabu", "café"), ["reason"] = "kept" }),
            (["--set-aside", "rare", "--remove", "typo", "--reason", "retired"],
                new JsonObject { ["set_aside"] = new JsonArray("rare"), ["remove"] = new JsonArray("typo"), ["reason"] = "retired" }),
            (["--measure", "paka"], new JsonObject { ["measure"] = new JsonArray("paka") }),
            (["--drop", "kitabu"], new JsonObject { ["drop"] = new JsonArray("kitabu") }),
        };
        foreach (var (cliArguments, mcpArguments) in steps)
        {
            mcpArguments["proposal_id"] = _proposalId;
            var cli = await Cli(_proposalId, cliArguments);
            var (mcp, refusal) = await Mcp(mcpArguments);
            Assert.Null(refusal);
            Assert.True(JsonNode.DeepEquals(WithoutTimes(cli), WithoutTimes(mcp!)), cli.ToJsonString());
        }
    }

    [Fact]
    public async Task ARefusedEditIsTheSameRefusalOverTheCliAndMcp()
    {
        var cli = await Cli(_proposalId, "--add", "kitabu");
        Assert.Contains("selection.invalid", cli.ToJsonString(), StringComparison.Ordinal);
        var (_, refusal) = await Mcp(new JsonObject { ["proposal_id"] = _proposalId, ["add"] = new JsonArray("kitabu") });
        Assert.Equal("selection.invalid", refusal);
    }

    [Theory]
    [InlineData("--raise-limit", "9")]
    [InlineData("--set-aside", "a")]
    public async Task ApplyAllPendingRefusesTheWordLimitFlags(string flag, string value)
    {
        var result = await CliProcess.RunAsync(Path.Combine(_root, "worker"), null, false,
            ["apply", "--all-pending", flag, value, "--project", _cliProject, "--json"]);
        var text = result.Output + result.Error;
        Assert.Contains("apply --proposal", text, StringComparison.Ordinal);
        Assert.Contains("--all-pending", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheToolIsAWriteThatDoesNotApply()
    {
        var tool = AgentTools.All.Single(t => t.Name == "motif_proposal_regression");
        Assert.False(tool.ReadOnly);
        Assert.Equal(AgentClass.Draft, CommandCatalog.All.Single(c => c.Name == "proposal regression").Agent);
    }
}
