using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class MergePhonemeDraftTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    private static string Intent(object value) => JsonSerializer.Serialize(value);

    private static string StagePhoneme(string path, string draft, string name, params string[] representations)
    {
        var staged = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft,
            "compose-author-phoneme", Intent(new { name, representations })), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        return Assert.Single(staged.Value!.Operations, o => o.Kind.EndsWith("/createPhonemes", StringComparison.Ordinal)).EntityId!;
    }

    [Fact]
    public void ComposeIntentStagesAMergeOfTwoProjectPhonemesAndNamesTheClassesTheSourceLeaves()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        Phonemes(cache, out var target, out var source);
        AddClass(cache, "Vowels", source, target);
        new FwDataProjectLoader().SavePrivate(cache);
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "merge", "Merge o into u"), TestActors.Person).Succeeded);

        var merged = ProposalCommands.ComposeIntent(new(path, Version, "merge", "compose-merge-phoneme",
            Intent(new { source = CanonicalId.FromGuid(source).Value, target = CanonicalId.FromGuid(target).Value })), TestActors.Person);

        Assert.True(merged.Succeeded, merged.Refusal?.Message);
        Assert.Equal(["grammar/phNCSegments/removeRefSegments", "grammar/phPhonemeSet/deletePhonemes",
                "grammar/phTerminalUnit/createCodes", "grammar/phCode/setRepresentation"],
            merged.Value!.Operations.Select(item => item.Kind));
        Assert.Contains(merged.Value.RelatedObjects!, item => item.Kind == "natural-class"
            && item.Name.Contains("Vowels", StringComparison.Ordinal)
            && item.Name.Contains("now names the merged phoneme", StringComparison.Ordinal));
    }

    [Fact]
    public void ComposeIntentNamesEachRuleTheMergedPhonemeNewlyMeetsAndWhereItMatches()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        Phonemes(cache, out var target, out var source);
        var rounded = AddNamedClass(cache, "Rounded", source, PhonemeOf(cache, "m"));
        var back = AddNamedClass(cache, "Back", target, PhonemeOf(cache, "t"));
        var both = AddNamedClass(cache, "Both", source, target);
        var newInput = AddRule(cache, "Input gains", input: back);
        var newLeft = AddRule(cache, "Left gains", left: target);
        var oldInput = AddRule(cache, "Input kept", input: rounded);
        var shared = AddRule(cache, "Shared", input: both, right: both);
        new FwDataProjectLoader().SavePrivate(cache);
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "reach", "Merge o into u"), TestActors.Person).Succeeded);

        var merged = ProposalCommands.ComposeIntent(new(path, Version, "reach", "compose-merge-phoneme",
            Intent(new { source = CanonicalId.FromGuid(source).Value, target = CanonicalId.FromGuid(target).Value })), TestActors.Person);

        Assert.True(merged.Succeeded, merged.Refusal?.Message);
        var met = merged.Value!.NewlyMetRules!;
        Assert.Equal(2, met.Count);
        var input = Assert.Single(met, rule => rule.RuleId == CanonicalId.FromGuid(newInput).Value);
        Assert.Contains("Input gains", input.RuleName, StringComparison.Ordinal);
        Assert.Contains(input.Where, place => place.StartsWith("input", StringComparison.Ordinal)
            && place.Contains("Back", StringComparison.Ordinal));
        var left = Assert.Single(met, rule => rule.RuleId == CanonicalId.FromGuid(newLeft).Value);
        Assert.Contains(left.Where, place => place.StartsWith("left environment", StringComparison.Ordinal));
        Assert.DoesNotContain(merged.Value.RelatedObjects ?? [], item => item.Kind == "newly-met-rule");
        Assert.DoesNotContain(met, rule => rule.RuleId == CanonicalId.FromGuid(oldInput).Value
            || rule.RuleId == CanonicalId.FromGuid(shared).Value);
    }

    [Fact]
    public void ComposeIntentSplitsRelatedObjectsFromNewlyMetAndUncheckedRules()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        Phonemes(cache, out var target, out var source);
        var rounded = AddNamedClass(cache, "Rounded", source, PhonemeOf(cache, "m"));
        var back = AddNamedClass(cache, "Back", target, PhonemeOf(cache, "t"));
        var met = AddRule(cache, "Input gains", input: back);
        var featured = AddNegatedFeatureRule(cache, "By features");
        new FwDataProjectLoader().SavePrivate(cache);
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "split", "Merge o into u"), TestActors.Person).Succeeded);

        var merged = ProposalCommands.ComposeIntent(new(path, Version, "split", "compose-merge-phoneme",
            Intent(new { source = CanonicalId.FromGuid(source).Value, target = CanonicalId.FromGuid(target).Value })), TestActors.Person);

        Assert.True(merged.Succeeded, merged.Refusal?.Message);
        var related = merged.Value!.RelatedObjects!;
        Assert.Contains(related, item => item.Kind == "natural-class" && item.Id == CanonicalId.FromGuid(rounded).Value);
        Assert.DoesNotContain(related, item => item.Kind is "newly-met-rule" or "unchecked-rule");
        Assert.Equal(CanonicalId.FromGuid(met).Value, Assert.Single(merged.Value.NewlyMetRules!).RuleId);
        var unchecked_ = Assert.Single(merged.Value.UncheckedRules!);
        Assert.Equal(CanonicalId.FromGuid(featured).Value, unchecked_.RuleId);
        Assert.Contains("By features", unchecked_.RuleName, StringComparison.Ordinal);
        Assert.Contains("unsupported", unchecked_.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ComposeIntentChecksFeatureBasedNaturalClassesStaticallyViaSubsumption()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        Phonemes(cache, out var target, out var source);
        AddPhonologicalFeature(cache, "high", out var highFeature, out var highPlus, out var highMinus);
        AddPhonologicalFeature(cache, "round", out var roundFeature, out var roundPlus, out _);
        AddPhonologicalFeature(cache, "nasal", out var nasalFeature, out var nasalPlus, out _);
        // target (u): [+high, +round]; source (o): [-high, +round]
        SetClosedFeature(cache, target, highFeature, highPlus);
        SetClosedFeature(cache, target, roundFeature, roundPlus);
        SetClosedFeature(cache, source, highFeature, highMinus);
        SetClosedFeature(cache, source, roundFeature, roundPlus);

        var highClass = AddFeatureClass(cache, "High", (highFeature, highPlus));
        var roundClass = AddFeatureClass(cache, "Round", (roundFeature, roundPlus));
        var nasalClass = AddFeatureClass(cache, "Nasal", (nasalFeature, nasalPlus));
        var lowOnlyClass = AddFeatureClass(cache, "Non-high", (highFeature, highMinus));
        var emptyClass = AddFeatureClass(cache, "Empty");

        var highInput = AddRule(cache, "High input", input: highClass);
        var highRight = AddRule(cache, "High right", right: highClass);
        var bothMatch = AddRule(cache, "Round input", input: roundClass);
        var neitherMatches = AddRule(cache, "Nasal input", input: nasalClass);
        var sourceOnly = AddRule(cache, "Non-high input", input: lowOnlyClass);
        var emptyRule = AddRule(cache, "Empty class", input: emptyClass);
        var segTargetClass = AddNamedClass(cache, "TargetSeg", target);
        var alphaRule = AddAlphaFeatureRule(cache, "Alpha voice", nasalFeature, highClass);
        var alphaSegRule = AddAlphaFeatureRule(cache, "Alpha seg", nasalFeature, segTargetClass);
        var negatedRule = AddNegatedFeatureRule(cache, "Negated nasal");
        new FwDataProjectLoader().SavePrivate(cache);
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "features", "Merge o into u"), TestActors.Person).Succeeded);

        var merged = ProposalCommands.ComposeIntent(new(path, Version, "features", "compose-merge-phoneme",
            Intent(new { source = CanonicalId.FromGuid(source).Value, target = CanonicalId.FromGuid(target).Value })), TestActors.Person);

        Assert.True(merged.Succeeded, merged.Refusal?.Message);
        var met = merged.Value!.NewlyMetRules!;
        Assert.Equal(2, met.Count);
        var inputHit = Assert.Single(met, rule => rule.RuleId == CanonicalId.FromGuid(highInput).Value);
        Assert.Contains(inputHit.Where, place => place.StartsWith("input", StringComparison.Ordinal)
            && place.Contains("High", StringComparison.Ordinal));
        var rightHit = Assert.Single(met, rule => rule.RuleId == CanonicalId.FromGuid(highRight).Value);
        Assert.Contains(rightHit.Where, place => place.StartsWith("right environment", StringComparison.Ordinal)
            && place.Contains("High", StringComparison.Ordinal));
        Assert.DoesNotContain(met, rule => rule.RuleId == CanonicalId.FromGuid(bothMatch).Value
            || rule.RuleId == CanonicalId.FromGuid(neitherMatches).Value
            || rule.RuleId == CanonicalId.FromGuid(sourceOnly).Value
            || rule.RuleId == CanonicalId.FromGuid(emptyRule).Value
            || rule.RuleId == CanonicalId.FromGuid(alphaSegRule).Value);

        var unchecked_ = merged.Value.UncheckedRules!;
        Assert.Equal(3, unchecked_.Count);
        Assert.Contains(unchecked_, rule => rule.RuleId == CanonicalId.FromGuid(alphaRule).Value
            && rule.Reason.Contains("alpha", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(unchecked_, rule => rule.RuleId == CanonicalId.FromGuid(alphaSegRule).Value
            && rule.Reason.Contains("alpha", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(unchecked_, rule => rule.RuleId == CanonicalId.FromGuid(negatedRule).Value
            && rule.Reason.Contains("unsupported", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(unchecked_, rule => rule.RuleId == CanonicalId.FromGuid(highInput).Value
            || rule.RuleId == CanonicalId.FromGuid(highRight).Value
            || rule.RuleId == CanonicalId.FromGuid(bothMatch).Value
            || rule.RuleId == CanonicalId.FromGuid(neitherMatches).Value
            || rule.RuleId == CanonicalId.FromGuid(sourceOnly).Value
            || rule.RuleId == CanonicalId.FromGuid(emptyRule).Value);
    }

    [Fact]
    public void AMergeThatMeetsNoNewRuleReportsNone()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        Phonemes(cache, out var target, out var source);
        AddClass(cache, "Vowels", source, target);
        new FwDataProjectLoader().SavePrivate(cache);
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "none", "Merge"), TestActors.Person).Succeeded);

        var merged = ProposalCommands.ComposeIntent(new(path, Version, "none", "compose-merge-phoneme",
            Intent(new { source = CanonicalId.FromGuid(source).Value, target = CanonicalId.FromGuid(target).Value })), TestActors.Person);

        Assert.True(merged.Succeeded, merged.Refusal?.Message);
        Assert.Null(merged.Value!.NewlyMetRules);
        Assert.Null(merged.Value.UncheckedRules);
    }

    [Fact]
    public void AMergeOfAPhonemeStagedInTheSameDraftIsRefusedAsConflictingEdits()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "staged", "Merge"), TestActors.Person).Succeeded);
        var u = StagePhoneme(path, "staged", "u", "u");
        var o = StagePhoneme(path, "staged", "o", "o");

        var refused = ProposalCommands.ComposeIntent(new(path, Version, "staged", "compose-merge-phoneme",
            Intent(new { source = o, target = u })), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Contains("address the same slot", refused.Refusal!.Message);
    }

    [Fact]
    public void ABatchOfThreeMergesRepointsOneInsertStepAndOneClassWithoutSlotConflicts()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        Phonemes(cache, out _, out _);
        var set = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0];
        Guid Of(string letter) => set.PhonemesOC.Single(p => p.CodesOS.Any(c =>
            c.Representation.get_String(cache.DefaultVernWs)?.Text == letter)).Guid;
        var (o, f, b, a, u, i, t) = (Of("o"), Of("f"), Of("b"), Of("a"), Of("u"), Of("i"), Of("t"));
        AddClass(cache, "Sources", o, f, b);
        var intent = new AuthorAffixProcessIntent(CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphInfix), "AFX",
            cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs),
            new(LexicalEntryMsaKind.Unclassified, CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId)),
            [new("c", Phoneme: CanonicalId.FromGuid(a)), new("rest", Remaining: true)],
            [new(Copy: "c"), new(Insert: [CanonicalId.FromGuid(o)]), new(Copy: "rest")], "Synthetic process");
        var objects = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var operation in AuthorAffixProcessComposer.Build(cache, intent))
                OperationHandlerRegistry.Resolve(operation.Kind, "merge-phoneme batch fixture").ApplyAndCaptureEffect(cache, operation, []);
            // The composer writes one phoneme per step; FieldWorks lets one step hold several.
            var insert = cache.ServiceLocator.GetInstance<IMoInsertPhonesRepository>().AllInstances()
                .Single(step => step.ContentRS.Any(item => item.Guid == o));
            foreach (var phoneme in new[] { f, b, a })
                insert.ContentRS.Add((IPhPhoneme)objects.GetObject(phoneme));
        });
        new FwDataProjectLoader().SavePrivate(cache);
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "batch", "Three merges"), TestActors.Person).Succeeded);

        var batch = ProposalCommands.ComposeBatch(new(path, Version, "batch", JsonSerializer.Serialize(new
        {
            intents = new[] { (o, u), (f, i), (b, t) }.Select(pair => new
            {
                verb = "compose-merge-phoneme",
                intent = new { source = CanonicalId.FromGuid(pair.Item1).Value, target = CanonicalId.FromGuid(pair.Item2).Value },
            }),
        })), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var operations = batch.Value!.Intents.SelectMany(result => result.Operations).ToArray();
        Assert.Equal(3, operations.Count(operation => operation.Kind == MoInsertPhonesReplaceOperationKinds.ReplaceRefContent));
        Assert.Equal(3, operations.Count(operation => operation.Kind == "grammar/phPhonemeSet/deletePhonemes"));
    }

    [Fact]
    public void ARefusedMergeStagesNothingAndNamesTheRefusal()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "same", "Merge"), TestActors.Person).Succeeded);
        var u = StagePhoneme(path, "same", "u", "u");

        var refused = ProposalCommands.ComposeIntent(new(path, Version, "same", "compose-merge-phoneme",
            Intent(new { source = u, target = u })), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Contains("phoneme-merge-same", refused.Refusal!.Message);
    }

    private static void AddClass(LcmCache cache, string name, params Guid[] members) =>
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var naturalClass = cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
            cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(naturalClass);
            naturalClass.Name.set_String(cache.DefaultAnalWs, name);
            naturalClass.Abbreviation.set_String(cache.DefaultAnalWs, "V");
            foreach (var member in members)
                naturalClass.SegmentsRC.Add(
                    (IPhPhoneme)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(member));
        });

    private static Guid PhonemeOf(LcmCache cache, string letter) =>
        cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC.Single(p => p.CodesOS.Any(c =>
            c.Representation.get_String(cache.DefaultVernWs)?.Text == letter)).Guid;

    private static Guid AddNamedClass(LcmCache cache, string name, params Guid[] members)
    {
        Guid id = default;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var naturalClass = cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
            cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(naturalClass);
            naturalClass.Name.set_String(cache.DefaultAnalWs, name);
            naturalClass.Abbreviation.set_String(cache.DefaultAnalWs, name);
            foreach (var member in members)
                naturalClass.SegmentsRC.Add(
                    (IPhPhoneme)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(member));
            id = naturalClass.Guid;
        });
        return id;
    }

    private static void AddPhonologicalFeature(LcmCache cache, string name, out Guid feature, out Guid plus, out Guid minus)
    {
        Guid f = default, p = default, m = default;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var closed = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(closed);
            closed.Name.set_String(cache.DefaultAnalWs, name);
            var plusVal = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            closed.ValuesOC.Add(plusVal);
            plusVal.Name.set_String(cache.DefaultAnalWs, "+");
            var minusVal = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            closed.ValuesOC.Add(minusVal);
            minusVal.Name.set_String(cache.DefaultAnalWs, "-");
            (f, p, m) = (closed.Guid, plusVal.Guid, minusVal.Guid);
        });
        (feature, plus, minus) = (f, p, m);
    }

    private static void SetClosedFeature(LcmCache cache, Guid phonemeId, Guid featureId, Guid valueId) =>
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var objects = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
            var phoneme = (IPhPhoneme)objects.GetObject(phonemeId);
            if (phoneme.FeaturesOA is null)
                phoneme.FeaturesOA = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
            phoneme.FeaturesOA.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = (IFsClosedFeature)objects.GetObject(featureId);
            spec.ValueRA = (IFsSymFeatVal)objects.GetObject(valueId);
        });

    private static Guid AddFeatureClass(LcmCache cache, string name, params (Guid Feature, Guid Value)[] specs)
    {
        Guid id = default;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var objects = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
            var naturalClass = cache.ServiceLocator.GetInstance<IPhNCFeaturesFactory>().Create();
            cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(naturalClass);
            naturalClass.Name.set_String(cache.DefaultAnalWs, name);
            if (specs.Length > 0)
            {
                var fs = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
                naturalClass.FeaturesOA = fs;
                foreach (var (feature, value) in specs)
                {
                    var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
                    fs.FeatureSpecsOC.Add(spec);
                    spec.FeatureRA = (IFsClosedFeature)objects.GetObject(feature);
                    spec.ValueRA = (IFsSymFeatVal)objects.GetObject(value);
                }
            }
            id = naturalClass.Guid;
        });
        return id;
    }

    private static Guid AddAlphaFeatureRule(LcmCache cache, string name, Guid variableFeatureId, Guid classId)
    {
        Guid id = default;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var objects = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
            var constraint = cache.ServiceLocator.GetInstance<IPhFeatureConstraintFactory>().Create();
            cache.LangProject.PhonologicalDataOA.FeatConstraintsOS.Add(constraint);
            constraint.FeatureRA = (IFsClosedFeature)objects.GetObject(variableFeatureId);
            var rule = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
            rule.Name.set_String(cache.DefaultAnalWs, name);
            var context = cache.ServiceLocator.GetInstance<IPhSimpleContextNCFactory>().Create();
            rule.StrucDescOS.Add(context);
            context.FeatureStructureRA = (IPhNaturalClass)objects.GetObject(classId);
            context.PlusConstrRS.Add(constraint);
            id = rule.Guid;
        });
        return id;
    }

    private static Guid AddNegatedFeatureRule(LcmCache cache, string name)
    {
        Guid id = default;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var feature = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(feature);
            feature.Name.set_String(cache.DefaultAnalWs, "negated-" + name);
            var val = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(val);
            val.Name.set_String(cache.DefaultAnalWs, "+");
            var naturalClass = cache.ServiceLocator.GetInstance<IPhNCFeaturesFactory>().Create();
            cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(naturalClass);
            naturalClass.Name.set_String(cache.DefaultAnalWs, "Featured");
            var fs = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            naturalClass.FeaturesOA = fs;
            var negated = cache.ServiceLocator.GetInstance<IFsNegatedValueFactory>().Create();
            fs.FeatureSpecsOC.Add(negated);
            negated.FeatureRA = feature;
            negated.ValueRA = val;
            var rule = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
            rule.Name.set_String(cache.DefaultAnalWs, name);
            var context = cache.ServiceLocator.GetInstance<IPhSimpleContextNCFactory>().Create();
            rule.StrucDescOS.Add(context);
            context.FeatureStructureRA = naturalClass;
            id = rule.Guid;
        });
        return id;
    }

    private static Guid AddRule(LcmCache cache, string name, Guid? input = null, Guid? left = null, Guid? right = null)
    {
        Guid id = default;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var objects = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
            var rule = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
            rule.Name.set_String(cache.DefaultAnalWs, name);
            var rhs = cache.ServiceLocator.GetInstance<IPhSegRuleRHSFactory>().Create();
            rule.RightHandSidesOS.Add(rhs);
            if (input is { } inputClass)
            {
                var context = cache.ServiceLocator.GetInstance<IPhSimpleContextNCFactory>().Create();
                rule.StrucDescOS.Add(context);
                context.FeatureStructureRA = (IPhNaturalClass)objects.GetObject(inputClass);
            }
            if (left is { } leftPhoneme)
            {
                var context = cache.ServiceLocator.GetInstance<IPhSimpleContextSegFactory>().Create();
                rhs.LeftContextOA = context;
                context.FeatureStructureRA = (IPhPhoneme)objects.GetObject(leftPhoneme);
            }
            if (right is { } rightClass)
            {
                var context = cache.ServiceLocator.GetInstance<IPhSimpleContextNCFactory>().Create();
                rhs.RightContextOA = context;
                context.FeatureStructureRA = (IPhNaturalClass)objects.GetObject(rightClass);
            }
            id = rule.Guid;
        });
        return id;
    }

    internal static void Phonemes(LcmCache cache, out Guid target, out Guid source)
    {
        RealParserProject.PrepareForParsing(cache, "m", "o", "u", "t", "i", "f", "b", "a");
        var set = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0];
        Guid Of(string letter) => set.PhonemesOC.Single(p => p.CodesOS.Any(c =>
            c.Representation.get_String(cache.DefaultVernWs)?.Text == letter)).Guid;
        target = Of("u");
        source = Of("o");
    }
}
