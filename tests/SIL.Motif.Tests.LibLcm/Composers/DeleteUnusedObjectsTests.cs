using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>The four composers that delete an object nothing refers to: delete, refuse naming referrers, Dry Run effect.</summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class DeleteUnusedObjectsTests(PristineProjectFixture pristine)
{
    private static CanonicalId NewFeature(LcmCache cache, string name) =>
        Created(ApplyOps(cache, AuthorExceptionFeatureComposer.Build(cache, new(name, Anal(cache)))),
            CmPossibilityListPossibilitiesOperationKinds.Create);

    private static CanonicalId NewNaturalClass(LcmCache cache, string name, string abbreviation)
    {
        IPhNaturalClass created = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            created = cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
            cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(created);
            created.Name.set_String(cache.DefaultAnalWs, name);
            created.Abbreviation.set_String(cache.DefaultAnalWs, abbreviation);
        });
        return Id(created);
    }

    private static string Refusal(Action build) => Assert.Throws<InvalidOperationException>(build).Message;

    [Fact]
    public void AnUnreferencedExceptionFeatureIsDeletedAndTheDryRunReportsTheEffect()
    {
        using var cache = pristine.NewScratch();
        var feature = NewFeature(cache, "Loan stem");
        var operations = DeleteUnusedObjectsComposer.BuildExceptionFeature(cache, new(feature, "Loan stem"));
        var operation = Assert.Single(operations);
        Assert.Equal(UnusedObjectDeleteOperationKinds.DeleteExceptionFeature, operation.Kind);
        var dry = ScratchDryRun.Of(cache, Proposal(operations));
        var effect = Assert.Single(dry.ExpectedEffects);
        Assert.Equal(feature, effect.CanonicalId);
        Assert.True(Exists(cache, feature));
        ApplyOps(cache, operations);
        Assert.False(Exists(cache, feature));
    }

    [Fact]
    public void AnExceptionFeatureAStemStillCarriesIsRefusedNamingTheStem()
    {
        using var cache = pristine.NewScratch();
        var verb = AddCategory(cache, "Verb");
        var stem = AddStem(cache, "kaun", verb);
        var feature = NewFeature(cache, "Loan stem");
        ApplyOps(cache, EditExceptionFeaturesComposer.Build(cache, new(stem.Msa, [feature])));
        var message = Refusal(() => DeleteUnusedObjectsComposer.BuildExceptionFeature(cache, new(feature, "Loan stem")));
        Assert.Contains("MoStemMsa", message);
        Assert.Contains(stem.Msa.ToGuid().ToString("D"), message);
        Assert.Contains("kaun", message);
        Assert.True(Exists(cache, feature));
        Assert.Contains("not 'Other'", Refusal(() =>
            DeleteUnusedObjectsComposer.BuildExceptionFeature(cache, new(feature, "Other"))));
    }

    [Fact]
    public void AnUnreferencedEnvironmentIsDeletedAndAnAllomorphUseIsRefused()
    {
        using var cache = pristine.NewScratch();
        var unused = AddEnvironment(cache, "free");
        var used = AddEnvironment(cache, "used");
        var proposal = ApplyOps(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent("tu", Vern(cache),
            MorphType(MoMorphTypeTags.kguidMorphStem), "person", Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, AddCategory(cache, "Noun")), null, null, [used])));
        var form = Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm);
        var message = Refusal(() => DeleteUnusedObjectsComposer.BuildEnvironment(cache, new(used, "used")));
        Assert.Contains(form.ToGuid().ToString("D"), message);
        Assert.Contains("tu", message);

        var operations = DeleteUnusedObjectsComposer.BuildEnvironment(cache, new(unused, "free"));
        var dry = ScratchDryRun.Of(cache, Proposal(operations));
        Assert.Equal(unused, Assert.Single(dry.ExpectedEffects).CanonicalId);
        ApplyOps(cache, operations);
        Assert.False(Exists(cache, unused));
        Assert.True(Exists(cache, used));
    }

    [Fact]
    public void AnEnvironmentNameIsMatchedInEitherNormalizationFormAndTheRefusalTextRoundTrips()
    {
        using var cache = pristine.NewScratch();
        const string nfc = "SME-7 complete word before \u010D\u0161\u00E1";
        var id = AddEnvironment(cache, nfc);

        Assert.Single(DeleteUnusedObjectsComposer.BuildEnvironment(cache, new(id, nfc)));
        Assert.Single(DeleteUnusedObjectsComposer.BuildEnvironment(cache, new(id, nfc.Normalize(System.Text.NormalizationForm.FormD))));

        var message = Refusal(() => DeleteUnusedObjectsComposer.BuildEnvironment(cache, new(id, "SME-7 other")));
        var printed = message.Split("the name or string ")[1].Split('\'')[1];
        Assert.Equal(nfc, printed.Normalize(System.Text.NormalizationForm.FormC));
        Assert.Single(DeleteUnusedObjectsComposer.BuildEnvironment(cache, new(id, printed)));
    }

    [Fact]
    public void ANaturalClassNamedInAnEnvironmentStringIsRefusedAndAFreeOneIsDeleted()
    {
        using var cache = pristine.NewScratch();
        var named = NewNaturalClass(cache, "Consonants", "C");
        var free = NewNaturalClass(cache, "Vowels", "V");
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            environment.StringRepresentation = TsStringUtils.MakeString("/ [C] _", cache.DefaultVernWs);
        });
        var message = Refusal(() => DeleteUnusedObjectsComposer.BuildNaturalClass(cache, new(named, "Consonants")));
        Assert.Contains("PhEnvironment", message);

        var operations = DeleteUnusedObjectsComposer.BuildNaturalClass(cache, new(free, "Vowels"));
        var dry = ScratchDryRun.Of(cache, Proposal(operations));
        Assert.Equal(free, Assert.Single(dry.ExpectedEffects).CanonicalId);
        ApplyOps(cache, operations);
        Assert.False(Exists(cache, free));
        Assert.True(Exists(cache, named));
    }

    [Fact]
    public void ANaturalClassAnotherObjectReferencesIsRefusedAtComposeTime()
    {
        using var cache = pristine.NewScratch();
        var data = cache.LangProject.PhonologicalDataOA;
        var target = NewNaturalClass(cache, "Stops", "STP");
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var rule = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
            data.PhonRulesOS.Add(rule);
            var rhs = cache.ServiceLocator.GetInstance<IPhSegRuleRHSFactory>().Create();
            rule.RightHandSidesOS.Add(rhs);
            var context = cache.ServiceLocator.GetInstance<IPhSimpleContextNCFactory>().Create();
            rhs.LeftContextOA = context;
            context.FeatureStructureRA = Get<IPhNaturalClass>(cache, target);
        });
        Assert.Contains("PhSimpleContextNC", Refusal(() =>
            DeleteUnusedObjectsComposer.BuildNaturalClass(cache, new(target, "Stops"))));
    }

    [Fact]
    public void ATextSegmentNoteIsDeletedAndTheDryRunReportsTheEffect()
    {
        using var cache = pristine.NewScratch();
        INote note = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var text = cache.ServiceLocator.GetInstance<ITextFactory>().Create();
            text.Name.set_String(cache.DefaultAnalWs, "T");
            text.ContentsOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            var para = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            text.ContentsOA.ParagraphsOS.Add(para);
            para.Contents = TsStringUtils.MakeString("alpha beta.", cache.DefaultVernWs);
            ParagraphParser.ParseParagraph(para);
            note = cache.ServiceLocator.GetInstance<INoteFactory>().Create();
            para.SegmentsOS[0].NotesOS.Add(note);
            note.Content.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("check this", cache.DefaultAnalWs));
        });
        var id = Id(note);
        var segment = (ISegment)note.Owner;
        Assert.Contains("not 'other'", Refusal(() =>
            DeleteUnusedObjectsComposer.BuildTextSegmentNote(cache, new(id, "other"))));
        var operations = DeleteUnusedObjectsComposer.BuildTextSegmentNote(cache, new(id, "check this"));
        var dry = ScratchDryRun.Of(cache, Proposal(operations));
        Assert.Equal(id, Assert.Single(dry.ExpectedEffects).CanonicalId);
        ApplyOps(cache, operations);
        Assert.False(Exists(cache, id));
        Assert.Empty(segment.NotesOS);
    }

    [Fact]
    public void ANoteTargetThatIsNotASegmentNoteIsRefused()
    {
        using var cache = pristine.NewScratch();
        var feature = NewFeature(cache, "Loan stem");
        Assert.ThrowsAny<Exception>(() => DeleteUnusedObjectsComposer.BuildTextSegmentNote(cache, new(feature, "x")));
    }

    [Fact]
    public void AnEmptyInflectionClassIsDeletedThroughAProposalAndTheDryRunReportsTheEffect()
    {
        using var cache = pristine.NewScratch();
        var noun = AddCategory(cache, "Noun");
        var empty = AddInflectionClass(cache, noun, "G8");
        var kept = AddInflectionClass(cache, noun, "G1");
        var parsed = DeleteUnusedObjectsIntentParser.ParseInflectionClass(System.Text.Json.JsonDocument.Parse(
            $"{{\"inflectionClass\":\"{empty.Value}\",\"expectedName\":\"G8\"}}").RootElement);
        var operations = DeleteUnusedObjectsComposer.BuildInflectionClass(cache, parsed);
        var operation = Assert.Single(operations);
        Assert.Equal(UnusedObjectDeleteOperationKinds.DeleteInflectionClass, operation.Kind);
        var dry = ScratchDryRun.Of(cache, Proposal(operations));
        Assert.Equal(empty, Assert.Single(dry.ExpectedEffects).CanonicalId);
        Assert.True(Exists(cache, empty));
        ApplyOps(cache, operations);
        Assert.False(Exists(cache, empty));
        Assert.True(Exists(cache, kept));
        Assert.Single(Get<IPartOfSpeech>(cache, noun).InflectionClassesOC);
    }

    [Fact]
    public void AnInflectionClassAStemAndAnAffixAllomorphStillUseIsRefusedNamingThem()
    {
        using var cache = pristine.NewScratch();
        var noun = AddCategory(cache, "Noun");
        var used = AddInflectionClass(cache, noun, "G3");
        var stem = AddStem(cache, "kaun", noun, used);
        var prefix = AddInflectionalPrefix(cache, "wa", noun);
        ApplyOps(cache, EditAffixInflectionClassesComposer.Build(cache, new(prefix.Form, [], [used])));
        var message = Refusal(() => DeleteUnusedObjectsComposer.BuildInflectionClass(cache, new(used, "G3")));
        Assert.Contains("MoStemMsa", message);
        Assert.Contains(stem.Msa.ToGuid().ToString("D"), message);
        Assert.Contains("kaun", message);
        Assert.Contains("MoAffixAllomorph", message);
        Assert.Contains(prefix.Form.ToGuid().ToString("D"), message);
        Assert.True(Exists(cache, used));
        Assert.Contains("not 'G9'", Refusal(() =>
            DeleteUnusedObjectsComposer.BuildInflectionClass(cache, new(used, "G9"))));
    }

    [Fact]
    public void AnInflectionClassWithSubclassesIsRefusedNamingTheSubclass()
    {
        using var cache = pristine.NewScratch();
        var noun = AddCategory(cache, "Noun");
        var parent = AddInflectionClass(cache, noun, "Parent");
        var child = Created(ApplyOps(cache, AuthorInflectionClassComposer.Build(cache,
            new(noun, "Child", Anal(cache), Parent: parent))), MoInflClassSubclassesOperationKinds.Create);
        var message = Refusal(() => DeleteUnusedObjectsComposer.BuildInflectionClass(cache, new(parent, "Parent")));
        Assert.Contains("subclass", message);
        Assert.Contains(child.ToGuid().ToString("D"), message);
        Assert.True(Exists(cache, parent));
        // The subclass itself is empty and deletes, leaving the parent.
        ApplyOps(cache, DeleteUnusedObjectsComposer.BuildInflectionClass(cache, new(child, "Child")));
        Assert.False(Exists(cache, child));
        Assert.True(Exists(cache, parent));
    }

    [Fact]
    public void AnUnknownInflectionClassIdIsRefused()
    {
        using var cache = pristine.NewScratch();
        Assert.ThrowsAny<Exception>(() => DeleteUnusedObjectsComposer.BuildInflectionClass(cache,
            new(CanonicalId.Mint(), "G8")));
    }

    private static (CanonicalId Feature, CanonicalId Sg, CanonicalId Pl) NewClosedFeature(LcmCache cache, string name)
    {
        IFsClosedFeature feature = null!;
        IFsSymFeatVal sg = null!, pl = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var system = cache.LangProject.MsFeatureSystemOA;
            feature = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            system.FeaturesOC.Add(feature);
            feature.Name.set_String(cache.DefaultAnalWs, name);
            sg = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(sg);
            sg.Name.set_String(cache.DefaultAnalWs, "singular");
            pl = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(pl);
            pl.Name.set_String(cache.DefaultAnalWs, "plural");
        });
        return (Id(feature), Id(sg), Id(pl));
    }

    [Fact]
    public void AnUnusedClosedInflectionFeatureAndItsValuesAreDeletedAndTheDryRunReportsTheEffect()
    {
        using var cache = pristine.NewScratch();
        var (feature, sg, pl) = NewClosedFeature(cache, "Number");
        var parsed = DeleteUnusedObjectsIntentParser.ParseInflectionFeature(System.Text.Json.JsonDocument.Parse(
            $"{{\"feature\":\"{feature.Value}\",\"expectedName\":\"Number\"}}").RootElement);
        var operations = DeleteUnusedObjectsComposer.BuildInflectionFeature(cache, parsed);
        var operation = Assert.Single(operations);
        Assert.Equal(UnusedObjectDeleteOperationKinds.DeleteInflectionFeature, operation.Kind);
        var dry = ScratchDryRun.Of(cache, Proposal(operations));
        Assert.Equal(feature, Assert.Single(dry.ExpectedEffects).CanonicalId);
        Assert.True(Exists(cache, feature));
        Assert.True(Exists(cache, sg));
        Assert.True(Exists(cache, pl));
        ApplyOps(cache, operations);
        Assert.False(Exists(cache, feature));
        Assert.False(Exists(cache, sg));
        Assert.False(Exists(cache, pl));
    }

    [Fact]
    public void AnInflectionFeatureWithStaleNameOrOutsideMsFeatureSystemIsRefused()
    {
        using var cache = pristine.NewScratch();
        var (feature, _, _) = NewClosedFeature(cache, "Gender");
        Assert.Contains("not 'Number'", Refusal(() =>
            DeleteUnusedObjectsComposer.BuildInflectionFeature(cache, new(feature, "Number"))));

        IFsClosedFeature phFeature = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            phFeature = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.PhonologicalDataOA.FeatConstraintsOS.Add(
                cache.ServiceLocator.GetInstance<IPhFeatureConstraintFactory>().Create());
            cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(phFeature);
            phFeature.Name.set_String(cache.DefaultAnalWs, "Voice");
        });
        Assert.Contains("morphosyntactic feature system", Refusal(() =>
            DeleteUnusedObjectsComposer.BuildInflectionFeature(cache, new(Id(phFeature), "Voice"))));
    }

    [Fact]
    public void AnInflectionFeatureReferencedByMsaAllomorphTemplateSlotStemNameOrCategoryIsRefused()
    {
        using var cache = pristine.NewScratch();
        var noun = AddCategory(cache, "Noun");
        var stem = AddStem(cache, "mesa", noun);
        var prefix = AddInflectionalPrefix(cache, "lo", noun);
        var (byMsa, msaVal, _) = NewClosedFeature(cache, "NumMsa");
        var (byAllo, alloVal, _) = NewClosedFeature(cache, "NumAllo");
        var (bySlot, slotVal, _) = NewClosedFeature(cache, "NumSlot");
        var (byStemName, snVal, _) = NewClosedFeature(cache, "NumStemName");
        var (byCategory, _, _) = NewClosedFeature(cache, "NumCat");
        var (byValueOnly, valOnly, _) = NewClosedFeature(cache, "NumValOnly");

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            static void Attach(IFsFeatStruc fs, LcmCache c, CanonicalId? feat, CanonicalId? val)
            {
                var spec = c.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
                fs.FeatureSpecsOC.Add(spec);
                if (feat is { } f) spec.FeatureRA = Get<IFsClosedFeature>(c, f);
                if (val is { } v) spec.ValueRA = Get<IFsSymFeatVal>(c, v);
            }

            var stemMsa = Get<IMoStemMsa>(cache, stem.Msa);
            stemMsa.MsFeaturesOA = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            Attach(stemMsa.MsFeaturesOA, cache, byMsa, msaVal);

            var allo = Get<IMoAffixAllomorph>(cache, prefix.Form);
            allo.MsEnvFeaturesOA = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            Attach(allo.MsEnvFeaturesOA, cache, byAllo, alloVal);

            var template = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create();
            Get<IPartOfSpeech>(cache, noun).AffixTemplatesOS.Add(template);
            var slot = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
            Get<IPartOfSpeech>(cache, noun).AffixSlotsOC.Add(slot);
            slot.Name.set_String(cache.DefaultAnalWs, "NumberSlot");
            template.PrefixSlotsRS.Add(slot);
            var inflMsa = Get<IMoInflAffMsa>(cache, prefix.Msa);
            inflMsa.SlotsRC.Add(slot);
            inflMsa.InflFeatsOA = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            Attach(inflMsa.InflFeatsOA, cache, bySlot, slotVal);

            var stemName = cache.ServiceLocator.GetInstance<IMoStemNameFactory>().Create();
            Get<IPartOfSpeech>(cache, noun).StemNamesOC.Add(stemName);
            stemName.Name.set_String(cache.DefaultAnalWs, "PluralStem");
            var region = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            stemName.RegionsOC.Add(region);
            Attach(region, cache, byStemName, snVal);

            Get<IPartOfSpeech>(cache, noun).InflectableFeatsRC.Add(Get<IFsClosedFeature>(cache, byCategory));

            var valOnlyFs = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            var valOnlySn = cache.ServiceLocator.GetInstance<IMoStemNameFactory>().Create();
            Get<IPartOfSpeech>(cache, noun).StemNamesOC.Add(valOnlySn);
            valOnlySn.Name.set_String(cache.DefaultAnalWs, "ValOnlyStem");
            valOnlySn.RegionsOC.Add(valOnlyFs);
            Attach(valOnlyFs, cache, null, valOnly);
        });

        var msaMsg = Refusal(() => DeleteUnusedObjectsComposer.BuildInflectionFeature(cache, new(byMsa, "NumMsa")));
        Assert.Contains("MoStemMsa", msaMsg);
        Assert.Contains("mesa", msaMsg);

        var alloMsg = Refusal(() => DeleteUnusedObjectsComposer.BuildInflectionFeature(cache, new(byAllo, "NumAllo")));
        Assert.Contains("MoAffixAllomorph", alloMsg);
        Assert.Contains("lo", alloMsg);

        var slotMsg = Refusal(() => DeleteUnusedObjectsComposer.BuildInflectionFeature(cache, new(bySlot, "NumSlot")));
        Assert.Contains("MoInflAffMsa", slotMsg);
        Assert.Contains("lo", slotMsg);

        var snMsg = Refusal(() => DeleteUnusedObjectsComposer.BuildInflectionFeature(cache, new(byStemName, "NumStemName")));
        Assert.Contains("MoStemName", snMsg);
        Assert.Contains("PluralStem", snMsg);

        var catMsg = Refusal(() => DeleteUnusedObjectsComposer.BuildInflectionFeature(cache, new(byCategory, "NumCat")));
        Assert.Contains("PartOfSpeech", catMsg);
        Assert.Contains("Noun", catMsg);

        var valOnlyMsg = Refusal(() => DeleteUnusedObjectsComposer.BuildInflectionFeature(cache, new(byValueOnly, "NumValOnly")));
        Assert.Contains("ValOnlyStem", valOnlyMsg);
    }

    [Fact]
    public void AnInflectionFeatureReferencedByAnInflectionClassVariantTypeIsRefused()
    {
        using var cache = pristine.NewScratch();
        var (feature, val, _) = NewClosedFeature(cache, "Tense");
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var inflType = cache.ServiceLocator.GetInstance<ILexEntryInflTypeFactory>().Create();
            cache.LangProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS.Add(inflType);
            inflType.Name.set_String(cache.DefaultAnalWs, "PastIrreg");
            inflType.InflFeatsOA = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
            inflType.InflFeatsOA.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = Get<IFsClosedFeature>(cache, feature);
            spec.ValueRA = Get<IFsSymFeatVal>(cache, val);
        });
        var message = Refusal(() => DeleteUnusedObjectsComposer.BuildInflectionFeature(cache, new(feature, "Tense")));
        Assert.Contains("LexEntryInflType", message);
        Assert.Contains("PastIrreg", message);
    }

    [Fact]
    public void AnUnusedInflectionFeatureValueIsDeletedLeavingTheFeatureAndOtherValuesIntact()
    {
        using var cache = pristine.NewScratch();
        var (feature, sg, pl) = NewClosedFeature(cache, "Case");
        var parsed = DeleteUnusedObjectsIntentParser.ParseInflectionFeatureValue(System.Text.Json.JsonDocument.Parse(
            $"{{\"value\":\"{pl.Value}\",\"expectedName\":\"plural\"}}").RootElement);
        var operations = DeleteUnusedObjectsComposer.BuildInflectionFeatureValue(cache, parsed);
        var operation = Assert.Single(operations);
        Assert.Equal(UnusedObjectDeleteOperationKinds.DeleteInflectionFeatureValue, operation.Kind);
        var dry = ScratchDryRun.Of(cache, Proposal(operations));
        Assert.Equal(pl, Assert.Single(dry.ExpectedEffects).CanonicalId);
        Assert.True(Exists(cache, pl));
        ApplyOps(cache, operations);
        Assert.False(Exists(cache, pl));
        Assert.True(Exists(cache, feature));
        Assert.True(Exists(cache, sg));
        Assert.Single(Get<IFsClosedFeature>(cache, feature).ValuesOC);
    }

    [Fact]
    public void AnInflectionFeatureValueInUseStaleOrLastOrOutsideMsSystemIsRefusedNamingUsers()
    {
        using var cache = pristine.NewScratch();
        var noun = AddCategory(cache, "Noun");
        var stem = AddStem(cache, "ev", noun);
        var (feature, sg, pl) = NewClosedFeature(cache, "Case");
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var msa = Get<IMoStemMsa>(cache, stem.Msa);
            msa.MsFeaturesOA = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
            msa.MsFeaturesOA.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = Get<IFsClosedFeature>(cache, feature);
            spec.ValueRA = Get<IFsSymFeatVal>(cache, sg);
        });

        var inUse = Refusal(() => DeleteUnusedObjectsComposer.BuildInflectionFeatureValue(cache, new(sg, "singular")));
        Assert.Contains("MoStemMsa", inUse);
        Assert.Contains("ev", inUse);

        Assert.Contains("not 'other'", Refusal(() =>
            DeleteUnusedObjectsComposer.BuildInflectionFeatureValue(cache, new(pl, "other"))));

        // Delete the unused second value, then the remaining value is refused as the last value.
        ApplyOps(cache, DeleteUnusedObjectsComposer.BuildInflectionFeatureValue(cache, new(pl, "plural")));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var spec in Get<IMoStemMsa>(cache, stem.Msa).MsFeaturesOA.FeatureSpecsOC.ToArray())
                spec.Delete();
        });
        var last = Refusal(() => DeleteUnusedObjectsComposer.BuildInflectionFeatureValue(cache, new(sg, "singular")));
        Assert.Contains("last value", last);
        Assert.Contains("compose-delete-inflection-feature", last);

        // A phonological feature value is refused by the inflection feature value composer.
        IFsSymFeatVal phVal = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var phFeat = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(phFeat);
            phFeat.Name.set_String(cache.DefaultAnalWs, "Voice");
            phVal = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            phFeat.ValuesOC.Add(phVal);
            phVal.Name.set_String(cache.DefaultAnalWs, "plus");
        });
        Assert.Contains("morphosyntactic feature system", Refusal(() =>
            DeleteUnusedObjectsComposer.BuildInflectionFeatureValue(cache, new(Id(phVal), "plus"))));
    }

    private static (CanonicalId Feature, CanonicalId Plus, CanonicalId Minus) NewPhonologicalFeature(LcmCache cache, string name)
    {
        IFsClosedFeature feature = null!;
        IFsSymFeatVal plus = null!, minus = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var system = cache.LangProject.PhFeatureSystemOA;
            feature = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            system.FeaturesOC.Add(feature);
            feature.Name.set_String(cache.DefaultAnalWs, name);
            plus = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(plus);
            plus.Name.set_String(cache.DefaultAnalWs, "plus");
            minus = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(minus);
            minus.Name.set_String(cache.DefaultAnalWs, "minus");
        });
        return (Id(feature), Id(plus), Id(minus));
    }

    [Fact]
    public void AnUnusedClosedPhonologicalFeatureAndItsValuesAreDeletedAndTheDryRunReportsTheEffect()
    {
        using var cache = pristine.NewScratch();
        var (feature, plus, minus) = NewPhonologicalFeature(cache, "SegmentIdentity");
        var parsed = DeleteUnusedObjectsIntentParser.ParsePhonologicalFeature(System.Text.Json.JsonDocument.Parse(
            $"{{\"feature\":\"{feature.Value}\",\"expectedName\":\"SegmentIdentity\"}}").RootElement);
        var operations = DeleteUnusedObjectsComposer.BuildPhonologicalFeature(cache, parsed);
        var operation = Assert.Single(operations);
        Assert.Equal(UnusedObjectDeleteOperationKinds.DeletePhonologicalFeature, operation.Kind);
        var dry = ScratchDryRun.Of(cache, Proposal(operations));
        Assert.Equal(feature, Assert.Single(dry.ExpectedEffects).CanonicalId);
        Assert.True(Exists(cache, feature));
        Assert.True(Exists(cache, plus));
        Assert.True(Exists(cache, minus));
        ApplyOps(cache, operations);
        Assert.False(Exists(cache, feature));
        Assert.False(Exists(cache, plus));
        Assert.False(Exists(cache, minus));
    }

    [Fact]
    public void APhonologicalFeatureWithStaleNameOrOutsidePhFeatureSystemIsRefused()
    {
        using var cache = pristine.NewScratch();
        var (phFeature, _, _) = NewPhonologicalFeature(cache, "Voice");
        Assert.Contains("not 'Nasality'", Refusal(() =>
            DeleteUnusedObjectsComposer.BuildPhonologicalFeature(cache, new(phFeature, "Nasality"))));

        var (msFeature, _, _) = NewClosedFeature(cache, "Number");
        Assert.Contains("phonological feature system", Refusal(() =>
            DeleteUnusedObjectsComposer.BuildPhonologicalFeature(cache, new(msFeature, "Number"))));
    }

    [Fact]
    public void APhonologicalFeatureUsedByPhonemeNaturalClassRuleOrConstraintIsRefusedNamingUsers()
    {
        using var cache = pristine.NewScratch();
        var (byPhoneme, pPlus, _) = NewPhonologicalFeature(cache, "VoiceP");
        var (byClass, cPlus, _) = NewPhonologicalFeature(cache, "VoiceC");
        var (byRule, _, _) = NewPhonologicalFeature(cache, "VoiceR");
        var (byOrphan, _, _) = NewPhonologicalFeature(cache, "VoiceO");

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            static void Attach(IFsFeatStruc fs, LcmCache c, CanonicalId feat, CanonicalId val)
            {
                var spec = c.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
                fs.FeatureSpecsOC.Add(spec);
                spec.FeatureRA = Get<IFsClosedFeature>(c, feat);
                spec.ValueRA = Get<IFsSymFeatVal>(c, val);
            }

            var data = cache.LangProject.PhonologicalDataOA;
            var phonemeSet = data.PhonemeSetsOS.FirstOrDefault();
            if (phonemeSet is null)
            {
                phonemeSet = cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create();
                data.PhonemeSetsOS.Add(phonemeSet);
            }
            var phoneme = cache.ServiceLocator.GetInstance<IPhPhonemeFactory>().Create();
            phonemeSet.PhonemesOC.Add(phoneme);
            phoneme.Name.set_String(cache.DefaultAnalWs, "p");
            phoneme.FeaturesOA = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            Attach(phoneme.FeaturesOA, cache, byPhoneme, pPlus);

            var nc = cache.ServiceLocator.GetInstance<IPhNCFeaturesFactory>().Create();
            data.NaturalClassesOS.Add(nc);
            nc.Name.set_String(cache.DefaultAnalWs, "VoicedStops");
            nc.FeaturesOA = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            Attach(nc.FeaturesOA, cache, byClass, cPlus);

            var rule = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
            data.PhonRulesOS.Add(rule);
            rule.Name.set_String(cache.DefaultAnalWs, "VoicingRule");
            var rhs = cache.ServiceLocator.GetInstance<IPhSegRuleRHSFactory>().Create();
            rule.RightHandSidesOS.Add(rhs);
            var ctx = cache.ServiceLocator.GetInstance<IPhSimpleContextNCFactory>().Create();
            rhs.LeftContextOA = ctx;
            var ruleConstraint = cache.ServiceLocator.GetInstance<IPhFeatureConstraintFactory>().Create();
            data.FeatConstraintsOS.Add(ruleConstraint);
            ruleConstraint.FeatureRA = Get<IFsClosedFeature>(cache, byRule);
            ctx.PlusConstrRS.Add(ruleConstraint);

            var orphanConstraint = cache.ServiceLocator.GetInstance<IPhFeatureConstraintFactory>().Create();
            data.FeatConstraintsOS.Add(orphanConstraint);
            orphanConstraint.FeatureRA = Get<IFsClosedFeature>(cache, byOrphan);
        });

        var phonemeMsg = Refusal(() => DeleteUnusedObjectsComposer.BuildPhonologicalFeature(cache, new(byPhoneme, "VoiceP")));
        Assert.Contains("PhPhoneme", phonemeMsg);
        Assert.Contains("'p'", phonemeMsg);

        var classMsg = Refusal(() => DeleteUnusedObjectsComposer.BuildPhonologicalFeature(cache, new(byClass, "VoiceC")));
        Assert.Contains("PhNCFeatures", classMsg);
        Assert.Contains("VoicedStops", classMsg);

        var ruleMsg = Refusal(() => DeleteUnusedObjectsComposer.BuildPhonologicalFeature(cache, new(byRule, "VoiceR")));
        Assert.Contains("PhRegularRule", ruleMsg);
        Assert.Contains("VoicingRule", ruleMsg);

        var orphanMsg = Refusal(() => DeleteUnusedObjectsComposer.BuildPhonologicalFeature(cache, new(byOrphan, "VoiceO")));
        Assert.Contains("PhFeatureConstraint", orphanMsg);
    }
}
