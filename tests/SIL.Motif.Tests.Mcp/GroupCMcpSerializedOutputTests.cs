using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.Scripture.Fixtures;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>
/// The reads changed for #398 slice C, called through the server's own result path: the text a model receives, envelope and next step
/// included, is within 8 KB on every page, and paging by <c>nextCursor</c> visits every row exactly once.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class GroupCMcpSerializedOutputTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-group-c-mcp-" + Guid.NewGuid().ToString("N"));
    private static readonly IReadOnlyList<ExposedTool> Tools = MotifMcpServer.Expose(ToolProfile.Load("full"));

    private (int Bytes, JsonNode Answer) Call(string project, string tool, JsonObject arguments, bool projectScoped = true)
    {
        using (var machine = SIL.Motif.Host.Store.MachineDatabase.Open(SIL.Motif.Worker.RunnerOptions.ResolveRoot()))
            new SIL.Motif.Host.Store.KnownProjectRegistry(machine).Record(SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(
                new SIL.Motif.Contract.Projects.ProjectLocator(project, "project")), project, DateTimeOffset.UtcNow);
        var context = new ServerContext(project, "1.0",
            new NoRunnerLauncher(new JobRunnerLaunchOptions(SIL.Motif.Worker.RunnerOptions.ResolveRoot(), null)),
            new ActivityLog(), ToolProfile.Load("full"), TextWriter.Null);
        if (projectScoped) arguments["project"] = project;
        var result = MotifMcpServer.CallAsync(context, Tools, tool,
            arguments.ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value)), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        Assert.True(result.IsError != true, result.StructuredContent?.GetRawText());
        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
        return (System.Text.Encoding.UTF8.GetByteCount(text) + 1, JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!["result"]!);
    }

    private static JsonObject With(JsonObject arguments, string? cursor)
    {
        var copy = (JsonObject)arguments.DeepClone();
        if (cursor is not null) copy["cursor"] = cursor;
        return copy;
    }

    [Fact]
    public void TextsPagesToEveryTextWithinTheBudget()
    {
        var (path, ids) = GroupCReadSeeds.TextProject(pristine, Path.Combine(_root, "managed"));
        GroupBReadSeeds.WalkEveryRowOnce(cursor => Call(path, "motif_texts", With(new JsonObject(), cursor)),
            "texts", row => row["id"]!.GetValue<string>(), ids, minimumPages: 3);
    }

    [Fact]
    public void JobsListPagesToEveryJobWithinTheBudget()
    {
        var (path, ids) = GroupCReadSeeds.JobProject(_root, SIL.Motif.Worker.RunnerOptions.ResolveRoot());
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var (bytes, answer) = Call(path, "motif_jobs_list", With(new JsonObject(), cursor), projectScoped: false);
            Assert.True(bytes <= 8192, "page " + pages + " is " + bytes + " bytes");
            seen.AddRange(answer["jobs"]!.AsArray().Select(row => row!["jobId"]!.GetValue<string>()));
            cursor = answer["nextCursor"]?.GetValue<string>();
            pages++;
        }
        while (cursor is not null);
        Assert.True(pages >= 3, pages + " pages");
        Assert.All(ids, id => Assert.Contains(id, seen));
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    [Fact]
    public void SelectionRegressionShowPagesToEveryWordWithinTheBudget()
    {
        var (path, words) = GroupCReadSeeds.RegressionProject(_root);
        GroupBReadSeeds.WalkEveryRowOnce(cursor => Call(path, "motif_selection_regression_show", With(new JsonObject(), cursor)),
            "words", row => row["word"]!.GetValue<string>(), words, minimumPages: 3);
    }

    [Fact]
    public void SourcesPagesToEverySourceWithinTheBudget()
    {
        var (path, _, sources) = GroupCReadSeeds.SourceProject(pristine, Path.Combine(_root, "managed"));
        GroupBReadSeeds.WalkEveryRowOnce(cursor => Call(path, "motif_sources", With(new JsonObject(), cursor)),
            "sources", row => row["id"]!.GetValue<string>(), sources.Order(StringComparer.CurrentCultureIgnoreCase).ToArray(), minimumPages: 3);
    }

    [Fact]
    public void SourcesWithAnIdPagesToEveryDocumentWithinTheBudget()
    {
        var (path, documents, _) = GroupCReadSeeds.SourceProject(pristine, Path.Combine(_root, "managed"));
        GroupBReadSeeds.WalkEveryRowOnce(cursor =>
        {
            var (bytes, answer) = Call(path, "motif_sources", With(new JsonObject { ["id"] = "NOTES" }, cursor));
            return (bytes, new JsonObject { ["documents"] = answer["corpus"]!["documents"]!.DeepClone(), ["nextCursor"] = answer["nextCursor"]?.DeepClone() });
        }, "documents", row => row["documentId"]!.GetValue<string>(), documents, minimumPages: 3);
    }

    [Fact]
    public void ActivityPagesToEveryListAndTableRowWithinTheBudget()
    {
        var log = GroupCReadSeeds.ActivityLog(_root);
        var path = GroupCReadSeeds.RegressionProject(_root).Path;
        var seen = new List<string>();
        int? total = null;
        string? cursor = null;
        var pages = 0;
        do
        {
            var (bytes, answer) = Call(path, "motif_activity", With(new JsonObject { ["log"] = log }, cursor));
            Assert.True(bytes <= 8192, "page " + pages + " is " + bytes + " bytes");
            total ??= answer["rowTotal"]!.GetValue<int>();
            seen.AddRange(GroupCReadSeeds.ActivityRows(answer));
            cursor = answer["nextCursor"]?.GetValue<string>();
            pages++;
        }
        while (cursor is not null);
        Assert.True(pages >= 3, pages + " pages");
        Assert.Equal(total, seen.Count);
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
