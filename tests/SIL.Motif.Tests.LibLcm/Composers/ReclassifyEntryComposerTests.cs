using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class ReclassifyEntryComposerTests(PristineProjectFixture pristine)
{
    [Fact]
    public void ReclassifyUpdatesClassRetiresAlternatesClearsStemNameAndPreservesIdsAndApprovedReading()
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var listedClass = AddInflectionClass(cache, category, "listed");
        var ruleClass = AddInflectionClass(cache, category, "rule-based");
        var stemName = AddStemName(cache, category, "past-stem");
        var (entryId, msaId, lexemeId) = AddStem(cache, "walk", category, listedClass);
        var senseId = AddSense(cache, entryId, msaId, "walk");
        var altOne = AddAlternateStem(cache, entryId, "walka", stemName);
        var altTwo = AddAlternateStem(cache, entryId, "walko", stemName);
        SetStemName(cache, lexemeId, stemName);
        var bundleId = AddMorphBundle(cache, "walk", lexemeId, msaId, senseId);

        var ops = ReclassifyEntryComposer.Build(cache, new ReclassifyEntryIntent(
            entryId, ruleClass, ExpectedInflectionClass: listedClass, HasExpectedInflectionClass: true,
            RetireAllomorphs: [altOne, altTwo], ClearStemNames: true));

        Assert.Contains(ops, op => op.Kind == MoStemMsaInflectionClassOperationKinds.SetInflectionClass);
        Assert.Contains(ops, op => op.Kind == MoStemAllomorphStemNameOperationKinds.ClearStemName && op.Target == lexemeId);
        Assert.Equal(2, ops.Count(op => op.Kind == AlternateFormRemoveOperationKinds.Remove));
        Assert.DoesNotContain(ops, op => op.Kind == MoStemAllomorphStemNameOperationKinds.ClearStemName &&
            (op.Target == altOne || op.Target == altTwo));

        ApplyOps(cache, ops);

        Assert.True(Exists(cache, entryId));
        Assert.True(Exists(cache, senseId));
        Assert.True(Exists(cache, msaId));
        Assert.True(Exists(cache, lexemeId));
        Assert.False(Exists(cache, altOne));
        Assert.False(Exists(cache, altTwo));
        Assert.True(Exists(cache, stemName));
        Assert.Equal(ruleClass.ToGuid(), Get<IMoStemMsa>(cache, msaId).InflectionClassRA.Guid);
        Assert.Null(Get<IMoStemAllomorph>(cache, lexemeId).StemNameRA);
        Assert.Empty(Get<ILexEntry>(cache, entryId).AlternateFormsOS);

        var bundle = Get<IWfiMorphBundle>(cache, bundleId);
        Assert.Equal(lexemeId.ToGuid(), bundle.MorphRA.Guid);
        Assert.Equal(msaId.ToGuid(), bundle.MsaRA.Guid);
        Assert.Equal(senseId.ToGuid(), bundle.SenseRA.Guid);
    }

    [Fact]
    public void ClearFeaturesAndClearClassAndKeepStemNamesWorkAsAuthored()
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var cls = AddInflectionClass(cache, category, "classA");
        var stemName = AddStemName(cache, category, "stem-a");
        var (entryId, msaId, lexemeId) = AddStem(cache, "root", category, cls);
        SetStemName(cache, lexemeId, stemName);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            Get<IMoStemMsa>(cache, msaId).MsFeaturesOA = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create());

        var ops = ReclassifyEntryComposer.Build(cache, new ReclassifyEntryIntent(
            entryId, InflectionClass: null, ClearFeatures: true, ClearStemNames: false));

        Assert.Equal(
            [MoStemMsaInflectionClassOperationKinds.ClearInflectionClass, MoStemMsaMsFeaturesOperationKinds.DeleteMsFeatures],
            ops.Select(op => op.Kind).ToArray());

        ApplyOps(cache, ops);

        Assert.Null(Get<IMoStemMsa>(cache, msaId).InflectionClassRA);
        Assert.Null(Get<IMoStemMsa>(cache, msaId).MsFeaturesOA);
        Assert.Equal(stemName.ToGuid(), Get<IMoStemAllomorph>(cache, lexemeId).StemNameRA.Guid);
    }

    [Fact]
    public void KeptAlternateWithoutEnvironmentWarnsWhenItsStemNameIsCleared()
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var listed = AddInflectionClass(cache, category, "listed");
        var ruled = AddInflectionClass(cache, category, "ruled");
        var stemName = AddStemName(cache, category, "past");
        var env = AddEnvironment(cache, "before-vowel");
        var (entryId, _, _) = AddStem(cache, "run", category, listed);
        var bareAlt = AddAlternateStem(cache, entryId, "ran", stemName);
        var envAlt = AddAlternateStem(cache, entryId, "runn", stemName, env);

        var warnings = ReclassifyEntryComposer.ReadWarnings(cache, new ReclassifyEntryIntent(entryId, ruled));
        var only = Assert.Single(warnings);
        Assert.Equal("unrestricted-alternate-form", only.Kind);
        Assert.Equal(bareAlt.Value, only.Id);
        Assert.DoesNotContain(warnings, item => item.Id == envAlt.Value);

        var retiredWarnings = ReclassifyEntryComposer.ReadWarnings(cache,
            new ReclassifyEntryIntent(entryId, ruled, RetireAllomorphs: [bareAlt]));
        Assert.Empty(retiredWarnings);
    }

    [Fact]
    public void MultipleStemMsasRequireExplicitSelectionAndNoOpEmitsNothing()
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var clsA = AddInflectionClass(cache, category, "classA");
        var clsB = AddInflectionClass(cache, category, "classB");
        var (entryId, firstMsa, _) = AddStem(cache, "dual", category, clsA);
        var secondMsa = AddExtraStemMsa(cache, entryId, category, clsA);

        var ambiguous = Assert.ThrowsAny<ProposalRefusalException>(() =>
            ReclassifyEntryComposer.Build(cache, new ReclassifyEntryIntent(entryId, clsB)));
        Assert.Equal(RefusalCodes.ReclassifyEntryInvalidMsa, ambiguous.Code);

        var targeted = ReclassifyEntryComposer.Build(cache,
            new ReclassifyEntryIntent(entryId, clsB, Msa: secondMsa));
        var op = Assert.Single(targeted);
        Assert.Equal(secondMsa, op.Target);
        ApplyOps(cache, targeted);
        Assert.Equal(clsA.ToGuid(), Get<IMoStemMsa>(cache, firstMsa).InflectionClassRA.Guid);
        Assert.Equal(clsB.ToGuid(), Get<IMoStemMsa>(cache, secondMsa).InflectionClassRA.Guid);

        Assert.Empty(ReclassifyEntryComposer.Build(cache,
            new ReclassifyEntryIntent(entryId, clsB, Msa: secondMsa)));
    }

    [Fact]
    public void RefusalsReportTypedCodesAndLeaveLiveStateUnchanged()
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var foreignCategory = AddCategory(cache, "foreign");
        var clsA = AddInflectionClass(cache, category, "classA");
        var clsB = AddInflectionClass(cache, category, "classB");
        var foreignClass = AddInflectionClass(cache, foreignCategory, "foreignClass");
        var (entryId, msaId, lexemeId) = AddStem(cache, "base", category, clsA);
        var (otherEntryId, otherMsaId, otherLexemeId) = AddStem(cache, "other", category, clsA);
        var otherAlt = AddAlternateStem(cache, otherEntryId, "other-alt");
        var unusedAlt = AddAlternateStem(cache, entryId, "base-alt");
        var usedAlt = AddAlternateStem(cache, entryId, "base-used");
        var affixAlt = AddAlternateAffix(cache, entryId, "-x");
        AddMorphBundle(cache, "base-used", usedAlt, msaId, senseId: null);
        var before = BaselineSemanticDigest.Compute(cache);

        AssertRefusal(RefusalCodes.ReclassifyEntryInvalidEntry,
            () => ReclassifyEntryComposer.Build(cache, new ReclassifyEntryIntent(CanonicalId.Mint(), clsB)));
        AssertRefusal(RefusalCodes.ReclassifyEntryInvalidMsa,
            () => ReclassifyEntryComposer.Build(cache, new ReclassifyEntryIntent(entryId, clsB, Msa: otherMsaId)));
        AssertRefusal(RefusalCodes.ReclassifyEntryInvalidMsa,
            () => ReclassifyEntryComposer.Build(cache, new ReclassifyEntryIntent(entryId, clsB, Msa: lexemeId)));
        AssertRefusal(RefusalCodes.ReclassifyEntryInflectionClassMismatch,
            () => ReclassifyEntryComposer.Build(cache, new ReclassifyEntryIntent(
                entryId, clsB, HasExpectedInflectionClass: true, ExpectedInflectionClass: clsB)));
        AssertRefusal(RefusalCodes.ReclassifyEntryInvalidInflectionClass,
            () => ReclassifyEntryComposer.Build(cache, new ReclassifyEntryIntent(entryId, foreignClass)));
        AssertRefusal(RefusalCodes.ReclassifyEntryInvalidInflectionClass,
            () => ReclassifyEntryComposer.Build(cache, new ReclassifyEntryIntent(entryId, CanonicalId.Mint())));
        AssertRefusal(RefusalCodes.ReclassifyEntryUnknownAllomorph,
            () => ReclassifyEntryComposer.Build(cache, new ReclassifyEntryIntent(entryId, clsB, RetireAllomorphs: [lexemeId])));
        AssertRefusal(RefusalCodes.ReclassifyEntryUnknownAllomorph,
            () => ReclassifyEntryComposer.Build(cache, new ReclassifyEntryIntent(entryId, clsB, RetireAllomorphs: [otherAlt])));
        AssertRefusal(RefusalCodes.ReclassifyEntryUnknownAllomorph,
            () => ReclassifyEntryComposer.Build(cache, new ReclassifyEntryIntent(entryId, clsB, RetireAllomorphs: [otherLexemeId])));
        AssertRefusal(RefusalCodes.ReclassifyEntryUnknownAllomorph,
            () => ReclassifyEntryComposer.Build(cache, new ReclassifyEntryIntent(entryId, clsB, RetireAllomorphs: [unusedAlt, unusedAlt])));
        AssertRefusal(RefusalCodes.ReclassifyEntryUnknownAllomorph,
            () => ReclassifyEntryComposer.Build(cache, new ReclassifyEntryIntent(entryId, clsB, RetireAllomorphs: [affixAlt])));
        var inUse = AssertRefusal(RefusalCodes.ReclassifyEntryAllomorphInUse,
            () => ReclassifyEntryComposer.Build(cache, new ReclassifyEntryIntent(entryId, clsB, RetireAllomorphs: [usedAlt])));
        Assert.Contains("WfiMorphBundle", inUse.Message, StringComparison.Ordinal);
        Assert.Equal(before, BaselineSemanticDigest.Compute(cache));

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            Get<IMoStemMsa>(cache, msaId).PartOfSpeechRA = null);
        var beforeNoPos = BaselineSemanticDigest.Compute(cache);
        AssertRefusal(RefusalCodes.ReclassifyEntryMissingPartOfSpeech,
            () => ReclassifyEntryComposer.Build(cache, new ReclassifyEntryIntent(entryId, clsB)));
        Assert.Equal(beforeNoPos, BaselineSemanticDigest.Compute(cache));
    }

    [Fact]
    public void ParserHandlesDefaultsNullableExpectedAndRejectsUnknownFields()
    {
        var entry = CanonicalId.Mint();
        var cls = CanonicalId.Mint();
        var alt = CanonicalId.Mint();
        using var minimalDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            entry = entry.Value,
            inflectionClass = cls.Value,
        }));
        var minimal = ReclassifyEntryIntentParser.Parse(minimalDoc.RootElement);
        Assert.Equal(entry, minimal.Entry);
        Assert.Equal(cls, minimal.InflectionClass);
        Assert.False(minimal.HasExpectedInflectionClass);
        Assert.False(minimal.ClearFeatures);
        Assert.True(minimal.ClearStemNames);
        Assert.Null(minimal.RetireAllomorphs);

        using var guardedDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            entry = entry.Value,
            expectedInflectionClass = (string?)null,
            inflectionClass = (string?)null,
            clearFeatures = true,
            clearStemNames = false,
            retireAllomorphs = new[] { alt.Value },
        }));
        var guarded = ReclassifyEntryIntentParser.Parse(guardedDoc.RootElement);
        Assert.True(guarded.HasExpectedInflectionClass);
        Assert.Null(guarded.ExpectedInflectionClass);
        Assert.Null(guarded.InflectionClass);
        Assert.True(guarded.ClearFeatures);
        Assert.False(guarded.ClearStemNames);
        Assert.Equal([alt], guarded.RetireAllomorphs);

        using var badDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            entry = entry.Value,
            inflectionClass = cls.Value,
            extra = true,
        }));
        Assert.Throws<ContractParseException>(() => ReclassifyEntryIntentParser.Parse(badDoc.RootElement));
    }

    private static ProposalRefusalException AssertRefusal(string code, Action action)
    {
        var refused = Assert.ThrowsAny<ProposalRefusalException>(action);
        Assert.Equal(code, refused.Code);
        return refused;
    }

    private static CanonicalId AddStemName(LcmCache cache, CanonicalId category, string name)
    {
        IMoStemName created = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            created = cache.ServiceLocator.GetInstance<IMoStemNameFactory>().Create();
            Get<IPartOfSpeech>(cache, category).StemNamesOC.Add(created);
            created.Name.set_String(cache.DefaultAnalWs, name);
        });
        return Id(created);
    }

    private static CanonicalId AddSense(LcmCache cache, CanonicalId entryId, CanonicalId msaId, string gloss)
    {
        ILexSense sense = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            Get<ILexEntry>(cache, entryId).SensesOS.Add(sense);
            sense.MorphoSyntaxAnalysisRA = Get<IMoMorphSynAnalysis>(cache, msaId);
            sense.Gloss.set_String(cache.DefaultAnalWs, gloss);
        });
        return Id(sense);
    }

    private static CanonicalId AddExtraStemMsa(LcmCache cache, CanonicalId entryId, CanonicalId category, CanonicalId cls)
    {
        IMoStemMsa msa = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            msa = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            Get<ILexEntry>(cache, entryId).MorphoSyntaxAnalysesOC.Add(msa);
            msa.PartOfSpeechRA = Get<IPartOfSpeech>(cache, category);
            msa.InflectionClassRA = Get<IMoInflClass>(cache, cls);
        });
        return Id(msa);
    }

    private static CanonicalId AddAlternateStem(
        LcmCache cache, CanonicalId entryId, string text, CanonicalId? stemName = null, CanonicalId? environment = null)
    {
        IMoStemAllomorph form = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            form = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            Get<ILexEntry>(cache, entryId).AlternateFormsOS.Add(form);
            form.MorphTypeRA = (IMoMorphType)cache.ServiceLocator.GetInstance<ICmObjectRepository>()
                .GetObject(MoMorphTypeTags.kguidMorphStem);
            form.Form.set_String(cache.DefaultVernWs, text);
            if (stemName is { } sn) form.StemNameRA = Get<IMoStemName>(cache, sn);
            if (environment is { } env) form.PhoneEnvRC.Add(Get<IPhEnvironment>(cache, env));
        });
        return Id(form);
    }

    private static CanonicalId AddAlternateAffix(LcmCache cache, CanonicalId entryId, string text)
    {
        IMoAffixAllomorph form = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            form = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            Get<ILexEntry>(cache, entryId).AlternateFormsOS.Add(form);
            form.MorphTypeRA = (IMoMorphType)cache.ServiceLocator.GetInstance<ICmObjectRepository>()
                .GetObject(MoMorphTypeTags.kguidMorphSuffix);
            form.Form.set_String(cache.DefaultVernWs, text);
        });
        return Id(form);
    }

    private static void SetStemName(LcmCache cache, CanonicalId formId, CanonicalId stemNameId) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            Get<IMoStemAllomorph>(cache, formId).StemNameRA = Get<IMoStemName>(cache, stemNameId));

    private static CanonicalId AddMorphBundle(
        LcmCache cache, string word, CanonicalId formId, CanonicalId msaId, CanonicalId? senseId)
    {
        IWfiMorphBundle bundle = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create();
            wordform.Form.set_String(cache.DefaultVernWs, word);
            var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
            analysis.MorphBundlesOS.Add(bundle);
            bundle.MorphRA = Get<IMoForm>(cache, formId);
            bundle.MsaRA = Get<IMoMorphSynAnalysis>(cache, msaId);
            if (senseId is { } sense) bundle.SenseRA = Get<ILexSense>(cache, sense);
        });
        return Id(bundle);
    }
}
