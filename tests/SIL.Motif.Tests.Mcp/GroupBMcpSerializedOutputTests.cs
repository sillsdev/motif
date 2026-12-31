using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.Scripture.Fixtures;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>
/// The reads changed for #398 slice B, called through the server's own result path: the text a model receives, envelope and next step
/// included, is within 8 KB on every page, and paging by <c>nextCursor</c> visits every row exactly once.
/// </summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class GroupBMcpSerializedOutputTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-group-b-mcp-");
    private static readonly IReadOnlyList<ExposedTool> Tools = MotifMcpServer.Expose(ToolProfile.Load("full"));

    private static void Know(string project)
    {
        using (var machine = SIL.Motif.Host.Store.MachineDatabase.Open(SIL.Motif.Worker.RunnerOptions.ResolveRoot()))
            new SIL.Motif.Host.Store.KnownProjectRegistry(machine).Record(SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(
                new SIL.Motif.Contract.Projects.ProjectLocator(project, "project")), project, DateTimeOffset.UtcNow);
    }

    private (int Bytes, JsonNode Answer) Call(string project, string tool, JsonObject arguments)
    {
        Know(project);
        var context = new ServerContext(project, "1.0",
            new NoRunnerLauncher(new JobRunnerLaunchOptions(SIL.Motif.Worker.RunnerOptions.ResolveRoot(), null)),
            new ActivityLog(), ToolProfile.Load("full"), TextWriter.Null);
        arguments["project"] = project;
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
    public async Task ACursorIsRefusedWhenTheNextCallAsksAnotherQuery()
    {
        using var project = new WalkthroughProject(pristine);
        Know(project.FwDataPath);
        var context = new ServerContext(project.FwDataPath, "1.0",
            new NoRunnerLauncher(new JobRunnerLaunchOptions(SIL.Motif.Worker.RunnerOptions.ResolveRoot(), null)),
            new ActivityLog(), ToolProfile.Load("full"), TextWriter.Null);
        string cursor;
        using (PageCursorBinding.Begin(PageCursorBinding.KeyOf("motif_activity", [KeyValuePair.Create("log", "\"a\"")])))
            cursor = ResultPaging.Cursor(2);

        // The call names a real project: an unknown project is reported before the cursor is checked.
        var result = await MotifMcpServer.CallAsync(context, Tools, "motif_activity", new Dictionary<string, JsonElement>
        {
            ["project"] = JsonSerializer.SerializeToElement(project.FwDataPath),
            ["cursor"] = JsonSerializer.SerializeToElement(cursor),
        }, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("paging.invalid", result.StructuredContent!.Value.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void ProgressTextsPassagesPageToEveryTextWithinTheBudget()
    {
        var (path, ids) = GroupBReadSeeds.ProgressTexts(pristine);
        var scope = new JsonObject { ["kind"] = "texts", ["texts"] = new JsonArray(ids.Select(id => (JsonNode)id.ToString()).ToArray()) };
        var arguments = new JsonObject { ["scope"] = scope, ["detail"] = "passages" };
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var (bytes, answer) = Call(path, "motif_progress", With(arguments, cursor));
            Assert.True(bytes <= 8192, "page " + pages + " is " + bytes + " bytes");
            seen.AddRange(answer["rows"]!.AsArray().Select(row => row!["id"]!.GetValue<string>()));
            cursor = answer["nextCursor"]?.GetValue<string>();
            pages++;
        }
        while (cursor is not null);
        Assert.True(pages > 1);
        Assert.Equal(ids.Select(id => id.ToString()).Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    [Fact]
    public void SourcePassageAndSourceProgressPageToEveryRowWithinTheBudget()
    {
        var path = GroupBReadSeeds.SourceProject(_root);
        GroupBReadSeeds.WalkEveryRowOnce(cursor => Call(path, "motif_source_passage",
                With(new JsonObject { ["source"] = "WEB", ["ref"] = "MAT 1" }, cursor)),
            "places", row => row["anchor"]!.GetValue<string>(), Enumerable.Range(1, GroupBReadSeeds.Places).Select(i => "MAT 1:1#" + i).ToArray());
        var (_, first) = Call(path, "motif_progress", new JsonObject
            { ["scope"] = new JsonObject { ["kind"] = "source", ["source"] = "WEB" }, ["detail"] = "passages" });
        Assert.Equal(GroupBReadSeeds.Passages, first["total"]!.GetValue<int>());
        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var (bytes, answer) = Call(path, "motif_progress", With(new JsonObject
                { ["scope"] = new JsonObject { ["kind"] = "source", ["source"] = "WEB" }, ["detail"] = "passages" }, cursor));
            Assert.True(bytes <= 8192);
            seen.AddRange(answer["passages"]!.AsArray().Select(row => row!["id"]!.GetValue<string>()));
            cursor = answer["nextCursor"]?.GetValue<string>();
        }
        while (cursor is not null);
        Assert.Equal(GroupBReadSeeds.Passages, seen.Distinct().Count());
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    [Fact]
    public void PhonologyExamplesListShowAndResultsPageToEveryRowWithinTheBudget()
    {
        var seeds = GroupBReadSeeds.Phonology(pristine);
        var listed = new List<string>();
        string? cursor = null;
        do
        {
            var (bytes, answer) = Call(seeds.Path, "motif_phonology_examples_list", With(new JsonObject(), cursor));
            Assert.True(bytes <= 8192);
            listed.AddRange(answer["items"]!.AsArray().Select(item => item!["revision"]!["setId"]!.GetValue<string>()));
            cursor = answer["nextCursor"]?.GetValue<string>();
        }
        while (cursor is not null);
        Assert.Equal(seeds.SetIds.Order(StringComparer.Ordinal), listed.Order(StringComparer.Ordinal));
        Assert.Equal(listed.Count, listed.Distinct().Count());

        GroupBReadSeeds.WalkEveryRowOnce(next => Call(seeds.Path, "motif_phonology_examples_show",
                With(new JsonObject { ["revision_id"] = seeds.RevisionId }, next)),
            "items", row => row["id"]!.GetValue<string>(), seeds.ExampleIds);
        GroupBReadSeeds.WalkEveryRowOnce(next => Call(seeds.Path, "motif_phonology_examples_results", new JsonObject
            {
                ["assessment_id"] = seeds.AssessmentId,
                ["read"] = next is null ? new JsonObject { ["kind"] = "page" } : new JsonObject { ["kind"] = "page", ["cursor"] = next },
            }),
            "items", row => row["example"]!["id"]!.GetValue<string>(), seeds.ExampleIds);
    }

    [Fact]
    public void AssessWithNoLimitShowsEveryWordUpToTheCursorWithinTheBudget()
    {
        var tool = Tools.Single(candidate => candidate.Name == "motif_assess");
        var response = new AssessCommandResponse(null!, null!, ["a-1"], "")
        {
            Words = Enumerable.Range(0, 1000).Select(index => new AssessmentWordResult("w" + index.ToString("D4"), "no-analysis", false,
                "Search completed", 1)).ToArray(),
            Measurements = [new ProducedAssessmentReference("a-1", "Coverage", "inv")],
        };
        var seen = new List<string>();
        var offset = 0;
        var pages = 0;
        while (true)
        {
            var page = AssessSummary.Page(response, offset, null, detailed: false);
            var outcome = ToolOutcome.Ok(page, "Read more words with motif_assess assessment=a-1 and the nextCursor of this page as cursor; detail=detailed adds each word's readings for that page.");
            var served = MotifMcpServer.Success(tool, outcome, new JsonObject());
            var text = string.Concat(served.Content.OfType<TextContentBlock>().Select(block => block.Text));
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(text) <= 8192, "page " + pages + " is over 8 KB");
            var result = JsonNode.Parse(served.StructuredContent!.Value.GetRawText())!["result"]!;
            seen.AddRange(result["words"]!.AsArray().Select(word => word!["word"]!.GetValue<string>()));
            pages++;
            if (result["nextCursor"] is not { } next) break;
            Assert.True(SIL.Motif.Contract.Responses.ResultPaging.TryOffset(next.GetValue<string>(), out offset));
            Assert.Equal(offset, seen.Count);
        }
        Assert.True(pages > 1);
        Assert.Equal(Enumerable.Range(0, 1000).Select(index => "w" + index.ToString("D4")), seen);
    }

    [Fact]
    public void DecisionEvidenceWithNoLimitKeepsEveryRowOfTheFittedPage()
    {
        var tool = Tools.Single(candidate => candidate.Name == "motif_decision_evidence");
        var page = new JsonObject
        {
            ["items"] = new JsonArray(Enumerable.Range(0, 60).Select(index => (JsonNode)new JsonObject { ["id"] = "e" + index.ToString("D2") }).ToArray()),
            ["nextCursor"] = "c60",
        };
        var served = MotifMcpServer.Success(tool, ToolOutcome.Ok(page, "Read more."), new JsonObject());
        var result = JsonNode.Parse(served.StructuredContent!.Value.GetRawText())!["result"]!;
        Assert.Equal(Enumerable.Range(0, 60).Select(index => "e" + index.ToString("D2")),
            result["items"]!.AsArray().Select(row => row!["id"]!.GetValue<string>()));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
