using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class StemInflectionClassFeatureWarningsTests(PristineProjectFixture pristine)
{
    [Fact]
    public void MovingStemWithConflictingClosedFeatureWarnsInDryRun()
    {
        using var cache = pristine.NewScratch();
        var cat = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var clsA = AddInflectionClass(cache, cat, "ClassAlpha");
        var clsB = AddInflectionClass(cache, cat, "ClassBeta");
        var (feat, valOne, valTwo) = AddClosedFeature(cache, cat, "trait", "valOne", "valTwo");
        var (_, stemMsa, _) = AddStem(cache, "tala", cat, clsA);
        SetClosedFeature(cache, Get<IMoStemMsa>(cache, stemMsa), feat, valOne);
        AddClassPrefixWithFeature(cache, "pa", cat, clsB, feat, valTwo);

        var ops = EditStemInflectionClassComposer.Build(cache, new(stemMsa, clsA, clsB));
        var dryRun = ScratchDryRun.Of(cache, Proposal(ops));

        var warning = Assert.Single(dryRun.ExpectedEffects, effect =>
            effect.Field == ExpectedEffect.WarningField &&
            effect.After["warning"].Contains("trait=valOne", StringComparison.Ordinal));
        var text = warning.After["warning"];
        Assert.Contains("tala", text, StringComparison.Ordinal);
        Assert.Contains("ClassBeta", text, StringComparison.Ordinal);
        Assert.Contains("valTwo", text, StringComparison.Ordinal);
        Assert.Contains("clearFeatures", text, StringComparison.Ordinal);
        Assert.Contains("compose-remove-feature-value", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ClearFeaturesAndSameProposalRemovalSilenceDryRunWarning()
    {
        using var cache = pristine.NewScratch();
        var cat = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var clsA = AddInflectionClass(cache, cat, "ClassAlpha");
        var clsB = AddInflectionClass(cache, cat, "ClassBeta");
        var (feat, valOne, valTwo) = AddClosedFeature(cache, cat, "trait", "valOne", "valTwo");
        var (_, stemMsa, _) = AddStem(cache, "tala", cat, clsA);
        var featStruc = SetClosedFeature(cache, Get<IMoStemMsa>(cache, stemMsa), feat, valOne);
        AddClassPrefixWithFeature(cache, "pa", cat, clsB, feat, valTwo);

        var withClear = EditStemInflectionClassComposer.Build(cache, new(stemMsa, clsA, clsB, ClearFeatures: true));
        var clearDryRun = ScratchDryRun.Of(cache, Proposal(withClear));
        Assert.DoesNotContain(clearDryRun.ExpectedEffects, effect =>
            effect.Field == ExpectedEffect.WarningField && effect.After["warning"].Contains("MsFeatures", StringComparison.Ordinal));

        var moveAndRemove = EditStemInflectionClassComposer.Build(cache, new(stemMsa, clsA, clsB))
            .Concat(RemoveFeatureValueComposer.Build(cache, new(featStruc, feat))).ToArray();
        var removeDryRun = ScratchDryRun.Of(cache, Proposal(moveAndRemove));
        Assert.DoesNotContain(removeDryRun.ExpectedEffects, effect =>
            effect.Field == ExpectedEffect.WarningField && effect.After["warning"].Contains("MsFeatures", StringComparison.Ordinal));
    }

    [Fact]
    public void NoFalsePositiveWhenNoAffixConstrainsFeatureOrOneAcceptsValue()
    {
        using var cache = pristine.NewScratch();
        var cat = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var clsA = AddInflectionClass(cache, cat, "ClassAlpha");
        var clsB = AddInflectionClass(cache, cat, "ClassBeta");
        var clsC = AddInflectionClass(cache, cat, "ClassGamma");
        var (feat, valOne, valTwo) = AddClosedFeature(cache, cat, "trait", "valOne", "valTwo");
        var (otherFeat, otherVal, _) = AddClosedFeature(cache, cat, "other", "optA", "optB");
        var (_, stemMsa, _) = AddStem(cache, "tala", cat, clsA);
        SetClosedFeature(cache, Get<IMoStemMsa>(cache, stemMsa), feat, valOne);
        AddClassPrefixWithFeature(cache, "ka", cat, clsB, otherFeat, otherVal);
        AddClassPrefixWithFeature(cache, "pa", cat, clsC, feat, valTwo);
        AddClassPrefixWithFeature(cache, "ma", cat, clsC, feat, valOne);

        Assert.Empty(StemInflectionClassFeatureWarnings.FindConflicts(cache, Get<IMoStemMsa>(cache, stemMsa), Get<IMoInflClass>(cache, clsB)));
        Assert.Empty(StemInflectionClassFeatureWarnings.FindConflicts(cache, Get<IMoStemMsa>(cache, stemMsa), Get<IMoInflClass>(cache, clsC)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADerivationalAffixRestrictedToTheClassAcceptsItsFromValue(bool restrictedByFromClass)
    {
        using var cache = pristine.NewScratch();
        var cat = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var cls = AddInflectionClass(cache, cat, "ClassBeta");
        var (feat, valOne, valTwo) = AddClosedFeature(cache, cat, "trait", "valOne", "valTwo");
        var (_, stemMsa, _) = AddStem(cache, "tala", cat, null);
        SetClosedFeature(cache, Get<IMoStemMsa>(cache, stemMsa), feat, valOne);
        AddClassPrefixWithFeature(cache, "pa", cat, cls, feat, valTwo);
        var (entryId, _, formId) = AddInflectionalPrefix(cache, "ka", cat);
        if (!restrictedByFromClass)
            ApplyOps(cache, EditAffixInflectionClassesComposer.Build(cache, new(formId, [], [cls])));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = Get<ILexEntry>(cache, entryId);
            var derivation = cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(derivation);
            derivation.FromPartOfSpeechRA = Get<IPartOfSpeech>(cache, cat);
            derivation.ToPartOfSpeechRA = Get<IPartOfSpeech>(cache, cat);
            if (restrictedByFromClass) derivation.FromInflectionClassRA = Get<IMoInflClass>(cache, cls);
            entry.SensesOS[0].MorphoSyntaxAnalysisRA = derivation;
            var structure = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            derivation.FromMsFeaturesOA = structure;
            var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
            structure.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = Get<IFsFeatDefn>(cache, feat);
            spec.ValueRA = Get<IFsSymFeatVal>(cache, valOne);
        });

        Assert.Empty(StemInflectionClassFeatureWarnings.FindConflicts(cache, Get<IMoStemMsa>(cache, stemMsa), Get<IMoInflClass>(cache, cls)));
    }

    [Fact]
    public void SubclassInheritsAncestorClassAffixConstraints()
    {
        using var cache = pristine.NewScratch();
        var cat = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var parentAccept = AddInflectionClass(cache, cat, "ParentAccept");
        var childAccept = AddSubclass(cache, parentAccept, "ChildAccept");
        var parentReject = AddInflectionClass(cache, cat, "ParentReject");
        var childReject = AddSubclass(cache, parentReject, "ChildReject");
        var (feat, valOne, valTwo) = AddClosedFeature(cache, cat, "trait", "valOne", "valTwo");
        var (_, stemMsa, _) = AddStem(cache, "tala", cat, null);
        SetClosedFeature(cache, Get<IMoStemMsa>(cache, stemMsa), feat, valOne);

        AddClassPrefixWithFeature(cache, "pa", cat, parentAccept, feat, valOne);
        AddClassPrefixWithFeature(cache, "qa", cat, childAccept, feat, valTwo);
        AddClassPrefixWithFeature(cache, "ra", cat, parentReject, feat, valTwo);

        Assert.Empty(StemInflectionClassFeatureWarnings.FindConflicts(cache, Get<IMoStemMsa>(cache, stemMsa), Get<IMoInflClass>(cache, childAccept)));
        var conflict = Assert.Single(StemInflectionClassFeatureWarnings.FindConflicts(cache, Get<IMoStemMsa>(cache, stemMsa), Get<IMoInflClass>(cache, childReject)));
        Assert.Equal("trait", conflict.FeatureName);
        Assert.Equal("valOne", conflict.StemValueName);
    }

    [Fact]
    public void NestedComplexFeatureConflictsAreDetected()
    {
        using var cache = pristine.NewScratch();
        var cat = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var clsB = AddInflectionClass(cache, cat, "ClassBeta");
        var (feat, valOne, valTwo) = AddClosedFeature(cache, cat, "trait", "valOne", "valTwo");
        var outer = AddComplexFeature(cache, "agr");
        var (_, stemMsa, _) = AddStem(cache, "tala", cat, null);
        SetNestedClosedFeature(cache, Get<IMoStemMsa>(cache, stemMsa), outer, feat, valOne);
        var (_, prefixMsa, prefixForm) = AddInflectionalPrefix(cache, "pa", cat);
        ApplyOps(cache, EditAffixInflectionClassesComposer.Build(cache, new(prefixForm, [], [clsB])));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var msa = Get<IMoInflAffMsa>(cache, prefixMsa);
            var fs = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            msa.InflFeatsOA = fs;
            AddNestedClosedSpec(cache, fs, outer, feat, valTwo);
        });

        var conflict = Assert.Single(StemInflectionClassFeatureWarnings.FindConflicts(cache, Get<IMoStemMsa>(cache, stemMsa), Get<IMoInflClass>(cache, clsB)));
        Assert.Equal("agr.trait", conflict.FeatureName);
        Assert.Equal("valOne", conflict.StemValueName);
        Assert.Equal(["valTwo"], conflict.AcceptedValueNames);
    }

    [Fact]
    public void IndexedBatchAppendMatchesFindConflictsAcrossMultipleStemsAndClasses()
    {
        using var cache = pristine.NewScratch();
        var cat = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var clsA = AddInflectionClass(cache, cat, "ClassAlpha");
        var clsB = AddInflectionClass(cache, cat, "ClassBeta");
        var clsC = AddSubclass(cache, clsB, "ClassGamma");
        var (feat, valOne, valTwo) = AddClosedFeature(cache, cat, "trait", "valOne", "valTwo");
        var (_, stemOne, _) = AddStem(cache, "tala", cat, clsA);
        var (_, stemTwo, _) = AddStem(cache, "kora", cat, clsA);
        var (_, stemOk, _) = AddStem(cache, "mina", cat, clsA);
        SetClosedFeature(cache, Get<IMoStemMsa>(cache, stemOne), feat, valOne);
        SetClosedFeature(cache, Get<IMoStemMsa>(cache, stemTwo), feat, valOne);
        SetClosedFeature(cache, Get<IMoStemMsa>(cache, stemOk), feat, valTwo);
        AddClassPrefixWithFeature(cache, "pa", cat, clsB, feat, valTwo);

        var ops = EditStemInflectionClassComposer.Build(cache, new(stemOne, clsA, clsB))
            .Concat(EditStemInflectionClassComposer.Build(cache, new(stemTwo, clsA, clsC)))
            .Concat(EditStemInflectionClassComposer.Build(cache, new(stemOk, clsA, clsB)))
            .ToArray();
        var dryRun = ScratchDryRun.Of(cache, Proposal(ops));

        var warnings = dryRun.ExpectedEffects
            .Where(effect => effect.Field == ExpectedEffect.WarningField &&
                             effect.After["warning"].Contains("trait=valOne", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.Equal([stemOne, stemTwo], warnings.Select(warning => warning.CanonicalId).ToArray());
    }

    private static (CanonicalId Feature, CanonicalId First, CanonicalId Second) AddClosedFeature(
        LcmCache cache, CanonicalId category, string name, string first, string second)
    {
        IFsClosedFeature created = null!;
        IFsSymFeatVal v1 = null!, v2 = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var system = cache.LangProject.MsFeatureSystemOA;
            created = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            system.FeaturesOC.Add(created);
            created.Name.set_String(cache.DefaultAnalWs, name);
            var valFactory = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>();
            v1 = valFactory.Create();
            v2 = valFactory.Create();
            created.ValuesOC.Add(v1);
            created.ValuesOC.Add(v2);
            v1.Name.set_String(cache.DefaultAnalWs, first);
            v2.Name.set_String(cache.DefaultAnalWs, second);
            Get<IPartOfSpeech>(cache, category).InflectableFeatsRC.Add(created);
        });
        return (Id(created), Id(v1), Id(v2));
    }

    private static CanonicalId AddComplexFeature(LcmCache cache, string name)
    {
        IFsComplexFeature created = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            created = cache.ServiceLocator.GetInstance<IFsComplexFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(created);
            created.Name.set_String(cache.DefaultAnalWs, name);
        });
        return Id(created);
    }

    private static CanonicalId AddSubclass(LcmCache cache, CanonicalId parent, string name)
    {
        IMoInflClass child = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            child = cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            Get<IMoInflClass>(cache, parent).SubclassesOC.Add(child);
            child.Name.set_String(cache.DefaultAnalWs, name);
        });
        return Id(child);
    }

    private static CanonicalId SetClosedFeature(LcmCache cache, IMoStemMsa msa, CanonicalId feature, CanonicalId value)
    {
        IFsFeatStruc fs = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            fs = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            msa.MsFeaturesOA = fs;
            var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
            fs.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = Get<IFsFeatDefn>(cache, feature);
            spec.ValueRA = Get<IFsSymFeatVal>(cache, value);
        });
        return Id(fs);
    }

    private static void SetNestedClosedFeature(LcmCache cache, IMoStemMsa msa, CanonicalId outer, CanonicalId inner, CanonicalId value)
    {
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var fs = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            msa.MsFeaturesOA = fs;
            AddNestedClosedSpec(cache, fs, outer, inner, value);
        });
    }

    private static void AddNestedClosedSpec(LcmCache cache, IFsFeatStruc fs, CanonicalId outer, CanonicalId inner, CanonicalId value)
    {
        var complex = cache.ServiceLocator.GetInstance<IFsComplexValueFactory>().Create();
        fs.FeatureSpecsOC.Add(complex);
        complex.FeatureRA = Get<IFsFeatDefn>(cache, outer);
        var nested = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
        complex.ValueOA = nested;
        var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
        nested.FeatureSpecsOC.Add(spec);
        spec.FeatureRA = Get<IFsFeatDefn>(cache, inner);
        spec.ValueRA = Get<IFsSymFeatVal>(cache, value);
    }

    private static void AddClassPrefixWithFeature(LcmCache cache, string form, CanonicalId category, CanonicalId cls,
        CanonicalId feature, CanonicalId value)
    {
        var (_, prefixMsa, prefixForm) = AddInflectionalPrefix(cache, form, category);
        ApplyOps(cache, EditAffixInflectionClassesComposer.Build(cache, new(prefixForm, [], [cls])));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var msa = Get<IMoInflAffMsa>(cache, prefixMsa);
            var fs = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            msa.InflFeatsOA = fs;
            var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
            fs.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = Get<IFsFeatDefn>(cache, feature);
            spec.ValueRA = Get<IFsSymFeatVal>(cache, value);
        });
    }
}
