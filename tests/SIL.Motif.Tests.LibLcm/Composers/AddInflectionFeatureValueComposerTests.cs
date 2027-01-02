using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class AddInflectionFeatureValueComposerTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly CanonicalId _category;
    private readonly CanonicalId _possession;
    private readonly CanonicalId _possessed;

    public AddInflectionFeatureValueComposerTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var created = ApplyOps(_cache, AuthorInflectionFeatureComposer.Build(
            _cache, new("Possession", Anal(_cache), [new("Possessed", "poss")], "pos", [_category])));
        _possession = Created(created, FsFeatureSystemFeaturesOperationKinds.Create);
        _possessed = Created(created, FsClosedFeatureValuesOperationKinds.Create);
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void AddedValuePersistsAcrossApplyAndReloadAndWorksInFeatureStructuresAndStemNames()
    {
        var operations = AddInflectionFeatureValueComposer.Build(
            _cache, new(_possession, new("Unpossessed", "unposs")));
        var valueId = Created(Proposal(operations), FsClosedFeatureValuesOperationKinds.Create);

        ApplyOps(_cache, operations);

        new FwDataProjectLoader().SavePrivate(_cache);
        using var reopened = new FwDataProjectLoader().LoadScratchCopy(_cache.ProjectId.Path);
        var stored = Get<IFsClosedFeature>(reopened, _possession);
        Assert.Equal(2, stored.ValuesOC.Count);
        var added = Assert.Single(stored.ValuesOC, item => CanonicalId.FromGuid(item.Guid) == valueId);
        Assert.Equal("Unpossessed", added.Name.get_String(reopened.DefaultAnalWs).Text);
        Assert.Equal("unposs", added.Abbreviation.get_String(reopened.DefaultAnalWs).Text);

        var (_, msaId, _) = AddStem(reopened, "kitabu", _category);
        ApplyOps(reopened, AuthorFeatureStructureComposer.Build(reopened, new(msaId)));
        var featStrucId = CanonicalId.FromGuid(Get<IMoStemMsa>(reopened, msaId).MsFeaturesOA.Guid);
        ApplyOps(reopened, AuthorFeatureValueComposer.Build(reopened, new(featStrucId, _possession, valueId)));
        var spec = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(Get<IFsFeatStruc>(reopened, featStrucId).FeatureSpecsOC));
        Assert.Equal(valueId.ToGuid(), spec.ValueRA.Guid);

        var stemNameProposal = ApplyOps(reopened, AuthorStemNameComposer.Build(
            reopened, new(_category, "PossessedStem", Anal(reopened), [[new(_possession, _possessed)]])));
        var stemNameId = Created(stemNameProposal, PartOfSpeechStemNamesOperationKinds.Create);
        ApplyOps(reopened, EditStemNameComposer.Build(
            reopened, new(stemNameId, "PossessedStem", null, null, [[new(_possession, valueId)]], [])));
        Assert.Equal(2, Get<IMoStemName>(reopened, stemNameId).RegionsOC.Count);
    }

    [Fact]
    public void RefusesMissingNonClosedPhonologicalAndExceptionFeatures()
    {
        var missing = CanonicalId.Mint();
        var missingRefusal = Assert.Throws<InflectionReferenceRefusal>(() =>
            AddInflectionFeatureValueComposer.Build(_cache, new(missing, new("None"))));
        Assert.Equal(RefusalCodes.InflectionUnknownFeature, missingRefusal.Code);

        var categoryRefusal = Assert.Throws<InflectionReferenceRefusal>(() =>
            AddInflectionFeatureValueComposer.Build(_cache, new(_category, new("None"))));
        Assert.Equal(RefusalCodes.InflectionUnknownFeature, categoryRefusal.Code);

        var exception = Created(ApplyOps(_cache, AuthorExceptionFeatureComposer.Build(
            _cache, new("NoPlural", Anal(_cache), "nopl"))), CmPossibilityListPossibilitiesOperationKinds.Create);
        var exceptionRefusal = Assert.Throws<InflectionReferenceRefusal>(() =>
            AddInflectionFeatureValueComposer.Build(_cache, new(exception, new("None"))));
        Assert.Equal(RefusalCodes.InflectionUnknownFeature, exceptionRefusal.Code);

        var phono = Created(ApplyOps(_cache, AuthorPhonologicalFeatureComposer.Build(
            _cache, new("voice", [new("plus", "+")]))), FsFeatureSystemFeaturesOperationKinds.Create);
        var phonoRefusal = Assert.Throws<InflectionReferenceRefusal>(() =>
            AddInflectionFeatureValueComposer.Build(_cache, new(phono, new("minus"))));
        Assert.Equal(RefusalCodes.InflectionUnknownFeature, phonoRefusal.Code);

        CanonicalId complexId = default;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var complex = _cache.ServiceLocator.GetInstance<IFsComplexFeatureFactory>().Create();
            _cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(complex);
            complexId = Id(complex);
        });
        var complexRefusal = Assert.Throws<InflectionReferenceRefusal>(() =>
            AddInflectionFeatureValueComposer.Build(_cache, new(complexId, new("None"))));
        Assert.Equal(RefusalCodes.InflectionUnknownFeature, complexRefusal.Code);
    }

    [Fact]
    public void RefusesDuplicateNamesAbbreviationsAndInvalidTextOrWritingSystem()
    {
        Assert.Throws<InvalidOperationException>(() =>
            AddInflectionFeatureValueComposer.Build(_cache, new(_possession, new("Possessed"))));
        Assert.Throws<InvalidOperationException>(() =>
            AddInflectionFeatureValueComposer.Build(_cache, new(_possession, new("  Possessed  "))));
        Assert.Throws<InvalidOperationException>(() =>
            AddInflectionFeatureValueComposer.Build(_cache, new(_possession, new("Unpossessed", "poss"))));
        Assert.Throws<InvalidOperationException>(() =>
            AddInflectionFeatureValueComposer.Build(_cache, new(_possession, new("   "))));
        Assert.Throws<InvalidOperationException>(() =>
            AddInflectionFeatureValueComposer.Build(_cache, new(_possession, new("Unpossessed", "   "))));
        Assert.Throws<InvalidOperationException>(() =>
            AddInflectionFeatureValueComposer.Build(_cache, new(_possession, new("Unpossessed"), "   ")));
        Assert.Throws<InvalidOperationException>(() =>
            AddInflectionFeatureValueComposer.Build(_cache, new(_possession, new("Unpossessed"), "qaa-x-unknown")));

        ApplyOps(_cache, AddInflectionFeatureValueComposer.Build(
            _cache, new(_possession, new("e\u0301", "acc"))));
        Assert.Throws<InvalidOperationException>(() =>
            AddInflectionFeatureValueComposer.Build(_cache, new(_possession, new("\u00e9"))));
    }

    [Fact]
    public void IntentParserRequiresClosedObjectAndValidTypes()
    {
        using var valid = JsonDocument.Parse(
            $$"""{"feature":"{{_possession.Value}}","name":"None","abbreviation":"none","ws":"en"}""");
        var parsed = AddInflectionFeatureValueIntentParser.Parse(valid.RootElement);
        Assert.Equal(_possession, parsed.Feature);
        Assert.Equal("None", parsed.Value.Name);
        Assert.Equal("none", parsed.Value.Abbreviation);
        Assert.Equal("en", parsed.WritingSystem);

        using var minimal = JsonDocument.Parse($$"""{"feature":"{{_possession.Value}}","name":"None"}""");
        var minParsed = AddInflectionFeatureValueIntentParser.Parse(minimal.RootElement);
        Assert.Null(minParsed.Value.Abbreviation);
        Assert.Null(minParsed.WritingSystem);

        using var extra = JsonDocument.Parse($$"""{"feature":"{{_possession.Value}}","name":"None","extra":true}""");
        Assert.Throws<ContractParseException>(() => AddInflectionFeatureValueIntentParser.Parse(extra.RootElement));

        using var nullWs = JsonDocument.Parse($$"""{"feature":"{{_possession.Value}}","name":"None","ws":null}""");
        Assert.Throws<ContractParseException>(() => AddInflectionFeatureValueIntentParser.Parse(nullWs.RootElement));

        using var withCatalog = JsonDocument.Parse(
            $$"""{"feature":"{{_possession.Value}}","name":"None","catalogSourceId":"vNone"}""");
        Assert.Equal("vNone", AddInflectionFeatureValueIntentParser.Parse(withCatalog.RootElement).Value.CatalogSourceId);

        using var nullCatalog = JsonDocument.Parse(
            $$"""{"feature":"{{_possession.Value}}","name":"None","catalogSourceId":null}""");
        Assert.Throws<ContractParseException>(() => AddInflectionFeatureValueIntentParser.Parse(nullCatalog.RootElement));
    }

    [Fact]
    public void CatalogSourceId_WhenGiven_IsTrimmedAndPersisted_AndRefusesBlank()
    {
        var withTag = AddInflectionFeatureValueComposer.Build(
            _cache, new(_possession, new("Alienable", "al", "  vAlien  ")));
        var valueId = Created(Proposal(withTag), FsClosedFeatureValuesOperationKinds.Create);
        var setTag = Assert.Single(withTag, op => op.Kind == CatalogSourceIdOperationKinds.Set);
        Assert.Equal(valueId, setTag.Target);

        ApplyOps(_cache, withTag);
        var withoutTag = AddInflectionFeatureValueComposer.Build(
            _cache, new(_possession, new("Inalienable", "inal")));
        Assert.DoesNotContain(withoutTag, op => op.Kind == CatalogSourceIdOperationKinds.Set);
        ApplyOps(_cache, withoutTag);

        new FwDataProjectLoader().SavePrivate(_cache);
        using var reopened = new FwDataProjectLoader().LoadScratchCopy(_cache.ProjectId.Path);
        var stored = Get<IFsClosedFeature>(reopened, _possession);
        var alien = Assert.Single(stored.ValuesOC, item => item.Name.get_String(reopened.DefaultAnalWs).Text == "Alienable");
        Assert.Equal("vAlien", alien.CatalogSourceId);
        var inalien = Assert.Single(stored.ValuesOC, item => item.Name.get_String(reopened.DefaultAnalWs).Text == "Inalienable");
        Assert.True(string.IsNullOrEmpty(inalien.CatalogSourceId));

        Assert.Throws<InvalidOperationException>(() =>
            AddInflectionFeatureValueComposer.Build(_cache, new(_possession, new("Neutral", CatalogSourceId: "   "))));
    }
}
