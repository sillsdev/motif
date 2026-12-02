using System.Text.Json;
using ModelContextProtocol.Protocol;
using SIL.Motif.Commands;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class AnalysesWordToolTests(PristineProjectFixture pristine)
{
    private static async Task<JsonElement> Result(ServerContext context, IReadOnlyList<ExposedTool> tools, string path, string? word)
    {
        var args = new Dictionary<string, JsonElement> { ["project"] = JsonSerializer.SerializeToElement(path) };
        if (word is not null) args["word"] = JsonSerializer.SerializeToElement(word);
        var call = await MotifMcpServer.CallAsync(context, tools, "motif_analyses", args, CancellationToken.None);
        Assert.True(call.IsError != true, call.StructuredContent?.GetRawText() ?? string.Join(" ", call.Content.OfType<TextContentBlock>().Select(c => c.Text)));
        return call.StructuredContent!.Value.GetProperty("result");
    }

    private static string[] Forms(JsonElement result) =>
        result.GetProperty("wordForms").EnumerateArray().Select(form => form.GetProperty("form").GetString()!).ToArray();

    [Fact]
    public async Task TheAnalysesToolFiltersByWordAndAnUnknownWordIsEmpty()
    {
        var path = TwoManualAnalysesProject.Create(pristine);
        using var privateRoot = PrivateManagedRoot.Use(Path.GetDirectoryName(path)!);
        KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), path, "analyses-word");
        var profile = new ToolProfile("analyses-word", null, null, "concise", [], AllTools: true);
        var context = new ServerContext(path, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), null)),
            new ActivityLog(), profile, TextWriter.Null);
        var tools = MotifMcpServer.Expose(profile);

        Assert.Equal([SeededProject.AnalysedWordForm, TwoManualAnalysesProject.OtherWordForm],
            Forms(await Result(context, tools, path, null)).Order());
        Assert.Equal([SeededProject.AnalysedWordForm], Forms(await Result(context, tools, path, SeededProject.AnalysedWordForm)));
        Assert.Equal([TwoManualAnalysesProject.OtherWordForm], Forms(await Result(context, tools, path, TwoManualAnalysesProject.OtherWordForm)));
        Assert.Empty(Forms(await Result(context, tools, path, "absent-exact-form")));

        var blank = await MotifMcpServer.CallAsync(context, tools, "motif_analyses", new Dictionary<string, JsonElement>
        {
            ["project"] = JsonSerializer.SerializeToElement(path), ["word"] = JsonSerializer.SerializeToElement(" "),
        }, CancellationToken.None);
        Assert.True(blank.IsError);
        Assert.Contains("analyses.empty-word", blank.StructuredContent!.Value.GetRawText(), StringComparison.Ordinal);
    }
}
