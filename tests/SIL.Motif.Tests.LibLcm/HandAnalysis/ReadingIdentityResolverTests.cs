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
        new FwDataProjectLoader().SavePrivate(_cache);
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

    // The first entry gains a second allomorph; a second entry has a stem MSA of its own.
    private (string Path, string First, string Alternate, string Msa, string Other, string OtherMsa, string Entry) AddAnAllomorphAndAnEntry()
    {
        string alternate = "", other = "", otherMsa = "";
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var services = _cache.ServiceLocator;
            var entry = services.GetInstance<ILexEntryRepository>().GetObject(_seed.FirstEntryId);
            var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.AlternateFormsOS.Add(form);
            form.Form.set_String(_cache.DefaultVernWs, "alt");
            alternate = form.Guid.ToString();
            var second = services.GetInstance<ILexEntryFactory>().Create();
            var secondForm = services.GetInstance<IMoStemAllomorphFactory>().Create();
            second.LexemeFormOA = secondForm;
            secondForm.Form.set_String(_cache.DefaultVernWs, "other");
            var msa = services.GetInstance<IMoStemMsaFactory>().Create();
            second.MorphoSyntaxAnalysesOC.Add(msa);
            other = secondForm.Guid.ToString();
            otherMsa = msa.Guid.ToString();
        });
        new FwDataProjectLoader().SavePrivate(_cache);
        var reading = Reading()[0];
        return (_cache.ProjectId.Path, reading.Form, alternate, reading.Msa, other, otherMsa,
            _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_seed.FirstEntryId).Guid.ToString());
    }

    [Fact]
    public void TwoAllomorphsOfOneEntryAndAnalysisShareAMorphsIdentityButNotAnAllomorphsOne()
    {
        var project = AddAnAllomorphAndAnEntry();
        using var resolver = ReadingIdentityResolver.Open(project.Path);
        (string, string, string?)[] Of(string form, string msa) => [(form, msa, null)];

        Assert.Equal(resolver.Identity(Of(project.First, project.Msa), true), resolver.Identity(Of(project.Alternate, project.Msa), true));
        Assert.NotEqual(resolver.Identity(Of(project.First, project.Msa)), resolver.Identity(Of(project.Alternate, project.Msa)));
        Assert.Equal(resolver.Identity(Of(project.First, project.Msa)), resolver.Identity(Of(project.First, project.Msa), false));
        Assert.Equal(resolver.EntryOf(project.First), resolver.EntryOf(project.Alternate));
        Assert.NotNull(resolver.EntryOf(project.First));
        Assert.Null(resolver.EntryOf(project.Msa));
    }

    [Fact]
    public void ADifferentEntryChangesTheIdentityInBothForms()
    {
        var project = AddAnAllomorphAndAnEntry();
        using var resolver = ReadingIdentityResolver.Open(project.Path);
        (string, string, string?)[] Of(string form, string msa) => [(form, msa, null)];

        Assert.NotEqual(resolver.Identity(Of(project.First, project.Msa), true), resolver.Identity(Of(project.Other, project.OtherMsa), true));
        Assert.NotEqual(resolver.Identity(Of(project.First, project.Msa)), resolver.Identity(Of(project.Other, project.OtherMsa)));
        Assert.NotEqual(resolver.EntryOf(project.First), resolver.EntryOf(project.Other));
    }
}
