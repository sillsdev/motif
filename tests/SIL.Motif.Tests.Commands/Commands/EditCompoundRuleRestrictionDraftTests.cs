using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class EditCompoundRuleRestrictionDraftTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";
    private const string Verb = "compose-edit-compound-rule";

    [Fact]
    public void TwoEditsOfOneRulesMembersInOneDraftNeverUnionAndConflictPlainly()
    {
        var (path, rule, first, second, third) = Project();
        Assert.True(ProposalCommands.New(new(path, Version, "twice", "Edit twice"), TestActors.Person).Succeeded);

        var one = Compose(path, new { target = rule, leftExceptionFeatures = new[] { first } });
        Assert.True(one.Succeeded, one.Refusal?.Message);
        var two = Compose(path, new { target = rule, leftExceptionFeatures = new[] { second } });
        var other = Compose(path, new { target = rule, rightExceptionFeatures = new[] { third } });
        Assert.True(other.Succeeded, other.Refusal?.Message);
        var finalized = ProposalCommands.Finalize(new(path, Version, "twice"));

        var conflict = two.Succeeded ? finalized.Refusal : two.Refusal;
        Assert.True(conflict is not null, $"both edits were accepted and the Draft finalized: {two.Succeeded}/{finalized.Succeeded}");
        Assert.False(string.IsNullOrWhiteSpace(conflict!.Message));
    }

    [Fact]
    public void RestrictingAMemberToAFeatureNoStemCarriesIsAdvisedAtCompose()
    {
        var (path, rule, first, _, _) = Project();
        Assert.True(ProposalCommands.New(new(path, Version, "advice", "Edit"), TestActors.Person).Succeeded);

        var batch = ProposalCommands.ComposeBatch(new(path, Version, "advice",
            "{\"intents\":[{\"verb\":\"compose-edit-compound-rule\",\"intent\":{\"target\":\"" + rule + "\",\"leftExceptionFeatures\":[\"" + first + "\"]}}]}"), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var advisory = Assert.Single(batch.Value!.Advisories!, a => a.Code == ComposeAdvisoryCodes.CompoundFeatureNoStem);
        Assert.Contains("carries any of the exception features", advisory.Message);
    }

    [Theory]
    [InlineData("inflectBeforeCompounding", true)]
    [InlineData("deriveBeforeCompounding", true)]
    [InlineData("deriveBeforeCompounding", false)]
    public void TurningABeforeCompoundingOptionOnIsAdvisedAsNotHonouredByPanGloss(string option, bool value)
    {
        var (path, rule, _, _, _) = Project();
        Assert.True(ProposalCommands.New(new(path, Version, "before", "Edit"), TestActors.Person).Succeeded);

        var batch = ProposalCommands.ComposeBatch(new(path, Version, "before",
            "{\"intents\":[{\"verb\":\"compose-edit-compound-rule\",\"intent\":{\"target\":\"" + rule + "\",\"" + option + "\":" +
            (value ? "true" : "false") + "}}]}"), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var advisories = (batch.Value!.Advisories ?? []).Where(a => a.Code == ComposeAdvisoryCodes.CompoundBeforeCompoundingNotHonoured).ToArray();
        if (!value) { Assert.Empty(advisories); return; }
        var advisory = Assert.Single(advisories);
        Assert.Contains(option, advisory.Message);
        Assert.Contains("grammar.compound-rule.before-compounding-not-honoured", advisory.Message);
    }

    private (string Path, string Rule, string First, string Second, string Third) Project()
    {
        using var cache = pristine.NewScratch();
        var noun = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
        string rule = "", f1 = "", f2 = "", f3 = "";
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var morphology = cache.LangProject.MorphologicalDataOA;
            morphology.ProdRestrictOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            var ids = new List<string>();
            foreach (var name in new[] { "F1", "F2", "F3" })
            {
                var feature = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
                morphology.ProdRestrictOA.PossibilitiesOS.Add(feature);
                feature.Name.set_String(cache.DefaultAnalWs, name);
                ids.Add(CanonicalId.FromGuid(feature.Guid).Value);
            }
            (f1, f2, f3) = (ids[0], ids[1], ids[2]);
            var made = cache.ServiceLocator.GetInstance<IMoEndoCompoundFactory>().Create();
            morphology.CompoundRulesOS.Add(made);
            var stems = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>();
            made.LeftMsaOA = stems.Create();
            made.LeftMsaOA.PartOfSpeechRA = noun;
            made.RightMsaOA = stems.Create();
            made.RightMsaOA.PartOfSpeechRA = noun;
            made.OverridingMsaOA = stems.Create();
            rule = CanonicalId.FromGuid(made.Guid).Value;
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return (cache.ProjectId.Path, rule, f1, f2, f3);
    }

    private static CommandOutcome<ComposedOperationsResponse> Compose(string path, object intent) =>
        ProposalCommands.ComposeIntent(new(path, Version, "twice", Verb, JsonSerializer.Serialize(intent)), TestActors.Person);
}
