using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The compound-member retarget, the affix category edit and the compound-rule delete compose on every route, for an agent too.</summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class CompoundAndMsaRetargetDraftTests(PristineProjectFixture pristine)
{
    private static string Version => MotifProductVersion.CurrentText;
    private static int _drafts;

    private sealed record World(string Path, string Rule, string Noun, string Verb, string Affix);

    private World Project()
    {
        using var cache = pristine.NewScratch();
        string rule = "", noun = "", verb = "", affix = "";
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var factory = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>();
            var nounCategory = factory.Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(nounCategory);
            nounCategory.Name.set_String(cache.DefaultAnalWs, "Noun");
            var verbCategory = factory.Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(verbCategory);
            verbCategory.Name.set_String(cache.DefaultAnalWs, "Verb");
            (noun, verb) = (CanonicalId.FromGuid(nounCategory.Guid).Value, CanonicalId.FromGuid(verbCategory.Guid).Value);
            var morphology = cache.LangProject.MorphologicalDataOA;
            var made = cache.ServiceLocator.GetInstance<IMoEndoCompoundFactory>().Create();
            morphology.CompoundRulesOS.Add(made);
            made.Name.set_String(cache.DefaultAnalWs, "N+N");
            var stems = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>();
            made.LeftMsaOA = stems.Create();
            made.LeftMsaOA.PartOfSpeechRA = nounCategory;
            made.RightMsaOA = stems.Create();
            made.RightMsaOA.PartOfSpeechRA = nounCategory;
            made.OverridingMsaOA = stems.Create();
            rule = CanonicalId.FromGuid(made.Guid).Value;
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
            var infl = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(infl);
            infl.PartOfSpeechRA = nounCategory;
            affix = CanonicalId.FromGuid(infl.Guid).Value;
        });
        SeededGdrs.Seed(cache);
        new FwDataProjectLoader().SavePrivate(cache);
        return new(cache.ProjectId.Path, rule, noun, verb, affix);
    }

    private static (string Verb, object Intent)[] Intents(World world) =>
    [
        ("compose-edit-compound-rule", new { target = world.Rule, leftPartOfSpeech = world.Verb }),
        ("compose-edit-affix-part-of-speech", new { target = world.Affix, expectedPartOfSpeech = world.Noun, partOfSpeech = world.Verb }),
        ("compose-delete-compound-rule", new { target = world.Rule, expectedName = "N+N" }),
    ];

    private static CommandOutcome<object> Erase<T>(CommandOutcome<T> outcome) where T : class =>
        outcome.Succeeded ? CommandOutcome<object>.Success(outcome.Value!) : CommandOutcome<object>.Refused(outcome.Refusal!);

    private static CommandOutcome<object> Run(string route, World world, string verb, object intent, bool autonomous,
        Actor? actor = null)
    {
        actor ??= TestActors.Person;
        using var guide = GuideCitation.Enter(["GDR-1"]);
        var draft = "retarget-" + Interlocked.Increment(ref _drafts);
        Assert.True(ProposalCommands.New(new(world.Path, Version, draft, "Retarget"), actor).Succeeded);
        var json = JsonSerializer.Serialize(intent);
        switch (route)
        {
            case "compose":
                using (var document = JsonDocument.Parse(json))
                    return Erase(ProposalCommands.Compose(new ComposeRequest(world.Path, Version, draft,
                        [new ComposeStepRequest(verb, document.RootElement.Clone())], null, autonomous), actor));
            case "batch":
                return Erase(ProposalCommands.ComposeBatch(new ComposeBatchRequest(world.Path, Version, draft,
                    "{\"intents\":[{\"verb\":\"" + verb + "\",\"intent\":" + json + "}]}", null, false, autonomous), actor));
            default:
                return Erase(ProposalCommands.ComposeIntent(new ComposeIntentRequest(world.Path, Version, draft, verb, json, null, autonomous), actor));
        }
    }

    [Theory]
    [InlineData("compose", false)]
    [InlineData("batch", false)]
    [InlineData("intent", false)]
    [InlineData("compose", true)]
    [InlineData("batch", true)]
    [InlineData("intent", true)]
    public void EachVerbStagesOnEveryRouteForAPersonAndForAnAgent(string route, bool autonomous)
    {
        var world = Project();
        foreach (var (verb, intent) in Intents(world))
        {
            var result = Run(route, world, verb, intent, autonomous);
            Assert.True(result.Succeeded, $"{verb} over {route} (autonomous {autonomous}): {result.Refusal?.Code} {result.Refusal?.Message}");
        }
    }

    [Fact]
    public void AnMcpCallerStagesTheVerbsToo()
    {
        var world = Project();
        foreach (var (verb, intent) in Intents(world))
        {
            var result = Run("batch", world, verb, intent, autonomous: false, TestActors.McpAs("lane/agent/session"));
            Assert.True(result.Succeeded, $"{verb}: {result.Refusal?.Code} {result.Refusal?.Message}");
        }
    }

    [Fact]
    public void ARetargetOfACompoundMemberAndAnAffixStagesOneOperationEachInOneBatch()
    {
        var world = Project();
        var draft = "warnings-" + Interlocked.Increment(ref _drafts);
        Assert.True(ProposalCommands.New(new(world.Path, Version, draft, "Warn"), TestActors.Person).Succeeded);
        var batch = ProposalCommands.ComposeBatch(new(world.Path, Version, draft, JsonSerializer.Serialize(new
        {
            intents = new object[]
            {
                new { verb = "compose-edit-compound-rule", intent = new { target = world.Rule, rightPartOfSpeech = world.Verb } },
                new { verb = "compose-edit-affix-part-of-speech", intent = new { target = world.Affix, expectedPartOfSpeech = world.Noun, partOfSpeech = world.Verb } },
            },
        })), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        Assert.Equal(2, batch.Value!.Intents.Count);
        Assert.Equal(2, batch.Value.OperationCount);
    }
}
