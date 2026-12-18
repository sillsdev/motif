using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>A page of <c>motif_query</c> with no limit fills the budget and the wrapped reply, with its next-step line, still fits 8 KB.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class QueryDefaultPageBudgetTests(PristineProjectFixture pristine)
{
    [Fact]
    public async Task ADefaultPageWithDetailStaysWithinTheReadBudgetOnceWrapped()
    {
        var path = pristine.CopyProjectFile();
        var root = Path.Combine(Path.GetDirectoryName(path)!, "mcp-root");
        Directory.CreateDirectory(root);
        var tool = AgentTools.All.Single(candidate => candidate.Name == "motif_query");
        var context = new ServerContext(path, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(root, null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null).ForActor(TestActors.Mcp);
        var args = new JsonObject { ["project"] = path, ["from"] = "objects", ["at"] = "file:" + path, ["select"] = "label,+detail" };
        var outcome = await tool.Run(context, new ToolArgs(args, tool.ArgumentNames), CancellationToken.None);
        Assert.Null(outcome.Refusal);
        var bytes = Encoding.UTF8.GetByteCount(outcome.Value!.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })) +
            Encoding.UTF8.GetByteCount(outcome.Next ?? "");
        Assert.True(bytes <= ReadBudget.Bytes, $"the wrapped reply is {bytes} bytes");
    }
}
