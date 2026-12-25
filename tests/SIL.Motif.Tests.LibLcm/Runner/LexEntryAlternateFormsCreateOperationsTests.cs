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
/// <c>LexEntry.AlternateForms</c> creation (owning/seq) against a real project: the concrete allomorph
/// class follows the morph type, the authored identity is kept, and the ordered sequence needs placement
/// once it is occupied.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class LexEntryAlternateFormsCreateOperationsTests(
    PristineProjectFixture pristine,
    LexEntryAlternateFormsCreateOperationsTests.SharedAlternateFormsCache shared)
    : IClassFixture<LexEntryAlternateFormsCreateOperationsTests.SharedAlternateFormsCache>
{
    private readonly CanonicalId _category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);

    /// <summary>One initialized project cache reset between tests to skip per-test project opens.</summary>
    public sealed class SharedAlternateFormsCache : IDisposable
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
        private readonly HashSet<Guid> _initialResources;

        public SharedAlternateFormsCache(PristineProjectFixture pristine)
        {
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
                _initialResources = _cache.LangProject.LexDbOA.ResourcesOC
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

        // Post-order walk yields child categories before parents so deletion never orphans a parent first.
        private static IEnumerable<IPartOfSpeech> AllPartsOfSpeech(LcmCache cache)
        {
            static IEnumerable<IPartOfSpeech> Walk(IEnumerable<ICmPossibility> items)
            {
                foreach (var pos in items.OfType<IPartOfSpeech>())
                {
                    foreach (var child in Walk(pos.SubPossibilitiesOS))
                        yield return child;
                    yield return pos;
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
            var resources = _cache.LangProject.LexDbOA.ResourcesOC
                .Where(item => !_initialResources.Contains(item.Guid)).ToArray();

            if (rules.Length == 0 && environments.Length == 0 && contexts.Length == 0 &&
                naturalClasses.Length == 0 && prohibitions.Length == 0 && wordforms.Length == 0 &&
                entries.Length == 0 && slots.Length == 0 && classes.Length == 0 &&
                partsOfSpeech.Length == 0 && phonemes.Length == 0 && markers.Length == 0 &&
                msFeatures.Length == 0 && phFeatures.Length == 0 && resources.Length == 0)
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
                foreach (var item in resources)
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

    private static CanonicalId AddInflectionClassDirect(LcmCache cache, CanonicalId category, string name)
    {
        var ops = AuthorInflectionClassComposer.Build(cache, new(category, name, Anal(cache)));
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);
        return Created(Proposal(ops), PartOfSpeechInflectionClassesOperationKinds.Create);
    }

    private static OperationEnvelope Create(LcmCache cache, CanonicalId entry, Guid morphType, string text = "mw",
        CanonicalId? formId = null, Placement? placement = null, object? after = null) => new(CanonicalId.Mint(),
        LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms, entityId: formId ?? CanonicalId.Mint(),
        target: entry, placement: placement, after: JsonSerializer.SerializeToElement(
            after ?? new { morphType = CanonicalId.FromGuid(morphType).Value, ws = Vern(cache), text }));

    [Fact]
    public void AffixMorphType_CreatesAnAffixAllomorphWithTheAuthoredIdentityAndSurvivesReload()
    {
        // Use a fresh cache because this test saves and reopens the project file on disk.
        using var cache = pristine.NewScratch();
        var (entry, _, lexemeForm) = AddPrefixDirect(cache, "m", _category);
        var create = Create(cache, entry, MoMorphTypeTags.kguidMorphPrefix);
        var proposal = Proposal([create]);

        var dryRun = ScratchDryRun.Of(cache, proposal);

        var effect = Assert.Single(dryRun.ExpectedEffects);
        Assert.Equal(SnapshotFields.LexEntryAlternateForms, effect.Field);
        Assert.Empty(effect.Before);
        Assert.Equal(create.EntityId!.Value.Value, Assert.Single(effect.After).Value);
        ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "alternate-form-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        var form = Assert.IsAssignableFrom<IMoAffixAllomorph>(Assert.Single(Get<ILexEntry>(cache, entry).AlternateFormsOS));
        Assert.Equal(create.EntityId.Value.ToGuid(), form.Guid);
        Assert.Equal("mw", form.Form.get_String(cache.DefaultVernWs).Text);
        Assert.Equal(MoMorphTypeTags.kguidMorphPrefix, form.MorphTypeRA!.Guid);
        Assert.Equal(lexemeForm.ToGuid(), Get<ILexEntry>(cache, entry).LexemeFormOA!.Guid);
        new FwDataProjectLoader().SavePrivate(cache);
        using var reopened = new FwDataProjectLoader().LoadScratchCopy(cache.ProjectId.Path);
        var reloaded = Assert.IsAssignableFrom<IMoAffixAllomorph>(
            Assert.Single(Get<ILexEntry>(reopened, entry).AlternateFormsOS));
        Assert.Equal(form.Guid, reloaded.Guid);
        Assert.Equal("mw", reloaded.Form.get_String(reopened.DefaultVernWs).Text);
        Assert.Equal(create.EntityId.Value.Value, Assert.Single(LexEntryAlternateFormsSnapshotter
            .Snapshot(reopened, Get<ILexEntry>(reopened, entry)).AlternativesFields[SnapshotFields.LexEntryAlternateForms]).Value);
    }

    [Fact]
    public void StemMorphType_CreatesAStemAllomorph()
    {
        var cache = shared.AcquireClean();
        var (entry, _, _) = AddStemDirect(cache, "tu", _category);

        SoundSystemComposerTests.ExecuteHandlers(cache, [Create(cache, entry, MoMorphTypeTags.kguidMorphStem, "tw")]);

        Assert.IsAssignableFrom<IMoStemAllomorph>(Assert.Single(Get<ILexEntry>(cache, entry).AlternateFormsOS));
    }

    [Fact]
    public void ANonemptySequence_RequiresPlacementAndInsertsByIdentity()
    {
        var cache = shared.AcquireClean();
        var (entry, _, _) = AddPrefixDirect(cache, "m", _category);
        var first = Create(cache, entry, MoMorphTypeTags.kguidMorphPrefix, "mw");
        SoundSystemComposerTests.ExecuteHandlers(cache, [first]);
        var firstId = first.EntityId!.Value;

        var missing = Assert.Throws<InvalidOperationException>(() =>
            ScratchDryRun.Of(cache, Proposal([Create(cache, entry, MoMorphTypeTags.kguidMorphPrefix, "mu")])));
        Assert.Contains("requires an identity-relative placement", missing.Message, StringComparison.Ordinal);
        var stale = Assert.Throws<InvalidOperationException>(() => SoundSystemComposerTests.ExecuteHandlers(cache,
            [Create(cache, entry, MoMorphTypeTags.kguidMorphPrefix, "mu", placement: new Placement(CanonicalId.Mint(), null))]));
        Assert.Contains("placement neighbours", stale.Message, StringComparison.Ordinal);

        var before = Create(cache, entry, MoMorphTypeTags.kguidMorphPrefix, "mu", placement: new Placement(null, firstId));
        var after = Create(cache, entry, MoMorphTypeTags.kguidMorphPrefix, "mi", placement: new Placement(firstId, null));
        SoundSystemComposerTests.ExecuteHandlers(cache, [before]);
        SoundSystemComposerTests.ExecuteHandlers(cache, [after]);

        Assert.Equal([before.EntityId!.Value.ToGuid(), firstId.ToGuid(), after.EntityId!.Value.ToGuid()],
            Get<ILexEntry>(cache, entry).AlternateFormsOS.Select(form => form.Guid));
    }

    [Fact]
    public void AnEmptySequence_RefusesAPlacement()
    {
        var cache = shared.AcquireClean();
        var (entry, _, _) = AddPrefixDirect(cache, "m", _category);

        Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache, Proposal([Create(cache, entry,
            MoMorphTypeTags.kguidMorphPrefix, placement: new Placement(CanonicalId.Mint(), null))])));
    }

    [Fact]
    public void Create_RejectsAnOpenPayloadAMissingPropertyAndAnUnknownMorphType()
    {
        var cache = shared.AcquireClean();
        var (entry, _, _) = AddPrefixDirect(cache, "m", _category);
        var morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphPrefix).Value;

        Assert.ThrowsAny<Exception>(() => SoundSystemComposerTests.ExecuteHandlers(cache, [Create(cache, entry, MoMorphTypeTags.kguidMorphPrefix,
            after: new { morphType, ws = Vern(cache), text = "mw", isAbstract = true })]));
        Assert.ThrowsAny<Exception>(() => SoundSystemComposerTests.ExecuteHandlers(cache, [Create(cache, entry, MoMorphTypeTags.kguidMorphPrefix,
            after: new { morphType, ws = Vern(cache) })]));
        Assert.ThrowsAny<Exception>(() => SoundSystemComposerTests.ExecuteHandlers(cache, [Create(cache, entry, MoMorphTypeTags.kguidMorphPrefix,
            after: new { morphType = CanonicalId.Mint().Value, ws = Vern(cache), text = "mw" })]));
        // Keep real dry-run isolation here because the writing-system check throws after inserting the form.
        Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(cache, Proposal([Create(cache, entry, MoMorphTypeTags.kguidMorphPrefix,
            after: new { morphType, ws = "zz-notaws", text = "mw" })])));
        Assert.Empty(Get<ILexEntry>(cache, entry).AlternateFormsOS);
    }

    [Fact]
    public void Create_OnANonEntry_NamesTheTypeMismatch()
    {
        var cache = shared.AcquireClean();
        var (_, msa, _) = AddPrefixDirect(cache, "m", _category);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ScratchDryRun.Of(cache, Proposal([Create(cache, msa, MoMorphTypeTags.kguidMorphPrefix)])));

        Assert.Contains("not a LexEntry", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_RefusesTheZeroIdentityReuseAWrongTypeCollisionAndStorageOverrides()
    {
        var cache = shared.AcquireClean();
        var (entry, msa, lexemeForm) = AddPrefixDirect(cache, "m", _category);

        var zero = Assert.Throws<InvalidOperationException>(() => SoundSystemComposerTests.ExecuteHandlers(cache, [Create(cache, entry,
            MoMorphTypeTags.kguidMorphPrefix, formId: CanonicalId.FromGuid(Guid.Empty))]));
        var reuse = Assert.Throws<InvalidOperationException>(() => SoundSystemComposerTests.ExecuteHandlers(cache, [Create(cache, entry,
            MoMorphTypeTags.kguidMorphPrefix, formId: lexemeForm)]));
        var conflict = Assert.Throws<InvalidOperationException>(() => SoundSystemComposerTests.ExecuteHandlers(cache, [Create(cache, entry,
            MoMorphTypeTags.kguidMorphPrefix, formId: msa)]));
        var overridden = new OperationEnvelope(CanonicalId.Mint(),
            LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms, entityId: CanonicalId.Mint(), target: entry,
            storageIdOverride: CanonicalId.Mint(), after: JsonSerializer.SerializeToElement(new
                { morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphPrefix).Value, ws = Vern(cache), text = "mw" }));
        Assert.Throws<InvalidOperationException>(() => SoundSystemComposerTests.ExecuteHandlers(cache, [overridden]));

        Assert.Contains("zero identity", zero.Message, StringComparison.Ordinal);
        Assert.Contains("overwrite/reuse", reuse.Message, StringComparison.Ordinal);
        Assert.Contains("semantic conflict", conflict.Message, StringComparison.Ordinal);
        Assert.Empty(Get<ILexEntry>(cache, entry).AlternateFormsOS);
    }

    [Fact]
    public void TwoCreatesOfOneMember_AddressOneSlot()
    {
        var entry = CanonicalId.Mint();
        var member = CanonicalId.Mint();
        static OperationEnvelope CreatePure(CanonicalId target, Guid morphType, string text = "mw", CanonicalId? formId = null) =>
            new(CanonicalId.Mint(), LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms,
                entityId: formId ?? CanonicalId.Mint(), target: target,
                after: JsonSerializer.SerializeToElement(new
                    { morphType = CanonicalId.FromGuid(morphType).Value, ws = "en", text }));

        Assert.NotNull(ProposalOperationSlotValidator.FindConflict([
            CreatePure(entry, MoMorphTypeTags.kguidMorphPrefix, formId: member),
            CreatePure(entry, MoMorphTypeTags.kguidMorphPrefix, formId: member)]));
        Assert.Null(ProposalOperationSlotValidator.FindConflict([
            CreatePure(entry, MoMorphTypeTags.kguidMorphPrefix), CreatePure(entry, MoMorphTypeTags.kguidMorphPrefix, "mi")]));
    }

    [Fact]
    public void FailureAfterTheCreate_RemovesTheFormAndRestoresTheDigest()
    {
        // Use a fresh cache because this test injects an apply failure and verifies rollback.
        using var cache = pristine.NewScratch();
        var (entry, _, _) = AddPrefixDirect(cache, "m", _category);
        var create = Create(cache, entry, MoMorphTypeTags.kguidMorphPrefix);
        var proposal = Proposal([create]);
        var dryRun = ScratchDryRun.Of(cache, proposal);
        var digest = BaselineSemanticDigest.Compute(cache);

        Assert.Throws<InvalidOperationException>(() => ProposalApplier.Apply(cache, proposal, dryRun.Anchor,
            "alternate-form-tests", string.Empty, SIL.Motif.Contract.Requests.ApplyModes.Person,
            afterOperation: (_, _) => throw new InvalidOperationException("injected after the create")));

        Assert.Empty(Get<ILexEntry>(cache, entry).AlternateFormsOS);
        Assert.False(Exists(cache, create.EntityId!.Value));
        Assert.Equal(digest, BaselineSemanticDigest.Compute(cache));
    }

    [Fact]
    public void AnAppliedAlternateForm_ChangesTheSemanticDigest()
    {
        var cache = shared.AcquireClean();
        var (entry, _, _) = AddPrefixDirect(cache, "m", _category);
        var digest = BaselineSemanticDigest.Compute(cache);

        SoundSystemComposerTests.ExecuteHandlers(cache, [Create(cache, entry, MoMorphTypeTags.kguidMorphPrefix)]);

        Assert.NotEqual(digest, BaselineSemanticDigest.Compute(cache));
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RawCreateRefusesAMorphTypeOfTheOtherEntryKind(bool stemEntry)
    {
        var cache = shared.AcquireClean();
        var entry = stemEntry ? AddStemDirect(cache, "tu", _category).Entry
            : AddPrefixDirect(cache, "m", _category).Entry;
        var morphType = stemEntry ? MoMorphTypeTags.kguidMorphPrefix : MoMorphTypeTags.kguidMorphStem;
        Assert.Throws<InvalidOperationException>(() => SoundSystemComposerTests.ExecuteHandlers(cache, [Create(cache, entry, morphType)]));
        Assert.Empty(Get<ILexEntry>(cache, entry).AlternateFormsOS);
    }

    [Fact]
    public void RawClassLinkRefusesAForeignCategory()
    {
        var cache = shared.AcquireClean();
        var (entry, _, _) = AddPrefixDirect(cache, "m", _category);
        var category = AddCategory(cache, "foreign");
        var cls = AddInflectionClassDirect(cache, category, "foreign class");
        var create = Create(cache, entry, MoMorphTypeTags.kguidMorphPrefix);
        var link = new OperationEnvelope(CanonicalId.Mint(), MoAffixFormInflectionClassesOperationKinds.AddRefInflectionClasses,
            target: create.EntityId, after: JsonSerializer.SerializeToElement(new { member = cls.Value }),
            dependsOn: [new OperationDependency(create.OperationId)]);
        Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache, Proposal([create, link])));
        Assert.Empty(Get<ILexEntry>(cache, entry).AlternateFormsOS);
    }

    [Fact]
    public void RawAlternateCreateAcceptsAnEntryWithAProcessAlternate()
    {
        var cache = shared.AcquireClean();
        var (entry, _, _) = AddPrefixDirect(cache, "m", _category);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            Get<ILexEntry>(cache, entry).AlternateFormsOS.Add(
                cache.ServiceLocator.GetInstance<IMoAffixProcessFactory>().Create()));
        Assert.Null(Record.Exception(() => ScratchDryRun.Of(cache,
            Proposal([Create(cache, entry, MoMorphTypeTags.kguidMorphPrefix,
                placement: new Placement(Id(Get<ILexEntry>(cache, entry).AlternateFormsOS[0]), null))]))));
    }

}
