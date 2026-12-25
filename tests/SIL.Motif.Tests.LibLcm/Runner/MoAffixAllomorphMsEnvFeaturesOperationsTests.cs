using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Snapshotting;
using SIL.Motif.Tests.Composers;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Runner;

/// <summary>
/// <c>MoAffixAllomorph.MsEnvFeatures</c> (owning/atomic) against a real project: an allomorph's required
/// feature structure is created empty into an empty slot, and the slot is never replaced.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class MoAffixAllomorphMsEnvFeaturesOperationsTests(
    PristineProjectFixture pristine,
    MoAffixAllomorphMsEnvFeaturesOperationsTests.SharedMsEnvCache shared)
    : IClassFixture<MoAffixAllomorphMsEnvFeaturesOperationsTests.SharedMsEnvCache>
{
    private readonly CanonicalId _category = shared.Category;

    /// <summary>One project cache reset between tests to skip per-test setup copies.</summary>
    public sealed class SharedMsEnvCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly HashSet<Guid> _initialEntries;
        private readonly HashSet<Guid> _initialWordforms;
        private readonly HashSet<Guid> _initialProhibitions;
        private readonly HashSet<Guid> _initialPartsOfSpeech;
        private readonly HashSet<Guid> _initialSlots;
        private readonly HashSet<Guid> _initialInflectionClasses;
        private readonly HashSet<Guid> _initialNaturalClasses;
        private readonly HashSet<Guid> _initialEnvironments;
        private readonly HashSet<Guid> _initialRules;
        private readonly HashSet<Guid> _initialContexts;
        private readonly HashSet<Guid> _initialPhonemeSets;
        private readonly HashSet<Guid> _initialPhonemes;
        private readonly HashSet<Guid> _initialBoundaryMarkers;
        private readonly HashSet<Guid> _initialMsFeatures;
        private readonly HashSet<Guid> _initialPhFeatures;

        internal CanonicalId Category { get; }

        public SharedMsEnvCache(PristineProjectFixture pristine)
        {
            Category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
            _cache = pristine.NewScratch();
            try
            {
                var data = _cache.LangProject.PhonologicalDataOA;
                var allPos = AllPartsOfSpeech(_cache).ToArray();
                _initialEntries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                    .Select(item => item.Guid).ToHashSet();
                _initialWordforms = _cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                    .Select(item => item.Guid).ToHashSet();
                _initialProhibitions = _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC
                    .Select(item => item.Guid).ToHashSet();
                _initialPartsOfSpeech = allPos.Select(item => item.Guid).ToHashSet();
                _initialSlots = allPos.SelectMany(pos => pos.AffixSlotsOC).Select(item => item.Guid).ToHashSet();
                _initialInflectionClasses = allPos.SelectMany(pos => pos.InflectionClassesOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialNaturalClasses = data.NaturalClassesOS.Select(item => item.Guid).ToHashSet();
                _initialEnvironments = data.EnvironmentsOS.Select(item => item.Guid).ToHashSet();
                _initialRules = data.PhonRulesOS.Select(item => item.Guid).ToHashSet();
                _initialContexts = data.ContextsOS.Select(item => item.Guid).ToHashSet();
                _initialPhonemeSets = data.PhonemeSetsOS.Select(item => item.Guid).ToHashSet();
                _initialPhonemes = data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialBoundaryMarkers = data.PhonemeSetsOS.SelectMany(set => set.BoundaryMarkersOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialMsFeatures = _cache.LangProject.MsFeatureSystemOA.FeaturesOC
                    .Select(item => item.Guid).ToHashSet();
                _initialPhFeatures = _cache.LangProject.PhFeatureSystemOA.FeaturesOC
                    .Select(item => item.Guid).ToHashSet();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal LcmCache AcquireClean()
        {
            Reset();
            return _cache;
        }

        private static IEnumerable<IPartOfSpeech> AllPartsOfSpeech(LcmCache cache)
        {
            static IEnumerable<IPartOfSpeech> Walk(IEnumerable<ICmPossibility> items)
            {
                foreach (var pos in items.OfType<IPartOfSpeech>())
                {
                    yield return pos;
                    foreach (var child in Walk(pos.SubPossibilitiesOS))
                        yield return child;
                }
            }
            return Walk(cache.LangProject.PartsOfSpeechOA.PossibilitiesOS);
        }

        private void Reset()
        {
            var data = _cache.LangProject.PhonologicalDataOA;
            var allPos = AllPartsOfSpeech(_cache).ToArray();
            var rules = data.PhonRulesOS.Where(item => !_initialRules.Contains(item.Guid)).ToArray();
            var environments = data.EnvironmentsOS.Where(item => !_initialEnvironments.Contains(item.Guid)).ToArray();
            var contexts = data.ContextsOS.Where(item => !_initialContexts.Contains(item.Guid)).ToArray();
            var naturalClasses = data.NaturalClassesOS
                .Where(item => !_initialNaturalClasses.Contains(item.Guid)).ToArray();
            var prohibitions = _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC
                .Where(item => !_initialProhibitions.Contains(item.Guid)).ToArray();
            var wordforms = _cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Where(item => !_initialWordforms.Contains(item.Guid)).ToArray();
            var entries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                .Where(item => !_initialEntries.Contains(item.Guid)).ToArray();
            var slots = allPos.SelectMany(pos => pos.AffixSlotsOC)
                .Where(item => !_initialSlots.Contains(item.Guid)).ToArray();
            var classes = allPos.SelectMany(pos => pos.InflectionClassesOC)
                .Where(item => !_initialInflectionClasses.Contains(item.Guid)).ToArray();
            var partsOfSpeech = allPos.Where(item => !_initialPartsOfSpeech.Contains(item.Guid)).ToArray();
            var phonemes = data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)
                .Where(item => !_initialPhonemes.Contains(item.Guid)).ToArray();
            var markers = data.PhonemeSetsOS
                .SelectMany(set => set.BoundaryMarkersOC
                    .Where(marker => _initialPhonemeSets.Contains(set.Guid)
                        ? !_initialBoundaryMarkers.Contains(marker.Guid)
                        : marker.Guid != LangProjectTags.kguidPhRuleWordBdry &&
                          marker.Guid != LangProjectTags.kguidPhRuleMorphBdry))
                .ToArray();
            var msFeatures = _cache.LangProject.MsFeatureSystemOA.FeaturesOC
                .Where(item => !_initialMsFeatures.Contains(item.Guid)).ToArray();
            var phFeatures = _cache.LangProject.PhFeatureSystemOA.FeaturesOC
                .Where(item => !_initialPhFeatures.Contains(item.Guid)).ToArray();

            if (rules.Length == 0 && environments.Length == 0 && contexts.Length == 0 &&
                naturalClasses.Length == 0 && prohibitions.Length == 0 && wordforms.Length == 0 &&
                entries.Length == 0 && slots.Length == 0 && classes.Length == 0 &&
                partsOfSpeech.Length == 0 && phonemes.Length == 0 && markers.Length == 0 &&
                msFeatures.Length == 0 && phFeatures.Length == 0)
                return;

            // Keep newly created phoneme sets alive with standard boundary markers after clearing extras.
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
                foreach (var item in prohibitions)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in wordforms)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in entries)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in slots)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in classes)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in partsOfSpeech)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in phonemes)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in markers)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in msFeatures)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in phFeatures)
                    if (item.IsValidObject) item.Delete();
            });
        }

        public void Dispose()
        {
            if (!_cache.IsDisposed) _cache.Dispose();
        }
    }

    private static (CanonicalId Entry, CanonicalId Msa, CanonicalId Form) AddPrefixDirect(
        LcmCache cache, string form, CanonicalId category)
    {
        var ops = AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, category)));
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);
        var proposal = Proposal(ops);
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create),
            Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm));
    }

    private static (CanonicalId Entry, CanonicalId Msa, CanonicalId Form) AddStemDirect(
        LcmCache cache, string form, CanonicalId category)
    {
        var ops = AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphStem), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, category)));
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);
        var proposal = Proposal(ops);
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create),
            Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm));
    }

    private static (CanonicalId Feature, CanonicalId[] Values) AddFeatureDirect(
        LcmCache cache, string name, params string[] values)
    {
        var ops = AuthorInflectionFeatureComposer.Build(cache,
            new(name, Anal(cache), values.Select(value => new InflectionFeatureOption(value)).ToArray()));
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);
        return (ops.Single(op => op.Kind == FsFeatureSystemFeaturesOperationKinds.Create).EntityId!.Value,
            ops.Where(op => op.Kind == FsClosedFeatureValuesOperationKinds.Create)
                .Select(op => op.EntityId!.Value).ToArray());
    }

    private static OperationEnvelope Create(CanonicalId form, CanonicalId? featStruc = null, object? after = null) => new(
        CanonicalId.Mint(), MoAffixAllomorphMsEnvFeaturesOperationKinds.CreateMsEnvFeatures, entityId: featStruc ?? CanonicalId.Mint(),
        target: form, after: JsonSerializer.SerializeToElement(after ?? new { }));

    [Fact]
    public void Create_IntoAnEmptySlot_KeepsTheAuthoredIdentityThroughDryRunApplyAndReload()
    {
        using var cache = pristine.NewScratch();
        var (_, _, form) = AddPrefixDirect(cache, "m", _category);
        var digestBefore = BaselineSemanticDigest.Compute(cache);
        var create = Create(form);
        var proposal = Proposal([create]);

        var dryRun = ScratchDryRun.Of(cache, proposal);

        var effect = Assert.Single(dryRun.ExpectedEffects);
        Assert.Equal(SnapshotFields.MoAffixAllomorphMsEnvFeatures, effect.Field);
        Assert.Empty(effect.Before);
        Assert.Equal(create.EntityId!.Value.Value, Assert.Single(effect.After).Value);
        Assert.Null(Get<IMoAffixAllomorph>(cache, form).MsEnvFeaturesOA);

        ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "inflection-features-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        Assert.Equal(create.EntityId.Value.ToGuid(), Get<IMoAffixAllomorph>(cache, form).MsEnvFeaturesOA!.Guid);
        Assert.Empty(Get<IMoAffixAllomorph>(cache, form).MsEnvFeaturesOA!.FeatureSpecsOC);
        new FwDataProjectLoader().SavePrivate(cache);
        using var reopened = new FwDataProjectLoader().LoadScratchCopy(cache.ProjectId.Path);
        var reloaded = Get<IMoAffixAllomorph>(reopened, form);
        Assert.Equal(create.EntityId.Value.ToGuid(), reloaded.MsEnvFeaturesOA!.Guid);
        var snapshot = MoAffixAllomorphMsEnvFeaturesSnapshotter.Snapshot(reopened, reloaded);
        Assert.Equal(create.EntityId.Value.Value, Assert.Single(snapshot.AlternativesFields[SnapshotFields.MoAffixAllomorphMsEnvFeatures]).Value);
        Assert.NotEqual(digestBefore, BaselineSemanticDigest.Compute(reopened));
    }

    [Fact]
    public void Create_IntoAnOccupiedSlot_IsRefusedAndTheIncumbentSurvives()
    {
        var cache = shared.AcquireClean();
        var (_, _, form) = AddPrefixDirect(cache, "m", _category);
        var first = Create(form);
        SoundSystemComposerTests.ExecuteHandlers(cache, [first]);

        var exception = Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache, Proposal([Create(form)])));

        Assert.Contains("occupied", exception.Message, StringComparison.Ordinal);
        Assert.Equal(first.EntityId!.Value.ToGuid(), Get<IMoAffixAllomorph>(cache, form).MsEnvFeaturesOA!.Guid);
    }

    [Fact]
    public void Create_RejectsAnyPayloadProperty()
    {
        var cache = shared.AcquireClean();
        var (_, _, form) = AddPrefixDirect(cache, "m", _category);
        Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(cache, Proposal([Create(form, after: new { type = "x" })])));
    }

    [Fact]
    public void Create_OnAStemForm_NamesTheTypeMismatch()
    {
        var cache = shared.AcquireClean();
        var (_, _, stemMsa) = AddStemDirect(cache, "tu", _category);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ScratchDryRun.Of(cache, Proposal([Create(stemMsa)])));

        Assert.Contains("not a MoAffixAllomorph", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_RefusesTheZeroIdentityReuseAndAWrongTypeCollision()
    {
        var cache = shared.AcquireClean();
        var (entry, _, form) = AddPrefixDirect(cache, "m", _category);
        var (_, _, otherMsa) = AddPrefixDirect(cache, "n", _category);
        var existing = Create(otherMsa);
        SoundSystemComposerTests.ExecuteHandlers(cache, [existing]);

        var zero = Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache,
            Proposal([Create(form, CanonicalId.FromGuid(Guid.Empty))])));
        var reuse = Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache,
            Proposal([Create(form, existing.EntityId)])));
        var conflict = Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache,
            Proposal([Create(form, entry)])));

        Assert.Contains("zero identity", zero.Message, StringComparison.Ordinal);
        Assert.Contains("overwrite/reuse", reuse.Message, StringComparison.Ordinal);
        Assert.Contains("semantic conflict", conflict.Message, StringComparison.Ordinal);
        Assert.Null(Get<IMoAffixAllomorph>(cache, form).MsEnvFeaturesOA);
    }

    [Fact]
    public void Create_RefusesStorageOverrides()
    {
        var cache = shared.AcquireClean();
        var (_, _, form) = AddPrefixDirect(cache, "m", _category);
        var create = new OperationEnvelope(CanonicalId.Mint(), MoAffixAllomorphMsEnvFeaturesOperationKinds.CreateMsEnvFeatures,
            entityId: CanonicalId.Mint(), target: form, after: JsonSerializer.SerializeToElement(new { }),
            storageIdOverride: CanonicalId.Mint());

        Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache, Proposal([create])));
    }

    [Fact]
    public void Create_TwiceInOneProposal_AddressesOneSlot()
    {
        var form = CanonicalId.Mint();

        Assert.NotNull(ProposalOperationSlotValidator.FindConflict([Create(form), Create(form)]));
    }

    [Fact]
    public void FailureAfterTheCreate_LeavesTheProjectAsItWas()
    {
        using var cache = pristine.NewScratch();
        var (_, _, form) = AddPrefixDirect(cache, "m", _category);
        var create = Create(form);
        var proposal = Proposal([create]);
        var dryRun = ScratchDryRun.Of(cache, proposal);
        var digest = BaselineSemanticDigest.Compute(cache);

        Assert.Throws<InvalidOperationException>(() => ProposalApplier.Apply(cache, proposal, dryRun.Anchor,
            "inflection-features-tests", string.Empty, SIL.Motif.Contract.Requests.ApplyModes.Person,
            afterOperation: (_, _) => throw new InvalidOperationException("injected after the create")));

        Assert.Null(Get<IMoAffixAllomorph>(cache, form).MsEnvFeaturesOA);
        Assert.False(Exists(cache, create.EntityId!.Value));
        Assert.Equal(digest, BaselineSemanticDigest.Compute(cache));
    }
    [Fact]
    public void AtomicFeatureCreateRefusesPlacement()
    {
        var cache = shared.AcquireClean();
        var (_, _, form) = AddPrefixDirect(cache, "m", _category);
        var operation = new OperationEnvelope(CanonicalId.Mint(), MoAffixAllomorphMsEnvFeaturesOperationKinds.CreateMsEnvFeatures,
            entityId: CanonicalId.Mint(), target: form, after: JsonSerializer.SerializeToElement(new { }),
            placement: new Placement(CanonicalId.Mint(), null));
        Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache, Proposal([operation])));
    }

    [Fact]
    public void ClosedSpecificationCreateKeepsItsExactAuthoredIdentity()
    {
        using var cache = pristine.NewScratch();
        var (_, _, form) = AddPrefixDirect(cache, "m", _category);
        var structure = Create(form);
        SoundSystemComposerTests.ExecuteHandlers(cache, [structure]);
        var specId = CanonicalId.Mint("spec:");
        var createSpec = new OperationEnvelope(CanonicalId.Mint(), FsFeatStrucFeatureSpecsOperationKinds.CreateFeatureSpecs,
            entityId: specId, target: structure.EntityId, after: JsonSerializer.SerializeToElement(new { }));
        var proposal = Proposal([createSpec]);
        var dryRun = ScratchDryRun.Of(cache, proposal);
        Assert.Equal(CanonicalId.FromGuid(specId.ToGuid()).Value, Assert.Single(dryRun.ExpectedEffects).After["ref"]);
        ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "affix-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.Equal(specId.ToGuid(), Assert.Single(Get<IMoAffixAllomorph>(cache, form).MsEnvFeaturesOA!.FeatureSpecsOC).Guid);
    }

    [Theory]
    [InlineData("zero")]
    [InlineData("same")]
    [InlineData("wrong")]
    [InlineData("override")]
    [InlineData("placement")]
    public void ClosedSpecificationCreateRefusesUnsafeIdentityOrShape(string scenario)
    {
        var cache = shared.AcquireClean();
        var (entry, _, form) = AddPrefixDirect(cache, "m", _category);
        var structure = Create(form);
        SoundSystemComposerTests.ExecuteHandlers(cache, [structure]);
        var specId = CanonicalId.Mint();
        var createSpec = new OperationEnvelope(CanonicalId.Mint(), FsFeatStrucFeatureSpecsOperationKinds.CreateFeatureSpecs,
            entityId: specId, target: structure.EntityId, after: JsonSerializer.SerializeToElement(new { }));
        SoundSystemComposerTests.ExecuteHandlers(cache, [createSpec]);
        var entity = scenario switch { "zero" => CanonicalId.FromGuid(Guid.Empty), "same" => specId,
            "wrong" => entry, _ => CanonicalId.Mint() };
        var invalid = new OperationEnvelope(CanonicalId.Mint(), FsFeatStrucFeatureSpecsOperationKinds.CreateFeatureSpecs,
            entityId: entity, target: structure.EntityId, after: JsonSerializer.SerializeToElement(new { }),
            storageIdOverride: scenario == "override" ? CanonicalId.Mint() : null,
            placement: scenario == "placement" ? new Placement(specId, null) : null);
        Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache, Proposal([invalid])));
        Assert.Equal(specId.ToGuid(), Assert.Single(Get<IMoAffixAllomorph>(cache, form).MsEnvFeaturesOA!.FeatureSpecsOC).Guid);
    }

    [Fact]
    public void RawRequiredSelectionRefusesAValueOfAnotherFeature()
    {
        var cache = shared.AcquireClean();
        var (_, _, form) = AddPrefixDirect(cache, "m", _category);
        var (feature, _) = AddFeatureDirect(cache, "number", "one");
        var (_, values) = AddFeatureDirect(cache, "case", "nominative");
        var structure = Create(form);
        var specId = CanonicalId.Mint();
        var spec = new OperationEnvelope(CanonicalId.Mint(), FsFeatStrucFeatureSpecsOperationKinds.CreateFeatureSpecs,
            target: structure.EntityId, entityId: specId, after: JsonSerializer.SerializeToElement(new { }),
            dependsOn: [new OperationDependency(structure.OperationId)]);
        var setFeature = new OperationEnvelope(CanonicalId.Mint(), FsFeatureSpecificationFeatureOperationKinds.SetFeature,
            target: specId, after: JsonSerializer.SerializeToElement(new { @ref = feature.Value }),
            dependsOn: [new OperationDependency(spec.OperationId)]);
        var setValue = new OperationEnvelope(CanonicalId.Mint(), FsClosedValueValueOperationKinds.SetValue,
            target: specId, after: JsonSerializer.SerializeToElement(new { @ref = values[0].Value }),
            dependsOn: [new OperationDependency(spec.OperationId)]);
        Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache,
            Proposal([structure, spec, setFeature, setValue])));
        Assert.Null(Get<IMoAffixAllomorph>(cache, form).MsEnvFeaturesOA);
    }

    [Theory]
    [InlineData("missing-target")]
    [InlineData("missing-entity")]
    [InlineData("missing-after")]
    [InlineData("scalar-after")]
    [InlineData("missing-object")]
    public void CreateRefusesIncompleteOrMalformedEnvelopes(string scenario)
    {
        var cache = shared.AcquireClean();
        var (_, _, form) = AddPrefixDirect(cache, "m", _category);
        var operation = new OperationEnvelope(CanonicalId.Mint(), MoAffixAllomorphMsEnvFeaturesOperationKinds.CreateMsEnvFeatures,
            target: scenario == "missing-target" ? null : scenario == "missing-object" ? CanonicalId.Mint() : form,
            entityId: scenario == "missing-entity" ? null : CanonicalId.Mint(),
            after: scenario == "missing-after" ? null : JsonSerializer.SerializeToElement(scenario == "scalar-after" ? (object)42 : new { }));
        Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(cache, Proposal([operation])));
        Assert.Null(Get<IMoAffixAllomorph>(cache, form).MsEnvFeaturesOA);
    }

}
