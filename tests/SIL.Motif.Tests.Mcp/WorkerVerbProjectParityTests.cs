using System.Text.Json.Nodes;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Host;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>The verbs that read a captured FieldWorks project answer the same through the CLI and through MCP.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class WorkerVerbProjectParityTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.Scratch("motif-worker-project-parity", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private CliProcessResult Cli(params string[] arguments) => CliInProcess.Run(_root, null, false, [.. arguments, "--json"]);

    [Fact]
    public async Task QuerySubjectsAnswerAsTheCliDoesForEveryShape()
    {
        using var project = new WalkthroughProject(pristine, _root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project.FwDataPath), _root).Succeeded);
        var first = SeededProject.FirstForm;

        SameAnswer(Cli("query", "entries", "--project", project.FwDataPath, "--where", "form is " + first, "--select", "+senses,+forms,+msas"),
            await Mcp(project, new JsonObject { ["from"] = "entries", ["where"] = "form is " + first, ["select"] = "+senses,+forms,+msas" }));
        SameAnswer(Cli("query", "senses", "--project", project.FwDataPath, "--group", "gloss", "--limit", "5"),
            await Mcp(project, new JsonObject { ["from"] = "senses", ["group"] = "gloss", ["limit"] = 5 }));
        SameAnswer(Cli("query", "objects", "--project", project.FwDataPath, "--where", "class is no_such_class"),
            await Mcp(project, new JsonObject { ["from"] = "objects", ["where"] = "class is no_such_class" }));
    }

    [Fact]
    public async Task FormsTransduceAnswersAsTheCliDoes()
    {
        using var project = new WalkthroughProject(pristine, _root);
        SameAnswer(Cli("forms", "transduce", "--project", project.FwDataPath, "--from", "xx-none", "--to", "yy-none", "--converter", "Any-Latin"),
            await Mcp(project, "motif_forms_transduce", new JsonObject { ["from"] = "xx-none", ["to"] = "yy-none", ["converter"] = "Any-Latin" }));
    }

    private static void SameAnswer(CliProcessResult cli, ToolOutcome mcp) => WorkerVerbParityTests.SameAnswer(cli, mcp);

    private Task<ToolOutcome> Mcp(WalkthroughProject project, JsonObject args) => Mcp(project, "motif_query", args);

    private Task<ToolOutcome> Mcp(WalkthroughProject project, string tool, JsonObject args) =>
        WorkerVerbParityTests.Mcp(_root, project.FwDataPath, tool, args);
}
