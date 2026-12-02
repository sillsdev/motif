using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Projection.Grammar;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Phonological features, strata and morph types read as the LibLCM objects they are.</summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class GrammarReadPhonologyKindsTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose() => _cache.Dispose();

    private static string Id(ICmObject target) => CanonicalId.FromGuid(target.Guid).Value;

    private GrammarReadResponse Read(GrammarReadKind kind, string? query = null) =>
        GrammarReadProjectionBuilder.Build(_cache, new GrammarReadRequest("project", kind, Query: query, Limit: 100));

    [Fact]
    public void APhonologicalFeatureReadsWithItsValues()
    {
        IFsClosedFeature feature = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var services = _cache.ServiceLocator;
            feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
            _cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(feature);
            feature.Name.set_String(_cache.DefaultAnalWs, "voice");
            feature.Abbreviation.set_String(_cache.DefaultAnalWs, "vc");
            var plus = services.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(plus);
            plus.Name.set_String(_cache.DefaultAnalWs, "plus");
        });

        var read = Assert.IsType<GrammarPhonologicalFeatureRead>(Assert.Single(Read(GrammarReadKind.phonological_feature, "voice").Items));

        Assert.Equal(Id(feature), read.Id);
        Assert.Equal("vc", read.Abbreviation);
        Assert.Equal("plus", Assert.Single(read.Values).Name);
    }

    [Fact]
    public void NoKindCountsEveryKind()
    {
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var stratum = _cache.ServiceLocator.GetInstance<IMoStratumFactory>().Create();
            _cache.LangProject.MorphologicalDataOA.StrataOS.Add(stratum);
        });

        var counts = GrammarReadProjectionBuilder.Build(_cache, new GrammarReadRequest("project", null)).Counts!;

        Assert.Equal(Enum.GetNames<GrammarReadKind>().Order(), counts.Keys.Order());
        Assert.Equal(Read(GrammarReadKind.stratum).Total, counts["stratum"]);
        Assert.Equal(Read(GrammarReadKind.morph_type).Total, counts["morph_type"]);
    }

    [Fact]
    public void AStratumReadsWithItsNameAndAbbreviation()
    {
        IMoStratum stratum = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            stratum = _cache.ServiceLocator.GetInstance<IMoStratumFactory>().Create();
            _cache.LangProject.MorphologicalDataOA.StrataOS.Add(stratum);
            stratum.Name.set_String(_cache.DefaultAnalWs, "Native");
            stratum.Abbreviation.set_String(_cache.DefaultAnalWs, "nat");
        });

        var read = Assert.IsType<GrammarStratumRead>(Assert.Single(Read(GrammarReadKind.stratum).Items));

        Assert.Equal(Id(stratum), read.Id);
        Assert.Equal("Native", read.Name);
        Assert.Equal("nat", read.Abbreviation);
    }

    [Fact]
    public void MorphTypesReadWithTheMarkersFieldWorksWritesAroundTheirForms()
    {
        var types = Read(GrammarReadKind.morph_type).Items.Cast<GrammarMorphTypeRead>().ToArray();

        var prefix = types.Single(type => type.Id == Id(_cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphPrefix)));
        var suffix = types.Single(type => type.Id == Id(_cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphSuffix)));
        Assert.Equal("-", prefix.Postfix);
        Assert.Null(prefix.Prefix);
        Assert.Equal("-", suffix.Prefix);
        Assert.Null(suffix.Postfix);
    }

    private (IPhNCSegments Class, IPhPhoneme Phoneme) SeedSegmentClass(string abbreviation)
    {
        IPhNCSegments segments = null!;
        IPhPhoneme phoneme = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var services = _cache.ServiceLocator;
            var sets = _cache.LangProject.PhonologicalDataOA.PhonemeSetsOS;
            if (sets.Count == 0) sets.Add(services.GetInstance<IPhPhonemeSetFactory>().Create());
            phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
            sets[0].PhonemesOC.Add(phoneme);
            phoneme.Name.set_String(_cache.DefaultAnalWs, "short a");
            var code = services.GetInstance<IPhCodeFactory>().Create();
            phoneme.CodesOS.Add(code);
            code.Representation.set_String(_cache.DefaultVernWs, "a");
            segments = services.GetInstance<IPhNCSegmentsFactory>().Create();
            _cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(segments);
            segments.Name.set_String(_cache.DefaultAnalWs, "Vowels");
            segments.Abbreviation.set_String(_cache.DefaultAnalWs, abbreviation);
            segments.SegmentsRC.Add(phoneme);
        });
        return (segments, phoneme);
    }

    private GrammarNaturalClassRead ReadClass(IPhNCSegments segments) =>
        Read(GrammarReadKind.natural_class).Items.Cast<GrammarNaturalClassRead>().Single(item => item.Id == Id(segments));

    [Fact]
    public void ASegmentNaturalClassCarriesItsMemberCount()
    {
        var (segments, _) = SeedSegmentClass("V");

        Assert.Equal(1, ReadClass(segments).MemberCount);
    }

    [Fact]
    public void ASegmentNaturalClassMemberCarriesTheSymbolItIsWrittenWith()
    {
        var (segments, phoneme) = SeedSegmentClass("V");

        var member = Assert.Single(ReadClass(segments).Members);

        Assert.Equal(Id(phoneme), member.Id);
        Assert.Equal("a", member.Symbol);
    }

    [Theory]
    [InlineData("V", "V")]
    [InlineData("Non V", "[Non V]")]
    public void ANaturalClassCarriesTheTokenAPatternWritesItWith(string abbreviation, string token)
    {
        var (segments, _) = SeedSegmentClass(abbreviation);

        Assert.Equal(token, ReadClass(segments).Token);
    }
}
