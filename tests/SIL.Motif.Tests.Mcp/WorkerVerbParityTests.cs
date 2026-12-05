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
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-worker-parity", Guid.NewGuid().ToString("N"));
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

    internal static ServerContext Context(string root, string project) => new(project, MotifProductVersion.CurrentText,
        IsolatedRunner.None(root, FakeParser.ExecutablePath), new ActivityLog(), ToolProfile.Builtin, TextWriter.Null, FakeParser.ExecutablePath);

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
    public async Task QueryPairsAnswersAsTheCliDoes()
    {
        var corpus = Write("words.tsv", Words);
        var cli = Cli("query", "pairs", "--corpus", corpus, "--differ", "suffix", "--limit", "5");
        Assert.True(cli.ExitCode == 0, cli.FailureDetails);
        SameAnswer(cli, await Mcp(_root, _project, "motif_query_pairs",
            new JsonObject { ["corpus"] = corpus, ["differ"] = "suffix", ["limit"] = 5 }));
    }

    [Fact]
    public async Task QueryCorpusFormsAnswersAsTheCliDoesForAWhereAndForAnInlineDocument()
    {
        var corpus = Write("words.tsv", Words);
        var where = Cli("query", "--corpus", corpus, "forms", "--where", "tokens > 2", "--limit", "3");
        Assert.True(where.ExitCode == 0, where.FailureDetails);
        SameAnswer(where, await Mcp(_root, _project, "motif_query_corpus_forms",
            new JsonObject { ["corpus"] = corpus, ["where"] = "tokens > 2", ["limit"] = 3 }));

        const string document = "{\"version\":\"motif.query.v2\",\"from\":\"forms\",\"where\":{\"field\":\"tokens\",\"op\":\"gt\",\"value\":2}}";
        var file = Write("query.json", document);
        var byFile = Cli("query", "--corpus", corpus, "forms", "--query-json", file);
        SameAnswer(byFile, await Mcp(_root, _project, "motif_query_corpus_forms",
            new JsonObject { ["corpus"] = corpus, ["query_json"] = JsonNode.Parse(document) }));
    }

    [Theory]
    [InlineData("nonsense = x", "form, tokens, parse.state")]
    [InlineData("vs.nonsense not same", "form, tokens, parse.state")]
    public async Task QueryCorpusFormsRefusesAnUnknownWhereColumnListingTheColumnsAsTheCliDoes(string expression, string listed)
    {
        var corpus = Write("words.tsv", Words);
        var cli = Cli("query", "--corpus", corpus, "forms", "--where", expression);
        Assert.NotEqual(0, cli.ExitCode);
        Assert.Contains(listed, cli.Error);
        SameAnswer(cli, await Mcp(_root, _project, "motif_query_corpus_forms", new JsonObject { ["corpus"] = corpus, ["where"] = expression }));
    }

    [Fact]
    public async Task QueryCorpusFormsNamesTheStateAndTheFileFlagsAsArguments()
    {
        var tool = AgentTools.All.Single(candidate => candidate.Name == "motif_query_corpus_forms");
        Assert.Superset(new HashSet<string> { "at", "vs", "out", "write_words", "force", "twin" },
            tool.ArgumentNames.ToHashSet());
        var corpus = Write("words.tsv", Words);
        var cli = Cli("query", "--corpus", corpus, "forms", "--project", _project, "--at", "draft:no-such-draft");
        SameAnswer(cli, await Mcp(_root, _project, "motif_query_corpus_forms",
            new JsonObject { ["corpus"] = corpus, ["at"] = "draft:no-such-draft" }));
    }

    [Fact]
    public async Task QueryCorpusFormsWritesTheWordsFileAsTheCliDoes()
    {
        var corpus = Write("words.tsv", Words);
        var cliOut = Path.Combine(_root, "cli-words.txt");
        var mcpOut = Path.Combine(_root, "mcp-words.txt");
        var cli = Cli("query", "--corpus", corpus, "forms", "--where", "tokens > 2", "--write-words", cliOut, "--with-counts");
        Assert.True(cli.ExitCode == 0, cli.FailureDetails);
        var mcp = await Mcp(_root, _project, "motif_query_corpus_forms", new JsonObject
            { ["corpus"] = corpus, ["where"] = "tokens > 2", ["write_words"] = mcpOut, ["with_counts"] = true });
        Assert.Null(mcp.Refusal);
        Assert.Equal(File.ReadAllText(cliOut), File.ReadAllText(mcpOut));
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
    public async Task QueryCorpusFormsRefusesAnExistingWordsFileUnlessForcedAsTheCliDoes()
    {
        var corpus = Write("words.tsv", Words);
        var existing = Write("existing-words.txt", "keep");
        var cli = Cli("query", "--corpus", corpus, "forms", "--where", "tokens > 2", "--write-words", existing);
        Assert.NotEqual(0, cli.ExitCode);
        SameAnswer(cli, await Mcp(_root, _project, "motif_query_corpus_forms",
            new JsonObject { ["corpus"] = corpus, ["where"] = "tokens > 2", ["write_words"] = existing }));
        Assert.Equal("keep", File.ReadAllText(existing));
        var forced = await Mcp(_root, _project, "motif_query_corpus_forms",
            new JsonObject { ["corpus"] = corpus, ["where"] = "tokens > 2", ["write_words"] = existing, ["force"] = true });
        Assert.Null(forced.Refusal);
        Assert.NotEqual("keep", File.ReadAllText(existing));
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
