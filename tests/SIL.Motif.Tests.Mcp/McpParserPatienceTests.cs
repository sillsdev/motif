using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Mcp;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Trait("MotifTestLevel", "Unit")]
public sealed class McpParserPatienceTests
{
    [Fact]
    public async Task AToolCallWaitsForTheParserAsAnMcpCall()
    {
        PanGlossWaiter? seen = null;
        var tools = MotifMcpServer.Expose(ToolProfile.Builtin);
        var real = tools.Single(tool => tool.Name == "motif_overview");
        var probe = real with
        {
            Tool = real.Tool with
            {
                InputSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                Run = (_, _, _) =>
                {
                    seen = PanGlossSlotWait.Waiter;
                    throw new ToolArgumentException("tool.invalid-argument", "probe");
                },
            },
        };
        var context = new ServerContext(MachineScope.Scratch("no-such-motif-project.fwdata"), "1.0",
            new SIL.Motif.Commands.NoRunnerLauncher(new SIL.Motif.Commands.JobRunnerLaunchOptions("root", null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null);

        await MotifMcpServer.CallAsync(context, [probe], probe.Name, new Dictionary<string, JsonElement>(),
            CancellationToken.None);

        Assert.Equal(PanGlossWaiter.McpCall, seen);
    }
}
