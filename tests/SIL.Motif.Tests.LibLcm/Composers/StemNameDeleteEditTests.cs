using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Deleting a stem name and editing its name and regions: what is refused, what is staged and what Apply re-checks.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class StemNameDeleteEditTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly CanonicalId _pronoun;
    private readonly CanonicalId _case;
    private readonly CanonicalId _gen;
    private readonly CanonicalId _dat;
    private readonly CanonicalId _nom;

    public StemNameDeleteEditTests(PristineProjectFixture pristine)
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

    private CanonicalId AddName(string name, params CanonicalId[] values) => Created(ApplyOps(_cache,
        AuthorStemNameComposer.Build(_cache, new(_pronoun, name, Anal(_cache),
            [.. values.Select(value => (IReadOnlyList<InflectionFeatureChoice>)[new(_case, value)])]))),
        PartOfSpeechStemNamesOperationKinds.Create);

    private CanonicalId AddOblique(string form)
    {
        var proposal = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(form,
            Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem), form, Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, _pronoun))));
        return Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm);
    }

    private static ProposalRefusalException Refusal(Action build) => Assert.IsAssignableFrom<ProposalRefusalException>(
        Assert.ThrowsAny<Exception>(build));

    private void Rename(CanonicalId stemName, string name) =>
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            Get<IMoStemName>(_cache, stemName).Name.set_String(_cache.DefaultAnalWs, name));

    [Fact]
    public void AnUnusedStemNameIsDeletedWithItsRegions()
    {
        var name = AddName("OBL", _gen, _dat);
        var regions = Get<IMoStemName>(_cache, name).RegionsOC.Select(Id).ToArray();
        Assert.Equal(2, regions.Length);

        var operations = DeleteStemNameComposer.Build(_cache, new(name, "OBL"));
        Assert.Equal(StemNameDeleteOperationKinds.DeleteStemNames, Assert.Single(operations).Kind);
        Assert.Contains("2 region", Assert.Single(DeleteStemNameComposer.ReadAffected(_cache, new(name, "OBL"))).Name);
        ApplyOps(_cache, operations);

        Assert.False(Exists(_cache, name));
        Assert.All(regions, region => Assert.False(Exists(_cache, region)));
        Assert.Empty(Get<IPartOfSpeech>(_cache, _pronoun).StemNamesOC);
    }

    [Fact]
    public void AStemNameInUseIsRefusedAndTheUsersAreNamed()
    {
        var name = AddName("OBL", _gen);
        var allomorph = AddOblique("ob");
        ApplyOps(_cache, EditStemAllomorphStemNameComposer.Build(_cache, new(allomorph, null, name)));

        var refusal = Refusal(() => DeleteStemNameComposer.Build(_cache, new(name, "OBL")));

        Assert.Equal(RefusalCodes.InflectionStemNameInUse, refusal.Code);
        Assert.Equal(name.Value, refusal.Facts["stemName"]);
        Assert.Equal("1", refusal.Facts["userCount"]);
        Assert.Contains(allomorph.Value, refusal.Facts["users"]);
        Assert.Contains("stem-allomorph", refusal.Message);
        Assert.Contains(allomorph.Value, refusal.Message);
        Assert.True(Exists(_cache, name));

        ApplyOps(_cache, EditStemAllomorphStemNameComposer.Build(_cache, new(allomorph, name, null)));
        ApplyOps(_cache, DeleteStemNameComposer.Build(_cache, new(name, "OBL")));
        Assert.False(Exists(_cache, name));
    }

    [Fact]
    public void AnotherStemNamesDefaultStemCountsAsAUser()
    {
        var name = AddName("BASE", _gen);
        var other = AddName("OTHER", _dat);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            Get<IMoStemName>(_cache, other).DefaultStemRA = Get<IMoStemName>(_cache, name));

        var refusal = Refusal(() => DeleteStemNameComposer.Build(_cache, new(name, "BASE")));

        Assert.Equal(RefusalCodes.InflectionStemNameInUse, refusal.Code);
        Assert.Contains(other.Value, refusal.Facts["users"]);
    }

    [Fact]
    public void ADeleteNamesTheWrongStemNameAndApplyRechecksNameAndUse()
    {
        var name = AddName("OBL", _gen);
        var wrong = Refusal(() => DeleteStemNameComposer.Build(_cache, new(name, "NOT-IT")));
        Assert.Equal(RefusalCodes.InflectionStemNameChanged, wrong.Code);

        var operations = DeleteStemNameComposer.Build(_cache, new(name, "OBL"));
        Rename(name, "RENAMED");
        var changed = Assert.ThrowsAny<Exception>(() => ApplyOps(_cache, operations));
        Assert.Contains("changed since", changed.ToString());
        Assert.True(Exists(_cache, name));

        Rename(name, "OBL");
        var allomorph = AddOblique("ob");
        ApplyOps(_cache, EditStemAllomorphStemNameComposer.Build(_cache, new(allomorph, null, name)));
        var used = Assert.ThrowsAny<Exception>(() => ApplyOps(_cache, operations));
        Assert.Contains("still used by 1", used.ToString());
        Assert.True(Exists(_cache, name));
    }

    [Fact]
    public void ARegionIsAddedAndAnotherRemovedByTheirChoices()
    {
        var name = AddName("OBL", _gen, _dat);
        var stemName = Get<IMoStemName>(_cache, name);

        ApplyOps(_cache, EditStemNameComposer.Build(_cache, new(name, "OBL", null, null,
            [[new(_case, _nom)]], [])));
        Assert.Equal(3, stemName.RegionsOC.Count);
        Assert.Contains(stemName.RegionsOC, region => region.FeatureSpecsOC.OfType<IFsClosedValue>()
            .Any(spec => spec.ValueRA.Guid == _nom.ToGuid()));

        var removed = stemName.RegionsOC.Single(region => region.FeatureSpecsOC.OfType<IFsClosedValue>()
            .Any(spec => spec.ValueRA.Guid == _gen.ToGuid())).Guid;
        var operations = EditStemNameComposer.Build(_cache, new(name, "OBL", null, null, [], [[new(_case, _gen)]]));
        Assert.Equal(StemNameDeleteOperationKinds.DeleteRegions, Assert.Single(operations).Kind);
        ApplyOps(_cache, operations);

        Assert.Equal(2, stemName.RegionsOC.Count);
        Assert.DoesNotContain(stemName.RegionsOC, region => region.Guid == removed);
        Assert.Equal("OBL", stemName.Name.get_String(_cache.DefaultAnalWs).Text);
    }

    [Fact]
    public void ARenameChangesTheNameAndARegionRemovalRechecksItAtApply()
    {
        var name = AddName("OBL", _gen, _dat);
        var removal = EditStemNameComposer.Build(_cache, new(name, "OBL", null, null, [], [[new(_case, _gen)]]));
        Rename(name, "SOMETHING ELSE");
        var changed = Assert.ThrowsAny<Exception>(() => ApplyOps(_cache, removal));
        Assert.Contains("changed since", changed.ToString());
        Assert.Equal(2, Get<IMoStemName>(_cache, name).RegionsOC.Count);

        Rename(name, "OBL");
        var operations = EditStemNameComposer.Build(_cache, new(name, "OBL", "OBLIQUE", Anal(_cache), [], []));
        Assert.Equal(MoStemNameNameOperationKinds.SetName, Assert.Single(operations).Kind);
        ApplyOps(_cache, EditStemNameComposer.Build(_cache, new(name, "OBL", "OBLIQUE", Anal(_cache), [], [])));
        Assert.Equal("OBLIQUE", Get<IMoStemName>(_cache, name).Name.get_String(_cache.DefaultAnalWs).Text);
    }

    [Fact]
    public void AnEditRefusesAStaleNameAnUnknownRegionAndAnEmptyResult()
    {
        var name = AddName("OBL", _gen);
        Assert.Equal(RefusalCodes.InflectionStemNameChanged, Refusal(() => EditStemNameComposer.Build(_cache,
            new(name, "OLD", null, null, [[new(_case, _dat)]], []))).Code);
        Assert.Equal(RefusalCodes.InflectionStemNameRegionInvalid, Refusal(() => EditStemNameComposer.Build(_cache,
            new(name, "OBL", null, null, [], [[new(_case, _dat)]]))).Code);
        Assert.Equal(RefusalCodes.InflectionStemNameRegionInvalid, Refusal(() => EditStemNameComposer.Build(_cache,
            new(name, "OBL", null, null, [], [[new(_case, _gen)]]))).Code);
        Assert.Equal(RefusalCodes.InflectionStemNameRegionInvalid, Refusal(() => EditStemNameComposer.Build(_cache,
            new(name, "OBL", null, null, [[new(_case, _gen)]], []))).Code);
        var removeAndAdd = EditStemNameComposer.Build(_cache,
            new(name, "OBL", null, null, [[new(_case, _dat)]], [[new(_case, _gen)]]));
        ApplyOps(_cache, removeAndAdd);
        var region = Assert.Single(Get<IMoStemName>(_cache, name).RegionsOC);
        Assert.Equal(_dat.ToGuid(), Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(region.FeatureSpecsOC)).ValueRA.Guid);
    }

    [Fact]
    public void TheEditReportsTheUsersAndTheIntentsAreClosed()
    {
        var name = AddName("OBL", _gen);
        var allomorph = AddOblique("ob");
        ApplyOps(_cache, EditStemAllomorphStemNameComposer.Build(_cache, new(allomorph, null, name)));
        var related = Assert.Single(EditStemNameComposer.ReadAffectedUsers(_cache, new(name, "OBL", null, null, [], [])));
        Assert.Equal("stem-allomorph", related.Kind);
        Assert.Equal(allomorph.Value, related.Id);

        Assert.ThrowsAny<Exception>(() => EditStemNameIntentParser.Parse(
            JsonDocument.Parse($$"""{"target":"{{name.Value}}","expectedName":"OBL"}""").RootElement));
        Assert.ThrowsAny<Exception>(() => EditStemNameIntentParser.Parse(
            JsonDocument.Parse($$"""{"target":"{{name.Value}}","expectedName":"OBL","name":"X"}""").RootElement));
        Assert.ThrowsAny<Exception>(() => DeleteStemNameIntentParser.Parse(
            JsonDocument.Parse($$"""{"target":"{{name.Value}}"}""").RootElement));
    }

    [Fact]
    public void TwoEditsInOneDraftCannotLeaveTheStemNameWithoutARegion()
    {
        var name = AddName("OBL", _gen, _dat);
        var dropGen = EditStemNameComposer.Build(_cache, new(name, "OBL", null, null, [], [[new(_case, _gen)]]));
        var dropDat = EditStemNameComposer.Build(_cache, new(name, "OBL", null, null, [], [[new(_case, _dat)]]));
        ApplyOps(_cache, dropGen);

        var refused = Assert.ThrowsAny<Exception>(() => ApplyOps(_cache, dropDat));

        Assert.Contains("no region", refused.ToString());
        Assert.Single(Get<IMoStemName>(_cache, name).RegionsOC);
    }

    [Fact]
    public void ARemovalWithAnAddedRegionIsOrderedSoApplyKeepsOneRegion()
    {
        var name = AddName("OBL", _gen);
        var operations = EditStemNameComposer.Build(_cache, new(name, "OBL", null, null, [[new(_case, _dat)]], [[new(_case, _gen)]]));
        Assert.Equal(StemNameDeleteOperationKinds.DeleteRegions, operations[^1].Kind);
        ApplyOps(_cache, operations);
        Assert.Single(Get<IMoStemName>(_cache, name).RegionsOC);
    }

    [Fact]
    public void AnUnknownOrWrongKindOfTargetIsRefusedAsNoStemName()
    {
        var missing = CanonicalId.Mint();
        Assert.Equal(RefusalCodes.InflectionUnknownStemName,
            Refusal(() => DeleteStemNameComposer.Build(_cache, new(missing, "OBL"))).Code);
        Assert.Equal(RefusalCodes.InflectionUnknownStemName,
            Refusal(() => EditStemNameComposer.Build(_cache, new(missing, "OBL", null, null, [[new(_case, _gen)]], []))).Code);
        Assert.Equal(RefusalCodes.InflectionUnknownStemName,
            Refusal(() => DeleteStemNameComposer.Build(_cache, new(_pronoun, "Pronoun"))).Code);
        Assert.Equal(RefusalCodes.InflectionUnknownStemName,
            Refusal(() => EditStemNameComposer.Build(_cache, new(_case, "Case", null, null, [[new(_case, _gen)]], []))).Code);
    }

    [Fact]
    public void ARegionNamedToRemoveTwiceIsRefused()
    {
        var name = AddName("OBL", _gen, _dat);
        var refusal = Refusal(() => EditStemNameComposer.Build(_cache,
            new(name, "OBL", null, null, [], [[new(_case, _gen)], [new(_case, _gen)]])));
        Assert.Equal(RefusalCodes.InflectionStemNameRegionInvalid, refusal.Code);
        Assert.Contains("twice", refusal.Message);
    }

    [Fact]
    public void MovingAStemNameToAnAncestorKeepsItsIdRegionsAndUsers()
    {
        var nominal = AddCategory(_cache, "Nominal");
        var noun = AddSubcategory(nominal, "Noun");
        var sibling = AddSubcategory(nominal, "PronounSub");
        var name = Created(ApplyOps(_cache,
            AuthorStemNameComposer.Build(_cache, new(noun, "POSS", Anal(_cache), [[new(_case, _gen)]]))),
            PartOfSpeechStemNamesOperationKinds.Create);
        var regionBefore = Assert.Single(Get<IMoStemName>(_cache, name).RegionsOC).Guid;
        var entry = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent("stem",
            Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem), "stem", Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, noun))));
        var allomorph = Created(entry, LexEntryLexemeFormOperationKinds.CreateLexemeForm);
        ApplyOps(_cache, EditStemAllomorphStemNameComposer.Build(_cache, new(allomorph, null, name)));

        var operations = EditStemNameComposer.Build(_cache, new(name, "POSS", null, null, [], [], nominal));
        Assert.Equal(MoStemNameMoveOperationKinds.MoveToOwner, Assert.Single(operations).Kind);
        ApplyOps(_cache, operations);

        var moved = Get<IMoStemName>(_cache, name);
        Assert.Equal(nominal.ToGuid(), moved.Owner.Guid);
        Assert.Equal(regionBefore, Assert.Single(moved.RegionsOC).Guid);
        Assert.Equal(name.ToGuid(), Get<IMoStemAllomorph>(_cache, allomorph).StemNameRA.Guid);
        Assert.Empty(Get<IPartOfSpeech>(_cache, noun).StemNamesOC);
        Assert.Single(Get<IPartOfSpeech>(_cache, nominal).StemNamesOC);
        // After moving to the shared parent, a sibling subcategory can reuse the same stem name.
        Assert.True(LexicalFormAuthoring.InCategoryOrAncestor(moved.Owner as IPartOfSpeech, Get<IPartOfSpeech>(_cache, sibling)));
    }

    [Fact]
    public void MovingAStemNameWithAnIncompatibleUserOrSameOwnerOrDuplicateNameIsRefused()
    {
        var nominal = AddCategory(_cache, "Nominal");
        var noun = AddSubcategory(nominal, "Noun");
        var other = AddSubcategory(nominal, "VerbLike");
        var name = Created(ApplyOps(_cache,
            AuthorStemNameComposer.Build(_cache, new(noun, "POSS", Anal(_cache), [[new(_case, _gen)]]))),
            PartOfSpeechStemNamesOperationKinds.Create);
        var entry = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent("stem",
            Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem), "stem", Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, noun))));
        var allomorph = Created(entry, LexEntryLexemeFormOperationKinds.CreateLexemeForm);
        ApplyOps(_cache, EditStemAllomorphStemNameComposer.Build(_cache, new(allomorph, null, name)));

        var wrongTarget = Refusal(() => EditStemNameComposer.Build(_cache, new(name, "POSS", null, null, [], [], other)));
        Assert.Equal(RefusalCodes.InflectionStemNameWrongCategory, wrongTarget.Code);
        Assert.Contains(allomorph.Value, wrongTarget.Message);

        var sameOwner = Refusal(() => EditStemNameComposer.Build(_cache, new(name, "POSS", null, null, [], [], noun)));
        Assert.Equal(RefusalCodes.InflectionStemNameWrongCategory, sameOwner.Code);

        ApplyOps(_cache, AuthorStemNameComposer.Build(_cache, new(nominal, "POSS", Anal(_cache), [[new(_case, _dat)]])));
        Assert.Throws<InvalidOperationException>(() =>
            EditStemNameComposer.Build(_cache, new(name, "POSS", null, null, [], [], nominal)));

        // Moving and renaming in the same call succeeds when the new name is unique on the target category.
        var moveAndRename = EditStemNameComposer.Build(_cache, new(name, "POSS", "POSS-SHARED", Anal(_cache), [], [], nominal));
        Assert.Equal(MoStemNameNameOperationKinds.SetName, moveAndRename[0].Kind);
        Assert.Equal(MoStemNameMoveOperationKinds.MoveToOwner, moveAndRename[1].Kind);
        ApplyOps(_cache, moveAndRename);
        Assert.Equal(nominal.ToGuid(), Get<IMoStemName>(_cache, name).Owner.Guid);
    }

    [Fact]
    public void MovingAndRenamingChecksOtherWritingSystemsAndApplyRechecksTargetUniqueness()
    {
        var nominal = AddCategory(_cache, "Nominal");
        var noun = AddSubcategory(nominal, "Noun");
        var analWs = Anal(_cache);
        var otherWs = _cache.DefaultVernWs;
        var name = Created(ApplyOps(_cache,
            AuthorStemNameComposer.Build(_cache, new(noun, "POSS", analWs, [[new(_case, _gen)]]))),
            PartOfSpeechStemNamesOperationKinds.Create);
        var existingOnNominal = Created(ApplyOps(_cache,
            AuthorStemNameComposer.Build(_cache, new(nominal, "OTHER", analWs, [[new(_case, _dat)]]))),
            PartOfSpeechStemNamesOperationKinds.Create);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            Get<IMoStemName>(_cache, name).Name.set_String(otherWs, "POSS-FR");
            Get<IMoStemName>(_cache, existingOnNominal).Name.set_String(otherWs, "POSS-FR");
        });

        // Renaming only the analysis WS must still refuse a collision on the second WS.
        var collision = Assert.Throws<InvalidOperationException>(() =>
            EditStemNameComposer.Build(_cache, new(name, "POSS", "POSS-SHARED", analWs, [], [], nominal)));
        Assert.Contains("POSS-FR", collision.Message);

        // Clear the collision, compose the move, then create a duplicate on the target before Apply.
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            Get<IMoStemName>(_cache, existingOnNominal).Name.set_String(otherWs, "DIFF-FR"));
        var move = EditStemNameComposer.Build(_cache, new(name, "POSS", null, null, [], [], nominal));
        ApplyOps(_cache, AuthorStemNameComposer.Build(_cache, new(nominal, "POSS", analWs, [[new(_case, _nom)]])));
        var applyDuplicate = Assert.Throws<InvalidOperationException>(() => ApplyOps(_cache, move));
        Assert.Contains("already exists", applyDuplicate.Message);
        Assert.Equal(noun.ToGuid(), Get<IMoStemName>(_cache, name).Owner.Guid);
    }

    [Fact]
    public void EditStemNameIntentParserParsesOwnerPartOfSpeechAndCombinedMoveAppliesCleanly()
    {
        var nominal = AddCategory(_cache, "Nominal");
        var noun = AddSubcategory(nominal, "Noun");
        var name = Created(ApplyOps(_cache,
            AuthorStemNameComposer.Build(_cache, new(noun, "POSS", Anal(_cache), [[new(_case, _gen)]]))),
            PartOfSpeechStemNamesOperationKinds.Create);
        var regionBefore = Assert.Single(Get<IMoStemName>(_cache, name).RegionsOC).Guid;

        var parsed = EditStemNameIntentParser.Parse(JsonDocument.Parse(
            $$"""{"target":"{{name.Value}}","expectedName":"POSS","ownerPartOfSpeech":"{{nominal.Value}}"}""").RootElement);
        Assert.Equal(nominal, parsed.OwnerPartOfSpeech);

        // Combined move + addRegion + removeRegion + rename passes slot registration, Dry Run, and Apply.
        var combined = EditStemNameComposer.Build(_cache,
            new(name, "POSS", "POSS-SHARED", Anal(_cache), [[new(_case, _dat)]], [[new(_case, _gen)]], nominal));
        var kinds = combined.Select(op => op.Kind).ToArray();
        Assert.Contains(StemNameDeleteOperationKinds.DeleteRegions, kinds);
        var setNameIndex = Array.IndexOf(kinds, MoStemNameNameOperationKinds.SetName);
        var moveIndex = Array.IndexOf(kinds, MoStemNameMoveOperationKinds.MoveToOwner);
        Assert.True(setNameIndex >= 0 && moveIndex > setNameIndex);
        var slots = combined.SelectMany(OperationSlotRegistry.Resolve).ToArray();
        Assert.Contains(slots, slot => slot.Field == MoStemNameMoveOperationKinds.OwnerField);
        ApplyOps(_cache, combined);

        var moved = Get<IMoStemName>(_cache, name);
        Assert.Equal(nominal.ToGuid(), moved.Owner.Guid);
        Assert.Equal("POSS-SHARED", moved.Name.get_String(_cache.DefaultAnalWs).Text);
        var regionAfter = Assert.Single(moved.RegionsOC);
        Assert.NotEqual(regionBefore, regionAfter.Guid);
        Assert.Equal(_dat.ToGuid(), Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(regionAfter.FeatureSpecsOC)).ValueRA.Guid);
    }

    [Fact]
    public void MovingAStemNameChecksDerivationalAffixAndDefaultStemUsers()
    {
        var nominal = AddCategory(_cache, "Nominal");
        var noun = AddSubcategory(nominal, "Noun");
        var other = AddSubcategory(nominal, "VerbLike");
        var name = Created(ApplyOps(_cache,
            AuthorStemNameComposer.Build(_cache, new(noun, "POSS", Anal(_cache), [[new(_case, _gen)]]))),
            PartOfSpeechStemNamesOperationKinds.Create);

        // Derivational affix whose FromPartOfSpeechRA is noun blocks moving to sibling other, allows parent nominal.
        var affixProposal = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent("der-",
            Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), "der", Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, noun, ToCategory: noun))));
        var derivMsa = Created(affixProposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create);
        ApplyOps(_cache, EditDerivationalAffixRestrictionComposer.Build(_cache, new(derivMsa, FromStemName: name)));

        var blockedByDeriv = Refusal(() => EditStemNameComposer.Build(_cache, new(name, "POSS", null, null, [], [], other)));
        Assert.Equal(RefusalCodes.InflectionStemNameWrongCategory, blockedByDeriv.Code);
        Assert.Contains(derivMsa.Value, blockedByDeriv.Message);

        // Another stem name on noun using DefaultStemRA also blocks moving to sibling other.
        ApplyOps(_cache, EditDerivationalAffixRestrictionComposer.Build(_cache, new(derivMsa, ClearFromStemName: true)));
        var dependent = Created(ApplyOps(_cache,
            AuthorStemNameComposer.Build(_cache, new(noun, "DEP", Anal(_cache), [[new(_case, _dat)]]))),
            PartOfSpeechStemNamesOperationKinds.Create);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            Get<IMoStemName>(_cache, dependent).DefaultStemRA = Get<IMoStemName>(_cache, name));

        var blockedByDefault = Refusal(() => EditStemNameComposer.Build(_cache, new(name, "POSS", null, null, [], [], other)));
        Assert.Equal(RefusalCodes.InflectionStemNameWrongCategory, blockedByDefault.Code);
        Assert.Contains(dependent.Value, blockedByDefault.Message);

        // Moving up to nominal keeps both the derivational affix and the dependent stem name valid.
        ApplyOps(_cache, EditDerivationalAffixRestrictionComposer.Build(_cache, new(derivMsa, FromStemName: name)));
        ApplyOps(_cache, EditStemNameComposer.Build(_cache, new(name, "POSS", null, null, [], [], nominal)));
        Assert.Equal(nominal.ToGuid(), Get<IMoStemName>(_cache, name).Owner.Guid);
        Assert.Equal(name.ToGuid(), Get<IMoDerivAffMsa>(_cache, derivMsa).FromStemNameRA!.Guid);
        Assert.Equal(name.ToGuid(), Get<IMoStemName>(_cache, dependent).DefaultStemRA!.Guid);
    }

    [Fact]
    public void MovingAStemNameChecksExpectedNameAgainAtApply()
    {
        var nominal = AddCategory(_cache, "Nominal");
        var noun = AddSubcategory(nominal, "Noun");
        var name = Created(ApplyOps(_cache,
            AuthorStemNameComposer.Build(_cache, new(noun, "POSS", Anal(_cache), [[new(_case, _gen)]]))),
            PartOfSpeechStemNamesOperationKinds.Create);
        var move = EditStemNameComposer.Build(_cache, new(name, "POSS", null, null, [], [], nominal));
        Rename(name, "RENAMED");

        var refused = Refusal(() => ApplyOps(_cache, move));

        Assert.Equal(RefusalCodes.InflectionStemNameChanged, refused.Code);
        Assert.Equal(noun.ToGuid(), Get<IMoStemName>(_cache, name).Owner.Guid);
    }

    private CanonicalId AddSubcategory(CanonicalId parent, string name)
    {
        var created = default(CanonicalId);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var pos = _cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            Get<IPartOfSpeech>(_cache, parent).SubPossibilitiesOS.Add(pos);
            pos.Name.set_String(_cache.DefaultAnalWs, name);
            created = CanonicalId.FromGuid(pos.Guid);
        });
        return created;
    }

    [Fact]
    public void ARenameToAnotherStemNamesNameIsRefused()
    {
        var name = AddName("OBL", _gen);
        AddName("OTHER", _dat);
        var duplicate = Assert.ThrowsAny<Exception>(() => EditStemNameComposer.Build(_cache,
            new(name, "OBL", "OTHER", Anal(_cache), [], [])));
        Assert.Contains("already exists", duplicate.Message);
        Assert.Single(EditStemNameComposer.Build(_cache, new(name, "OBL", "OBL", Anal(_cache), [], [])));
    }

    [Fact]
    public void AnAddedRegionWithAnUnknownOrRepeatedFeatureOrValueIsRefused()
    {
        var name = AddName("OBL", _gen);
        Assert.Equal(RefusalCodes.InflectionUnknownFeature, Refusal(() => EditStemNameComposer.Build(_cache,
            new(name, "OBL", null, null, [[new(CanonicalId.Mint(), _dat)]], []))).Code);
        Assert.Equal(RefusalCodes.InflectionUnknownFeatureValue, Refusal(() => EditStemNameComposer.Build(_cache,
            new(name, "OBL", null, null, [[new(_case, CanonicalId.Mint())]], []))).Code);
        var repeated = Assert.ThrowsAny<Exception>(() => EditStemNameComposer.Build(_cache,
            new(name, "OBL", null, null, [[new(_case, _dat), new(_case, _nom)]], [])));
        Assert.Contains("only once", repeated.Message);
        Assert.Single(Get<IMoStemName>(_cache, name).RegionsOC);
    }
}
