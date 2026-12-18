using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>An agent's staging call through the MCP tool needs <c>guide</c>; with it, the section is recorded on the operations.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class GuideCiteRequiredToolTests(PristineProjectFixture pristine)
{
    private const string Version = "1.0";
    private const string Verb = "compose-author-alternate-form";

    private (string Path, ServerContext Context, IReadOnlyList<ExposedTool> Tools, JsonNode Intent) NewWorld()
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var intent = JsonSerializer.SerializeToNode(new
        {
            entry = CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value, form = "variant", formWs = vern,
            morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
        })!;
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        var profile = new ToolProfile("cite-required", null, null, "concise", [], AllTools: true);
        var context = new ServerContext(path, Version, new NoRunnerLauncher(new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), null)),
            new ActivityLog(), profile, TextWriter.Null);
        return (path, context, MotifMcpServer.Expose(profile), intent);
    }

    private static Dictionary<string, JsonElement> Arguments(JsonObject node) =>
        node.ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value));

    private static JsonObject BatchArguments(string path, string draft, JsonNode intent, string? guide)
    {
        var args = new JsonObject
        {
            ["draft"] = draft, ["project"] = path,
            ["intents"] = new JsonArray(new JsonObject { ["verb"] = Verb, ["intent"] = intent.DeepClone() }),
        };
        if (guide is not null) args["guide"] = guide;
        return args;
    }

    private static JsonObject ComposeArguments(string path, string draft, JsonNode intent, string? guide)
    {
        var args = new JsonObject
        {
            ["draft"] = draft, ["project"] = path,
            ["steps"] = new JsonArray(new JsonObject { ["verb"] = Verb, ["intent"] = intent.DeepClone() }),
        };
        if (guide is not null) args["guide"] = guide;
        return args;
    }

    private static DraftDocument ReadDraft(string path, string draft)
    {
        using var database = ProjectMotifDatabase.Open(path);
        return ProposalCommands.DeserializeDraft(new ProposalRepository(database).GetDraft(draft).ProposalJson!);
    }

    [Theory]
    [InlineData("motif_compose_batch")]
    [InlineData("motif_compose")]
    public async Task AnMcpStagingCallWithoutGuideIsRefusedAndOneWithGuideStagesTheSection(string tool)
    {
        var world = NewWorld();
        using var privateRoot = PrivateManagedRoot.Use(Path.GetDirectoryName(world.Path)!);
        KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), world.Path, "cite-required");
        Assert.True(ProposalCommands.New(new(world.Path, Version, "cite-bare", "Cite"), TestActors.Mcp).Succeeded);
        Assert.True(ProposalCommands.New(new(world.Path, Version, "cite-guided", "Cite"), TestActors.Mcp).Succeeded);
        JsonObject Build(string draft, string? guide) => tool == "motif_compose"
            ? ComposeArguments(world.Path, draft, world.Intent, guide)
            : BatchArguments(world.Path, draft, world.Intent, guide);

        var refused = await MotifMcpServer.CallAsync(world.Context, world.Tools, tool,
            Arguments(Build("cite-bare", null)), CancellationToken.None);
        Assert.True(refused.IsError == true, refused.StructuredContent?.ToString());
        Assert.Contains("guide.cite-required", refused.StructuredContent?.ToString() + string.Join("", refused.Content.Select(c => c.ToString())));

        var staged = await MotifMcpServer.CallAsync(world.Context, world.Tools, tool,
            Arguments(Build("cite-guided", "GDR-1")), CancellationToken.None);
        Assert.False(staged.IsError == true, staged.StructuredContent?.ToString());
        var operations = ReadDraft(world.Path, "cite-guided").Operations;
        Assert.NotEmpty(operations);
        Assert.All(operations, operation =>
        {
            var refs = OperationGuideRefs.FromProvenance(operation.Provenance);
            Assert.Equal(OperationGuideRefs.Agent, refs!.By);
            Assert.Single(refs.Sections);
        });
    }
}
