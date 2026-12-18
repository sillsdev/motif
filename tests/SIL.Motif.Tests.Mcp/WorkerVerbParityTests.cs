using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>
/// For each verb opened to workers, the CLI's <c>--json</c> answer equals the MCP tool's answer for the same input, and a
/// refusal carries the same code and message on both.
/// </summary>
public sealed class WorkerVerbParityTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("motif-worker-parity", Guid.NewGuid().ToString("N"));
    private readonly string _project;

    public WorkerVerbParityTests()
    {
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "ledger.fwdata");
        File.WriteAllText(_project, "placeholder");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    internal static ServerContext Context(string root, string project) => new ServerContext(project, MotifProductVersion.CurrentText,
        IsolatedRunner.None(root, FakeParser.ExecutablePath), new ActivityLog(), ToolProfile.Builtin, TextWriter.Null, FakeParser.ExecutablePath)
        .ForActor(TestActors.Mcp);

    internal static async Task<ToolOutcome> Mcp(string root, string project, string tool, JsonObject args)
    {
        var found = AgentTools.All.Single(candidate => candidate.Name == tool);
        return await found.Run(Context(root, project), new ToolArgs(args, found.ArgumentNames), CancellationToken.None);
    }

    internal static void SameAnswer(CliProcessResult cli, ToolOutcome mcp)
    {
        if (cli.ExitCode == 0)
        {
            Assert.Null(mcp.Refusal);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(cli.Output), mcp.Value), cli.Output + "\n!=\n" + mcp.Value);
            return;
        }
        var failure = ProjectionJson.Deserialize<FailureEnvelope>(cli.Error)!;
        Assert.NotNull(mcp.Refusal);
        Assert.Equal(failure.Code, mcp.Refusal!.Code);
        Assert.Equal(failure.Message, mcp.Refusal.Message);
    }

    private CliProcessResult Cli(params string[] arguments) => CliInProcess.Run(Path.Combine(_root, "worker"), null, false, [.. arguments, "--json"]);

    private string Write(string name, string text)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, text);
        return path;
    }

    private const string Words = "walk\t5\nwalked\t3\nwalking\t2\ntalk\t4\ntalked\t1\ntalking\t1\nwalks\t1\n";

    [Fact]
    public async Task QueryWordsPairsAnswersAsTheCliDoes()
    {
        var corpus = Write("words.tsv", Words);
        var cli = Cli("query", "words", "--in", "file:" + corpus, "--pair", "suffix", "--limit", "5");
        Assert.True(cli.ExitCode == 0, cli.FailureDetails);
        SameAnswer(cli, await Mcp(_root, _project, "motif_query",
            new JsonObject { ["from"] = "words", ["in"] = "file:" + corpus, ["pair"] = "suffix", ["limit"] = 5 }));
    }

    [Fact]
    public async Task GenerateBatchRefusesAnExistingOutFileUnlessForcedAsTheCliDoes()
    {
        var rows = Write("rows.jsonl", "{\"id\":\"r1\",\"entry\":\"missing\"}\n");
        var existing = Write("existing-out.jsonl", "keep");
        var cli = Cli("explain", "--batch", rows, "--out", existing, "--project", _project);
        Assert.NotEqual(0, cli.ExitCode);
        SameAnswer(cli, await Mcp(_root, _project, "motif_explain", new JsonObject { ["batch"] = rows, ["out"] = existing }));
        Assert.Equal("keep", File.ReadAllText(existing));
        Assert.Contains("--force", cli.Error);
        var forced = Cli("explain", "--batch", rows, "--out", existing, "--project", _project, "--force");
        var forcedTool = await Mcp(_root, _project, "motif_explain",
            new JsonObject { ["batch"] = rows, ["out"] = existing, ["force"] = true });
        Assert.DoesNotContain("exists; nothing was written", forced.Error);
        Assert.DoesNotContain("exists; nothing was written", forcedTool.Refusal?.Message ?? "");
    }

    [Fact]
    public async Task HandAnalysisCheckAnswersAsTheCliDoesForAnInlineDocument()
    {
        const string document = "{\"schema\":\"motif.hand-analysis/1\"}";
        var file = Write("hand.json", document);
        var cli = Cli("hand-analysis", "check", "--project", _project, "--input", file);
        SameAnswer(cli, await Mcp(_root, _project, "motif_hand_analysis_check", new JsonObject { ["input"] = JsonNode.Parse(document) }));
    }

    [Fact]
    public async Task GenerateBatchAnswersAsTheCliDoes()
    {
        var rows = Write("rows.jsonl", "{\"id\":\"r1\",\"entry\":\"missing\"}\n");
        var cliOut = Path.Combine(_root, "cli-out.jsonl");
        var cli = Cli("explain", "--batch", rows, "--out", cliOut, "--project", _project, "--timeout-ms", "999999");
        Assert.NotEqual(0, cli.ExitCode);
        SameAnswer(cli, await Mcp(_root, _project, "motif_explain",
            new JsonObject { ["batch"] = rows, ["out"] = cliOut, ["timeout_ms"] = 999999 }));
    }

    [Fact]
    public async Task HypothesisReadsAnswerAsTheCliDoes()
    {
        var added = HypothesisCommands.Add(new AddHypothesisRequest(_project, MotifProductVersion.CurrentText,
            new HypothesisDraft("Stem-final d becomes r before -an.", "environment", "d>r", "none-found", Environment: "_ an",
                Predictions: Enumerable.Range(0, 25).Select(i => $"form{i}").ToList(),
                Questions: [new HypothesisQuestionDraft("Is kadan a word?", "yes")])));
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var id = added.Value!.Hypothesis.HypothesisId;

        SameAnswer(Cli("list", "hypotheses", "--project", _project),
            await Mcp(_root, _project, "motif_list_hypotheses", new JsonObject()));
        SameAnswer(Cli("list", "hypotheses", "--project", _project, "--id", id),
            await Mcp(_root, _project, "motif_list_hypotheses", new JsonObject { ["id"] = id }));
        SameAnswer(Cli("hypothesis", "neighbours", "--project", _project, "--change", "d>r", "--environment", "_ an"),
            await Mcp(_root, _project, "motif_hypothesis_neighbours", new JsonObject { ["change"] = "d>r", ["environment"] = "_ an" }));
        SameAnswer(Cli("hypothesis", "report", "--project", _project, "--kind", "decisions"),
            await Mcp(_root, _project, "motif_hypothesis_report", new JsonObject { ["kind"] = "decisions" }));
    }

    [Fact]
    public async Task ActivityAnswersAsTheCliDoesForALogFile()
    {
        var log = Write("calls-2026-12-02.jsonl",
            "{\"tool\":\"motif_overview\",\"outcome\":\"ok\"}\n{\"tool\":\"motif_query\",\"outcome\":\"error\",\"code\":\"x.y\"}\nnot json\n");
        SameAnswer(Cli("activity", "--log", log), await Mcp(_root, _project, "motif_activity", new JsonObject { ["log"] = log }));
    }

    [Fact]
    public async Task ActivityRefusesAMissingLogAsTheCliDoes()
    {
        var log = Path.Combine(_root, "none");
        SameAnswer(Cli("activity", "--log", log), await Mcp(_root, _project, "motif_activity", new JsonObject { ["log"] = log }));
    }
}
