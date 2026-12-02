using System.Text.Json.Nodes;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>The verbs that read a captured FieldWorks project answer the same through the CLI and through MCP.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class WorkerVerbProjectParityTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-worker-project-parity", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private CliProcessResult Cli(params string[] arguments) => CliInProcess.Run(_root, null, false, [.. arguments, "--json"]);

    [Fact]
    public async Task LexiconFindAnswersAsTheCliDoesForEveryFilterShape()
    {
        using var project = new WalkthroughProject(pristine, _root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project.FwDataPath), _root).Succeeded);
        var first = SeededProject.FirstForm;

        SameAnswer(Cli("lexicon", "find", "--project", project.FwDataPath, "--exact", first, "--detail"),
            await Mcp(project, new JsonObject { ["exact"] = first, ["detail"] = true }));
        SameAnswer(Cli("lexicon", "find", "--project", project.FwDataPath, "--form-regex", "^" + System.Text.RegularExpressions.Regex.Escape(first) + "$",
                "--id-format", "guid"),
            await Mcp(project, new JsonObject { ["form_regex"] = "^" + System.Text.RegularExpressions.Regex.Escape(first) + "$", ["id_format"] = "guid" }));
        SameAnswer(Cli("lexicon", "find", "--project", project.FwDataPath, "--suffix", first[^1..], "--limit", "5", "--class-restricted", "false"),
            await Mcp(project, new JsonObject { ["suffix"] = first[^1..], ["limit"] = 5, ["class_restricted"] = false }));
        SameAnswer(Cli("lexicon", "find", "--project", project.FwDataPath, "--class", "no such class"),
            await Mcp(project, new JsonObject { ["class"] = "no such class" }));
    }

    [Fact]
    public async Task LexiconFindBatchAnswersEveryItemAsTheCliBatchDoes()
    {
        using var project = new WalkthroughProject(pristine, _root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project.FwDataPath), _root).Succeeded);
        var items = new[]
        {
            "{\"exact\":\"" + SeededProject.FirstForm + "\"}",
            "{\"form-regex\":\"(\"}",
            "{\"suffix\":\"zzzz\",\"limit\":5}",
            "{\"nonsense\":\"a\"}",
            "{\"form_regex\":\"a\"}",
        };
        var file = Path.Combine(_root, "queries.jsonl");
        File.WriteAllText(file, string.Join('\n', items) + "\n");
        var cli = CliInProcess.Run(_root, null, false, "lexicon", "find", "--project", project.FwDataPath, "--batch", file);
        Assert.True(cli.ExitCode == 0, cli.FailureDetails);
        var expected = cli.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonNode.Parse(line)!).ToArray();

        var mcp = await Mcp(project, new JsonObject
        {
            ["batch"] = new JsonArray(
                new JsonObject { ["exact"] = SeededProject.FirstForm },
                new JsonObject { ["form-regex"] = "(" },
                new JsonObject { ["suffix"] = "zzzz", ["limit"] = 5 },
                new JsonObject { ["nonsense"] = "a" },
                new JsonObject { ["form_regex"] = "a" }),
        });
        Assert.Null(mcp.Refusal);
        var actual = mcp.Value!.AsArray();
        Assert.Equal(expected.Length, actual.Count);
        Assert.True(JsonNode.DeepEquals(expected[0], actual[0]), expected[0] + "\n!=\n" + actual[0]);
        Assert.True(JsonNode.DeepEquals(expected[1], actual[1]), expected[1] + "\n!=\n" + actual[1]);
        Assert.True(JsonNode.DeepEquals(expected[2], actual[2]), expected[2] + "\n!=\n" + actual[2]);
        Assert.True(JsonNode.DeepEquals(expected[3], actual[3]), expected[3] + "\n!=\n" + actual[3]);
        Assert.Contains("unknown filter", expected[4]["refusal"]!["message"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(expected[4], actual[4]), expected[4] + "\n!=\n" + actual[4]);
    }

    [Fact]
    public async Task LexiconFindBatchRefusesAnArgumentOutsideTheItems()
    {
        using var project = new WalkthroughProject(pristine, _root);
        var found = AgentTools.All.Single(candidate => candidate.Name == "motif_lexicon_find");
        var args = new JsonObject { ["batch"] = new JsonArray(new JsonObject()), ["exact"] = "a" };
        var thrown = await Assert.ThrowsAsync<ToolArgumentException>(() =>
            found.Run(WorkerVerbParityTests.Context(_root, project.FwDataPath), new ToolArgs(args, found.ArgumentNames), CancellationToken.None));
        Assert.Equal("tool.invalid-argument", thrown.Code);
    }

    [Fact]
    public async Task FormsTransduceAnswersAsTheCliDoes()
    {
        using var project = new WalkthroughProject(pristine, _root);
        SameAnswer(Cli("forms", "transduce", "--project", project.FwDataPath, "--from", "xx-none", "--to", "yy-none", "--converter", "Any-Latin"),
            await Mcp(project, "motif_forms_transduce", new JsonObject { ["from"] = "xx-none", ["to"] = "yy-none", ["converter"] = "Any-Latin" }));
    }

    private static void SameAnswer(CliProcessResult cli, ToolOutcome mcp) => WorkerVerbParityTests.SameAnswer(cli, mcp);

    private Task<ToolOutcome> Mcp(WalkthroughProject project, JsonObject args) => Mcp(project, "motif_lexicon_find", args);

    private Task<ToolOutcome> Mcp(WalkthroughProject project, string tool, JsonObject args) =>
        WorkerVerbParityTests.Mcp(_root, project.FwDataPath, tool, args);
}
