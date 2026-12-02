using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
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

/// <summary>One call that authors a stem name, sets it on stem allomorphs and sets Inflection Features on several affixes.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class StemNameParadigmComposerTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly CanonicalId _pronoun;
    private readonly CanonicalId _case;
    private readonly CanonicalId _nom;
    private readonly CanonicalId _gen;
    private readonly CanonicalId _dat;

    public StemNameParadigmComposerTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _pronoun = AddCategory(_cache, "Pronoun");
        var feature = ApplyOps(_cache, AuthorInflectionFeatureComposer.Build(_cache, new("Case", Anal(_cache),
            [new("NOM"), new("GEN"), new("DAT")], null, [_pronoun])));
        _case = Created(feature, FsFeatureSystemFeaturesOperationKinds.Create);
        var values = feature.Operations.Where(op => op.Kind == FsClosedFeatureValuesOperationKinds.Create)
            .Select(op => op.EntityId!.Value).ToArray();
        (_nom, _gen, _dat) = (values[0], values[1], values[2]);
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    private CanonicalId AddStem(string form, out CanonicalId lexeme, out CanonicalId entry)
    {
        var proposal = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(form,
            Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem), form, Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, _pronoun))));
        entry = Created(proposal, LexDbEntriesOperationKinds.Create);
        lexeme = Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm);
        return entry;
    }

    private CanonicalId AddOblique(CanonicalId entry, string form) => Created(ApplyOps(_cache,
        AuthorAlternateFormComposer.Build(_cache, new AuthorAlternateFormIntent(entry, form, Vern(_cache),
            MorphType(MoMorphTypeTags.kguidMorphStem)))), LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms);

    private CanonicalId AddSuffix(string form, IReadOnlyList<InflectionFeatureChoice>? inflFeats) => Created(ApplyOps(_cache,
        AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(form, Vern(_cache),
            MorphType(MoMorphTypeTags.kguidMorphSuffix), form, Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _pronoun, InflFeats: inflFeats)))),
        LexEntryMorphoSyntaxAnalysesOperationKinds.Create);

    private AuthorStemNameParadigmIntent New(CanonicalId[] allomorphs, params (CanonicalId Msa, CanonicalId Value)[] affixes) =>
        new(allomorphs, [.. affixes.Select(item => new StemNameParadigmAffix(item.Msa, [new(_case, item.Value)]))],
            Category: _pronoun, Name: "OBL", WritingSystem: Anal(_cache),
            Regions: [[new(_case, _gen)], [new(_case, _dat)]]);

    private static ProposalRefusalException Refusal(Action build) => Assert.IsAssignableFrom<ProposalRefusalException>(
        Assert.ThrowsAny<Exception>(build));

    [Fact]
    public void OneCallAuthorsTheNameSetsItOnTwoAllomorphsAndMergesCaseIntoThreeAffixes()
    {
        AddStem("he", out _, out var entry);
        var ob = AddOblique(entry, "ob");
        var ot = AddOblique(entry, "ot");
        var plain = AddSuffix("n", null);
        var number = ApplyOps(_cache, AuthorInflectionFeatureComposer.Build(_cache, new("Number", Anal(_cache), [new("PL")])));
        var pl = number.Operations.Single(op => op.Kind == FsClosedFeatureValuesOperationKinds.Create).EntityId!.Value;
        var numberFeature = Created(number, FsFeatureSystemFeaturesOperationKinds.Create);
        var kept = AddSuffix("ku", [new(numberFeature, pl)]);
        var already = AddSuffix("in", [new(_case, _gen)]);

        var proposal = ApplyOps(_cache, AuthorStemNameParadigmComposer.Build(_cache,
            New([ob, ot], (plain, _gen), (kept, _dat), (already, _gen))));

        var name = Get<IMoStemName>(_cache, Created(proposal, PartOfSpeechStemNamesOperationKinds.Create));
        Assert.Equal(2, name.RegionsOC.Count);
        Assert.Equal(name.Guid, Get<IMoStemAllomorph>(_cache, ob).StemNameRA.Guid);
        Assert.Equal(name.Guid, Get<IMoStemAllomorph>(_cache, ot).StemNameRA.Guid);
        Assert.Equal(_gen.ToGuid(), Assert.IsAssignableFrom<IFsClosedValue>(
            Assert.Single(Get<IMoInflAffMsa>(_cache, plain).InflFeatsOA.FeatureSpecsOC)).ValueRA.Guid);
        var merged = Get<IMoInflAffMsa>(_cache, kept).InflFeatsOA.FeatureSpecsOC.OfType<IFsClosedValue>().ToArray();
        Assert.Equal(2, merged.Length);
        Assert.Contains(merged, spec => spec.FeatureRA.Guid == numberFeature.ToGuid() && spec.ValueRA.Guid == pl.ToGuid());
        Assert.Contains(merged, spec => spec.FeatureRA.Guid == _case.ToGuid() && spec.ValueRA.Guid == _dat.ToGuid());
        Assert.Single(Get<IMoInflAffMsa>(_cache, already).InflFeatsOA.FeatureSpecsOC);
    }

    [Fact]
    public void AnExistingStemNameIsReusedWithoutCreatingAnother()
    {
        AddStem("he", out _, out var entry);
        var ob = AddOblique(entry, "ob");
        var suffix = AddSuffix("n", null);
        var name = Created(ApplyOps(_cache, AuthorStemNameComposer.Build(_cache,
            new(_pronoun, "OBL", Anal(_cache), [[new(_case, _gen)]]))), PartOfSpeechStemNamesOperationKinds.Create);

        var operations = AuthorStemNameParadigmComposer.Build(_cache, new([ob], [new(suffix, [new(_case, _gen)])], StemName: name));
        ApplyOps(_cache, operations);

        Assert.DoesNotContain(operations, op => op.Kind == PartOfSpeechStemNamesOperationKinds.Create);
        Assert.Equal(name.ToGuid(), Get<IMoStemAllomorph>(_cache, ob).StemNameRA.Guid);
    }

    [Fact]
    public void UnknownIdsAreRefusedWithInflectionCodesNamingTheMissingObject()
    {
        AddStem("he", out _, out var entry);
        var ob = AddOblique(entry, "ob");
        var suffix = AddSuffix("n", null);
        var missing = CanonicalId.FromGuid(Guid.NewGuid());

        var allomorph = Refusal(() => AuthorStemNameParadigmComposer.Build(_cache, New([missing], (suffix, _gen))));
        var msa = Refusal(() => AuthorStemNameParadigmComposer.Build(_cache, New([ob], (missing, _gen))));
        var value = Refusal(() => AuthorStemNameParadigmComposer.Build(_cache, New([ob], (suffix, missing))));
        var name = Refusal(() => AuthorStemNameParadigmComposer.Build(_cache,
            new([ob], [new(suffix, [new(_case, _gen)])], StemName: missing)));
        var notStem = Refusal(() => AuthorStemNameParadigmComposer.Build(_cache, New([suffix], (suffix, _gen))));

        Assert.Equal(RefusalCodes.InflectionUnknownAllomorph, allomorph.Code);
        Assert.Equal(missing.Value, allomorph.Facts["allomorph"]);
        Assert.Equal(RefusalCodes.InflectionUnknownAffixMsa, msa.Code);
        Assert.Equal(missing.Value, msa.Facts["msa"]);
        Assert.Equal(RefusalCodes.InflectionUnknownFeatureValue, value.Code);
        Assert.Equal(missing.Value, value.Facts["value"]);
        Assert.Equal(RefusalCodes.InflectionUnknownStemName, name.Code);
        Assert.Equal(missing.Value, name.Facts["stemName"]);
        Assert.Equal(RefusalCodes.InflectionUnknownAllomorph, notStem.Code);
    }

    [Fact]
    public void ADifferentExistingCaseOnAnAffixIsRefusedNamingTheAffixAndTheFeature()
    {
        AddStem("he", out _, out var entry);
        var ob = AddOblique(entry, "ob");
        var suffix = AddSuffix("n", [new(_case, _nom)]);

        var refusal = Refusal(() => AuthorStemNameParadigmComposer.Build(_cache, New([ob], (suffix, _gen))));

        Assert.Equal(RefusalCodes.InflectionFeatureConflict, refusal.Code);
        Assert.Equal(suffix.Value, refusal.Facts["msa"]);
        Assert.Equal(_case.Value, refusal.Facts["feature"]);
        Assert.Equal(_nom.Value, refusal.Facts["existingValue"]);
    }

    [Fact]
    public void AnAllomorphWithAnotherStemNameIsRefused()
    {
        AddStem("he", out _, out var entry);
        var ob = AddOblique(entry, "ob");
        var suffix = AddSuffix("n", null);
        ApplyOps(_cache, AuthorStemNameParadigmComposer.Build(_cache, New([ob], (suffix, _gen))));
        var other = AddSuffix("ku", null);
        var intent = New([ob], (other, _gen)) with { Name = "OBL2" };

        var refusal = Refusal(() => AuthorStemNameParadigmComposer.Build(_cache, intent));

        Assert.Equal(RefusalCodes.InflectionStemNameConflict, refusal.Code);
        Assert.Equal(ob.Value, refusal.Facts["allomorph"]);
    }

    [Fact]
    public void AnAffixNoRegionAcceptsIsRefused()
    {
        AddStem("he", out _, out var entry);
        var ob = AddOblique(entry, "ob");
        var nominative = AddSuffix("n", null);
        var silent = AddSuffix("ku", null);

        var wrongCase = Refusal(() => AuthorStemNameParadigmComposer.Build(_cache, New([ob], (nominative, _nom))));
        var noCase = Refusal(() => AuthorStemNameParadigmComposer.Build(_cache,
            new([ob], [new(silent, [new(_case, _nom)])], Category: _pronoun, Name: "OBL", WritingSystem: Anal(_cache),
                Regions: [[new(_case, _gen)]])));

        Assert.Equal(RefusalCodes.InflectionAffixOutsideStemName, wrongCase.Code);
        Assert.Equal(nominative.Value, wrongCase.Facts["msa"]);
        Assert.Equal(RefusalCodes.InflectionAffixOutsideStemName, noCase.Code);
    }

    private CanonicalId ExistingName(IReadOnlyList<IReadOnlyList<InflectionFeatureChoice>> regions, string name = "EXIST") =>
        Created(ApplyOps(_cache, AuthorStemNameComposer.Build(_cache, new(_pronoun, name, Anal(_cache), regions))),
            PartOfSpeechStemNamesOperationKinds.Create);

    private void Edit(Action edit) => NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, edit);

    private IFsClosedValue NewClosedValue(IFsFeatStruc owner, CanonicalId? feature, CanonicalId? value)
    {
        var spec = _cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
        owner.FeatureSpecsOC.Add(spec);
        if (feature is { } f) spec.FeatureRA = Get<IFsClosedFeature>(_cache, f);
        if (value is { } v) spec.ValueRA = Get<IFsSymFeatVal>(_cache, v);
        return spec;
    }

    [Fact]
    public void AnExistingStemNameWithAnEmptyRegionRestrictsNothingAndIsNotRefused()
    {
        AddStem("he", out _, out var entry);
        var ob = AddOblique(entry, "ob");
        var suffix = AddSuffix("n", null);
        var name = ExistingName([[new(_case, _gen)]]);
        Edit(() => Get<IMoStemName>(_cache, name).RegionsOC.Single().FeatureSpecsOC.Clear());

        var operations = AuthorStemNameParadigmComposer.Build(_cache, new([ob], [new(suffix, [new(_case, _nom)])], StemName: name));

        Assert.Contains(operations, op => op.Kind == MoStemAllomorphStemNameOperationKinds.SetStemName);
    }

    [Fact]
    public void AnExistingRegionWithAnUnvaluedSpecOrAComplexSpecIsNotRefused()
    {
        AddStem("he", out _, out var entry);
        var ob = AddOblique(entry, "ob");
        var suffix = AddSuffix("n", null);
        var unvalued = ExistingName([[new(_case, _gen)]]);
        var complex = ExistingName([[new(_case, _gen)]], "COMPLEX");
        Edit(() =>
        {
            var region = Get<IMoStemName>(_cache, unvalued).RegionsOC.Single();
            region.FeatureSpecsOC.Clear();
            NewClosedValue(region, _case, null);
            var other = Get<IMoStemName>(_cache, complex).RegionsOC.Single();
            other.FeatureSpecsOC.Clear();
            var group = _cache.ServiceLocator.GetInstance<IFsComplexFeatureFactory>().Create();
            _cache.LanguageProject.MsFeatureSystemOA.FeaturesOC.Add(group);
            var spec = _cache.ServiceLocator.GetInstance<IFsComplexValueFactory>().Create();
            other.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = group;
        });

        foreach (var name in new[] { unvalued, complex })
            Assert.NotEmpty(AuthorStemNameParadigmComposer.Build(_cache,
                new([ob], [new(suffix, [new(_case, _nom)])], StemName: name)));
    }

    [Fact]
    public void ARegionThatNeedsAValueTheStemItselfSuppliesIsNotRefused()
    {
        var number = ApplyOps(_cache, AuthorInflectionFeatureComposer.Build(_cache, new("Number", Anal(_cache), [new("PL")])));
        var numberFeature = Created(number, FsFeatureSystemFeaturesOperationKinds.Create);
        var pl = number.Operations.Single(op => op.Kind == FsClosedFeatureValuesOperationKinds.Create).EntityId!.Value;
        AddStem("he", out _, out var entry);
        var ob = AddOblique(entry, "ob");
        var plural = AddSuffix("n", null);
        Edit(() =>
        {
            var msa = Get<ILexEntry>(_cache, entry).MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().Single();
            msa.MsFeaturesOA = _cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            NewClosedValue(msa.MsFeaturesOA, _case, _gen);
        });
        var intent = new AuthorStemNameParadigmIntent([ob], [new(plural, [new(numberFeature, pl)])],
            Category: _pronoun, Name: "OBL", WritingSystem: Anal(_cache), Regions: [[new(_case, _gen)]]);

        Assert.NotEmpty(AuthorStemNameParadigmComposer.Build(_cache, intent));
        var wrongStem = intent with { Regions = [[new(_case, _dat)]] };
        Assert.Equal(RefusalCodes.InflectionAffixOutsideStemName,
            Refusal(() => AuthorStemNameParadigmComposer.Build(_cache, wrongStem)).Code);
    }

    [Fact]
    public void AMultiFeatureRegionPassesWhenOnlyOneOfItsFeaturesIsGivenAndThatIsDocumented()
    {
        var number = ApplyOps(_cache, AuthorInflectionFeatureComposer.Build(_cache, new("Number", Anal(_cache), [new("PL")])));
        var numberFeature = Created(number, FsFeatureSystemFeaturesOperationKinds.Create);
        var pl = number.Operations.Single(op => op.Kind == FsClosedFeatureValuesOperationKinds.Create).EntityId!.Value;
        AddStem("he", out _, out var entry);
        var ob = AddOblique(entry, "ob");
        var suffix = AddSuffix("n", null);

        var operations = AuthorStemNameParadigmComposer.Build(_cache, new([ob], [new(suffix, [new(_case, _gen)])],
            Category: _pronoun, Name: "OBL", WritingSystem: Anal(_cache),
            Regions: [[new(_case, _gen), new(numberFeature, pl)]]));

        Assert.Contains(operations, op => op.Kind == MoStemAllomorphStemNameOperationKinds.SetStemName);
    }

    [Fact]
    public void ARepeatedAllomorphAndARepeatedFeatureAreRefusedWithRegisteredCodes()
    {
        AddStem("he", out _, out var entry);
        var ob = AddOblique(entry, "ob");
        var suffix = AddSuffix("n", null);

        var repeatedAllomorph = Refusal(() => AuthorStemNameParadigmComposer.Build(_cache, New([ob, ob], (suffix, _gen))));
        var repeatedFeature = Refusal(() => AuthorStemNameParadigmComposer.Build(_cache, new([ob],
            [new(suffix, [new(_case, _gen), new(_case, _gen)])], Category: _pronoun, Name: "OBL", WritingSystem: Anal(_cache),
            Regions: [[new(_case, _gen)]])));

        Assert.Equal(RefusalCodes.InflectionRepeatedAllomorph, repeatedAllomorph.Code);
        Assert.Equal(ob.Value, repeatedAllomorph.Facts["allomorph"]);
        Assert.Equal(RefusalCodes.InflectionRepeatedFeature, repeatedFeature.Code);
        Assert.Equal(suffix.Value, repeatedFeature.Facts["msa"]);
        Assert.Equal(_case.Value, repeatedFeature.Facts["feature"]);
    }

    [Fact]
    public void AnAffixValueThatContradictsTheStemsOwnValueIsRefused()
    {
        AddStem("he", out _, out var entry);
        var ob = AddOblique(entry, "ob");
        var suffix = AddSuffix("n", null);
        Edit(() =>
        {
            var msa = Get<ILexEntry>(_cache, entry).MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().Single();
            msa.MsFeaturesOA = _cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            NewClosedValue(msa.MsFeaturesOA, _case, _gen);
        });

        var refusal = Refusal(() => AuthorStemNameParadigmComposer.Build(_cache, new([ob], [new(suffix, [new(_case, _nom)])],
            Category: _pronoun, Name: "OBL", WritingSystem: Anal(_cache), Regions: [[new(_case, _nom)]])));

        Assert.Equal(RefusalCodes.InflectionAffixConflictsWithStem, refusal.Code);
        Assert.Equal(suffix.Value, refusal.Facts["msa"]);
        Assert.Equal(_case.Value, refusal.Facts["feature"]);
    }

    [Fact]
    public void AnEmptyRegionNextToAClosedRegionIsDroppedAndTheClosedOneStillChecks()
    {
        AddStem("he", out _, out var entry);
        var ob = AddOblique(entry, "ob");
        var gen = AddSuffix("g", null);
        var nom = AddSuffix("n", null);
        var name = ExistingName([[new(_case, _gen)], [new(_case, _dat)]]);
        Edit(() => Get<IMoStemName>(_cache, name).RegionsOC.First(region => region.FeatureSpecsOC
            .OfType<IFsClosedValue>().Any(spec => spec.ValueRA.Guid == _dat.ToGuid())).FeatureSpecsOC.Clear());

        Assert.NotEmpty(AuthorStemNameParadigmComposer.Build(_cache, new([ob], [new(gen, [new(_case, _gen)])], StemName: name)));
        Assert.Equal(RefusalCodes.InflectionAffixOutsideStemName, Refusal(() => AuthorStemNameParadigmComposer.Build(_cache,
            new([ob], [new(nom, [new(_case, _nom)])], StemName: name))).Code);
    }

    [Fact]
    public void ARegionHoldingAClosedSpecAndAnUnvaluedSpecRestrictsNothingReadable()
    {
        AddStem("he", out _, out var entry);
        var ob = AddOblique(entry, "ob");
        var suffix = AddSuffix("n", null);
        var name = ExistingName([[new(_case, _gen)]]);
        Edit(() => NewClosedValue(Get<IMoStemName>(_cache, name).RegionsOC.Single(), _case, null));

        Assert.NotEmpty(AuthorStemNameParadigmComposer.Build(_cache, new([ob], [new(suffix, [new(_case, _nom)])], StemName: name)));
    }

    [Fact]
    public void AReusedStemNameForAnEntryWithNoStemCategoryIsRefusedByCode()
    {
        AddStem("he", out _, out var entry);
        var ob = AddOblique(entry, "ob");
        var suffix = AddSuffix("n", null);
        var name = ExistingName([[new(_case, _gen)]]);
        Edit(() => Get<ILexEntry>(_cache, entry).MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().Single().PartOfSpeechRA = null);

        var refusal = Refusal(() => AuthorStemNameParadigmComposer.Build(_cache,
            new([ob], [new(suffix, [new(_case, _gen)])], StemName: name)));

        Assert.Equal(RefusalCodes.InflectionEntryWithoutStemCategory, refusal.Code);
        Assert.Equal(entry.Value, refusal.Facts["entry"]);
    }

    [Fact]
    public void TheIntentIsClosedAndNeedsEitherAStemNameOrAWholeNewOne()
    {
        const string id = "00000000-0000-0000-0000-000000000001";
        var affixes = $$"""[{"msa":"{{id}}","inflFeats":[{"feature":"{{id}}","value":"{{id}}"}]}]""";

        ContractParseException Parse(string json)
        {
            using var document = JsonDocument.Parse(json);
            return Assert.Throws<ContractParseException>(() => AuthorStemNameParadigmIntentParser.Parse(document.RootElement));
        }

        Parse($$"""{"allomorphs":["{{id}}"],"affixes":{{affixes}}}""");
        Parse($$"""{"stemName":"{{id}}","name":"X","allomorphs":["{{id}}"],"affixes":{{affixes}}}""");
        Parse($$"""{"stemName":"{{id}}","allomorphs":["{{id}}"],"affixes":[]}""");
        Parse($$"""{"stemName":"{{id}}","allomorphs":["{{id}}"],"affixes":{{affixes}},"extra":1}""");
        using var good = JsonDocument.Parse($$"""{"stemName":"{{id}}","allomorphs":["{{id}}"],"affixes":{{affixes}}}""");
        Assert.NotNull(AuthorStemNameParadigmIntentParser.Parse(good.RootElement).StemName);
    }
}
