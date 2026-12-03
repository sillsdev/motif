using System.Text.Json;
using ModelContextProtocol.Protocol;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>A tool that opens a project whose writing system LibLCM cannot load reports a setup problem.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class WritingSystemMissingToolTests(PristineProjectFixture pristine)
{
    private const string SeamVariable = "MOTIF_TEST_FAIL_WRITING_SYSTEM_FOR";

    /// <summary>A path as it appears inside raw JSON text: Windows backslashes are escaped there.</summary>
    private static string JsonPath(string path) => JsonEncodedText.Encode(path).ToString();

    [Fact]
    public async Task ACaptureOfAProjectWithAMissingWritingSystemIsASetupProblemNotDamage()
    {
        var copy = pristine.CopyProjectFile();
        var path = Path.Combine(Path.GetDirectoryName(copy)!, "Wsfail" + Guid.NewGuid().ToString("N") + ".fwdata");
        File.Move(copy, path);
        using var privateRoot = PrivateManagedRoot.Use(Path.GetDirectoryName(path)!);
        KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), path, "wsfail");
        var context = new ServerContext(path, "1.0", new NoRunnerLauncher(
            new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), null)), new ActivityLog(), ToolProfile.Load("full"),
            TextWriter.Null);

        CallToolResult result;
        Environment.SetEnvironmentVariable(SeamVariable, Path.GetFileName(path));
        try
        {
            result = await MotifMcpServer.CallAsync(context, MotifMcpServer.Expose(ToolProfile.Load("full")),
                "motif_capture_baseline", new Dictionary<string, JsonElement> { ["project"] = JsonSerializer.SerializeToElement(path) }, CancellationToken.None);
        }
        finally { Environment.SetEnvironmentVariable(SeamVariable, null); }

        Assert.True(result.IsError);
        var structured = result.StructuredContent!.Value;
        Assert.Equal("project.writing-system-missing", structured.GetProperty("code").GetString());
        var text = structured.GetRawText();
        Assert.Contains("setup problem", structured.GetProperty("next").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("damaged", structured.GetProperty("message").GetString()!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(JsonPath(Path.Combine(Path.GetDirectoryName(path)!, "WritingSystemStore")), text,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGrammarReadNamesTheProjectsOwnStoreNeverTheSavedCopy()
    {
        var copy = pristine.CopyProjectFile();
        var path = Path.Combine(Path.GetDirectoryName(copy)!, "Wsfail" + Guid.NewGuid().ToString("N") + ".fwdata");
        File.Move(copy, path);
        using var privateRoot = PrivateManagedRoot.Use(Path.GetDirectoryName(path)!);
        KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), path, "wsfail");
        var context = new ServerContext(path, "1.0", new NoRunnerLauncher(
            new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), null)), new ActivityLog(), ToolProfile.Load("full"),
            TextWriter.Null);
        var tools = MotifMcpServer.Expose(ToolProfile.Load("full"));
        var project = new Dictionary<string, JsonElement> { ["project"] = JsonSerializer.SerializeToElement(path) };
        var captured = await MotifMcpServer.CallAsync(context, tools, "motif_capture_baseline", project, CancellationToken.None);
        Assert.NotEqual(true, captured.IsError);

        CallToolResult result;
        Environment.SetEnvironmentVariable(SeamVariable, Path.GetFileName(path));
        try
        {
            result = await MotifMcpServer.CallAsync(context, tools, "motif_query",
                new Dictionary<string, JsonElement>(project) { ["from"] = JsonSerializer.SerializeToElement("objects"), ["where"] = JsonSerializer.SerializeToElement("class is phoneme") }, CancellationToken.None);
        }
        finally { Environment.SetEnvironmentVariable(SeamVariable, null); }

        Assert.True(result.IsError);
        var structured = result.StructuredContent!.Value;
        Assert.True(structured.GetProperty("code").GetString() == "project.writing-system-missing", structured.GetRawText());
        var store = Path.Combine(Path.GetDirectoryName(path)!, "WritingSystemStore");
        Assert.DoesNotContain(store, structured.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(store, structured.GetProperty("facts").GetProperty("projectWritingSystemStore").GetString());
        Assert.DoesNotContain("SIL.Motif.BaselineRead", structured.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATrialOfAProjectWithAMissingWritingSystemIsASetupProblemNotARetry()
    {
        var copy = pristine.CopyProjectFile();
        var path = Path.Combine(Path.GetDirectoryName(copy)!, "Wsfail" + Guid.NewGuid().ToString("N") + ".fwdata");
        File.Move(copy, path);
        using var privateRoot = PrivateManagedRoot.Use(Path.GetDirectoryName(path)!);
        KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), path, "wsfail");
        var context = new ServerContext(path, "1.0", new NoRunnerLauncher(
            new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), FakeParser.ExecutablePath)), new ActivityLog(), ToolProfile.Load("full"),
            TextWriter.Null, parserPath: FakeParser.ExecutablePath);
        var tools = MotifMcpServer.Expose(ToolProfile.Load("full"));
        var captured = await MotifMcpServer.CallAsync(context, tools, "motif_capture_baseline",
            new Dictionary<string, JsonElement> { ["project"] = JsonSerializer.SerializeToElement(path) }, CancellationToken.None);
        Assert.NotEqual(true, captured.IsError);
        var created = ProposalCommands.New(new NewDraftRequest(path, "1.0", "ws-trial", "a label"));
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var added = ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", "ws-trial",
            SIL.Motif.Contract.Ids.CanonicalId.Mint().Value, "en", "a gloss"));
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var proposalId = created.Value!.ProposalId;

        CallToolResult result;
        Environment.SetEnvironmentVariable(SeamVariable, Path.GetFileName(path));
        try
        {
            result = await MotifMcpServer.CallAsync(context, tools, "motif_trial", new Dictionary<string, JsonElement>
            {
                ["project"] = JsonSerializer.SerializeToElement(path),
                ["proposal"] = JsonSerializer.SerializeToElement(proposalId),
                ["words"] = JsonSerializer.SerializeToElement(new[] { "word" }),
                ["wait_seconds"] = JsonSerializer.SerializeToElement(5),
            }, CancellationToken.None);
        }
        finally { Environment.SetEnvironmentVariable(SeamVariable, null); }

        Assert.True(result.IsError, result.StructuredContent?.GetRawText());
        var structured = result.StructuredContent!.Value;
        Assert.True(structured.GetProperty("code").GetString() == "project.writing-system-missing", structured.GetRawText());
        Assert.DoesNotContain("Repeat the call once", structured.GetProperty("next").GetString(), StringComparison.Ordinal);
        Assert.Contains(JsonPath(Path.Combine(Path.GetDirectoryName(path)!, "WritingSystemStore")),
            structured.GetRawText(), StringComparison.Ordinal);
    }
}
