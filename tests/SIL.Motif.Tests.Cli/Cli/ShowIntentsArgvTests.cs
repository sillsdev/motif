using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ShowIntentsArgvTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-show-intents-argv-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    private (string Project, string Id) Finalized()
    {
        Directory.CreateDirectory(_root);
        var project = pristine.CopyProjectFile();
        var version = MotifProductVersion.CurrentText;
        Assert.True(ProposalCommands.New(new NewDraftRequest(project, version, "d", "d")).Succeeded);
        var composed = ProposalCommands.ComposeBatch(new ComposeBatchRequest(project, version, "d", """
            {"intents":[
              {"verb":"compose-author-phoneme","as":"ph","intent":{"name":"zz","representations":["zq"]}},
              {"verb":"compose-author-natural-class","intent":{"name":"back","abbreviation":"B","members":["@ph:phonemes"]}}
            ]}
            """), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        DraftRationale.Author(project, "d", "d", "Two verbs made these.");
        return (project, ProposalCommands.Finalize(new FinalizeRequest(project, version, "d")).Value!.ProposalId);
    }

    private static void Matches(string golden, string actual)
    {
        var repositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
        var path = Path.Combine(repositoryRoot, "tests", "SIL.Motif.Tests.Cli", "Golden", golden);
        if (Environment.GetEnvironmentVariable("MOTIF_UPDATE_GOLDEN") == "1") File.WriteAllText(path, actual);
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), actual.ReplaceLineEndings("\n"));
    }

    private static void Outline(JsonElement element, string path, List<string> lines)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject()) Outline(property.Value, path + "/" + property.Name, lines);
        else lines.Add(path + " " + element.ValueKind);
    }

    [Fact]
    public async Task SelectIntentsWithOutAnswersTheHeaderAndAReceiptAndWritesTheFile()
    {
        var (project, id) = Finalized();
        var file = Path.Combine(_root, "intents.json");

        var result = await CliProcess.RunAsync(_root, null, false, ["show", "--project", project, id, "--select", "intents", "--out", file]);

        Assert.True(result.ExitCode == 0, result.Error);
        using var document = JsonDocument.Parse(result.Output);
        var shape = new List<string>();
        Outline(document.RootElement, "", shape);
        Matches("show-intents-out.shape.txt", string.Join('\n', shape));
        Assert.Equal(file, document.RootElement.GetProperty("out").GetProperty("path").GetString());
        Assert.Equal(2, document.RootElement.GetProperty("out").GetProperty("rows").GetInt32());
        Assert.Equal("json", document.RootElement.GetProperty("out").GetProperty("format").GetString());
        Assert.StartsWith("sha256:", document.RootElement.GetProperty("out").GetProperty("sha256").GetString());
        Matches("show-intents.json", File.ReadAllText(file));
    }

    [Fact]
    public async Task SelectIntentsWithNoOutPrintsTheFileItself()
    {
        var (project, id) = Finalized();

        var result = await CliProcess.RunAsync(_root, null, false, ["show", "--project", project, id, "--select", "intents"]);

        Assert.True(result.ExitCode == 0, result.Error);
        Matches("show-intents.json", result.Output);
    }

    [Theory]
    [InlineData("--select", "rows")]
    [InlineData("--limit", "5")]
    [InlineData("--cursor", "1")]
    public async Task ASelectOrOutThatCannotBeHonouredIsAnInvalidArgumentRefusal(string flag, string value)
    {
        var (project, id) = Finalized();

        string[] extra = flag is "--limit" or "--cursor" ? ["--select", "intents", flag, value] : [flag, value];
        var result = await CliProcess.RunAsync(_root, null, false, ["show", "--project", project, id, .. extra, "--json"]);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), result.ExitCode);
        Assert.Contains("proposal.select-invalid", result.Output + result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABareOutIsRefusedAndWritesNoFile()
    {
        var (project, id) = Finalized();

        var result = await CliProcess.RunAsync(_root, null, false, ["show", "--project", project, id, "--select", "intents", "--out", "--json"]);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), result.ExitCode);
        Assert.False(File.Exists(Path.Combine(_root, "true")));
    }

    [Theory]
    [InlineData("--limit", "5")]
    [InlineData("--cursor", "1")]
    public async Task OutWithAPagingFlagIsRefusedAndWritesNoFile(string flag, string value)
    {
        var (project, id) = Finalized();
        var file = Path.Combine(_root, "ops.json");

        var result = await CliProcess.RunAsync(_root, null, false, ["show", "--project", project, id, "--out", file, flag, value, "--json"]);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), result.ExitCode);
        Assert.Contains("--limit or --cursor", result.Output + result.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task OutWithoutSelectWritesTheOperationsAndAnswersTheHeaderAndAReceipt()
    {
        var (project, id) = Finalized();
        var file = Path.Combine(_root, "ops.json");

        var result = await CliProcess.RunAsync(_root, null, false, ["show", "--project", project, id, "--out", file]);

        Assert.True(result.ExitCode == 0, result.Error);
        using var reply = JsonDocument.Parse(result.Output);
        Assert.Equal(file, reply.RootElement.GetProperty("out").GetProperty("path").GetString());
        using var written = JsonDocument.Parse(File.ReadAllText(file));
        Assert.Equal(written.RootElement.GetProperty("operationTotal").GetInt32(), reply.RootElement.GetProperty("out").GetProperty("rows").GetInt32());
        Assert.True(written.RootElement.GetProperty("operations").GetArrayLength() > 0);
    }
}
