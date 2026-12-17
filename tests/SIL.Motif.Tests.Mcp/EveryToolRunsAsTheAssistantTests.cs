using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Mcp;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Trait("MotifTestLevel", "Unit")]
public sealed class EveryToolRunsAsTheAssistantTests
{
    [Fact]
    public async Task EveryMcpToolCallRunsWithTheTransportsAgentIdentityAndNeverAsAPerson()
    {
        var context = new ServerContext("unused.fwdata", "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions("root", null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null);
        var seen = new Dictionary<string, bool>(StringComparer.Ordinal);
        var tools = AgentTools.All.Select(tool => new ExposedTool(tool with
        {
            InputSchema = Schema.Object(),
            Run = (boundContext, _, _) =>
            {
                seen[tool.Name] = CallerIdentity.McpCaller is not null &&
                    boundContext.Actor.IsAgent &&
                    boundContext.Actor.Identity == CallerIdentity.McpCaller;
                return Task.FromResult(ToolOutcome.Ok(System.Text.Json.Nodes.JsonValue.Create("ok")!));
            },
        }, tool.Name, tool.Description, "concise")).ToArray();

        foreach (var tool in tools)
            await MotifMcpServer.CallAsync(context, tools, tool.Name, new Dictionary<string, JsonElement>(), CancellationToken.None);

        Assert.Equal(AgentTools.All.Count, seen.Count);
        Assert.All(seen, pair => Assert.True(pair.Value, pair.Key));
    }

    [Fact]
    public void ServerContextRequiresAndPreservesAnExplicitActor()
    {
        var context = new ServerContext("unused.fwdata", "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions("root", null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null);
        Assert.Throws<InvalidOperationException>(() => _ = context.Actor);
        Assert.Throws<ArgumentNullException>(() => context.ForActor(null!));

        var agent = Actor.Agent("mcp:lane/agent/session");
        var rebound = context.ForActor(agent).ForProject("other.fwdata");
        Assert.Equal(agent, rebound.Actor);
        Assert.Equal("other.fwdata", rebound.ProjectPath);
    }
}
