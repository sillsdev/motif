using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class McpIssueBatchTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-mcp-issue-batch-");

    public McpIssueBatchTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task TheToolTakesTheChangesAsAnArray()
    {
        using (var cache = NewLangProjFixture.CreateCache(_root))
        {
            MotifIssueSchema.Create(cache);
            new FwDataProjectLoader().Save(cache);
        }
        var profile = ToolProfile.Load("full");
        var context = new ServerContext(NewLangProjFixture.FwDataPath(_root), "1.0",
            new NoRunnerLauncher(new JobRunnerLaunchOptions(Path.Combine(_root, "worker"), null)),
            new ActivityLog(), profile, TextWriter.Null);
        var args = new Dictionary<string, JsonElement>
        {
            ["changes"] = JsonSerializer.SerializeToElement(new object[]
            {
                new Dictionary<string, object> { ["verb"] = "add", ["title"] = "One", ["ref"] = "a" },
                new Dictionary<string, object> { ["verb"] = "add", ["title"] = "Two", ["blocked-by"] = new[] { "@a" } },
            }),
            ["interpretation"] = JsonSerializer.SerializeToElement("Filed both."),
        };

        using var scope = MotifSettings.Push((MotifSettings.WorkerRoot, Path.Combine(_root, "worker")));
        var result = await MotifMcpServer.CallAsync(context, MotifMcpServer.Expose(profile), "motif_issue_batch", args,
            CancellationToken.None);

        Assert.True(result.IsError != true, string.Join("\n", result.Content));
        Assert.Contains("BI-2", result.StructuredContent!.Value.GetRawText(), StringComparison.Ordinal);
    }
}
