using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Snapshotting;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class SoundSystemComposerTests(
    PristineProjectFixture pristine,
    SoundSystemComposerTests.SharedSoundSystemCache shared)
    : IClassFixture<SoundSystemComposerTests.SharedSoundSystemCache>
{
    /// <summary>One initialized project cache reset in memory between tests.</summary>
    public sealed class SharedSoundSystemCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly HashSet<Guid> _initialNaturalClasses;
        private readonly HashSet<Guid> _initialEnvironments;
        private readonly HashSet<Guid> _initialRules;
        private readonly HashSet<Guid> _initialContexts;
        private readonly HashSet<Guid> _initialPhonemeSets;
        private readonly HashSet<Guid> _initialPhonemes;
        private readonly HashSet<Guid> _initialBoundaryMarkers;
        private readonly HashSet<Guid> _initialFeatures;

        public SharedSoundSystemCache(PristineProjectFixture pristine)
        {
            _cache = pristine.NewScratch();
            try
            {
                var data = _cache.LangProject.PhonologicalDataOA;
                _initialNaturalClasses = data.NaturalClassesOS.Select(item => item.Guid).ToHashSet();
                _initialEnvironments = data.EnvironmentsOS.Select(item => item.Guid).ToHashSet();
                _initialRules = data.PhonRulesOS.Select(item => item.Guid).ToHashSet();
                _initialContexts = data.ContextsOS.Select(item => item.Guid).ToHashSet();
                _initialPhonemeSets = data.PhonemeSetsOS.Select(item => item.Guid).ToHashSet();
                _initialPhonemes = data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialBoundaryMarkers = data.PhonemeSetsOS.SelectMany(set => set.BoundaryMarkersOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialFeatures = _cache.LangProject.PhFeatureSystemOA.FeaturesOC
                    .Select(item => item.Guid).ToHashSet();
            }
            catch
            {
                if (!_cache.IsDisposed) _cache.Dispose();
                throw;
            }
        }

        internal LcmCache AcquireClean()
        {
            Reset();
            return _cache;
        }

        private void Reset()
        {
            var data = _cache.LangProject.PhonologicalDataOA;
            var rules = data.PhonRulesOS.Where(item => !_initialRules.Contains(item.Guid)).ToArray();
            var contexts = data.ContextsOS.Where(item => !_initialContexts.Contains(item.Guid)).ToArray();
            var naturalClasses = data.NaturalClassesOS
                .Where(item => !_initialNaturalClasses.Contains(item.Guid)).ToArray();
            var environments = data.EnvironmentsOS
                .Where(item => !_initialEnvironments.Contains(item.Guid)).ToArray();
            var extraPhonemeSets = data.PhonemeSetsOS
                .Where(item => !_initialPhonemeSets.Contains(item.Guid)).ToArray();
            var extraPhonemes = data.PhonemeSetsOS
                .Where(set => _initialPhonemeSets.Contains(set.Guid))
                .SelectMany(set => set.PhonemesOC)
                .Where(item => !_initialPhonemes.Contains(item.Guid)).ToArray();
            var extraMarkers = data.PhonemeSetsOS
                .Where(set => _initialPhonemeSets.Contains(set.Guid))
                .SelectMany(set => set.BoundaryMarkersOC)
                .Where(item => !_initialBoundaryMarkers.Contains(item.Guid)).ToArray();
            var extraFeatures = _cache.LangProject.PhFeatureSystemOA.FeaturesOC
                .Where(item => !_initialFeatures.Contains(item.Guid)).ToArray();

            if (rules.Length == 0 && contexts.Length == 0 && naturalClasses.Length == 0 &&
                environments.Length == 0 && extraPhonemeSets.Length == 0 && extraPhonemes.Length == 0 &&
                extraMarkers.Length == 0 && extraFeatures.Length == 0)
                return;

            NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            {
                foreach (var item in rules)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in environments)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in contexts)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in naturalClasses)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in extraPhonemes)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in extraMarkers)
                    if (item.IsValidObject) item.Delete();
                // Keep any newly created phoneme set alive (with standard boundary markers) and clear its phonemes.
                foreach (var set in extraPhonemeSets)
                    foreach (var phoneme in set.PhonemesOC.ToArray())
                        if (phoneme.IsValidObject) phoneme.Delete();
                foreach (var item in extraFeatures)
                    if (item.IsValidObject) item.Delete();
            });
        }

        public void Dispose()
        {
            if (!_cache.IsDisposed) _cache.Dispose();
        }
    }

    [Fact]
    public void SoundSystem_DryRunApplySaveReopen_UsesAuthoredIdsAndLeavesNoPlaceholder()
    {
        using var authoring = pristine.NewScratch();
        var operations = new List<OperationEnvelope>();
        var a = ComposeDirect(authoring, operations, () => AuthorPhonemeComposer.Build(authoring, new("a", ["a", "á"])));
        var i = ComposeDirect(authoring, operations, () => AuthorPhonemeComposer.Build(authoring, new("i", ["i"])));
        var naturalClass = ComposeDirect(authoring, operations, () => AuthorNaturalClassComposer.Build(authoring,
            new("vowels", "V", [a, i])));
        var environment = ComposeDirect(authoring, operations, () => AuthorEnvironmentComposer.Build(authoring,
            new("after a vowel", [new(NaturalClass: naturalClass)], [new(Boundary: "word")])));
        using var live = pristine.NewScratch();
        var before = SoundSystemSnapshots.Read(live);
        using var dryScratch = DryRunScratch.Adopt(pristine.NewScratch(), "pristine sound-system copy");
        var proposal = Proposal(operations);
        var dryRun = ProposalDryRunner.Run(dryScratch, proposal);
        Assert.NotEmpty(dryRun.ExpectedEffects);
        var wordBoundary = CanonicalId.FromGuid(LangProjectTags.kguidPhRuleWordBdry);
        Assert.Contains(dryRun.ExpectedEffects, effect =>
            effect.Field == SnapshotFields.PhPhonemeSetBoundaryMarkers &&
            effect.After.Values.Contains(wordBoundary.Value));
        Assert.Empty(SoundSystemSnapshots.Compare(before, SoundSystemSnapshots.Read(live)));
        var receipt = ProposalApplier.Apply(live, proposal, dryRun.Anchor, "sound-system tests", "Create sound system", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.False(receipt.AlreadyApplied);
        var after = SoundSystemSnapshots.Read(live);
        var differences = SoundSystemSnapshots.Compare(before, after);
        Assert.Contains(differences, e => e.CanonicalId == a && e.Field == "class" && e.Before.Count == 0);
        Assert.Contains(differences, e => e.CanonicalId == naturalClass);
        Assert.Contains(differences, e => e.CanonicalId == environment);
        Assert.Equal(SoundSystemSnapshots.Compare(before, after).Count, differences.Count);
        var loader = new FwDataProjectLoader();
        loader.Save(live);
        using var reopened = loader.LoadPrivateCache(live.ProjectId.Path);
        Assert.Empty(SoundSystemSnapshots.Compare(after, SoundSystemSnapshots.Read(reopened)));
        var repository = reopened.ServiceLocator.GetInstance<ICmObjectRepository>();
        var phoneme = (IPhPhoneme)repository.GetObject(a.ToGuid());
        Assert.Equal(2, phoneme.CodesOS.Count);
        Assert.DoesNotContain(phoneme.CodesOS, c => c.Representation.get_String(reopened.DefaultVernWs)?.Text == "***");
        Assert.Equal("/ [V] _ #", ((IPhEnvironment)repository.GetObject(environment.ToGuid())).StringRepresentation.Text);
        Assert.Equal(new[] { "a", "a\u0301" }, phoneme.CodesOS.Select(c => c.Representation.get_String(reopened.DefaultVernWs).Text));
        var phonemeSet = Assert.Single(reopened.LangProject.PhonologicalDataOA.PhonemeSetsOS);
        foreach (var (id, codeText) in new[]
                 {
                     (LangProjectTags.kguidPhRuleWordBdry, "#"),
                     (LangProjectTags.kguidPhRuleMorphBdry, "+"),
                 })
        {
            var marker = Assert.Single(phonemeSet.BoundaryMarkersOC, item => item.Guid == id);
            Assert.Equal(phonemeSet.Guid, marker.Owner?.Guid);
            Assert.Equal(codeText, marker.Name.get_String(reopened.DefaultVernWs)?.Text);
            Assert.Equal(codeText, Assert.Single(marker.CodesOS).Representation
                .get_String(reopened.DefaultVernWs)?.Text);
        }
    }

    [Fact]
    public void FeatureClassAndPhoneme_ChooseValuesFromThePhonologicalSystem()
    {
        var cache = shared.AcquireClean();
        var pair = Feature(cache);
        var operations = new List<OperationEnvelope>();
        var phonemeId = ComposeDirect(cache, operations, () => AuthorPhonemeComposer.Build(cache, new("a", ["a"], [pair])));
        var classId = ComposeDirect(cache, operations, () => AuthorNaturalClassComposer.Build(cache,
            new("voiced", "Voiced", Features: [pair])));
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var phoneme = (IPhPhoneme)repository.GetObject(phonemeId.ToGuid());
        var naturalClass = (IPhNCFeatures)repository.GetObject(classId.ToGuid());
        foreach (var structure in new[] { phoneme.FeaturesOA, naturalClass.FeaturesOA })
        {
            var spec = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(structure.FeatureSpecsOC));
            Assert.Equal(pair.Feature.ToGuid(), spec.FeatureRA.Guid);
            Assert.Equal(pair.Value.ToGuid(), spec.ValueRA.Guid);
        }
        var description = AuthorEnvironmentComposer.Build(cache, new("voiced context", [new(NaturalClass: classId)], []));
        ExecuteHandlers(cache, description);
        var snapshot = SoundSystemSnapshots.Read(cache);
        new FwDataProjectLoader().SavePrivate(cache);
        using var reopened = new FwDataProjectLoader().LoadPrivateCache(cache.ProjectId.Path);
        Assert.Empty(SoundSystemSnapshots.Compare(snapshot, SoundSystemSnapshots.Read(reopened)));
    }

    [Theory]
    [InlineData("(")]
    [InlineData(")")]
    [InlineData("/")]
    [InlineData("[")]
    [InlineData("]")]
    [InlineData("_")]
    [InlineData("#")]
    [InlineData("*")]
    [InlineData("|")]
    [InlineData("\\")]
    [InlineData("n g")]
    public void LiteralSymbolsStoreDistinctFeaturesAndWorkInClassesAndRuleContexts(string representation)
    {
        var cache = shared.AcquireClean();
        var featureOperations = AuthorPhonologicalFeatureComposer.Build(cache,
            new("identity", [new("literal"), new("letter")]));
        ExecuteHandlers(cache, featureOperations);
        var feature = featureOperations[0].EntityId!.Value;
        var values = featureOperations.Where(operation => operation.Kind == FsClosedFeatureValuesOperationKinds.Create)
            .Select(operation => operation.EntityId!.Value).ToArray();
        var all = new List<OperationEnvelope>();
        var literal = ComposeDirect(cache, all, () => AuthorPhonemeComposer.Build(cache,
            new("literal", [representation])));
        ExecuteHandlers(cache, EditPhonemeFeaturesComposer.Build(cache, new(literal, [new(feature, values[0])], [])));
        var letter = ComposeDirect(cache, all, () => AuthorPhonemeComposer.Build(cache,
            new("letter", ["c", "C"], [new(feature, values[1])])));
        var naturalClass = ComposeDirect(cache, all, () => AuthorNaturalClassComposer.Build(cache,
            new("literal class", "LIT", [literal])));
        ExecuteHandlers(cache, AuthorEnvironmentComposer.Build(cache,
            new("after literal class", [new(NaturalClass: naturalClass)], [])));
        ExecuteHandlers(cache, AuthorPhonologicalRuleComposer.Build(cache,
            new("literal to letter", PhonologicalRuleDirection.LeftToRightIterative,
                [new(Phoneme: literal)], [new(Phoneme: letter)], [], [])));
        var stored = cache.ServiceLocator.GetInstance<IPhPhonemeRepository>().GetObject(literal.ToGuid());
        Assert.Equal(representation, Assert.Single(stored.CodesOS).Representation.get_String(cache.DefaultVernWs).Text);
        var spec = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(stored.FeaturesOA.FeatureSpecsOC));
        Assert.Equal(values[0].ToGuid(), spec.ValueRA.Guid);
        Assert.Equal(feature.ToGuid(), spec.FeatureRA.Guid);
        var loader = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader();
        loader.Save(cache);
        using var readBack = loader.LoadPrivateCache(cache.ProjectId.Path);
        var reloaded = readBack.ServiceLocator.GetInstance<IPhPhonemeRepository>().GetObject(literal.ToGuid());
        Assert.Equal(representation, Assert.Single(reloaded.CodesOS).Representation.get_String(readBack.DefaultVernWs).Text);
        var reloadedClass = readBack.ServiceLocator.GetInstance<IPhNCSegmentsRepository>().GetObject(naturalClass.ToGuid());
        Assert.Equal(literal.ToGuid(), Assert.Single(reloadedClass.SegmentsRC).Guid);
        Assert.Equal(values[0].ToGuid(), Assert.IsAssignableFrom<IFsClosedValue>(
            Assert.Single(reloaded.FeaturesOA.FeatureSpecsOC)).ValueRA.Guid);
        var environmentRefusal = Assert.Throws<InvalidOperationException>(() => AuthorEnvironmentComposer.Build(cache,
            new("direct literal", [new(Phoneme: literal)], [])));
        Assert.Contains("natural class", environmentRefusal.Message);
    }

    [Fact]
    public void InvalidInputsRefuseBeforeMutatingTheProject()
    {
        var cache = shared.AcquireClean();
        var before = SoundSystemSnapshots.Read(cache);
        Assert.Throws<InvalidOperationException>(() => AuthorPhonemeComposer.Build(cache, new("bad", [])));
        Assert.Throws<InvalidOperationException>(() => AuthorPhonemeComposer.Build(cache, new("bad", ["."])));
        Assert.Throws<InvalidOperationException>(() => AuthorPhonemeComposer.Build(cache, new("bad", ["á", "a\u0301"])));
        Assert.Throws<InvalidOperationException>(() => AuthorNaturalClassComposer.Build(cache, new("bad", "V", [], [])));
        Assert.Throws<InvalidOperationException>(() => AuthorNaturalClassComposer.Build(cache, new("bad", "V")));
        Assert.Throws<InvalidOperationException>(() => AuthorNaturalClassComposer.Build(cache, new("bad", "[V]", [])));
        Assert.Throws<InvalidOperationException>(() => AuthorEnvironmentComposer.Build(cache, new("bad", [], [])));
        Assert.Throws<InvalidOperationException>(() => AuthorEnvironmentComposer.Build(cache,
            new("bad", [new(Boundary: "invalid")], [])));
        Assert.Throws<InvalidOperationException>(() => AuthorEnvironmentComposer.Build(cache,
            new("bad", [new(Boundary: "word"), new(Boundary: "word")], [])));
        Assert.Empty(SoundSystemSnapshots.Compare(before, SoundSystemSnapshots.Read(cache)));
    }

    private static void AssertWordBoundaryOnlyMessage(InvalidOperationException error)
    {
        Assert.Contains("only the word boundary '#'", error.Message, StringComparison.Ordinal);
        Assert.Contains("compose-author-phonological-rule", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PhonologicalRuleContextStillComposesWithMorphemeBoundary()
    {
        var cache = shared.AcquireClean();
        ExecuteHandlers(cache, AuthorPhonemeComposer.Build(cache, new("a", ["a"])));
        ExecuteHandlers(cache, AuthorPhonemeComposer.Build(cache, new("b", ["b"])));
        var set = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Single();
        CanonicalId Phoneme(string name) => CanonicalId.FromGuid(set.PhonemesOC.Single(phoneme =>
            phoneme.Name.get_String(cache.DefaultVernWs)?.Text == name).Guid);
        var operations = AuthorPhonologicalRuleComposer.Build(cache,
            new AuthorPhonologicalRuleIntent("morpheme rule", PhonologicalRuleDirection.Simultaneous,
                [new(Phoneme: Phoneme("a"))], [new(Phoneme: Phoneme("b"))],
                [new(Boundary: "word"), new(Boundary: "morpheme")], [new(Boundary: "morpheme"), new(Boundary: "word")]));
        Assert.NotEmpty(operations);
    }

    [Fact]
    public void AllomorphEnvironmentRefusesMorphemeBoundaryAndBoundaryMarkers()
    {
        using var cache = pristine.NewScratch();
        var phoneme = AuthorPhonemeComposer.Build(cache, new("a", ["a"]));
        ExecuteHandlers(cache, phoneme);
        var set = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Single();
        var existingMorpheme = set.BoundaryMarkersOC.SingleOrDefault(marker =>
            marker.Guid == LangProjectTags.kguidPhRuleMorphBdry);
        if (existingMorpheme is not null)
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                set.BoundaryMarkersOC.Remove(existingMorpheme));
        _ = AddBoundaryMarker(cache, Guid.NewGuid(), "+");
        var morpheme = AddBoundaryMarker(cache, LangProjectTags.kguidPhRuleMorphBdry, "+");
        var beforeMorpheme = SoundSystemSnapshots.Read(cache);
        var morphemeError = Assert.Throws<InvalidOperationException>(() => AuthorEnvironmentComposer.Build(cache,
            new("morpheme edge", [new(Boundary: "morpheme")], [])));
        AssertWordBoundaryOnlyMessage(morphemeError);
        var literalMorphemeError = Assert.Throws<InvalidOperationException>(() => AuthorEnvironmentComposer.Build(cache,
            new("literal plus marker", [new(BoundaryMarker: morpheme)], [])));
        AssertWordBoundaryOnlyMessage(literalMorphemeError);
        Assert.Empty(SoundSystemSnapshots.Compare(beforeMorpheme, SoundSystemSnapshots.Read(cache)));
        var literalHash = AddBoundaryMarker(cache, Guid.NewGuid(), "#");
        var beforeLiteralRefusal = SoundSystemSnapshots.Read(cache);
        var error = Assert.Throws<InvalidOperationException>(() => AuthorEnvironmentComposer.Build(cache,
            new("literal hash", [new(BoundaryMarker: literalHash)], [])));
        AssertWordBoundaryOnlyMessage(error);
        Assert.Equal(LangProjectTags.kguidPhRuleMorphBdry, morpheme.ToGuid());
        Assert.Empty(SoundSystemSnapshots.Compare(beforeLiteralRefusal, SoundSystemSnapshots.Read(cache)));
    }

    [Theory]
    [InlineData("phoneme", "{\"name\":\"a\",\"representations\":[\"a\"],\"setAnyField\":true}")]
    [InlineData("phoneme", "{\"name\":\"a\",\"name\":\"b\",\"representations\":[\"a\"]}")]
    [InlineData("class", "{\"name\":\"vowels\",\"abbreviation\":\"V\",\"features\":[{\"feature\":\"bad\",\"value\":\"bad\",\"condition\":true}]}")]
    [InlineData("environment", "{\"name\":\"x\",\"left\":[{\"boundary\":\"word\",\"phoneme\":\"bad\"}],\"right\":[]}")]
    [InlineData("environment", "{\"name\":\"x\",\"left\":[],\"right\":[],\"pattern\":\"/ _\"}")]
    public void IntentSchemasAreClosed(string family, string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Throws<ContractParseException>(() =>
        {
            if (family == "phoneme") AuthorPhonemeIntentParser.Parse(document.RootElement);
            else if (family == "class") AuthorNaturalClassIntentParser.Parse(document.RootElement);
            else AuthorEnvironmentIntentParser.Parse(document.RootElement);
        });
    }

    [Fact]
    public void DuplicateGraphemesAbbreviationsAndForeignValuesRefuse()
    {
        var cache = shared.AcquireClean();
        var operations = new List<OperationEnvelope>();
        var a = ComposeDirect(cache, operations, () => AuthorPhonemeComposer.Build(cache, new("a", ["a"])));
        ComposeDirect(cache, operations, () => AuthorNaturalClassComposer.Build(cache, new("vowels", "V", [a])));
        Assert.Throws<InvalidOperationException>(() => AuthorPhonemeComposer.Build(cache, new("another a", ["a"])));
        Assert.Throws<InvalidOperationException>(() => AuthorNaturalClassComposer.Build(cache, new("another V", "V", [a])));
        Assert.Throws<InvalidOperationException>(() => AuthorNaturalClassComposer.Build(cache, new("double a", "AA", [a, a])));
        var pair = Feature(cache);
        var other = Feature(cache);
        Assert.Throws<InvalidOperationException>(() => AuthorNaturalClassComposer.Build(cache,
            new("wrong value", "Wrong", Features: [new(pair.Feature, other.Value)])));
        Assert.Throws<InvalidOperationException>(() => AuthorPhonemeComposer.Build(cache, new("b", ["b"], [pair, pair])));
        Assert.ThrowsAny<Exception>(() => AuthorNaturalClassComposer.Build(cache, new("wrong type", "Wrong", [pair.Feature])));
    }

    [Fact]
    public void FailedProposalRollsBackEveryCreatedObjectAndMembership()
    {
        using var live = pristine.NewScratch();
        var authoring = shared.AcquireClean();
        var operations = new List<OperationEnvelope>();
        var a = ComposeDirect(authoring, operations, () => AuthorPhonemeComposer.Build(authoring, new("a", ["a"])));
        var naturalClass = ComposeDirect(authoring, operations, () => AuthorNaturalClassComposer.Build(authoring, new("vowels", "V", [a])));
        ComposeDirect(authoring, operations, () => AuthorEnvironmentComposer.Build(authoring, new("after vowel", [new(NaturalClass: naturalClass)], [])));
        var before = SoundSystemSnapshots.Read(live);
        var failing = new OperationEnvelope(CanonicalId.Mint(), PhCodeRepresentationOperationKinds.SetRepresentation,
            target: CanonicalId.Mint(), after: JsonSerializer.SerializeToElement(new { ws = "missing", text = "x" }));
        operations.Add(failing);
        using var unit = new UndoableUnitOfWorkHelper(live.ActionHandlerAccessor, "atomic", "atomic");
        Assert.ThrowsAny<Exception>(() =>
        {
            foreach (var operation in operations)
                OperationHandlerRegistry.Resolve(operation.Kind, "rollback test").ApplyAndCaptureEffect(live, operation, []);
        });
        unit.Dispose();
        Assert.Empty(SoundSystemSnapshots.Compare(before, SoundSystemSnapshots.Read(live)));
    }

    [Fact]
    public void SequenceDriftAndIdentityCollisionRefuseInsteadOfReinterpretingCreation()
    {
        using var live = pristine.NewScratch();
        var operations = new List<OperationEnvelope>();
        var a = ComposeDirect(live, operations, () => AuthorPhonemeComposer.Build(live, new("a", ["a"])));
        var proposal = Proposal(AuthorNaturalClassComposer.Build(live, new("vowels", "V", [a])));
        new FwDataProjectLoader().SavePrivate(live);
        using var scratchCache = new FwDataProjectLoader().LoadPrivateCache(live.ProjectId.Path);
        using var scratch = DryRunScratch.Adopt(scratchCache, "sequence drift copy");
        var run = ProposalDryRunner.Run(scratch, proposal);
        NonUndoableUnitOfWorkHelper.Do(live.ActionHandlerAccessor, () =>
            live.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(live.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create()));
        Assert.ThrowsAny<Exception>(() => ProposalApplier.Apply(live, proposal, run.Anchor, "test", "must refuse", SIL.Motif.Contract.Requests.ApplyModes.Person));
        var collision = new OperationEnvelope(CanonicalId.Mint(), PhPhonemeSetPhonemesOperationKinds.Create,
            entityId: a, target: CanonicalId.FromGuid(live.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].Guid),
            after: JsonSerializer.SerializeToElement(new { }));
        NonUndoableUnitOfWorkHelper.Do(live.ActionHandlerAccessor, () =>
        {
            var error = Assert.Throws<InvalidOperationException>(() => OperationHandlerRegistry.Resolve(collision.Kind, "test")
                .ApplyAndCaptureEffect(live, collision, []));
            Assert.Contains("overwrite/reuse", error.Message);
        });
    }

    [Fact]
    public void EnvironmentReferenceRenameRefusesRatherThanChangingItsCondition()
    {
        var cache = shared.AcquireClean();
        var all = new List<OperationEnvelope>();
        var phoneme = ComposeDirect(cache, all, () => AuthorPhonemeComposer.Build(cache, new("a", ["a"])));
        var naturalClass = ComposeDirect(cache, all, () => AuthorNaturalClassComposer.Build(cache, new("vowels", "V", [phoneme])));
        var environment = AuthorEnvironmentComposer.Build(cache, new("after vowel", [new(NaturalClass: naturalClass)], []));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            ((IPhNaturalClass)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(naturalClass.ToGuid()))
                .Abbreviation.set_String(cache.DefaultAnalWs, "Changed"));
        var error = Assert.Throws<InvalidOperationException>(() => ExecuteHandlers(cache, environment));
        Assert.Contains("no longer match", error.Message);
    }

    [Fact]
    public void AuthorEnvironment_OptionalAndRepeatedContexts_RenderValidFieldWorksPatternsAndRoundTrip()
    {
        var cache = shared.AcquireClean();
        var all = new List<OperationEnvelope>();
        var a = ComposeDirect(cache, all, () => AuthorPhonemeComposer.Build(cache, new("a", ["a"])));
        var t = ComposeDirect(cache, all, () => AuthorPhonemeComposer.Build(cache, new("t", ["t"])));
        var vowels = ComposeDirect(cache, all, () => AuthorNaturalClassComposer.Build(cache, new("vowels", "V", [a])));
        var consonants = ComposeDirect(cache, all, () => AuthorNaturalClassComposer.Build(cache, new("consonants", "C", [t])));
        var phonology = cache.LangProject.PhonologicalDataOA;
        var recognizer = new SIL.LCModel.Core.Phonology.PhonEnvRecognizer(
            phonology.AllPhonemes().Select(p => p.Replace("\u25CC", string.Empty)).ToArray(),
            phonology.AllNaturalClassAbbrs().ToArray());

        (string Name, string Json, string Expected)[] cases =
        [
            ("optional-class-left", $$"""{"name":"opt-left","left":[{"naturalClass":"{{vowels.Value}}"},{"naturalClass":"{{consonants.Value}}","optional":true}],"right":[]}""", "/ [V] ([C]) _"),
            ("zero-to-two-left", $$"""{"name":"zero-two","left":[{"naturalClass":"{{vowels.Value}}"},{"naturalClass":"{{consonants.Value}}","minimum":0,"maximum":2}],"right":[]}""", "/ [V] ([C]) ([C]) _"),
            ("one-to-two-right", $$"""{"name":"one-two","left":[],"right":[{"phoneme":"{{a.Value}}","minimum":1,"maximum":2}]}""", "/  _ a (a)"),
            ("exact-two-right", $$"""{"name":"exact-two","left":[],"right":[{"naturalClass":"{{consonants.Value}}","minimum":2,"maximum":2}]}""", "/  _ [C] [C]"),
            ("optional-before-edge", $$"""{"name":"opt-edge","left":[],"right":[{"phoneme":"{{a.Value}}","optional":true},{"boundary":"word"}]}""", "/  _ (a) #"),
            ("optional-false", $$"""{"name":"opt-false","left":[],"right":[{"phoneme":"{{a.Value}}","optional":false}]}""", "/  _ a"),
            ("one-to-one", $$"""{"name":"one-one","left":[],"right":[{"phoneme":"{{a.Value}}","minimum":1,"maximum":1}]}""", "/  _ a"),
        ];

        foreach (var (_, json, expected) in cases)
        {
            using var document = JsonDocument.Parse(json);
            var intent = AuthorEnvironmentIntentParser.Parse(document.RootElement);
            var id = ComposeDirect(cache, all, () => AuthorEnvironmentComposer.Build(cache, intent));
            var stored = ((IPhEnvironment)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(id.ToGuid()))
                .StringRepresentation.Text;
            Assert.Equal(expected, stored);
            Assert.True(recognizer.Recognize(stored), $"PhonEnvRecognizer rejected '{stored}'.");
        }
    }

    [Fact]
    public void AuthorEnvironment_InvalidRepeatBoundsAndUnboundedRepetitionRefuseCleanly()
    {
        var cache = shared.AcquireClean();
        var all = new List<OperationEnvelope>();
        var a = ComposeDirect(cache, all, () => AuthorPhonemeComposer.Build(cache, new("a", ["a"])));
        var vowels = ComposeDirect(cache, all, () => AuthorNaturalClassComposer.Build(cache, new("vowels", "V", [a])));
        var before = SoundSystemSnapshots.Read(cache);

        string[] badSyntax =
        [
            $$"""{"name":"x","left":[{"naturalClass":"{{vowels.Value}}","optional":true,"minimum":0}],"right":[]}""",
            $$"""{"name":"x","left":[{"naturalClass":"{{vowels.Value}}","optional":false,"minimum":0,"maximum":2}],"right":[]}""",
            $$"""{"name":"x","left":[{"naturalClass":"{{vowels.Value}}","minimum":-1,"maximum":1}],"right":[]}""",
            $$"""{"name":"x","left":[{"naturalClass":"{{vowels.Value}}","minimum":0,"maximum":0}],"right":[]}""",
            $$"""{"name":"x","left":[{"naturalClass":"{{vowels.Value}}","minimum":2,"maximum":1}],"right":[]}""",
            $$"""{"name":"x","left":[{"naturalClass":"{{vowels.Value}}","variables":[]}],"right":[]}""",
        ];
        foreach (var json in badSyntax)
        {
            using var document = JsonDocument.Parse(json);
            Assert.Throws<ContractParseException>(() => AuthorEnvironmentIntentParser.Parse(document.RootElement));
        }

        string[] unsupported =
        [
            $$"""{"name":"x","left":[{"naturalClass":"{{vowels.Value}}","minimum":0,"maximum":-1}],"right":[]}""",
            $$"""{"name":"x","left":[{"naturalClass":"{{vowels.Value}}","minimum":1}],"right":[]}""",
            """{"name":"x","left":[{"boundary":"word","optional":true}],"right":[]}""",
            $$"""{"name":"x","left":[{"naturalClass":"{{vowels.Value}}","minimum":0,"maximum":33}],"right":[]}""",
        ];
        foreach (var json in unsupported)
        {
            using var document = JsonDocument.Parse(json);
            var intent = AuthorEnvironmentIntentParser.Parse(document.RootElement);
            Assert.Throws<InvalidOperationException>(() => AuthorEnvironmentComposer.Build(cache, intent));
        }

        Assert.Throws<InvalidOperationException>(() => AuthorEnvironmentComposer.Build(cache,
            new("direct-bad", [new(NaturalClass: vowels, Minimum: 2, Maximum: 1)], [])));
        Assert.Empty(SoundSystemSnapshots.Compare(before, SoundSystemSnapshots.Read(cache)));
    }

    [Fact]
    public void LoweredDependenciesAndClosedPayloadsAreConformant()
    {
        using var cache = pristine.NewScratch();
        var operations = AuthorPhonemeComposer.Build(cache, new("a", ["a", "aa"]));
        var creates = operations.Where(o => o.EntityId is not null).ToDictionary(o => o.EntityId!.Value, o => o.OperationId);
        foreach (var operation in operations)
        {
            if (operation.Target is { } target && creates.TryGetValue(target, out var create))
                Assert.Contains(operation.DependsOn, d => d.OperationId == create);
            if (operation.Placement?.After is { } neighbour && creates.TryGetValue(neighbour, out var prior))
                Assert.Contains(operation.DependsOn, d => d.OperationId == prior);
        }
        var first = operations[0];
        var invalid = new OperationEnvelope(first.OperationId, first.Kind, first.EntityId, first.Target,
            JsonSerializer.SerializeToElement(new { condition = true }));
        Assert.Throws<ContractParseException>(() => ExecuteHandlers(cache, new[] { invalid }));
        Assert.Empty(cache.LangProject.PhonologicalDataOA.PhonemeSetsOS);
    }

    private static PhonologicalFeatureValue Feature(LcmCache cache)
    {
        PhonologicalFeatureValue result = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var feature = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(feature);
            var value = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(value);
            result = new(CanonicalId.FromGuid(feature.Guid), CanonicalId.FromGuid(value.Guid));
        });
        return result;
    }

    private static CanonicalId AddBoundaryMarker(LcmCache cache, Guid guid, string codeText)
    {
        IPhBdryMarker marker = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var set = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Single();
            marker = cache.ServiceLocator.GetInstance<IPhBdryMarkerFactory>().Create(guid);
            set.BoundaryMarkersOC.Add(marker);
            marker.Name.set_String(cache.DefaultVernWs, codeText);
            var code = cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create();
            marker.CodesOS.Add(code);
            code.Representation.set_String(cache.DefaultVernWs, codeText);
        });
        return CanonicalId.FromGuid(marker.Guid);
    }

    private static CanonicalId ComposeDirect(LcmCache cache, List<OperationEnvelope> all, Func<IReadOnlyList<OperationEnvelope>> build)
    {
        var operations = build();
        ExecuteHandlers(cache, operations);
        all.AddRange(operations);
        var created = operations.First(o => o.EntityId is not null && o.Kind is not
            (PhPhonDataPhonemeSetsOperationKinds.Create or PhPhonemeSetBoundaryMarkersOperationKinds.Create or PhTerminalUnitCodesOperationKinds.Create));
        return created.EntityId!.Value;
    }

    internal static CanonicalId Compose(LcmCache cache, List<OperationEnvelope> all, Func<IReadOnlyList<OperationEnvelope>> build)
    {
        var operations = build();
        Execute(cache, operations);
        all.AddRange(operations);
        var created = operations.First(o => o.EntityId is not null && o.Kind is not
            (PhPhonDataPhonemeSetsOperationKinds.Create or PhPhonemeSetBoundaryMarkersOperationKinds.Create or PhTerminalUnitCodesOperationKinds.Create));
        return created.EntityId!.Value;
    }

    internal static void Execute(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        if (operations.Count > 0)
        {
            var proposal = new Proposal(operations.Select(operation => operation.Kind.Split('/')[0])
                .Distinct().ToDictionary(group => group, _ => "1.0"), CanonicalId.Mint(), null, operations);
            _ = ScratchDryRun.Of(cache, proposal);
        }
        ExecuteHandlers(cache, operations);
    }

    internal static void ExecuteHandlers(LcmCache cache, IReadOnlyList<OperationEnvelope> operations) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var operation in operations)
                OperationHandlerRegistry.Resolve(operation.Kind, "sound-system fixture").ApplyAndCaptureEffect(cache, operation, []);
        });

    private static Proposal Proposal(IReadOnlyList<OperationEnvelope> operations) =>
        new(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, operations);
}
