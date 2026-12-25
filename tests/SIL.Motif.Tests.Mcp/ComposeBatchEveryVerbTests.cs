using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Mcp;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>#994: the MCP batch offers every composer the CLI's compose-batch file accepts, from one list.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ComposeBatchEveryVerbTests(PristineProjectFixture pristine)
{
    private static AgentTool Batch => AgentTools.All.Single(tool => tool.Name == "motif_compose_batch");

    private static string[] BatchVerbs => Batch.InputSchema["properties"]!["intents"]!["items"]!["oneOf"]!.AsArray()
        .Select(branch => branch!["properties"]!["verb"]!["enum"]![0]!.GetValue<string>()).ToArray();

    [Fact]
    public void ForEveryCatalogComposeVerbTheBatchAcceptsItOrItIsOnThePinnedNotOnMcpListWhichIsEmpty()
    {
        string[] notOnMcp = [];
        var batch = BatchVerbs.ToHashSet(StringComparer.Ordinal);
        var composeVerbs = CommandCatalog.All.Select(command => command.Name)
            .Where(name => name.StartsWith("compose-", StringComparison.Ordinal) && name != "compose-batch" ||
                ProposalCommands.ComposerVerbs.Contains(name)).ToArray();
        Assert.NotEmpty(composeVerbs);
        foreach (var verb in composeVerbs) Assert.True(batch.Contains(verb) || notOnMcp.Contains(verb), verb);
        Assert.Contains("compose-delete-environment", batch);
        Assert.Equal(ProposalCommands.ComposerVerbs.Order(StringComparer.Ordinal), batch.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheBatchStepAndComposeListsAreOneList()
    {
        Assert.Equal(AgentTools.StepVerbs.Order(StringComparer.Ordinal), BatchVerbs.Order(StringComparer.Ordinal));
        Assert.Equal(135, ProposalCommands.ComposerDescriptors.Count);
        Assert.Equal(ProposalCommands.ComposerDescriptors.Count, ProposalCommands.DraftComposers.Count);
        Assert.Equal(ProposalCommands.ComposerDescriptors.Count(composer => composer.InSteps),
            AgentTools.StepVerbs.Count);
    }

    [Fact]
    public void FindComposerNeverRecommendsAVerbTheBatchRefuses()
    {
        var batch = BatchVerbs.ToHashSet(StringComparer.Ordinal);
        var recommended = new HashSet<string>(StringComparer.Ordinal);
        foreach (var subject in ComposerSubjects.All)
            foreach (var match in FindComposerCommand.Find(new(null, subject)).Value!.Results) recommended.Add(match.Verb);
        foreach (var goal in new[] { "delete an unused environment", "add a missing consonant to the sound inventory",
                     "retire an allomorph", "rewrite environments in a new writing system", "edit stem inflection class" })
            foreach (var match in FindComposerCommand.Find(new(goal, null)).Value!.Results) recommended.Add(match.Verb);
        Assert.NotEmpty(recommended);
        foreach (var verb in recommended.Concat(ProposalCommands.ComposerVerbs)) Assert.Contains(verb, batch);
    }

    [Fact]
    public async Task ABatchWithComposeDeleteEnvironmentStagesTheDeleteAndTheCliStagesTheSameDraft()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        IPhEnvironment created = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            created = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(created);
            created.Name.set_String(cache.DefaultAnalWs, "free");
        });
        var environment = CanonicalId.FromGuid(created.Guid).Value;
        var loader = new FwDataProjectLoader();
        SIL.Motif.Tests.TestFixtures.SeededGdrs.Seed(cache);
        loader.Save(cache);
        cache.Dispose();
        using var privateRoot = PrivateManagedRoot.Use(Path.GetDirectoryName(path)!);
        KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), path, "delete-env");
        var hash = SHA256.HashData(File.ReadAllBytes(path));
        Assert.True(ProposalCommands.New(new(path, "1.0", "via-mcp", "Delete an unused environment"), TestActors.Mcp).Succeeded);
        Assert.True(ProposalCommands.New(new(path, "1.0", "via-cli", "Delete an unused environment"), TestActors.Person).Succeeded);
        var intents = new JsonArray(new JsonObject
        {
            ["verb"] = "compose-delete-environment",
            ["intent"] = new JsonObject { ["environment"] = environment, ["expectedText"] = "free" },
        });
        var context = new ServerContext(path, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null);
        var tools = MotifMcpServer.Expose(ToolProfile.Builtin);
        var arguments = new JsonObject { ["project"] = path, ["draft"] = "via-mcp", ["guide"] = "GDR-1", ["intents"] = intents.DeepClone() }
            .ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value));
        var staged = await MotifMcpServer.CallAsync(context, tools, "motif_compose_batch", arguments, CancellationToken.None);
        Assert.False(staged.IsError == true, staged.StructuredContent?.ToString());
        var cli = ProposalCommands.ComposeBatch(new(path, "1.0", "via-cli", new JsonObject { ["intents"] = intents.DeepClone() }.ToJsonString()), TestActors.Person);
        Assert.True(cli.Succeeded, cli.Refusal?.Message);

        var mcpDraft = ProposalCommands.DeserializeDraft(ReadDraft("via-mcp"));
        var cliDraft = ProposalCommands.DeserializeDraft(ReadDraft("via-cli"));
        var deleted = Assert.Single(mcpDraft.Operations, op => op.Kind == UnusedObjectDeleteOperationKinds.DeleteEnvironment);
        Assert.Equal(environment, deleted.Target);
        Assert.Equal(mcpDraft.Operations.Select(op => (op.Kind, op.Target, op.EntityId)),
            cliDraft.Operations.Select(op => (op.Kind, op.Target, op.EntityId)));
        Assert.Equal(mcpDraft.Operations.Select(op => JsonSerializer.Serialize(op.After)),
            cliDraft.Operations.Select(op => JsonSerializer.Serialize(op.After)));

        using (var scratch = DryRunScratch.Adopt(loader.LoadPrivateCache(path), "delete environment proof"))
        {
            var proposal = SIL.Motif.Contract.Parsing.ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(mcpDraft));
            var dry = ProposalDryRunner.Run(scratch, proposal);
            Assert.Contains(dry.ExpectedEffects, effect => effect.CanonicalId.Value == environment);
        }
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(path)));

        string ReadDraft(string name)
        {
            using var database = ProjectMotifDatabase.Open(path);
            return new ProposalRepository(database).GetDraft(name).ProposalJson!;
        }
    }
}
