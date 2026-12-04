using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.HandAnalysis;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class ReadingIdentityResolverTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly SeededProject _seed;
    private readonly string _before;

    public ReadingIdentityResolverTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _seed = pristine.Seed;
        _before = pristine.CopyProjectFile();
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    private (string Form, string Msa, string? InflType)[] Reading()
    {
        var entry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_seed.FirstEntryId);
        return [(entry.LexemeFormOA.Guid.ToString(), entry.MorphoSyntaxAnalysesOC.First().Guid.ToString(), null)];
    }

    private string TagTheMsaWithAFeature()
    {
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var services = _cache.ServiceLocator;
            _cache.LangProject.MsFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();
            var feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
            _cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feature);
            feature.Name.set_String(_cache.DefaultAnalWs, "tam");
            feature.Abbreviation.set_String(_cache.DefaultAnalWs, "tam");
            var value = services.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(value);
            value.Name.set_String(_cache.DefaultAnalWs, "tense");
            value.Abbreviation.set_String(_cache.DefaultAnalWs, "tense");
            var msa = (IMoStemMsa)_cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_seed.FirstEntryId)
                .MorphoSyntaxAnalysesOC.First();
            var structure = services.GetInstance<IFsFeatStrucFactory>().Create();
            msa.MsFeaturesOA = structure;
            var specification = services.GetInstance<IFsClosedValueFactory>().Create();
            structure.FeatureSpecsOC.Add(specification);
            specification.FeatureRA = feature;
            specification.ValueRA = value;
        });
        new FwDataProjectLoader().Save(_cache);
        return _cache.ProjectId.Path;
    }

    [Fact]
    public void AFeatureOnlyChangeChangesTheIdentityAndAnUnchangedProjectKeepsIt()
    {
        var reading = Reading();
        var after = TagTheMsaWithAFeature();

        using var was = ReadingIdentityResolver.Open(_before);
        using var again = ReadingIdentityResolver.Open(_before);
        using var now = ReadingIdentityResolver.Open(after);

        Assert.Equal(was.Identity(reading), again.Identity(reading));
        Assert.NotEqual(was.Identity(reading), now.Identity(reading));
    }
}
