using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// The deletions a Proposal makes by name apply through the commands, with a Dry Run that lists nothing beside them,
/// which is also the form of a Dry Run stored before removals were listed.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class RemovalApplyTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    [Theory]
    [InlineData("compose-remove-alternate-form")]
    [InlineData("compose-delete-inflection-class")]
    [InlineData("compose-delete-phonological-rule")]
    [InlineData("compose-retire-affix-template")]
    [InlineData("compose-retire-affix-slot")]
    public void ANamedDeletionApplies(string verb)
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        object intent = null!;
        Guid removed = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => (intent, removed) = Seed(cache, verb));
        new FwDataProjectLoader().SavePrivate(cache);
        cache.Dispose();
        const string draft = "named-deletion";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Delete one thing"), TestActors.Person).Succeeded);
        var composed = ProposalCommands.ComposeIntent(
            new(path, Version, draft, verb, JsonSerializer.Serialize(intent)), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        Assert.True(DraftRationale.Write(path, Version, draft, "Nothing uses it.").Succeeded);
        var finalized = DraftRationale.Finalize(new(path, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dryRun = DryRunJobRunner.Run(path, Version, finalized.Value!.ProposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        Assert.DoesNotContain(dryRun.Value!.Effects, effect => effect.Field == RemovedObjectViews.Field);

        var applied = ProposalCommands.Apply(new ApplyRequest(
            path, Version, finalized.Value.ProposalId, TestActors.Person, Force: true));

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        using var after = new FwDataProjectLoader().LoadScratchCopy(path);
        Assert.False(after.ServiceLocator.GetInstance<ICmObjectRepository>().IsValidObjectId(removed));
    }

    private (object Intent, Guid Removed) Seed(LcmCache cache, string verb)
    {
        var services = cache.ServiceLocator;
        var category = services.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
        switch (verb)
        {
            case "compose-remove-alternate-form":
            {
                var stem = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var lexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = lexeme;
                lexeme.MorphTypeRA = stem;
                lexeme.Form.set_String(cache.DefaultVernWs, "tuig");
                var alternate = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.AlternateFormsOS.Add(alternate);
                alternate.MorphTypeRA = stem;
                alternate.Form.set_String(cache.DefaultVernWs, "tinuig");
                return (new { entry = Id(entry.Guid), form = Id(alternate.Guid) }, alternate.Guid);
            }
            case "compose-delete-inflection-class":
            {
                var inflectionClass = services.GetInstance<IMoInflClassFactory>().Create();
                category.InflectionClassesOC.Add(inflectionClass);
                inflectionClass.Name.set_String(cache.DefaultAnalWs, "weak");
                return (new { inflectionClass = Id(inflectionClass.Guid), expectedName = "weak" }, inflectionClass.Guid);
            }
            case "compose-delete-phonological-rule":
            {
                var rule = services.GetInstance<IPhRegularRuleFactory>().Create();
                cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
                rule.Name.set_String(cache.DefaultAnalWs, "raise");
                return (new { target = Id(rule.Guid), expectedName = "raise" }, rule.Guid);
            }
            case "compose-retire-affix-template":
            {
                var template = services.GetInstance<IMoInflAffixTemplateFactory>().Create();
                category.AffixTemplatesOS.Add(template);
                return (new { template = Id(template.Guid) }, template.Guid);
            }
            default:
            {
                var slot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
                category.AffixSlotsOC.Add(slot);
                return (new { slot = Id(slot.Guid) }, slot.Guid);
            }
        }
    }

    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;
}
