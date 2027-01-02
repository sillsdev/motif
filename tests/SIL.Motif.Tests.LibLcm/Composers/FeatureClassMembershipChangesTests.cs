using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// A feature class lists the phonemes that carry every feature value of its own (Machine synthesis matches by subsumption), so editing a phoneme's or a class's features changes who
/// is in the class. The report names each rule using such a class with the members before and after and warns on growth into
/// another class, the same entries a phoneme merge produces.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class FeatureClassMembershipChangesTests(
    FeatureClassMembershipChangesTests.SharedFeatureClassCache shared)
    : IClassFixture<FeatureClassMembershipChangesTests.SharedFeatureClassCache>
{
    /// <summary>Seeded cache, feature values, phonemes, classes and rule shared across tests.</summary>
    internal sealed record Fixture(LcmCache Cache, PhonologicalFeatureValue[] Voice, CanonicalId B, CanonicalId P, CanonicalId A,
        CanonicalId VoicedClass, CanonicalId StopsClass, CanonicalId Rule);

    /// <summary>One initialized project cache with the voice feature, phonemes, classes and rule seeded once.</summary>
    public sealed class SharedFeatureClassCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly Fixture _fixture;
        private readonly HashSet<Guid> _initialRules;
        private readonly HashSet<Guid> _initialEnvironments;
        private readonly HashSet<Guid> _initialContexts;
        private readonly HashSet<Guid> _initialNaturalClasses;
        private readonly HashSet<Guid> _initialPhonemeSets;
        private readonly HashSet<Guid> _initialPhonemes;
        private readonly HashSet<Guid> _initialBoundaryMarkers;
        private readonly HashSet<Guid> _initialPhFeatures;
        private readonly HashSet<Guid> _initialResources;

        public SharedFeatureClassCache(PristineProjectFixture pristine)
        {
            _cache = pristine.NewScratch();
            try
            {
                var operations = AuthorPhonologicalFeatureComposer.Build(
                    _cache, new("voice", [new("plus", "+"), new("minus", "-")]));
                SoundSystemComposerTests.ExecuteHandlers(_cache, operations);
                var feature = operations[0].EntityId!.Value;
                var voice = operations.Where(o => o.Kind == FsClosedFeatureValuesOperationKinds.Create)
                    .Select(o => new PhonologicalFeatureValue(feature, o.EntityId!.Value)).ToArray();
                var b = ComposeDirect(_cache, () => AuthorPhonemeComposer.Build(_cache, new("b", ["b"], [voice[0]])));
                var p = ComposeDirect(_cache, () => AuthorPhonemeComposer.Build(_cache, new("p", ["p"], [voice[1]])));
                var a = ComposeDirect(_cache, () => AuthorPhonemeComposer.Build(_cache, new("a", ["a"])));
                var voiced = ComposeDirect(_cache,
                    () => AuthorNaturalClassComposer.Build(_cache, new("voiced", "VCD", Features: [voice[0]])));
                var stops = ComposeDirect(_cache,
                    () => AuthorNaturalClassComposer.Build(_cache, new("stops", "STP", Members: [p])));
                SoundSystemComposerTests.ExecuteHandlers(_cache, AuthorPhonologicalRuleComposer.Build(_cache,
                    new AuthorPhonologicalRuleIntent("after voiced", PhonologicalRuleDirection.Simultaneous,
                        [new(Phoneme: b)], [new(Phoneme: p)], [new EnvironmentContext(NaturalClass: voiced)], [])));
                var data = _cache.LangProject.PhonologicalDataOA;
                var rule = data.PhonRulesOS.Single(r => r.Name.BestAnalysisAlternative.Text == "after voiced");
                _fixture = new(_cache, voice, b, p, a, voiced, stops, CanonicalId.FromGuid(rule.Guid));

                _initialRules = data.PhonRulesOS.Select(item => item.Guid).ToHashSet();
                _initialEnvironments = data.EnvironmentsOS.Select(item => item.Guid).ToHashSet();
                _initialContexts = data.ContextsOS.Select(item => item.Guid).ToHashSet();
                _initialNaturalClasses = data.NaturalClassesOS.Select(item => item.Guid).ToHashSet();
                _initialPhonemeSets = data.PhonemeSetsOS.Select(item => item.Guid).ToHashSet();
                _initialPhonemes = data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialBoundaryMarkers = data.PhonemeSetsOS.SelectMany(set => set.BoundaryMarkersOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialPhFeatures = _cache.LangProject.PhFeatureSystemOA.FeaturesOC
                    .Select(item => item.Guid).ToHashSet();
                _initialResources = _cache.LangProject.LexDbOA.ResourcesOC
                    .Select(item => item.Guid).ToHashSet();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal Fixture AcquireClean()
        {
            Reset();
            return _fixture;
        }

        private void Reset()
        {
            var data = _cache.LangProject.PhonologicalDataOA;
            var rules = data.PhonRulesOS.Where(item => !_initialRules.Contains(item.Guid)).ToArray();
            var environments = data.EnvironmentsOS
                .Where(item => !_initialEnvironments.Contains(item.Guid)).ToArray();
            var contexts = data.ContextsOS.Where(item => !_initialContexts.Contains(item.Guid)).ToArray();
            var naturalClasses = data.NaturalClassesOS
                .Where(item => !_initialNaturalClasses.Contains(item.Guid)).ToArray();
            var phonemes = data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)
                .Where(item => !_initialPhonemes.Contains(item.Guid)).ToArray();
            var markers = data.PhonemeSetsOS
                .SelectMany(set => set.BoundaryMarkersOC
                    .Where(marker => _initialPhonemeSets.Contains(set.Guid)
                        ? !_initialBoundaryMarkers.Contains(marker.Guid)
                        : marker.Guid != LangProjectTags.kguidPhRuleWordBdry &&
                          marker.Guid != LangProjectTags.kguidPhRuleMorphBdry))
                .ToArray();
            var phFeatures = _cache.LangProject.PhFeatureSystemOA.FeaturesOC
                .Where(item => !_initialPhFeatures.Contains(item.Guid)).ToArray();
            var resources = _cache.LangProject.LexDbOA.ResourcesOC
                .Where(item => !_initialResources.Contains(item.Guid)).ToArray();

            if (rules.Length == 0 && environments.Length == 0 && contexts.Length == 0 &&
                naturalClasses.Length == 0 && phonemes.Length == 0 && markers.Length == 0 &&
                phFeatures.Length == 0 && resources.Length == 0)
                return;

            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            {
                foreach (var item in rules)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in environments)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in contexts)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in naturalClasses)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in phonemes)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in markers)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in phFeatures)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in resources)
                    if (item.IsValidObject) item.Delete();
            });
        }

        private static CanonicalId ComposeDirect(LcmCache cache, Func<IReadOnlyList<OperationEnvelope>> build)
        {
            var operations = build();
            SoundSystemComposerTests.ExecuteHandlers(cache, operations);
            var created = operations.First(o => o.EntityId is not null && o.Kind is not
                (PhPhonDataPhonemeSetsOperationKinds.Create or PhPhonemeSetBoundaryMarkersOperationKinds.Create or
                    PhTerminalUnitCodesOperationKinds.Create));
            return created.EntityId!.Value;
        }

        public void Dispose()
        {
            if (!_cache.IsDisposed) _cache.Dispose();
        }
    }

    private Fixture Project() => shared.AcquireClean();

    [Fact]
    public void ADevoicedPhonemeGivenTheClassValueJoinsItAndTheRuleListingNamesTheBeforeAndAfterMembers()
    {
        var f = Project();

        var related = NaturalClassMembershipChanges.ReportFeatureEdit(f.Cache, new(f.P, [f.Voice[0]], []), targetIsClass: false);

        var user = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassUserRuleKind);
        Assert.Equal(f.Rule.Value, user.Id);
        var line = Assert.Single(user.Where!);
        Assert.Matches(@"^uses class 'voiced': before \[b\], after \[(b p|p b)\]; underspecified after \[a \(voice\)\] \(not a member: the parser drops", line);
        var warning = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassGrowsKind);
        Assert.Equal(f.VoicedClass.Value, warning.Id);
        Assert.Contains("1 rule(s) use it", warning.Name);
        Assert.Equal(["p is also in 'stops'"], warning.Where);
    }

    [Fact]
    public void ChangingTheClassValueToTheOtherOneSwapsMembersAndWarnsWhenTheGainedPhonemeIsInAnotherClass()
    {
        var f = Project();

        var related = NaturalClassMembershipChanges.ReportFeatureEdit(f.Cache, new(f.VoicedClass, [f.Voice[1]], []), targetIsClass: true);

        var user = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassUserRuleKind);
        Assert.StartsWith("uses class 'voiced': before [b], after [p]; underspecified after [a (voice)]", Assert.Single(user.Where!));
        var warning = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassGrowsKind);
        Assert.Equal(["p is also in 'stops'"], warning.Where);
    }

    [Fact]
    public void APhonemeFeatureEditThatChangesNoClassReportsNothing()
    {
        var f = Project();
        var ops = AuthorPhonologicalFeatureComposer.Build(f.Cache, new("nasal", [new("plus", "+"), new("minus", "-")]));
        SoundSystemComposerTests.ExecuteHandlers(f.Cache, ops);
        var nasalFeature = ops[0].EntityId!.Value;
        var nasalPlus = ops.First(o => o.Kind == FsClosedFeatureValuesOperationKinds.Create).EntityId!.Value;

        var related = NaturalClassMembershipChanges.ReportFeatureEdit(f.Cache, new(f.A, [new(nasalFeature, nasalPlus)], []), targetIsClass: false);

        Assert.Empty(related);
    }

    [Fact]
    public void AFeaturelessPhonemeIsNotInTheClassUntilItIsGivenTheValue()
    {
        var f = Project();

        var related = NaturalClassMembershipChanges.ReportFeatureEdit(f.Cache, new(f.A, [f.Voice[0]], []), targetIsClass: false);

        var user = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassUserRuleKind);
        Assert.Matches(@"before \[b\], after \[(a b|b a)\](?!; underspecified after \[a )", Assert.Single(user.Where!));
    }

    [Fact]
    public void ClearingTheValueTakesThePhonemeOutOfTheClassWithoutAGrowthWarning()
    {
        var f = Project();

        var related = NaturalClassMembershipChanges.ReportFeatureEdit(f.Cache, new(f.B, [], [f.Voice[0].Feature]), targetIsClass: false);

        Assert.StartsWith("uses class 'voiced': before [b], after []; underspecified after [", Assert.Single(Assert.Single(related).Where!));
        Assert.Contains("b (voice)", Assert.Single(related).Where![0]);
        Assert.DoesNotContain(related, item => item.Kind == NaturalClassMembershipChanges.ClassGrowsKind);
    }

    [Fact]
    public void AReportOverManyPhonemesAndRulesStaysBoundedAndSaysHowManyRulesWereLeftOut()
    {
        var f = Project();
        for (var i = 0; i < 12; i++)
            SoundSystemComposerTests.ExecuteHandlers(f.Cache, AuthorPhonemeComposer.Build(f.Cache, new($"v{i}", [$"v{i}"], [f.Voice[0]])));
        for (var i = 0; i < 20; i++)
            SoundSystemComposerTests.ExecuteHandlers(f.Cache, AuthorPhonologicalRuleComposer.Build(f.Cache, new AuthorPhonologicalRuleIntent($"rule {i}",
                PhonologicalRuleDirection.Simultaneous, [new(Phoneme: f.B)], [new(Phoneme: f.P)], [new EnvironmentContext(NaturalClass: f.VoicedClass)], [], new Placement(f.Rule, null))));

        var related = NaturalClassMembershipChanges.ReportFeatureEdit(f.Cache, new(f.VoicedClass, [f.Voice[1]], []), targetIsClass: true);

        var text = string.Concat(related.Select(item => item.Id + item.Name + string.Concat(item.Where ?? [])));
        Assert.True(text.Length < 7000, text.Length.ToString());
        Assert.Contains("+7 more]", string.Concat(related.SelectMany(item => item.Where ?? [])));
        var cut = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.TruncatedKind);
        Assert.Contains("more rule(s) use the changed classes", cut.Name);
        Assert.Contains("motif query objects", cut.Name);
    }

    private static IPhPhoneme PhonemeObj(LcmCache cache, CanonicalId id) =>
        (IPhPhoneme)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(id.ToGuid());

    private static IPhNCFeatures FeatureClassObj(LcmCache cache, CanonicalId id) =>
        (IPhNCFeatures)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(id.ToGuid());

    private static IFsClosedFeature NewClosedFeature(LcmCache cache, string name, out IFsSymFeatVal plus, out IFsSymFeatVal minus)
    {
        IFsClosedFeature feature = null!;
        IFsSymFeatVal p = null!, m = null!;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            feature = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(feature);
            feature.Name.set_String(cache.DefaultAnalWs, name);
            p = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(p);
            p.Name.set_String(cache.DefaultAnalWs, "+");
            m = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(m);
            m.Name.set_String(cache.DefaultAnalWs, "-");
        });
        plus = p;
        minus = m;
        return feature;
    }

    private static IFsFeatStruc AddFeatureStruct(LcmCache cache, IPhNCFeatures owner)
    {
        IFsFeatStruc fs = null!;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            fs = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            owner.FeaturesOA = fs;
        });
        return fs;
    }

    private static IFsFeatStruc AddFeatureStruct(LcmCache cache, IPhPhoneme owner)
    {
        IFsFeatStruc fs = null!;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            fs = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            owner.FeaturesOA = fs;
        });
        return fs;
    }

    private static void AddClosed(LcmCache cache, IFsFeatStruc fs, IFsClosedFeature feature, IFsSymFeatVal value) =>
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
            fs.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = feature;
            spec.ValueRA = value;
        });

    private static IFsFeatStruc AddComplex(LcmCache cache, IFsFeatStruc fs, IFsComplexFeature feature)
    {
        IFsFeatStruc nested = null!;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var spec = cache.ServiceLocator.GetInstance<IFsComplexValueFactory>().Create();
            fs.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = feature;
            nested = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            spec.ValueOA = nested;
        });
        return nested;
    }

    [Fact]
    public void TrySubsumesMatchesExactSupersetMismatchMissingAndEmptyClassFeatures()
    {
        var f = Project();
        var voicedClass = FeatureClassObj(f.Cache, f.VoicedClass);
        var b = PhonemeObj(f.Cache, f.B);
        var p = PhonemeObj(f.Cache, f.P);
        var a = PhonemeObj(f.Cache, f.A);

        // Exact match, mismatch, and missing feature on phoneme.
        Assert.Equal(true, NaturalClassMembershipChanges.MatchesFeatureClass(b, voicedClass));
        Assert.Equal(false, NaturalClassMembershipChanges.MatchesFeatureClass(p, voicedClass));
        Assert.Equal(false, NaturalClassMembershipChanges.MatchesFeatureClass(a, voicedClass));
        Assert.Equal(false, NaturalClassMembershipChanges.TrySubsumes(voicedClass.FeaturesOA, null));

        // Superset phoneme subsumed by narrower class.
        var nasal = NewClosedFeature(f.Cache, "nasal", out var nasalPlus, out var nasalMinus);
        var extra = PhonemeObj(f.Cache, ComposePhoneme(f.Cache, "m", [f.Voice[0]]));
        AddClosed(f.Cache, extra.FeaturesOA, nasal, nasalPlus);
        Assert.Equal(true, NaturalClassMembershipChanges.MatchesFeatureClass(extra, voicedClass));

        // Two-feature class: missing a feature or carrying a different value does not match.
        var voicedNasal = NewFeatureClass(f.Cache, "voiced nasal");
        var vnFs = AddFeatureStruct(f.Cache, voicedNasal);
        AddClosed(f.Cache, vnFs, (IFsClosedFeature)f.Cache.ServiceLocator.ObjectRepository.GetObject(f.Voice[0].Feature.ToGuid()),
            (IFsSymFeatVal)f.Cache.ServiceLocator.ObjectRepository.GetObject(f.Voice[0].Value.ToGuid()));
        AddClosed(f.Cache, vnFs, nasal, nasalMinus);
        Assert.Equal(false, NaturalClassMembershipChanges.MatchesFeatureClass(b, voicedNasal));
        Assert.Equal(false, NaturalClassMembershipChanges.MatchesFeatureClass(extra, voicedNasal));

        // Empty or null class features subsume every phoneme (including null features).
        var emptyClass = NewFeatureClass(f.Cache, "empty");
        Assert.Equal(true, NaturalClassMembershipChanges.MatchesFeatureClass(b, emptyClass));
        Assert.Equal(true, NaturalClassMembershipChanges.MatchesFeatureClass(a, emptyClass));
        Assert.Equal(true, NaturalClassMembershipChanges.TrySubsumes(null, null));
        AddFeatureStruct(f.Cache, emptyClass);
        Assert.Equal(true, NaturalClassMembershipChanges.MatchesFeatureClass(a, emptyClass));
        Assert.Equal(true, NaturalClassMembershipChanges.TrySubsumes(emptyClass.FeaturesOA, null));
    }

    [Fact]
    public void TrySubsumesHandlesNestedComplexFeatureStructures()
    {
        var f = Project();
        var labial = NewClosedFeature(f.Cache, "labial", out var labPlus, out var labMinus);
        var round = NewClosedFeature(f.Cache, "round", out var rndPlus, out _);
        IFsComplexFeature place = null!;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(f.Cache.ActionHandlerAccessor, () =>
        {
            place = f.Cache.ServiceLocator.GetInstance<IFsComplexFeatureFactory>().Create();
            f.Cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(place);
            place.Name.set_String(f.Cache.DefaultAnalWs, "place");
        });

        var wantLabial = NewFeatureClass(f.Cache, "labial place");
        var wantNested = AddComplex(f.Cache, AddFeatureStruct(f.Cache, wantLabial), place);
        AddClosed(f.Cache, wantNested, labial, labPlus);

        var matching = PhonemeObj(f.Cache, ComposePhoneme(f.Cache, "w", []));
        var matchNested = AddComplex(f.Cache, AddFeatureStruct(f.Cache, matching), place);
        AddClosed(f.Cache, matchNested, labial, labPlus);
        AddClosed(f.Cache, matchNested, round, rndPlus);

        var mismatching = PhonemeObj(f.Cache, ComposePhoneme(f.Cache, "t", []));
        var misNested = AddComplex(f.Cache, AddFeatureStruct(f.Cache, mismatching), place);
        AddClosed(f.Cache, misNested, labial, labMinus);

        var missing = PhonemeObj(f.Cache, f.A);

        Assert.Equal(true, NaturalClassMembershipChanges.MatchesFeatureClass(matching, wantLabial));
        Assert.Equal(false, NaturalClassMembershipChanges.MatchesFeatureClass(mismatching, wantLabial));
        Assert.Equal(false, NaturalClassMembershipChanges.MatchesFeatureClass(missing, wantLabial));

        var wantEmptyPlace = NewFeatureClass(f.Cache, "any place");
        AddComplex(f.Cache, AddFeatureStruct(f.Cache, wantEmptyPlace), place);
        Assert.Equal(true, NaturalClassMembershipChanges.MatchesFeatureClass(matching, wantEmptyPlace));
        Assert.Equal(false, NaturalClassMembershipChanges.MatchesFeatureClass(missing, wantEmptyPlace));
    }

    [Fact]
    public void TrySubsumesReturnsNullForUnsupportedOrIncompleteSpecifications()
    {
        var f = Project();
        var nasal = NewClosedFeature(f.Cache, "nasal", out var nasalPlus, out _);
        var b = PhonemeObj(f.Cache, f.B);

        var negatedClass = NewFeatureClass(f.Cache, "not nasal");
        var negFs = AddFeatureStruct(f.Cache, negatedClass);
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(f.Cache.ActionHandlerAccessor, () =>
        {
            var negated = f.Cache.ServiceLocator.GetInstance<IFsNegatedValueFactory>().Create();
            negFs.FeatureSpecsOC.Add(negated);
            negated.FeatureRA = nasal;
            negated.ValueRA = nasalPlus;
        });
        Assert.Null(NaturalClassMembershipChanges.MatchesFeatureClass(b, negatedClass));

        // Even when another spec fails, an unsupported spec in the class leaves the check indeterminate (unchecked).
        var voiceFeature = (IFsClosedFeature)f.Cache.ServiceLocator.ObjectRepository.GetObject(f.Voice[0].Feature.ToGuid());
        var voicePlus = (IFsSymFeatVal)f.Cache.ServiceLocator.ObjectRepository.GetObject(f.Voice[0].Value.ToGuid());
        AddClosed(f.Cache, negFs, voiceFeature, voicePlus);
        Assert.Null(NaturalClassMembershipChanges.MatchesFeatureClass(PhonemeObj(f.Cache, f.P), negatedClass));

        // Incomplete closed value (missing ValueRA).
        var incompleteClass = NewFeatureClass(f.Cache, "incomplete");
        var incFs = AddFeatureStruct(f.Cache, incompleteClass);
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(f.Cache.ActionHandlerAccessor, () =>
        {
            var closed = f.Cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
            incFs.FeatureSpecsOC.Add(closed);
            closed.FeatureRA = nasal;
        });
        Assert.Null(NaturalClassMembershipChanges.MatchesFeatureClass(b, incompleteClass));

        // Unsupported negated value on phoneme for a feature the class requires.
        var nasalClass = NewFeatureClass(f.Cache, "nasal");
        AddClosed(f.Cache, AddFeatureStruct(f.Cache, nasalClass), nasal, nasalPlus);
        var weirdPhoneme = PhonemeObj(f.Cache, ComposePhoneme(f.Cache, "x", []));
        var weirdFs = AddFeatureStruct(f.Cache, weirdPhoneme);
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(f.Cache.ActionHandlerAccessor, () =>
        {
            var negated = f.Cache.ServiceLocator.GetInstance<IFsNegatedValueFactory>().Create();
            weirdFs.FeatureSpecsOC.Add(negated);
            negated.FeatureRA = nasal;
            negated.ValueRA = nasalPlus;
        });
        Assert.Null(NaturalClassMembershipChanges.MatchesFeatureClass(weirdPhoneme, nasalClass));
    }

    private static CanonicalId ComposePhoneme(LcmCache cache, string name, IReadOnlyList<PhonologicalFeatureValue> features)
    {
        var ops = AuthorPhonemeComposer.Build(cache, new(name, [name], features));
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);
        return ops.First(o => o.Kind == PhPhonemeSetPhonemesOperationKinds.Create).EntityId!.Value;
    }

    private static IPhNCFeatures NewFeatureClass(LcmCache cache, string name)
    {
        IPhNCFeatures nc = null!;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            nc = cache.ServiceLocator.GetInstance<IPhNCFeaturesFactory>().Create();
            cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(nc);
            nc.Name.set_String(cache.DefaultAnalWs, name);
        });
        return nc;
    }
}
