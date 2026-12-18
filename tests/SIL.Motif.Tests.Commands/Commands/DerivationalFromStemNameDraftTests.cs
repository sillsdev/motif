using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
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

/// <summary>Setting and clearing a derivational affix's From Stem Name composes on every route, for an agent too.</summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class DerivationalFromStemNameDraftTests(PristineProjectFixture pristine)
{
    private const string Verb = "compose-edit-derivational-affix-restriction";
    private static string Version => MotifProductVersion.CurrentText;
    private static int _drafts;

    private sealed record World(string Path, string Msa, string StemName, string ForeignStemName);

    private World Project(bool alreadyNamed = false)
    {
        using var cache = pristine.NewScratch();
        string msa = "", stemName = "", foreign = "";
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var categories = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>();
            var verb = categories.Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(verb);
            verb.Name.set_String(cache.DefaultAnalWs, "Verb");
            var noun = categories.Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(noun);
            noun.Name.set_String(cache.DefaultAnalWs, "Noun");
            var names = cache.ServiceLocator.GetInstance<IMoStemNameFactory>();
            var own = names.Create();
            verb.StemNamesOC.Add(own);
            own.Name.set_String(cache.DefaultAnalWs, "V Imprt.Du1 stem");
            var other = names.Create();
            noun.StemNamesOC.Add(other);
            other.Name.set_String(cache.DefaultAnalWs, "N stem");
            var prefix = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphPrefix);
            var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create(prefix,
                TsStringUtils.MakeString("pag", cache.DefaultVernWs), "agentive",
                new SandboxGenericMSA { MsaType = MsaType.kDeriv, MainPOS = verb, SecondaryPOS = noun });
            var derivational = (IMoDerivAffMsa)entry.MorphoSyntaxAnalysesOC.Single();
            if (alreadyNamed) derivational.FromStemNameRA = own;
            (msa, stemName, foreign) = (CanonicalId.FromGuid(derivational.Guid).Value,
                CanonicalId.FromGuid(own.Guid).Value, CanonicalId.FromGuid(other.Guid).Value);
        });
        SeededGdrs.Seed(cache);
        new FwDataProjectLoader().SavePrivate(cache);
        return new(cache.ProjectId.Path, msa, stemName, foreign);
    }

    private static CommandOutcome<object> Erase<T>(CommandOutcome<T> outcome) where T : class =>
        outcome.Succeeded ? CommandOutcome<object>.Success(outcome.Value!) : CommandOutcome<object>.Refused(outcome.Refusal!);

    private static CommandOutcome<object> Run(string route, World world, object intent, bool autonomous,
        Actor? actor = null)
    {
        actor ??= TestActors.Person;
        var draft = "from-stem-name-" + Interlocked.Increment(ref _drafts);
        Assert.True(ProposalCommands.New(new(world.Path, Version, draft, "From stem name"), actor).Succeeded);
        var json = JsonSerializer.Serialize(intent);
        using var guide = GuideCitation.Enter(["GDR-1"]);
        switch (route)
        {
            case "compose":
                using (var document = JsonDocument.Parse(json))
                    return Erase(ProposalCommands.Compose(new ComposeRequest(world.Path, Version, draft,
                        [new ComposeStepRequest(Verb, document.RootElement.Clone())], null, autonomous), actor));
            case "batch":
                return Erase(ProposalCommands.ComposeBatch(new ComposeBatchRequest(world.Path, Version, draft,
                    "{\"intents\":[{\"verb\":\"" + Verb + "\",\"intent\":" + json + "}]}", null, false, autonomous), actor));
            default:
                return Erase(ProposalCommands.ComposeIntent(new ComposeIntentRequest(world.Path, Version, draft, Verb, json, null, autonomous), actor));
        }
    }

    [Theory]
    [InlineData("compose", false)]
    [InlineData("batch", false)]
    [InlineData("intent", false)]
    [InlineData("compose", true)]
    [InlineData("batch", true)]
    [InlineData("intent", true)]
    public void SetAndClearStageOnEveryRouteForAPersonAndForAnAgent(string route, bool autonomous)
    {
        var world = Project();
        var set = Run(route, world, new { msa = world.Msa, fromStemName = world.StemName }, autonomous);
        Assert.True(set.Succeeded, $"set over {route} (autonomous {autonomous}): {set.Refusal?.Code} {set.Refusal?.Message}");
        var named = Project(alreadyNamed: true);
        var clear = Run(route, named, new { msa = named.Msa, clearFromStemName = true }, autonomous);
        Assert.True(clear.Succeeded,
            $"clear over {route} (autonomous {autonomous}): {clear.Refusal?.Code} {clear.Refusal?.Message}");
    }

    [Fact]
    public void AnMcpCallerStagesTheSetThroughABatch()
    {
        var world = Project();
        var result = Run("batch", world, new { msa = world.Msa, fromStemName = world.StemName }, autonomous: false,
            TestActors.McpAs("lane/agent/session"));
        Assert.True(result.Succeeded, $"{result.Refusal?.Code} {result.Refusal?.Message}");
    }

    [Fact]
    public void AStemNameOfAnotherCategoryIsRefusedOnTheBatchRouteWithItsCodeAndFacts()
    {
        var world = Project();

        var result = Run("batch", world, new { msa = world.Msa, fromStemName = world.ForeignStemName }, autonomous: true);

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.InflectionStemNameWrongCategory, result.Refusal!.Code);
        Assert.Equal(world.ForeignStemName, result.Refusal.Facts!["stemName"]);
    }

    [Fact]
    public void TheVerbIsADraftClassCommandAnAgentMayCall()
    {
        var command = CommandCatalog.All.Single(item => item.Name == Verb);

        Assert.Equal(AgentClass.Draft, command.Agent);
    }
}
