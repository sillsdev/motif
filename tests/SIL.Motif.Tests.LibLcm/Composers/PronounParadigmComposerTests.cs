using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// The three fields a case paradigm needs on existing composers: a feature's categories, an alternate form's stem
/// name and an inflectional affix's inflection features.
/// </summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class PronounParadigmComposerTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly CanonicalId _pronoun;

    public PronounParadigmComposerTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _pronoun = AddCategory(_cache, "Pronoun");
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    private (CanonicalId Feature, CanonicalId Nom, CanonicalId Gen) AddCase(IReadOnlyList<CanonicalId>? categories)
    {
        var proposal = ApplyOps(_cache, AuthorInflectionFeatureComposer.Build(_cache, new("Case", Anal(_cache),
            [new("NOM"), new("GEN")], null, categories)));
        var values = proposal.Operations.Where(op => op.Kind == FsClosedFeatureValuesOperationKinds.Create)
            .Select(op => op.EntityId!.Value).ToArray();
        return (Created(proposal, FsFeatureSystemFeaturesOperationKinds.Create), values[0], values[1]);
    }

    private (CanonicalId Entry, CanonicalId Form) AddPronounStem(string form)
    {
        var proposal = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(form,
            Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem), form, Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, _pronoun))));
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm));
    }

    private CanonicalId AddStemName(CanonicalId feature, CanonicalId value) =>
        Created(ApplyOps(_cache, AuthorStemNameComposer.Build(_cache,
            new(_pronoun, "OBL", Anal(_cache), [[new(feature, value)]]))), PartOfSpeechStemNamesOperationKinds.Create);

    private AuthorAlternateFormIntent Alternate(CanonicalId entry, CanonicalId morphType, CanonicalId? stemName) =>
        new(entry, "ob", Vern(_cache), morphType, StemName: stemName);

    private static ProposalRefusalException Refusal(Action build) => Assert.IsAssignableFrom<ProposalRefusalException>(
        Assert.ThrowsAny<Exception>(build));

    [Fact]
    public void CategoriesAddTheFeatureToEachPartOfSpeechesInflectableFeatures()
    {
        var (feature, _, _) = AddCase([_pronoun]);

        var pronoun = Get<IPartOfSpeech>(_cache, _pronoun);
        Assert.Equal([feature.ToGuid()], pronoun.InflectableFeatsRC.Select(item => item.Guid));
    }

    [Fact]
    public void WithoutCategoriesTheFeatureIsInNoPartOfSpeechesInflectableFeatures()
    {
        AddCase(null);

        Assert.Empty(Get<IPartOfSpeech>(_cache, _pronoun).InflectableFeatsRC);
    }

    [Fact]
    public void AnUnknownCategoryIsRefusedWithACodeThatNamesIt()
    {
        var missing = CanonicalId.FromGuid(Guid.NewGuid());

        var refusal = Refusal(() => AuthorInflectionFeatureComposer.Build(_cache,
            new("Case", Anal(_cache), [new("NOM")], null, [missing])));

        Assert.Equal(RefusalCodes.InflectionUnknownCategory, refusal.Code);
        Assert.Equal(missing.Value, refusal.Facts["category"]);
        Assert.Contains(missing.Value, refusal.Message);
    }

    [Fact]
    public void ACategoriesListThatIsEmptyOrRepeatsAnIdIsNotAnIntent()
    {
        using var empty = JsonDocument.Parse("""{"name":"Case","ws":"en","values":[{"name":"NOM"}],"categories":[]}""");

        Assert.Throws<ContractParseException>(() => AuthorInflectionFeatureIntentParser.Parse(empty.RootElement));
    }

    [Fact]
    public void AStemNameIsSetOnTheNewStemFormAfterTheFormIsCreated()
    {
        var (feature, _, gen) = AddCase([_pronoun]);
        var name = AddStemName(feature, gen);
        var (entry, _) = AddPronounStem("he");

        var operations = AuthorAlternateFormComposer.Build(_cache,
            Alternate(entry, MorphType(MoMorphTypeTags.kguidMorphStem), name));
        var proposal = ApplyOps(_cache, operations);

        var form = Get<IMoStemAllomorph>(_cache, Created(proposal, LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms));
        Assert.Equal(name.ToGuid(), form.StemNameRA!.Guid);
    }

    [Fact]
    public void AnAlternateFormWithoutAStemNameHasNone()
    {
        var (entry, _) = AddPronounStem("he");

        var proposal = ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache,
            Alternate(entry, MorphType(MoMorphTypeTags.kguidMorphStem), null)));

        var form = Get<IMoStemAllomorph>(_cache, Created(proposal, LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms));
        Assert.Null(form.StemNameRA);
    }

    [Fact]
    public void AnUnknownStemNameIsRefusedWithACodeThatNamesIt()
    {
        var (entry, _) = AddPronounStem("he");
        var missing = CanonicalId.FromGuid(Guid.NewGuid());

        var refusal = Refusal(() => AuthorAlternateFormComposer.Build(_cache,
            Alternate(entry, MorphType(MoMorphTypeTags.kguidMorphStem), missing)));

        Assert.Equal(RefusalCodes.InflectionUnknownStemName, refusal.Code);
        Assert.Equal(missing.Value, refusal.Facts["stemName"]);
    }

    [Fact]
    public void AStemNameOnAnAffixFormOrAnotherCategorysEntryIsRefused()
    {
        var (feature, _, gen) = AddCase([_pronoun]);
        var name = AddStemName(feature, gen);
        var affix = AddInflectionalPrefix(_cache, "m", _pronoun);
        var other = AddStem(_cache, "water", AddCategory(_cache, "Noun"));

        var onAffix = Refusal(() => AuthorAlternateFormComposer.Build(_cache,
            Alternate(affix.Entry, MorphType(MoMorphTypeTags.kguidMorphPrefix), name)));
        var onOther = Refusal(() => AuthorAlternateFormComposer.Build(_cache,
            Alternate(other.Entry, MorphType(MoMorphTypeTags.kguidMorphStem), name)));

        Assert.Equal(RefusalCodes.InflectionStemNameOnAffix, onAffix.Code);
        Assert.Equal(name.Value, onAffix.Facts["stemName"]);
        Assert.Equal(RefusalCodes.InflectionStemNameWrongCategory, onOther.Code);
        Assert.Equal(name.Value, onOther.Facts["stemName"]);
        Assert.Equal(_pronoun.Value, onOther.Facts["stemNameCategory"]);
        Assert.NotEqual(_pronoun.Value, onOther.Facts["entryCategory"]);
    }

    private AuthorLexicalEntryIntent Suffix(LexicalEntryMsa msa) => new("n", Vern(_cache),
        MorphType(MoMorphTypeTags.kguidMorphSuffix), "gen", Anal(_cache), msa);

    [Fact]
    public void InflFeatsGiveTheNewAffixAFeatureStructureWithItsValue()
    {
        var (feature, _, gen) = AddCase([_pronoun]);

        var proposal = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache,
            Suffix(new(LexicalEntryMsaKind.Inflectional, _pronoun, InflFeats: [new(feature, gen)]))));

        var msa = Get<IMoInflAffMsa>(_cache, Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create));
        var specification = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(msa.InflFeatsOA.FeatureSpecsOC));
        Assert.Equal(feature.ToGuid(), specification.FeatureRA.Guid);
        Assert.Equal(gen.ToGuid(), specification.ValueRA.Guid);
    }

    [Fact]
    public void AnUnknownFeatureOrAValueOfAnotherFeatureIsRefusedWithACodeThatNamesIt()
    {
        var (feature, nom, _) = AddCase(null);
        var missing = CanonicalId.FromGuid(Guid.NewGuid());
        var other = Created(ApplyOps(_cache, AuthorInflectionFeatureComposer.Build(_cache,
            new("Number", Anal(_cache), [new("SG")]))), FsFeatureSystemFeaturesOperationKinds.Create);

        var unknownFeature = Refusal(() => AuthorLexicalEntryComposer.Build(_cache,
            Suffix(new(LexicalEntryMsaKind.Inflectional, _pronoun, InflFeats: [new(missing, nom)]))));
        var unknownValue = Refusal(() => AuthorLexicalEntryComposer.Build(_cache,
            Suffix(new(LexicalEntryMsaKind.Inflectional, _pronoun, InflFeats: [new(other, nom)]))));

        Assert.Equal(RefusalCodes.InflectionUnknownFeature, unknownFeature.Code);
        Assert.Equal(missing.Value, unknownFeature.Facts["feature"]);
        Assert.Equal(RefusalCodes.InflectionUnknownFeatureValue, unknownValue.Code);
        Assert.Equal(nom.Value, unknownValue.Facts["value"]);
        Assert.NotEqual(feature, other);
    }

    [Fact]
    public void AFeatureNamedTwiceIsRefused()
    {
        var (feature, nom, gen) = AddCase(null);

        var refusal = Assert.Throws<InvalidOperationException>(() => AuthorLexicalEntryComposer.Build(_cache,
            Suffix(new(LexicalEntryMsaKind.Inflectional, _pronoun, InflFeats: [new(feature, nom), new(feature, gen)]))));

        Assert.Contains("more than once", refusal.Message);
    }

    [Fact]
    public void OnlyAStemOrInflectionalMsaTakesInflFeats()
    {
        using var unclassified = JsonDocument.Parse("""
            {"form":"he","formWs":"v","morphType":"00000000-0000-0000-0000-000000000001","gloss":"g","analysisWs":"en",
             "msa":{"kind":"unclassified","category":"00000000-0000-0000-0000-000000000002",
             "inflFeats":[{"feature":"00000000-0000-0000-0000-000000000003","value":"00000000-0000-0000-0000-000000000004"}]}}
            """);
        using var misshapen = JsonDocument.Parse("""
            {"form":"he","formWs":"v","morphType":"00000000-0000-0000-0000-000000000001","gloss":"g","analysisWs":"en",
             "msa":{"kind":"inflectional","category":"00000000-0000-0000-0000-000000000002","inflFeats":[]}}
            """);

        Assert.Contains("only a stem or inflectional msa takes 'inflFeats'",
            Assert.Throws<ContractParseException>(() => AuthorLexicalEntryIntentParser.Parse(unclassified.RootElement)).Message);
        Assert.Throws<ContractParseException>(() => AuthorLexicalEntryIntentParser.Parse(misshapen.RootElement));
    }
}
