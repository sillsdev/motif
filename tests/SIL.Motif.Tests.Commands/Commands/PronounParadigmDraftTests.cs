using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Operations;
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
        new FwDataProjectLoader().Save(cache);
        var path = cache.ProjectId.Path;
        Assert.True(ProposalCommands.New(new(path, Version, "case", "Case paradigm")).Succeeded);

        var feature = ProposalCommands.ComposeIntent(new(path, Version, "case", "compose-author-inflection-feature",
            JsonSerializer.Serialize(new
            {
                name = "Case", ws = anal, values = new[] { new { name = "NOM" }, new { name = "GEN" } },
                categories = new[] { category },
            })));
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
            JsonSerializer.Serialize(Suffix(gen))));
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Contains(staged.Value!.Operations, operation => operation.Kind == MoInflAffMsaInflFeatsOperationKinds.CreateInflFeats);

        var missing = CanonicalId.FromGuid(Guid.NewGuid()).Value;
        var refused = ProposalCommands.ComposeIntent(new(path, Version, "case", "compose-author-lexical-entry",
            JsonSerializer.Serialize(Suffix(missing))));
        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.InflectionUnknownFeatureValue, refused.Refusal!.Code);
        Assert.Equal(missing, refused.Refusal.Facts["value"]);
    }

    [Fact]
    public void AnUnknownCategoryOnAFeatureIsRefusedByCodeNamingIt()
    {
        using var cache = pristine.NewScratch();
        var anal = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        new FwDataProjectLoader().Save(cache);
        var path = cache.ProjectId.Path;
        Assert.True(ProposalCommands.New(new(path, Version, "case", "Case paradigm")).Succeeded);
        var missing = CanonicalId.FromGuid(Guid.NewGuid()).Value;

        var refused = ProposalCommands.ComposeIntent(new(path, Version, "case", "compose-author-inflection-feature",
            JsonSerializer.Serialize(new
            {
                name = "Case", ws = anal, values = new[] { new { name = "NOM" } }, categories = new[] { missing },
            })));

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.InflectionUnknownCategory, refused.Refusal!.Code);
        Assert.Equal(missing, refused.Refusal.Facts["category"]);
    }
}
