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
    private static void Apply(string path, string draft)
    {
        var root = Path.GetDirectoryName(path)!;
        Assert.True(DraftRationale.Write(path, "1.0", draft, "MCP disposition test.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, "1.0", draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dried = InCommandJobs.DryRun(new EnqueueDryRunRequest(path, "1.0", finalized.Value!.ProposalId),
            new InCommandRun(Path.Combine(root, "managed"), null), CancellationToken.None);
        Assert.True(dried.Succeeded, dried.Refusal?.Message);
        var applied = ProposalCommands.Apply(new ApplyRequest(path, "1.0", finalized.Value!.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    [Fact]
    public async Task AnAgentReadsAWordTypesDispositionAndThePageFromTheSavedProject()
    {
        string path;
        using (var cache = pristine.NewScratch()) path = cache.ProjectId.Path;
        using var privateRoot = PrivateManagedRoot.Use(Path.GetDirectoryName(path)!);
        KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), path, "disposition-tools");
        var profile = new ToolProfile("dispositions", null, null, "concise", [], AllTools: true);
        var context = new ServerContext(path, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), null)),
            new ActivityLog(), profile, TextWriter.Null);
        var tools = MotifMcpServer.Expose(profile);
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, "1.0", "d1", "dispositions"), TestActors.Person).Succeeded);
        Assert.True(WordTypeDispositionCommands.Record(new DisposeWordFormsRequest(path, "1.0", ["okay", "etc"], "other-language",
            "borrowed", RecordedBy: "ana", DraftName: "d1"), TestActors.Person).Succeeded);
        Apply(path, "d1");

        var shown = await Call(context, tools, "motif_disposition_show", path, ("form", "okay"));
        var result = shown.StructuredContent!.Value.GetProperty("result");
        Assert.Equal("other-language", result.GetProperty("current").GetProperty("category").GetString());
        Assert.Equal("person", result.GetProperty("current").GetProperty("recordedBy").GetString());
        Assert.Equal("word-wide", result.GetProperty("scope").GetString());

        var listed = await Call(context, tools, "motif_disposition_list", path, ("category", "other-language"));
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
        File.WriteAllLines(file, new[] { "form\tcategory\tevidence", "okay\tother-language\tquoted", "etc\tabbreviation\tshort form" });

        var dryRun = await CallWith(context, tools, "motif_wordform_dispose_from_file", path,
            new() { ["file_path"] = file, ["dry_run"] = true });
        Assert.False(dryRun.StructuredContent!.Value.GetProperty("result").GetProperty("written").GetBoolean());
        Assert.True(dryRun.StructuredContent!.Value.GetProperty("result").GetProperty("dryRun").GetBoolean());

        var afterDry = await Call(context, tools, "motif_disposition_list", path);
        Assert.Equal(0, afterDry.StructuredContent!.Value.GetProperty("result").GetProperty("total").GetInt32());

        var absent = await Call(context, tools, "motif_wordform_dispose_from_file", path,
            ("file_path", Path.Combine(Path.GetDirectoryName(path)!, "absent.tsv")), ("draft_name", "d1"));
        Assert.True(absent.IsError);
        var directory = await Call(context, tools, "motif_wordform_dispose_from_file", path,
            ("file_path", Path.GetDirectoryName(path)!), ("draft_name", "d1"));
        Assert.True(directory.IsError);

        Assert.True(ProposalCommands.New(new NewDraftRequest(path, "1.0", "d1", "dispositions"), TestActors.Mcp).Succeeded);
        var written = await CallWith(context, tools, "motif_wordform_dispose_from_file", path,
            new() { ["file_path"] = file, ["draft_name"] = "d1" });
        Assert.True(written.StructuredContent!.Value.GetProperty("result").GetProperty("written").GetBoolean());
        Apply(path, "d1");
        var shown = await Call(context, tools, "motif_disposition_show", path, ("form", "okay"));
        Assert.Equal("Motif assistant", shown.StructuredContent!.Value.GetProperty("result").GetProperty("current").GetProperty("recordedBy").GetString());

        var missing = await Call(context, tools, "motif_wordform_dispose", path, ("category", "other-language"), ("draft_name", "d2"));
        Assert.True(missing.IsError);
        var emptyEvidence = await CallWith(context, tools, "motif_wordform_dispose", path,
            new() { ["forms"] = new[] { "zzz" }, ["category"] = "non-word", ["evidence"] = "", ["draft_name"] = "d2" });
        Assert.True(emptyEvidence.IsError);

        Assert.True(ProposalCommands.New(new NewDraftRequest(path, "1.0", "d2", "withdraw"), TestActors.Mcp).Succeeded);
        var cleared = await CallWith(context, tools, "motif_wordform_undispose", path,
            new() { ["forms"] = new[] { "okay" }, ["reason"] = "wrong", ["draft_name"] = "d2" });
        Assert.NotEqual(true, cleared.IsError);
        Apply(path, "d2");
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
