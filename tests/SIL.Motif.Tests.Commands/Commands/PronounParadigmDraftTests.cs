using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Store;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The case-paradigm fields of three compose verbs, reached through a Draft the way a lane calls them.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class PronounParadigmDraftTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    [Fact]
    public void AFeatureWithCategoriesAndAnAffixWithInflFeatsComposeInOneDraftAndAnUnknownValueIsRefusedByCode()
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;
        var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var anal = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        Assert.True(ProposalCommands.New(new(path, Version, "case", "Case paradigm"), TestActors.Person).Succeeded);

        var feature = ProposalCommands.ComposeIntent(new(path, Version, "case", "compose-author-inflection-feature",
            JsonSerializer.Serialize(new
            {
                name = "Case", ws = anal, values = new[] { new { name = "NOM" }, new { name = "GEN" } },
                categories = new[] { category },
            })), TestActors.Person);
        Assert.True(feature.Succeeded, feature.Refusal?.Message);
        Assert.Contains(feature.Value!.Operations, operation => operation.Kind == PartOfSpeechInflectableFeatsOperationKinds.AddRefInflectableFeats);
        var featureId = feature.Value.CreatedObjects.Single(item => item.Kind == FsFeatureSystemFeaturesOperationKinds.Create).Id;
        var gen = feature.Value.CreatedObjects.Where(item => item.Kind == FsClosedFeatureValuesOperationKinds.Create).Last().Id;

        object Suffix(object value) => new
        {
            form = "n", formWs = vern, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphSuffix).Value,
            gloss = "gen", analysisWs = anal,
            msa = new { kind = "inflectional", category, inflFeats = new[] { new { feature = featureId, value } } },
        };
        var staged = ProposalCommands.ComposeIntent(new(path, Version, "case", "compose-author-lexical-entry",
            JsonSerializer.Serialize(Suffix(gen))), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Contains(staged.Value!.Operations, operation => operation.Kind == MoInflAffMsaInflFeatsOperationKinds.CreateInflFeats);

        var missing = CanonicalId.FromGuid(Guid.NewGuid()).Value;
        var refused = ProposalCommands.ComposeIntent(new(path, Version, "case", "compose-author-lexical-entry",
            JsonSerializer.Serialize(Suffix(missing))), TestActors.Person);
        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.InflectionUnknownFeatureValue, refused.Refusal!.Code);
        Assert.Equal(missing, refused.Refusal.Facts["value"]);
    }

    [Fact]
    public void AnUnknownCategoryOnAFeatureIsRefusedByCodeNamingIt()
    {
        using var cache = pristine.NewScratch();
        var anal = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        Assert.True(ProposalCommands.New(new(path, Version, "case", "Case paradigm"), TestActors.Person).Succeeded);
        var missing = CanonicalId.FromGuid(Guid.NewGuid()).Value;

        var refused = ProposalCommands.ComposeIntent(new(path, Version, "case", "compose-author-inflection-feature",
            JsonSerializer.Serialize(new
            {
                name = "Case", ws = anal, values = new[] { new { name = "NOM" } }, categories = new[] { missing },
            })), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.InflectionUnknownCategory, refused.Refusal!.Code);
        Assert.Equal(missing, refused.Refusal.Facts["category"]);
    }

    [Fact]
    public void AStemNameParadigmComposesInOneDraftCallAndAnUnknownAllomorphIsRefusedByCode()
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;
        var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var anal = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        Assert.True(ProposalCommands.New(new(path, Version, "case", "Case paradigm"), TestActors.Person).Succeeded);
        var feature = ProposalCommands.ComposeIntent(new(path, Version, "case", "compose-author-inflection-feature",
            JsonSerializer.Serialize(new { name = "Case", ws = anal, values = new[] { new { name = "GEN" } }, categories = new[] { category } })), TestActors.Person);
        var featureId = feature.Value!.CreatedObjects.Single(item => item.Kind == FsFeatureSystemFeaturesOperationKinds.Create).Id;
        var gen = feature.Value.CreatedObjects.Single(item => item.Kind == FsClosedFeatureValuesOperationKinds.Create).Id;
        var morphStem = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value;
        var stem = ProposalCommands.ComposeIntent(new(path, Version, "case", "compose-author-lexical-entry",
            JsonSerializer.Serialize(new { form = "he", formWs = vern, morphType = morphStem, gloss = "it", analysisWs = anal,
                msa = new { kind = "stem", category } })), TestActors.Person);
        var entry = stem.Value!.CreatedObjects.Single(item => item.Kind == LexDbEntriesOperationKinds.Create).Id;
        var oblique = ProposalCommands.ComposeIntent(new(path, Version, "case", "compose-author-alternate-form",
            JsonSerializer.Serialize(new { entry, form = "ob", formWs = vern, morphType = morphStem })), TestActors.Person);
        var allomorph = oblique.Value!.CreatedObjects.Single(item => item.Kind == LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms).Id;
        var suffix = ProposalCommands.ComposeIntent(new(path, Version, "case", "compose-author-lexical-entry",
            JsonSerializer.Serialize(new { form = "n", formWs = vern, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphSuffix).Value,
                gloss = "gen", analysisWs = anal, msa = new { kind = "inflectional", category } })), TestActors.Person);
        var msa = suffix.Value!.CreatedObjects.Single(item => item.Kind == LexEntryMorphoSyntaxAnalysesOperationKinds.Create).Id;
        object Choice(string value) => new { feature = featureId, value };
        object Paradigm(string allomorphId) => new
        {
            category, name = "OBL", ws = anal, regions = new[] { new { choices = new[] { Choice(gen) } } },
            allomorphs = new[] { allomorphId },
            affixes = new[] { new { msa, inflFeats = new[] { Choice(gen) } } },
        };

        var composed = ProposalCommands.ComposeIntent(new(path, Version, "case", "compose-author-stem-name-paradigm",
            JsonSerializer.Serialize(Paradigm(allomorph))), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        Assert.Contains(composed.Value!.Operations, operation => operation.Kind == MoStemAllomorphStemNameOperationKinds.SetStemName);
        Assert.Contains(composed.Value.Operations, operation => operation.Kind == MoInflAffMsaInflFeatsOperationKinds.CreateInflFeats);

        var missing = CanonicalId.FromGuid(Guid.NewGuid()).Value;
        var refused = ProposalCommands.ComposeIntent(new(path, Version, "case", "compose-author-stem-name-paradigm",
            JsonSerializer.Serialize(Paradigm(missing))), TestActors.Person);
        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.InflectionUnknownAllomorph, refused.Refusal!.Code);
        Assert.Equal(missing, refused.Refusal.Facts["allomorph"]);
    }

    [Fact]
    public void ARefusedStemNameParadigmLeavesTheDraftUnchanged()
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;
        var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var anal = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        Assert.True(ProposalCommands.New(new(path, Version, "late", "Late refusal"), TestActors.Person).Succeeded);
        var feature = ProposalCommands.ComposeIntent(new(path, Version, "late", "compose-author-inflection-feature",
            JsonSerializer.Serialize(new { name = "Case", ws = anal, values = new[] { new { name = "GEN" }, new { name = "NOM" } },
                categories = new[] { category } })), TestActors.Person);
        var featureId = feature.Value!.CreatedObjects.Single(item => item.Kind == FsFeatureSystemFeaturesOperationKinds.Create).Id;
        var values = feature.Value.CreatedObjects.Where(item => item.Kind == FsClosedFeatureValuesOperationKinds.Create).Select(item => item.Id).ToArray();
        var morphStem = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value;
        var stem = ProposalCommands.ComposeIntent(new(path, Version, "late", "compose-author-lexical-entry",
            JsonSerializer.Serialize(new { form = "he", formWs = vern, morphType = morphStem, gloss = "it", analysisWs = anal,
                msa = new { kind = "stem", category } })), TestActors.Person);
        var entry = stem.Value!.CreatedObjects.Single(item => item.Kind == LexDbEntriesOperationKinds.Create).Id;
        var oblique = ProposalCommands.ComposeIntent(new(path, Version, "late", "compose-author-alternate-form",
            JsonSerializer.Serialize(new { entry, form = "ob", formWs = vern, morphType = morphStem })), TestActors.Person);
        var allomorph = oblique.Value!.CreatedObjects.Single(item => item.Kind == LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms).Id;
        var suffix = ProposalCommands.ComposeIntent(new(path, Version, "late", "compose-author-lexical-entry",
            JsonSerializer.Serialize(new { form = "n", formWs = vern, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphSuffix).Value,
                gloss = "nom", analysisWs = anal, msa = new { kind = "inflectional", category } })), TestActors.Person);
        var msa = suffix.Value!.CreatedObjects.Single(item => item.Kind == LexEntryMorphoSyntaxAnalysesOperationKinds.Create).Id;
        int Count()
        {
            using var database = ProjectMotifDatabase.Open(path);
            return ProposalCommands.DeserializeDraft(new ProposalRepository(database).GetDraft("late").ProposalJson!).Operations.Count;
        }
        var before = Count();

        var refused = ProposalCommands.ComposeIntent(new(path, Version, "late", "compose-author-stem-name-paradigm",
            JsonSerializer.Serialize(new
            {
                category, name = "OBL", ws = anal, regions = new[] { new { choices = new[] { new { feature = featureId, value = values[0] } } } },
                allomorphs = new[] { allomorph },
                affixes = new[] { new { msa, inflFeats = new[] { new { feature = featureId, value = values[1] } } } },
            })), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.InflectionAffixOutsideStemName, refused.Refusal!.Code);
        Assert.Equal(before, Count());
    }
}
