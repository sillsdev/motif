using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Authoring and editing irregularly inflected variant types with features and slots, and relinking existing variants.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class VariantTypeComposerTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly CanonicalId _pronoun;
    private readonly CanonicalId _case;
    private readonly CanonicalId _acc;
    private readonly CanonicalId _dat;
    private readonly CanonicalId _slot;
    private readonly CanonicalId _otherSlot;
    private readonly CanonicalId _plainVariantType;

    public VariantTypeComposerTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _pronoun = AddCategory(_cache, "Pronoun");

        var feature = ApplyOps(_cache, AuthorInflectionFeatureComposer.Build(_cache, new("Case", Anal(_cache),
            [new("ACC"), new("DAT")], null, [_pronoun])));
        _case = Created(feature, FsFeatureSystemFeaturesOperationKinds.Create);
        var values = feature.Operations.Where(op => op.Kind == FsClosedFeatureValuesOperationKinds.Create)
            .Select(op => op.EntityId!.Value).ToArray();
        (_acc, _dat) = (values[0], values[1]);

        CanonicalId slot = default;
        CanonicalId otherSlot = default;
        CanonicalId plainType = default;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var pos = Get<IPartOfSpeech>(_cache, _pronoun);
            var s1 = _cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
            pos.AffixSlotsOC.Add(s1);
            s1.Name.set_String(_cache.DefaultAnalWs, "CaseSlot");
            slot = Id(s1);

            var s2 = _cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
            pos.AffixSlotsOC.Add(s2);
            s2.Name.set_String(_cache.DefaultAnalWs, "NumSlot");
            otherSlot = Id(s2);

            var list = _cache.LangProject.LexDbOA.VariantEntryTypesOA ??=
                _cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            var existing = list.PossibilitiesOS.OfType<ILexEntryType>().FirstOrDefault();
            if (existing is null)
            {
                existing = _cache.ServiceLocator.GetInstance<ILexEntryTypeFactory>().Create();
                list.PossibilitiesOS.Add(existing);
                existing.Name.set_String(_cache.DefaultAnalWs, "Irregularly Inflected Form");
            }
            plainType = Id(existing);
        });
        _slot = slot;
        _otherSlot = otherSlot;
        _plainVariantType = plainType;
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void AuthorCreatesIrregularVariantTypeUnderParentWithFeaturesAndSlotsAndVariantCanRelink()
    {
        var ws = Anal(_cache);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            name = "Accusative",
            ws,
            abbreviation = "acc.irr",
            glossPrepend = "PRE-",
            glossAppend = ".ACC",
            parent = _plainVariantType.Value,
            slots = new[] { _slot.Value },
            features = new[] { new { feature = _case.Value, value = _acc.Value } },
        }));
        var intent = AuthorVariantTypeIntentParser.Parse(json.RootElement);
        var operations = AuthorVariantTypeComposer.Build(_cache, intent);
        var proposal = Proposal(operations);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        Assert.NotEmpty(dryRun.ExpectedEffects);
        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person);

        var typeId = Created(proposal, LexEntryInflTypeOperationKinds.Create);
        var inflType = Get<ILexEntryInflType>(_cache, typeId);
        Assert.Equal(_plainVariantType.ToGuid(), inflType.Owner.Guid);
        Assert.Equal("Accusative", inflType.Name.get_String(_cache.DefaultAnalWs).Text);
        Assert.Equal("acc.irr", inflType.Abbreviation.get_String(_cache.DefaultAnalWs).Text);
        Assert.Equal("PRE-", inflType.GlossPrepend.get_String(_cache.DefaultAnalWs).Text);
        Assert.Equal(".ACC", inflType.GlossAppend.get_String(_cache.DefaultAnalWs).Text);
        Assert.Equal(_slot.ToGuid(), Assert.Single(inflType.SlotsRC).Guid);
        var spec = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(inflType.InflFeatsOA.FeatureSpecsOC));
        Assert.Equal(_case.ToGuid(), spec.FeatureRA.Guid);
        Assert.Equal(_acc.ToGuid(), spec.ValueRA.Guid);

        // Author a main entry and an untyped variant, then relink the existing variant onto the new type.
        var main = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(
            "eg", Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem), "I", ws,
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, _pronoun))));
        var mainSenseId = Created(main, LexEntrySensesOperationKinds.Create);
        var variant = ApplyOps(_cache, AuthorVariantEntryComposer.Build(_cache, new(
            mainSenseId, _plainVariantType, "mig", Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem))));
        var entryRefId = Created(variant, VariantRefCreateOperationKinds.Create);

        ApplyOps(_cache, LinkVariantComposer.Build(_cache, new(entryRefId, mainSenseId, typeId)));
        Assert.Equal(typeId.ToGuid(), Assert.Single(Get<ILexEntryRef>(_cache, entryRefId).VariantEntryTypesRS).Guid);

        // RemoveFeatureValueComposer also supports a variant type's InflFeats structure.
        ApplyOps(_cache, RemoveFeatureValueComposer.Build(_cache, new(Id(inflType.InflFeatsOA), _case)));
        Assert.Empty(inflType.InflFeatsOA.FeatureSpecsOC);
    }

    [Fact]
    public void EditUpdatesLabelsSlotsAndFeaturesInPlaceAndClearsWhenEmpty()
    {
        var ws = Anal(_cache);
        var created = ApplyOps(_cache, AuthorVariantTypeComposer.Build(_cache, new(
            "Dative", ws, Abbreviation: "dat", GlossAppend: ".DAT", Slots: [_slot],
            Features: [new(_case, _dat)])));
        var typeId = Created(created, LexEntryInflTypeOperationKinds.Create);

        // Unchanged intent is a no-op.
        Assert.Empty(EditVariantTypeComposer.Build(_cache, new(typeId, ws, "Dative",
            Name: "Dative", Abbreviation: "dat", GlossAppend: ".DAT", Slots: [_slot],
            Features: [new(_case, _dat)])));

        // Change name, abbreviation, glossPrepend, slots and feature value in place.
        ApplyOps(_cache, EditVariantTypeComposer.Build(_cache, new(typeId, ws, "Dative",
            Name: "Accusative", Abbreviation: "acc", GlossPrepend: "OBJ-", GlossAppend: "",
            Slots: [_otherSlot], Features: [new(_case, _acc)])));

        var inflType = Get<ILexEntryInflType>(_cache, typeId);
        Assert.Equal("Accusative", inflType.Name.get_String(_cache.DefaultAnalWs).Text);
        Assert.Equal("acc", inflType.Abbreviation.get_String(_cache.DefaultAnalWs).Text);
        Assert.Equal("OBJ-", inflType.GlossPrepend.get_String(_cache.DefaultAnalWs).Text);
        Assert.True(string.IsNullOrEmpty(inflType.GlossAppend.get_String(_cache.DefaultAnalWs).Text));
        Assert.Equal(_otherSlot.ToGuid(), Assert.Single(inflType.SlotsRC).Guid);
        var spec = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(inflType.InflFeatsOA.FeatureSpecsOC));
        Assert.Equal(_acc.ToGuid(), spec.ValueRA.Guid);

        // Clear slots, features, abbreviation and glossPrepend.
        ApplyOps(_cache, EditVariantTypeComposer.Build(_cache, new(typeId, ws, "Accusative",
            Abbreviation: "", GlossPrepend: "", Slots: [], Features: [])));
        Assert.True(string.IsNullOrEmpty(inflType.Abbreviation.get_String(_cache.DefaultAnalWs).Text));
        Assert.True(string.IsNullOrEmpty(inflType.GlossPrepend.get_String(_cache.DefaultAnalWs).Text));
        Assert.Empty(inflType.SlotsRC);
        Assert.Empty(inflType.InflFeatsOA.FeatureSpecsOC);
    }

    [Fact]
    public void RefusesDuplicateNameInvalidParentInvalidFeaturesStaleGuardAndPlainVariantType()
    {
        var ws = Anal(_cache);
        var created = ApplyOps(_cache, AuthorVariantTypeComposer.Build(_cache, new("Oblique", ws)));
        var typeId = Created(created, LexEntryInflTypeOperationKinds.Create);

        // Duplicate sibling name.
        Assert.Throws<InvalidOperationException>(() =>
            AuthorVariantTypeComposer.Build(_cache, new("Oblique", ws)));

        // Unknown WS.
        Assert.Throws<InvalidOperationException>(() =>
            AuthorVariantTypeComposer.Build(_cache, new("Genitive", "zz-unknown")));

        // Parent outside VariantEntryTypesOA.
        Assert.Throws<InvalidOperationException>(() =>
            AuthorVariantTypeComposer.Build(_cache, new("Bad", ws, Parent: _pronoun)));

        // Duplicate feature.
        Assert.Throws<InvalidOperationException>(() =>
            AuthorVariantTypeComposer.Build(_cache, new("Dup", ws,
                Features: [new(_case, _acc), new(_case, _dat)])));

        // Duplicate slot.
        Assert.Throws<InvalidOperationException>(() =>
            AuthorVariantTypeComposer.Build(_cache, new("DupSlot", ws, Slots: [_slot, _slot])));

        // Edit requires at least one editable property.
        Assert.Throws<ContractParseException>(() =>
            EditVariantTypeIntentParser.Parse(JsonDocument.Parse(
                JsonSerializer.Serialize(new { target = typeId.Value, ws, expectedName = "Oblique" })).RootElement));

        // Stale expectedName guard.
        Assert.Throws<InvalidOperationException>(() =>
            EditVariantTypeComposer.Build(_cache, new(typeId, ws, "Wrong", Name: "Renamed")));

        // Editing a plain LexEntryType (not LexEntryInflType) is refused.
        Assert.Throws<InvalidOperationException>(() =>
            EditVariantTypeComposer.Build(_cache, new(_plainVariantType, ws,
                Get<ILexEntryType>(_cache, _plainVariantType).Name.get_String(_cache.DefaultAnalWs).Text ?? "",
                Name: "Renamed")));
    }

    [Fact]
    public void EditAddsFeaturesWhenInflFeatsStartsNullAndReportsRefAndBundleUsers()
    {
        var ws = Anal(_cache);
        var created = ApplyOps(_cache, AuthorVariantTypeComposer.Build(_cache, new("Genitive", ws)));
        var typeId = Created(created, LexEntryInflTypeOperationKinds.Create);
        Assert.Null(Get<ILexEntryInflType>(_cache, typeId).InflFeatsOA);

        var main = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(
            "eg", Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem), "I", ws,
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, _pronoun))));
        var mainSenseId = Created(main, LexEntrySensesOperationKinds.Create);
        var variant = ApplyOps(_cache, AuthorVariantEntryComposer.Build(_cache, new(
            mainSenseId, typeId, "min", Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem))));
        var refId = Created(variant, VariantRefCreateOperationKinds.Create);

        CanonicalId bundleId = default;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var wordform = _cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create();
            wordform.Form.set_String(_cache.DefaultVernWs, "min");
            var analysis = _cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            var bundle = _cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
            analysis.MorphBundlesOS.Add(bundle);
            bundle.InflTypeRA = Get<ILexEntryInflType>(_cache, typeId);
            bundleId = Id(bundle);
        });

        var intent = new EditVariantTypeIntent(typeId, ws, "Genitive", Features: [new(_case, _dat)]);
        var users = EditVariantTypeComposer.ReadAffectedUsers(_cache, intent);
        Assert.Contains(users, item => item.Kind == "LexEntryRef" && item.Id == refId.Value);
        Assert.Contains(users, item => item.Kind == "WfiMorphBundle" && item.Id == bundleId.Value);

        ApplyOps(_cache, EditVariantTypeComposer.Build(_cache, intent));
        var spec = Assert.IsAssignableFrom<IFsClosedValue>(
            Assert.Single(Get<ILexEntryInflType>(_cache, typeId).InflFeatsOA.FeatureSpecsOC));
        Assert.Equal(_case.ToGuid(), spec.FeatureRA.Guid);
        Assert.Equal(_dat.ToGuid(), spec.ValueRA.Guid);
    }

    [Fact]
    public void DeleteInflFeatsBindsOwnedGraphForDriftRefusesEmptyAndDeletesWhenFresh()
    {
        var ws = Anal(_cache);
        var created = ApplyOps(_cache, AuthorVariantTypeComposer.Build(_cache, new(
            "Instrumental", ws, Features: [new(_case, _dat)])));
        var typeId = Created(created, LexEntryInflTypeOperationKinds.Create);

        var deleteProposal = Proposal([new OperationEnvelope(
            CanonicalId.Mint(), LexEntryInflTypeOperationKinds.DeleteInflFeats, target: typeId,
            after: JsonDocument.Parse("{}").RootElement.Clone())]);
        var dryRun = ScratchDryRun.Of(_cache, deleteProposal);

        // Mutating a feature value inside InflFeatsOA after Dry Run must trigger FootprintDrift on Apply.
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var spec = Assert.IsAssignableFrom<IFsClosedValue>(
                Assert.Single(Get<ILexEntryInflType>(_cache, typeId).InflFeatsOA.FeatureSpecsOC));
            spec.ValueRA = Get<IFsSymFeatVal>(_cache, _acc);
        });
        var drift = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, deleteProposal, dryRun.Anchor, "tester", "", ApplyModes.Person));
        Assert.Equal(PreconditionKind.FootprintDrift, drift.Kind);
        Assert.NotNull(Get<ILexEntryInflType>(_cache, typeId).InflFeatsOA);

        // A fresh Dry Run applies cleanly and deletes the owned FsFeatStruc.
        var fresh = ScratchDryRun.Of(_cache, deleteProposal);
        ProposalApplier.Apply(_cache, deleteProposal, fresh.Anchor, "tester", "", ApplyModes.Person);
        Assert.Null(Get<ILexEntryInflType>(_cache, typeId).InflFeatsOA);

        // Deleting from an already-empty slot is refused.
        Assert.Throws<InvalidOperationException>(() =>
            ApplyOps(_cache, deleteProposal.Operations));
    }
}
