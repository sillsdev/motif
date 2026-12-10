using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>An agent's grammar change cites a Guide section on every staging route; a person's may.</summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class GuideCiteRequiredTests(PristineProjectFixture pristine)
{
    private static string Version => MotifProductVersion.CurrentText;
    private static int _drafts;
    private const string Verb = "compose-author-alternate-form";

    private sealed record World(string Path, string Intent, string Sense);

    private World NewWorld()
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var entry = CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value;
        var sense = CanonicalId.FromGuid(cache.ServiceLocator.GetInstance<ILexSenseRepository>().AllInstances().First().Guid).Value;
        var intent = JsonSerializer.Serialize(new
        {
            entry, form = "variant", formWs = vern, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
        });
        new FwDataProjectLoader().Save(cache);
        return new World(cache.ProjectId.Path, intent, sense);
    }

    private static string NewDraft(World world)
    {
        var name = "cite-" + Interlocked.Increment(ref _drafts);
        Assert.True(ProposalCommands.New(new(world.Path, Version, name, "Cite")).Succeeded);
        return name;
    }

    private static IDisposable Agent() => CallerIdentity.Enter(CallerIdentity.McpPrefix + "lane/agent/session");

    private static DraftDocument Read(string path, string draft)
    {
        var loaded = ProjectStoreCommand.Run(path, Version, (database, _) =>
            CommandOutcome<DraftDocument>.Success(ProposalCommands.DeserializeDraft(
                new ProposalRepository(database).GetDraft(draft).ProposalJson!)));
        Assert.True(loaded.Succeeded, loaded.Refusal?.Message);
        return loaded.Value!;
    }

    // A refused batch discards the empty Draft it was aimed at, so a missing Draft counts as nothing staged.
    private static void AssertNothingStaged(World world, string draft)
    {
        try
        {
            Assert.Empty(Read(world.Path, draft).Operations);
        }
        catch (KeyNotFoundException)
        {
        }
    }

    private static CommandOutcome<object> Erase<T>(CommandOutcome<T> outcome) where T : class =>
        outcome.Succeeded ? CommandOutcome<object>.Success(outcome.Value!) : CommandOutcome<object>.Refused(outcome.Refusal!);

    private static CommandOutcome<object> Stage(string route, World world, string draft, string? guides = null)
    {
        var rowGuides = guides is null ? "" : ",\"guides\":" + JsonSerializer.Serialize(guides.Split(','));
        switch (route)
        {
            case "compose":
                using (var document = JsonDocument.Parse(world.Intent))
                    return Erase(ProposalCommands.Compose(new ComposeRequest(world.Path, Version, draft,
                        [new ComposeStepRequest(Verb, document.RootElement.Clone(),
                            Guides: guides?.Split(','))])));
            case "batch":
                return Erase(ProposalCommands.ComposeBatch(new ComposeBatchRequest(world.Path, Version, draft,
                    "{\"intents\":[{\"verb\":\"" + Verb + "\",\"intent\":" + world.Intent + rowGuides + "}]}")));
            default:
                return Erase(ProposalCommands.ComposeIntent(new ComposeIntentRequest(world.Path, Version, draft, Verb, world.Intent)));
        }
    }

    private static IEnumerable<OperationGuideRefs?> Refs(DraftDocument draft) =>
        draft.Operations.Select(operation => OperationGuideRefs.FromProvenance(operation.Provenance));

    [Theory]
    [InlineData("compose")]
    [InlineData("batch")]
    [InlineData("intent")]
    public void AnAgentWithoutAGuideIsRefusedAndNothingIsStaged(string route)
    {
        var world = NewWorld();
        var draft = NewDraft(world);
        using var agent = Agent();
        var outcome = Stage(route, world, draft);
        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.GuideCiteRequired, outcome.Refusal!.Code);
        Assert.Contains("--guide", outcome.Refusal.Message);
        AssertNothingStaged(world, draft);
    }

    [Theory]
    [InlineData("compose")]
    [InlineData("batch")]
    [InlineData("intent")]
    public void AnAgentWithADefaultGuideStagesWithTheSectionRecorded(string route)
    {
        var world = NewWorld();
        var draft = NewDraft(world);
        using var agent = Agent();
        using var scope = GuideCitation.Enter(["GDR-1"]);
        var outcome = Stage(route, world, draft);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var refs = Refs(Read(world.Path, draft)).ToArray();
        Assert.NotEmpty(refs);
        Assert.All(refs, r => { Assert.Equal(OperationGuideRefs.Agent, r!.By); Assert.Single(r.Sections); });
    }

    [Theory]
    [InlineData("compose")]
    [InlineData("batch")]
    public void AnAgentWithAPerRowGuideAndNoDefaultStagesWithThatSection(string route)
    {
        var world = NewWorld();
        var draft = NewDraft(world);
        using var agent = Agent();
        var outcome = Stage(route, world, draft, "GDR-2");
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.All(Refs(Read(world.Path, draft)), r => Assert.Single(r!.Sections));
    }

    [Fact]
    public void APerRowGuideReplacesTheDefaultRatherThanMergingWithIt()
    {
        var world = NewWorld();
        var defaultDraft = NewDraft(world);
        var rowDraft = NewDraft(world);
        using var agent = Agent();
        using var scope = GuideCitation.Enter(["GDR-1"]);
        Assert.True(Stage("batch", world, defaultDraft).Succeeded);
        Assert.True(Stage("batch", world, rowDraft, "GDR-2").Succeeded);
        var byDefault = Refs(Read(world.Path, defaultDraft)).First()!.Sections.Single();
        var byRow = Refs(Read(world.Path, rowDraft)).First()!.Sections.Single();
        Assert.NotEqual(byDefault, byRow);
    }

    [Theory]
    [InlineData("compose")]
    [InlineData("batch")]
    [InlineData("intent")]
    public void AnUnresolvedSectionIsRefusedForAnAgentAndForAPerson(string route)
    {
        var world = NewWorld();
        var agentDraft = NewDraft(world);
        var personDraft = NewDraft(world);
        using (var agent = Agent())
        using (GuideCitation.Enter(["GDR-999"]))
            Assert.Equal(RefusalCodes.GuideCiteRequired, Stage(route, world, agentDraft).Refusal!.Code);
        using (GuideCitation.Enter(["GDR-999"]))
            Assert.Equal(RefusalCodes.GuideCiteRequired, Stage(route, world, personDraft).Refusal!.Code);
        AssertNothingStaged(world, agentDraft);
        AssertNothingStaged(world, personDraft);
    }

    [Theory]
    [InlineData("compose")]
    [InlineData("batch")]
    [InlineData("intent")]
    public void APersonWithoutAGuideStagesAndRecordsNoCitation(string route)
    {
        var world = NewWorld();
        var draft = NewDraft(world);
        var outcome = Stage(route, world, draft);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.All(Refs(Read(world.Path, draft)), Assert.Null);
    }

    [Fact]
    public void APersonMayCiteASectionAndItIsRecordedAsAPersons()
    {
        var world = NewWorld();
        var draft = NewDraft(world);
        using var scope = GuideCitation.Enter(["GDR-1"]);
        Assert.True(Stage("intent", world, draft).Succeeded);
        Assert.All(Refs(Read(world.Path, draft)), r => Assert.Equal(OperationGuideRefs.Person, r!.By));
    }

    [Fact]
    public void TheDirectSetGlossRouteNeedsAGuideFromAnAgent()
    {
        var world = NewWorld();
        var draft = NewDraft(world);
        var request = new AddSetGlossRequest(world.Path, Version, draft, world.Sense, "en", "eat (demo)");
        using (var agent = Agent())
        {
            var refused = ProposalCommands.AddSetGloss(request);
            Assert.Equal(RefusalCodes.GuideCiteRequired, refused.Refusal!.Code);
            using var scope = GuideCitation.Enter(["GDR-1"]);
            Assert.True(ProposalCommands.AddSetGloss(request).Succeeded);
        }
        Assert.All(Refs(Read(world.Path, draft)), r => Assert.Equal(OperationGuideRefs.Agent, r!.By));
    }

    [Fact]
    public void TheDirectSetGlossRouteLetsAPersonStageWithoutAGuide()
    {
        var world = NewWorld();
        var draft = NewDraft(world);
        Assert.True(ProposalCommands.AddSetGloss(new(world.Path, Version, draft, world.Sense, "en", "eat (demo)")).Succeeded);
    }

    [Fact]
    public void AgentApplyIsRefusedAProposalHoldingAnUncitedAgentOperation()
    {
        var world = NewWorld();
        var draft = NewDraft(world);
        using (GuideCitation.Enter(["GDR-1"]))
        using (Agent())
            Assert.True(Stage("intent", world, draft).Succeeded);
        var operations = Read(world.Path, draft).Operations;
        OperationEnvelope Envelope(DraftOperation operation, OperationGuideRefs? refs) => new(
            CanonicalId.Parse(operation.OperationId), operation.Kind,
            provenance: OperationGuideRefs.Replace(operation.Provenance, refs));
        var proposalId = CanonicalId.Mint("proposal").Value;
        var uncited = operations.Select(operation => Envelope(operation, new(OperationGuideRefs.Agent, []))).ToArray();
        Assert.Null(ProposalCommands.AgentApplyUncitedRefusal(proposalId, uncited));
        using var agent = Agent();
        var refusal = ProposalCommands.AgentApplyUncitedRefusal(proposalId, uncited);
        Assert.Equal(RefusalCodes.ApplyAgentChangesUncited, refusal!.Code);
        var cited = operations.Select(operation => Envelope(operation,
            new(OperationGuideRefs.Agent, [Guid.NewGuid()]))).ToArray();
        Assert.Null(ProposalCommands.AgentApplyUncitedRefusal(proposalId, cited));
    }

    [Theory]
    [InlineData("intent")]
    [InlineData("setgloss")]
    public void AnAgentMayCiteASectionStagedInTheSameDraft(string route)
    {
        var world = NewWorld();
        var draft = NewDraft(world);
        using var agent = Agent();
        var section = ProposalCommands.StageGdrSection(world.Path, "Written with the rule", null, null, null, null, draft);
        Assert.True(section.Succeeded, section.Refusal?.Message);
        using var scope = GuideCitation.Enter([section.Value!.Abbreviation]);
        var outcome = route == "intent"
            ? Stage("intent", world, draft)
            : Erase(ProposalCommands.AddSetGloss(new(world.Path, Version, draft, world.Sense, "en", "eat (demo)")));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var staged = CanonicalId.Parse(section.Value.Id).ToGuid();
        Assert.Contains(Refs(Read(world.Path, draft)), r => r is not null && r.Sections.Contains(staged));
    }

    [Fact]
    public void ASectionNobodyStagedIsStillRefusedInTheDraft()
    {
        var world = NewWorld();
        var draft = NewDraft(world);
        using var agent = Agent();
        using var scope = GuideCitation.Enter(["GDR-77"]);
        Assert.Equal(RefusalCodes.GuideCiteRequired,
            ProposalCommands.AddSetGloss(new(world.Path, Version, draft, world.Sense, "en", "eat (demo)")).Refusal!.Code);
    }

    [Fact]
    public void AuthoringATextNeedsNoGuideFromAnAgent()
    {
        Assert.False(ProposalCommands.CitesGuideSections("compose-author-text"));
        Assert.True(ProposalCommands.CitesGuideSections("compose-author-alternate-form"));
        Assert.True(ProposalCommands.CitesGuideSections("forms transduce"));
    }

    // They stage a Notebook record of a judgment on a finding, not a grammar change, so an agent cites no section.
    [Theory]
    [InlineData("parsimony dispose")]
    [InlineData("parsimony revise")]
    [InlineData("parsimony retract")]
    [InlineData("parsimony negative confirm")]
    [InlineData("parsimony negative retract")]
    public void TheParsimonyDispositionVerbsAreNamedExemptAndNeedNoGuide(string verb)
    {
        Assert.Contains(verb, ProposalCommands.GuideExemptNotebookVerbs);
        Assert.False(ProposalCommands.CitesGuideSections(verb));
        Assert.Contains(SIL.Motif.Commands.Catalog.CommandCatalog.All, command => command.Name == verb);
    }

    [Fact]
    public void ApplyRefusesACitedSectionThatIsGoneUnlessTheProposalCreatesIt()
    {
        var world = NewWorld();
        var draft = NewDraft(world);
        using (GuideCitation.Enter(["GDR-1"]))
        using (Agent())
            Assert.True(Stage("intent", world, draft).Succeeded);
        var operations = Read(world.Path, draft).Operations;
        OperationEnvelope Envelope(DraftOperation operation, Guid cited) => new(
            CanonicalId.Parse(operation.OperationId), operation.Kind,
            provenance: OperationGuideRefs.Replace(operation.Provenance, new(OperationGuideRefs.Agent, [cited])));
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(world.Path, "cite");
        var proposalId = CanonicalId.Mint("proposal").Value;
        var saved = Refs(Read(world.Path, draft)).First()!.Sections.Single();
        Assert.Null(ProposalCommands.ApplyMissingGuideRefusal(project, proposalId,
            operations.Select(operation => Envelope(operation, saved)).ToArray()));
        var gone = ProposalCommands.ApplyMissingGuideRefusal(project, proposalId,
            operations.Select(operation => Envelope(operation, Guid.NewGuid())).ToArray());
        Assert.Equal(RefusalCodes.ApplyGuideSectionMissing, gone!.Code);
        Assert.Contains("guide list", gone.Message);
    }

    [Fact]
    public void AnAgentMayApplyAnOperationStagedBeforeCitationsExisted()
    {
        var world = NewWorld();
        var draft = NewDraft(world);
        Assert.True(Stage("intent", world, draft).Succeeded);
        var operations = Read(world.Path, draft).Operations
            .Select(operation => new OperationEnvelope(CanonicalId.Parse(operation.OperationId), operation.Kind)).ToArray();
        using var agent = Agent();
        Assert.Null(ProposalCommands.AgentApplyUncitedRefusal(CanonicalId.Mint("proposal").Value, operations));
    }
}
