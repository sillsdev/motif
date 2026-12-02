using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Mcp;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Trait("MotifTestLevel", "Unit")]
public sealed class ReadToolScopeWiringTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-read-tool-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private async Task<ModelContextProtocol.Protocol.CallToolResult> Call(AgentClass agentClass)
    {
        Directory.CreateDirectory(_root);
        var project = Path.Combine(_root, "sample.fwdata");
        File.WriteAllText(project, "<languageproject/>");
        var context = new ServerContext("unused.fwdata", "1.0", new NoRunnerLauncher(
            new JobRunnerLaunchOptions("root", null)), new ActivityLog(), ToolProfile.Builtin, TextWriter.Null);
        var tool = new AgentTool("motif_probe", "", agentClass,
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }, true, true, false, false,
            (_, _, _) =>
            {
                ProjectStoreCommand.Run<string>(project, "1.0", (_, _) => CommandOutcome<string>.Success("wrote"));
                return Task.FromResult(ToolOutcome.Ok(new JsonObject()));
            }) { NeedsProject = false };
        var exposed = new ExposedTool(tool, tool.Name, tool.Description, "concise");
        return await MotifMcpServer.CallAsync(context, [exposed], exposed.Name, null, CancellationToken.None);
    }

    [Fact]
    public async Task AReadToolThatOpensTheStoreForWritingFailsNamingTheTool()
    {
        var result = await Call(AgentClass.Read);

        Assert.True(result.IsError);
        Assert.Equal("tool.failed", result.StructuredContent!.Value.GetProperty("code").GetString());
        Assert.Contains("'motif_probe'", result.StructuredContent.Value.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADraftToolMayOpenTheStoreForWriting() =>
        Assert.NotEqual(true, (await Call(AgentClass.Draft)).IsError);

    [Fact]
    public void ReadingAReportResourceLeavesTheMachineStoreAlone()
    {
        Directory.CreateDirectory(_root);

        Assert.Throws<ModelContextProtocol.McpProtocolException>(() => ReviewReportResources.Read(
            "motif://projects/key/trial-reports/report", "1.0", _root));

        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }
}
