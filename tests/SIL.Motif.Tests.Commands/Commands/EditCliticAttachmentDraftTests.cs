using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class EditCliticAttachmentDraftTests(PristineProjectFixture pristine)
{
    [Fact]
    public void OneDraftSetsEncliticThenAttachmentAndDryRunsWithoutRefusal()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
        var form = CanonicalId.FromGuid(entry.LexemeFormOA.Guid).Value;
        var msa = CanonicalId.FromGuid(entry.SensesOS[0].MorphoSyntaxAnalysisRA.Guid).Value;
        string noun = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var category = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(category);
            category.Name.set_String(cache.DefaultAnalWs, "Noun");
            noun = CanonicalId.FromGuid(category.Guid).Value;
        });
        new FwDataProjectLoader().SavePrivate(cache);
        var created = ProposalCommands.New(new(path, "test", "clitic", "Clitic"), TestActors.Person);
        Assert.True(created.Succeeded);
        var steps = JsonSerializer.Serialize(new
        {
            intents = new object[]
            {
                new { verb = "compose-edit-morph-type", intent = new { target = form,
                    morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphEnclitic).Value } },
                new { verb = "compose-edit-clitic-attachment", intent = new { target = msa,
                    expectedCategories = Array.Empty<string>(), categories = new[] { noun } } },
            },
        });
        var composed = ProposalCommands.ComposeBatch(new(path, "test", "clitic", steps), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        var dry = DryRunJobRunner.Run(path, "test", created.Value!.ProposalId);
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
    }

    [Fact]
    public void ANonCliticTargetIsRefusedWithItsCatalogueCodeOnTheSingleVerb()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
        var msa = CanonicalId.FromGuid(entry.SensesOS[0].MorphoSyntaxAnalysisRA.Guid).Value;
        new FwDataProjectLoader().SavePrivate(cache);
        Assert.True(ProposalCommands.New(new(path, "test", "no-clitic", "Clitic"), TestActors.Person).Succeeded);
        var intent = JsonSerializer.Serialize(new { target = msa, expectedCategories = Array.Empty<string>(),
            categories = Array.Empty<string>() });
        var refused = ProposalCommands.ComposeIntent(new(path, "test", "no-clitic", "compose-edit-clitic-attachment", intent), TestActors.Person);
        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.CliticAttachmentNotClitic, refused.Refusal!.Code);
    }

    [Fact]
    public void AuthoringEncliticsWithFromPartsOfSpeechDryRunsDistinguishesHostsAndRefusesNonClitic()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var anal = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var baseCategory = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;
        string hostA = null!;
        string hostB = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var factory = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>();
            var posA = factory.Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(posA);
            posA.Name.set_String(cache.DefaultAnalWs, "SyntheticHostA");
            hostA = CanonicalId.FromGuid(posA.Guid).Value;
            var posB = factory.Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(posB);
            posB.Name.set_String(cache.DefaultAnalWs, "SyntheticHostB");
            hostB = CanonicalId.FromGuid(posB.Guid).Value;
        });
        new FwDataProjectLoader().SavePrivate(cache);
        var created = ProposalCommands.New(new(path, "test", "author-clitic", "Author clitic"), TestActors.Person);
        Assert.True(created.Succeeded);

        string Entry(string morphType, string host) => JsonSerializer.Serialize(new
        {
            form = "za", formWs = vern, morphType, gloss = "clitic-gloss", analysisWs = anal,
            msa = new { kind = "stem", category = baseCategory, fromPartsOfSpeech = new[] { host } },
        });
        var enclitic = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphEnclitic).Value;
        var first = ProposalCommands.ComposeIntent(
            new(path, "test", "author-clitic", "compose-author-lexical-entry", Entry(enclitic, hostA)), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        Assert.Contains(first.Value!.Operations,
            op => op.Kind == SIL.Motif.Runner.Operations.MoStemMsaFromPartsOfSpeechOperationKinds.AddRefFromPartsOfSpeech);

        var second = ProposalCommands.ComposeIntent(
            new(path, "test", "author-clitic", "compose-author-lexical-entry", Entry(enclitic, hostB)), TestActors.Person);
        Assert.True(second.Succeeded, second.Refusal?.Message);

        var dry = DryRunJobRunner.Run(path, "test", created.Value!.ProposalId);
        Assert.True(dry.Succeeded, dry.Refusal?.Message);

        var stem = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value;
        var refused = ProposalCommands.ComposeIntent(
            new(path, "test", "author-clitic", "compose-author-lexical-entry", Entry(stem, hostA)), TestActors.Person);
        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.CliticAttachmentNotClitic, refused.Refusal!.Code);
    }
}
