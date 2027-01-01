using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>One reviewed intent retags every stem a query selects, each stem guarded by the category it holds now.</summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class SetStemPartOfSpeechByQueryTests(PristineProjectFixture pristine)
{
    private static string Code(Action action) => Assert.Throws<CategoryEditRefusalException>(action).Code;

    [Fact]
    public void TheQueryRetagsOnlyTheMatchingStemsAndEveryStemIsOneListedOperation()
    {
        using var cache = pristine.NewScratch();
        var verb = AddCategory(cache, "Verb");
        var noun = AddCategory(cache, "Noun");
        var target = AddCategory(cache, "Compound head");
        var matching = Enumerable.Range(0, 3).Select(i => AddStem(cache, $"kaud{i}d", verb).Msa).ToArray();
        var others = Enumerable.Range(0, 2).Select(i => AddStem(cache, $"inum{i}", verb).Msa).ToArray();
        var nouns = AddStem(cache, "mad", noun).Msa;
        var intent = new SetStemPartOfSpeechByQueryIntent(new StemQuery(Category: verb, FinalLetters: "d"), target, ExpectedCount: 3);

        var operations = SetStemPartOfSpeechByQueryComposer.Build(cache, intent);
        Assert.Equal(3, operations.Count);
        Assert.All(operations, operation => Assert.Equal(MoStemMsaPartOfSpeechOperationKinds.SetPartOfSpeech, operation.Kind));
        var summary = Assert.Single(SetStemPartOfSpeechByQueryComposer.Summarize(cache, intent));
        Assert.StartsWith("3 stems match; 3 change to 'Compound head' (3 from Verb); 0 already hold it.", summary.Name, StringComparison.Ordinal);

        ApplyOps(cache, operations);
        Assert.All(matching, id => Assert.Equal(target.ToGuid(), Get<IMoStemMsa>(cache, id).PartOfSpeechRA!.Guid));
        Assert.All(others, id => Assert.Equal(verb.ToGuid(), Get<IMoStemMsa>(cache, id).PartOfSpeechRA!.Guid));
        Assert.Equal(noun.ToGuid(), Get<IMoStemMsa>(cache, nouns).PartOfSpeechRA!.Guid);
    }

    [Fact]
    public void AStemAlreadyInTheCategoryContributesNothingAndAFullySetQueryIsRefused()
    {
        using var cache = pristine.NewScratch();
        var verb = AddCategory(cache, "Verb");
        var target = AddCategory(cache, "Head");
        AddStem(cache, "kad", verb);
        AddStem(cache, "mad", target);
        var query = new StemQuery(FinalLetters: "ad", GlossContains: null);

        Assert.Single(SetStemPartOfSpeechByQueryComposer.Build(cache, new(query, target)));
        ApplyOps(cache, SetStemPartOfSpeechByQueryComposer.Build(cache, new(query, target)));
        Assert.Equal(RefusalCodes.SetStemPartOfSpeechByQueryAlreadyThere,
            Code(() => SetStemPartOfSpeechByQueryComposer.Build(cache, new(query, target))));
    }

    [Fact]
    public void RefusalsCarryCodes()
    {
        using var cache = pristine.NewScratch();
        var verb = AddCategory(cache, "Verb");
        var target = AddCategory(cache, "Head");
        AddStem(cache, "kad", verb);

        Assert.Equal(RefusalCodes.SetStemPartOfSpeechByQueryNeedsCondition,
            Code(() => SetStemPartOfSpeechByQueryComposer.Build(cache, new(new StemQuery(), target))));
        Assert.Equal(RefusalCodes.SetStemPartOfSpeechByQueryMatchesNothing,
            Code(() => SetStemPartOfSpeechByQueryComposer.Build(cache, new(new StemQuery(FinalLetters: "zzz"), target))));
        var count = Assert.Throws<CategoryEditRefusalException>(() => SetStemPartOfSpeechByQueryComposer.Build(cache,
            new(new StemQuery(Category: verb), target, ExpectedCount: 9)));
        Assert.Equal(RefusalCodes.SetStemPartOfSpeechByQueryCountDiffers, count.Code);
        Assert.Contains("selects 1 stems, not the expected 9", count.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheParserIsClosedAndTakesAnOptionalCount()
    {
        var (a, b) = (CanonicalId.Mint().Value, CanonicalId.Mint().Value);
        var ok = SetStemPartOfSpeechByQueryIntentParser.Parse(JsonSerializer.SerializeToElement(new
        {
            query = new { category = a, finalLetters = "d" }, partOfSpeech = b, expectedCount = 4414,
        }));
        Assert.Equal(4414, ok.ExpectedCount);
        Assert.Throws<SIL.Motif.Contract.Parsing.ContractParseException>(() => SetStemPartOfSpeechByQueryIntentParser.Parse(
            JsonSerializer.SerializeToElement(new { query = new { }, partOfSpeech = b, expectedCount = 0 })));
        Assert.Throws<SIL.Motif.Contract.Parsing.ContractParseException>(() => SetStemPartOfSpeechByQueryIntentParser.Parse(
            JsonSerializer.SerializeToElement(new { query = new { }, partOfSpeech = b, extra = 1 })));
    }

    [Fact]
    public void ByQueryInheritsSubcategoryRestoreForNestedClassAndUnborneFeature()
    {
        using var cache = pristine.NewScratch();
        var noun = AddCategory(cache, "Noun");
        var nounPos = Get<IPartOfSpeech>(cache, noun);
        IPartOfSpeech kin = null!;
        IMoInflClass nested = null!;
        Guid featureGuid = default;
        Guid valueGuid = default;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            kin = services.GetInstance<IPartOfSpeechFactory>().Create();
            nounPos.SubPossibilitiesOS.Add(kin);
            kin.Name.set_String(cache.DefaultAnalWs, "Kin");
            var parent = services.GetInstance<IMoInflClassFactory>().Create();
            nounPos.InflectionClassesOC.Add(parent);
            parent.Name.set_String(cache.DefaultAnalWs, "G1/2");
            nested = services.GetInstance<IMoInflClassFactory>().Create();
            parent.SubclassesOC.Add(nested);
            nested.Name.set_String(cache.DefaultAnalWs, "G1/2 m-V");
            var feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feature);
            feature.Name.set_String(cache.DefaultAnalWs, "gen");
            var value = services.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(value);
            value.Name.set_String(cache.DefaultAnalWs, "g9/10");
            featureGuid = feature.Guid;
            valueGuid = value.Guid;
        });
        var (_, msaId, _) = AddStem(cache, "baba", noun);
        var msa = Get<IMoStemMsa>(cache, msaId);
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            msa.InflectionClassRA = nested;
            var structure = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            msa.MsFeaturesOA = structure;
            var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
            structure.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = cache.ServiceLocator.GetObject(featureGuid) as IFsClosedFeature;
            spec.ValueRA = cache.ServiceLocator.GetObject(valueGuid) as IFsSymFeatVal;
        });

        var operations = SetStemPartOfSpeechByQueryComposer.Build(cache,
            new(new StemQuery(Category: noun), Id(kin), ExpectedCount: 1));
        ApplyOps(cache, operations);

        Assert.Equal(kin.Guid, msa.PartOfSpeechRA!.Guid);
        Assert.Equal(nested.Guid, msa.InflectionClassRA!.Guid);
        var kept = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(msa.MsFeaturesOA!.FeatureSpecsOC));
        Assert.Equal(featureGuid, kept.FeatureRA!.Guid);
        Assert.Equal(valueGuid, kept.ValueRA!.Guid);
    }
}
