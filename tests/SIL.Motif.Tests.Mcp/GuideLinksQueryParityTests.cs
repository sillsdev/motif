using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>The guide subject and the guide column answer the same rows through motif_query as through the CLI's command.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class GuideLinksQueryParityTests(PristineProjectFixture pristine)
{
    [Fact]
    public async Task MotifQueryAnswersTheGuideSubjectAndColumnLikeTheCommandAndRefusesAnUnknownSection()
    {
        string path;
        using (var cache = pristine.NewScratch())
        {
            SeededGdrs.Seed(cache);
            SeededGdrs.SeedLinks(cache);
            path = cache.ProjectId.Path;
            new FwDataProjectLoader().Save(cache);
        }
        var root = Path.Combine(Path.GetDirectoryName(path)!, "mcp-root");
        Directory.CreateDirectory(root);
        var tool = AgentTools.All.Single(candidate => candidate.Name == "motif_query");
        var context = new ServerContext(path, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(root, null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null);
        foreach (var (from, where, select) in new[] { ("guide", "number is " + SeededGdrs.LinksRecord, "id,number,links,cites"),
                     ("entries", "guide is " + SeededGdrs.LinksRecord, "id,guide") })
        {
            var cli = SubjectQueryCommand.Run(new SubjectQueryRequest(path, from, At: "file:" + path, Where: where, Select: select));
            Assert.True(cli.Succeeded, cli.Refusal?.Message);
            var args = new JsonObject { ["project"] = path, ["from"] = from, ["at"] = "file:" + path, ["where"] = where, ["select"] = select };
            var mcp = await tool.Run(context, new ToolArgs(args, tool.ArgumentNames), CancellationToken.None);
            Assert.Null(mcp.Refusal);
            Assert.Equal(cli.Value!["rows"]!.ToJsonString(), (mcp.Value!["result"] ?? mcp.Value!)["rows"]!.ToJsonString());
        }
        var missing = new JsonObject { ["project"] = path, ["from"] = "entries", ["at"] = "file:" + path, ["where"] = "guide is GDR-404" };
        var refused = await tool.Run(context, new ToolArgs(missing, tool.ArgumentNames), CancellationToken.None);
        Assert.Equal("guide.not-found", refused.Refusal?.Code);
    }
}
