using System.Text.Json;
using ModelContextProtocol.Protocol;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class DispositionToolTests(PristineProjectFixture pristine)
{
    [Fact]
    public async Task AnAgentReadsAWordTypesDispositionAndThePageButCannotWriteOne()
    {
        string path;
        using (var cache = pristine.NewScratch()) path = cache.ProjectId.Path;
        using var privateRoot = PrivateManagedRoot.Use(Path.GetDirectoryName(path)!);
        KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), path, "disposition-tools");
        var profile = new ToolProfile("dispositions", null, null, "concise", [], AllTools: true);
        var context = new ServerContext(path, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), null)),
            new ActivityLog(), profile, TextWriter.Null);
        var tools = MotifMcpServer.Expose(profile);
        Assert.True(WordTypeDispositionCommands.Record(new DisposeWordFormsRequest(path, "1.0", ["Nairobi", "Mombasa"], "name",
            "towns", RecordedBy: "ana")).Succeeded);

        var shown = await Call(context, tools, "motif_disposition_show", path, ("form", "Nairobi"));
        var result = shown.StructuredContent!.Value.GetProperty("result");
        Assert.Equal("name", result.GetProperty("current").GetProperty("category").GetString());
        Assert.Equal("ana", result.GetProperty("current").GetProperty("recordedBy").GetString());
        Assert.Equal("word-wide", result.GetProperty("scope").GetString());

        var listed = await Call(context, tools, "motif_disposition_list", path, ("category", "name"));
        var page = listed.StructuredContent!.Value.GetProperty("result");
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        Assert.Equal(2, page.GetProperty("items").GetArrayLength());

    }

    [Fact]
    public async Task AnAgentDisposesFromAFileWithADryRunUndisposesAndMissingEvidenceRefuses()
    {
        string path;
        using (var cache = pristine.NewScratch()) path = cache.ProjectId.Path;
        using var privateRoot = PrivateManagedRoot.Use(Path.GetDirectoryName(path)!);
        KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), path, "disposition-writes");
        var profile = new ToolProfile("dispositions", null, null, "concise", [], AllTools: true);
        var context = new ServerContext(path, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), null)),
            new ActivityLog(), profile, TextWriter.Null);
        var tools = MotifMcpServer.Expose(profile);
        Assert.All(new[] { "motif_wordform_dispose", "motif_wordform_dispose_from_file", "motif_wordform_undispose" },
            name => Assert.Contains(tools, tool => tool.Name == name));
        var file = Path.Combine(Path.GetDirectoryName(path)!, "agent.tsv");
        File.WriteAllLines(file, new[] { "form\tcategory\tevidence", "Nairobi\tname\ta town", "Kisumu\tloan\tborrowed" });

        var dryRun = await CallWith(context, tools, "motif_wordform_dispose_from_file", path,
            new() { ["file_path"] = file, ["dry_run"] = true });
        Assert.False(dryRun.StructuredContent!.Value.GetProperty("result").GetProperty("written").GetBoolean());
        Assert.True(dryRun.StructuredContent!.Value.GetProperty("result").GetProperty("dryRun").GetBoolean());

        var afterDry = await Call(context, tools, "motif_disposition_list", path);
        Assert.Equal(0, afterDry.StructuredContent!.Value.GetProperty("result").GetProperty("total").GetInt32());

        var absent = await Call(context, tools, "motif_wordform_dispose_from_file", path,
            ("file_path", Path.Combine(Path.GetDirectoryName(path)!, "absent.tsv")));
        Assert.True(absent.IsError);
        var directory = await Call(context, tools, "motif_wordform_dispose_from_file", path,
            ("file_path", Path.GetDirectoryName(path)!));
        Assert.True(directory.IsError);

        var written = await Call(context, tools, "motif_wordform_dispose_from_file", path, ("file_path", file));
        Assert.True(written.StructuredContent!.Value.GetProperty("result").GetProperty("written").GetBoolean());
        var shown = await Call(context, tools, "motif_disposition_show", path, ("form", "Nairobi"));
        Assert.Equal("Motif assistant", shown.StructuredContent!.Value.GetProperty("result").GetProperty("current").GetProperty("recordedBy").GetString());

        var missing = await Call(context, tools, "motif_wordform_dispose", path, ("category", "name"));
        Assert.True(missing.IsError);
        var emptyEvidence = await CallWith(context, tools, "motif_wordform_dispose", path,
            new() { ["forms"] = new[] { "Mombasa" }, ["category"] = "name", ["evidence"] = "" });
        Assert.True(emptyEvidence.IsError);

        var cleared = await CallWith(context, tools, "motif_wordform_undispose", path,
            new() { ["forms"] = new[] { "Nairobi" }, ["reason"] = "wrong" });
        Assert.NotEqual(true, cleared.IsError);
        var listed = await Call(context, tools, "motif_disposition_list", path);
        Assert.Equal(1, listed.StructuredContent!.Value.GetProperty("result").GetProperty("total").GetInt32());
    }

    [Fact]
    public void NoDispositionToolTakesARecorderBecauseAnMcpAgentIsAlwaysTheAssistant()
    {
        foreach (var name in new[] { "motif_wordform_dispose", "motif_wordform_dispose_from_file", "motif_wordform_undispose" })
            Assert.DoesNotContain("recorded_by", AgentTools.All.Single(tool => tool.Name == name).InputSchema["properties"]!.AsObject().Select(p => p.Key));
    }

    private static async Task<CallToolResult> CallWith(ServerContext context, IReadOnlyList<ExposedTool> tools, string tool,
        string project, Dictionary<string, object> values)
    {
        var args = new Dictionary<string, JsonElement> { ["project"] = JsonSerializer.SerializeToElement(project) };
        foreach (var (name, value) in values) args[name] = JsonSerializer.SerializeToElement(value);
        return await MotifMcpServer.CallAsync(context, tools, tool, args, CancellationToken.None);
    }

    private static async Task<CallToolResult> Call(ServerContext context, IReadOnlyList<ExposedTool> tools, string tool,
        string project, params (string Name, string Value)[] more)
    {
        var args = new Dictionary<string, JsonElement> { ["project"] = JsonSerializer.SerializeToElement(project) };
        foreach (var (name, value) in more) args[name] = JsonSerializer.SerializeToElement(value);
        return await MotifMcpServer.CallAsync(context, tools, tool, args, CancellationToken.None);
    }
}
