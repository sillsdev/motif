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
using static SIL.Motif.Tests.Composers.InflFeatsTestSupport;

namespace SIL.Motif.Tests.Runner;

/// <summary>
/// <c>MoDerivAffMsa.FromMsFeatures</c> and <c>ToMsFeatures</c> (owning/atomic) against a real project: each is created
/// empty into an empty slot and never replaces an occupant.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class MoDerivAffMsaMsFeaturesOperationsTests(
    PristineProjectFixture pristine,
    MoDerivAffMsaMsFeaturesOperationsTests.SharedDerivFeaturesCache shared)
    : IClassFixture<MoDerivAffMsaMsFeaturesOperationsTests.SharedDerivFeaturesCache>
{
    private readonly CanonicalId _category = shared.Category;

    /// <summary>One initialized project cache reset between tests so setup and refusals skip reopening.</summary>
    public sealed class SharedDerivFeaturesCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly HashSet<Guid> _initialEntries;
        private readonly HashSet<Guid> _initialPartsOfSpeech;
        private readonly HashSet<Guid> _initialSlots;
        private readonly HashSet<Guid> _initialInflectionClasses;
        private readonly bool _initialMsFeatureSystemWasNull;
        private readonly HashSet<Guid> _initialMsFeatures;
        private readonly bool _initialPhFeatureSystemWasNull;
        private readonly HashSet<Guid> _initialPhFeatures;
        private readonly HashSet<Guid> _initialResources;

        internal CanonicalId Category { get; }

        public SharedDerivFeaturesCache(PristineProjectFixture pristine)
        {
            Category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
            _cache = pristine.NewScratch();
            try
            {
                var allPos = AllPartsOfSpeech(_cache).ToArray();
                _initialEntries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                    .Select(item => item.Guid).ToHashSet();
                _initialPartsOfSpeech = allPos.Select(item => item.Guid).ToHashSet();
                _initialSlots = allPos.SelectMany(pos => pos.AffixSlotsOC).Select(item => item.Guid).ToHashSet();
                _initialInflectionClasses = allPos.SelectMany(pos => pos.InflectionClassesOC)
                    .Select(item => item.Guid).ToHashSet();
                var msSystem = _cache.LangProject.MsFeatureSystemOA;
                _initialMsFeatureSystemWasNull = msSystem is null;
                _initialMsFeatures = msSystem?.FeaturesOC.Select(item => item.Guid).ToHashSet() ?? [];
                var phSystem = _cache.LangProject.PhFeatureSystemOA;
                _initialPhFeatureSystemWasNull = phSystem is null;
                _initialPhFeatures = phSystem?.FeaturesOC.Select(item => item.Guid).ToHashSet() ?? [];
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
            var allPos = AllPartsOfSpeech(_cache).ToArray();
            var entries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                .Where(item => !_initialEntries.Contains(item.Guid)).ToArray();
            var slots = allPos.SelectMany(pos => pos.AffixSlotsOC)
                .Where(item => !_initialSlots.Contains(item.Guid)).ToArray();
            var classes = allPos.SelectMany(pos => pos.InflectionClassesOC)
                .Where(item => !_initialInflectionClasses.Contains(item.Guid)).ToArray();
            var partsOfSpeech = allPos.Where(item => !_initialPartsOfSpeech.Contains(item.Guid)).ToArray();
            var msSystem = _cache.LangProject.MsFeatureSystemOA;
            var msFeatures = msSystem?.FeaturesOC
                .Where(item => !_initialMsFeatures.Contains(item.Guid)).ToArray() ?? [];
            var dropMsSystem = _initialMsFeatureSystemWasNull && msSystem is not null;
            var phSystem = _cache.LangProject.PhFeatureSystemOA;
            var phFeatures = phSystem?.FeaturesOC
                .Where(item => !_initialPhFeatures.Contains(item.Guid)).ToArray() ?? [];
            var dropPhSystem = _initialPhFeatureSystemWasNull && phSystem is not null;
            var resources = _cache.LangProject.LexDbOA.ResourcesOC
                .Where(item => !_initialResources.Contains(item.Guid)).ToArray();

            if (entries.Length == 0 && slots.Length == 0 && classes.Length == 0 &&
                partsOfSpeech.Length == 0 && msFeatures.Length == 0 && !dropMsSystem &&
                phFeatures.Length == 0 && !dropPhSystem && resources.Length == 0)
                return;

            NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            {
                foreach (var item in entries)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in slots)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in classes)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in partsOfSpeech)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in msFeatures)
                    if (item.IsValidObject) item.Delete();
                if (dropMsSystem && _cache.LangProject.MsFeatureSystemOA is { IsValidObject: true })
                    _cache.LangProject.MsFeatureSystemOA = null;
                foreach (var item in phFeatures)
                    if (item.IsValidObject) item.Delete();
                if (dropPhSystem && _cache.LangProject.PhFeatureSystemOA is { IsValidObject: true })
                    _cache.LangProject.PhFeatureSystemOA = null;
                foreach (var item in resources)
                    if (item.IsValidObject) item.Delete();
            });
        }

        public void Dispose()
        {
            if (!_cache.IsDisposed) _cache.Dispose();
        }
    }

    public static TheoryData<string> Kinds() => new()
    {
        MoDerivAffMsaMsFeaturesOperationKinds.CreateFromMsFeatures,
        MoDerivAffMsaMsFeaturesOperationKinds.CreateToMsFeatures,
    };

    private static string FieldOf(string kind) => kind == MoDerivAffMsaMsFeaturesOperationKinds.CreateToMsFeatures
        ? SnapshotFields.MoDerivAffMsaToMsFeatures : SnapshotFields.MoDerivAffMsaFromMsFeatures;

    private static IFsFeatStruc? Slot(IMoDerivAffMsa msa, string kind) =>
        kind == MoDerivAffMsaMsFeaturesOperationKinds.CreateToMsFeatures ? msa.ToMsFeaturesOA : msa.FromMsFeaturesOA;

    private static Proposal ApplyDirect(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var proposal = Proposal(operations);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var operation in operations)
                OperationHandlerRegistry.Resolve(operation.Kind, "deriv-features-tests")
                    .ApplyAndCaptureEffect(cache, operation, []);
        });
        return proposal;
    }

    private CanonicalId Derivational(LcmCache cache) => Created(ApplyDirect(cache, AuthorLexicalEntryComposer.Build(cache,
        new AuthorLexicalEntryIntent("pa", Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), "pa", Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, _category, _category)))),
        LexEntryMorphoSyntaxAnalysesOperationKinds.Create);

    private static (CanonicalId Entry, CanonicalId Msa, CanonicalId Form) AddStemDirect(
        LcmCache cache, string form, CanonicalId category)
    {
        var proposal = ApplyDirect(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphStem), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, category))));
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create),
            Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm));
    }

    private static (CanonicalId Entry, CanonicalId Msa, CanonicalId Form) AddInflectionalPrefixDirect(
        LcmCache cache, string form, CanonicalId category)
    {
        var proposal = ApplyDirect(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, category))));
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create),
            Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm));
    }

    private static (CanonicalId Feature, CanonicalId[] Values) AddFeatureDirect(
        LcmCache cache, string name, params string[] values)
    {
        var operations = AuthorInflectionFeatureComposer.Build(cache,
            new(name, Anal(cache), values.Select(value => new InflectionFeatureOption(value)).ToArray()));
        ApplyDirect(cache, operations);
        return (operations.Single(operation => operation.Kind == FsFeatureSystemFeaturesOperationKinds.Create).EntityId!.Value,
            operations.Where(operation => operation.Kind == FsClosedFeatureValuesOperationKinds.Create)
                .Select(operation => operation.EntityId!.Value).ToArray());
    }

    private static OperationEnvelope Create(string kind, CanonicalId msa, CanonicalId? featStruc = null, object? after = null) => new(
        CanonicalId.Mint(), kind, entityId: featStruc ?? CanonicalId.Mint(), target: msa,
        after: JsonSerializer.SerializeToElement(after ?? new { }));

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Create_IntoAnEmptySlot_KeepsTheAuthoredIdentityThroughDryRunApplyAndReload(string kind)
    {
        using var cache = pristine.NewScratch();
        var msa = Derivational(cache);
        var digestBefore = BaselineSemanticDigest.Compute(cache);
        var create = Create(kind, msa);
        var proposal = Proposal([create]);

        var dryRun = ScratchDryRun.Of(cache, proposal);

        var effect = Assert.Single(dryRun.ExpectedEffects, item => item.Field != "dryRunWarning");
        Assert.Equal(FieldOf(kind), effect.Field);
        Assert.Empty(effect.Before);
        Assert.Equal(create.EntityId!.Value.Value, Assert.Single(effect.After).Value);
        Assert.Null(Slot(Get<IMoDerivAffMsa>(cache, msa), kind));

        ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "deriv-features-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        Assert.Equal(create.EntityId.Value.ToGuid(), Slot(Get<IMoDerivAffMsa>(cache, msa), kind)!.Guid);
        new FwDataProjectLoader().SavePrivate(cache);
        using var reopened = new FwDataProjectLoader().LoadScratchCopy(cache.ProjectId.Path);
        var reloaded = Get<IMoDerivAffMsa>(reopened, msa);
        Assert.Equal(create.EntityId.Value.ToGuid(), Slot(reloaded, kind)!.Guid);
        var snapshot = MoDerivAffMsaMsFeaturesSnapshotter.Snapshot(reopened, reloaded);
        Assert.Equal(create.EntityId.Value.Value, Assert.Single(snapshot.AlternativesFields[FieldOf(kind)]).Value);
        Assert.NotEqual(digestBefore, BaselineSemanticDigest.Compute(reopened));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Create_IntoAnOccupiedSlot_IsRefusedAndTheIncumbentSurvives(string kind)
    {
        var cache = shared.AcquireClean();
        var msa = Derivational(cache);
        var first = Create(kind, msa);
        ApplyDirect(cache, [first]);

        var exception = Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache, Proposal([Create(kind, msa)])));

        Assert.Contains("occupied", exception.Message, StringComparison.Ordinal);
        Assert.Equal(first.EntityId!.Value.ToGuid(), Slot(Get<IMoDerivAffMsa>(cache, msa), kind)!.Guid);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void FromAndToAreIndependentSlots(string kind)
    {
        var cache = shared.AcquireClean();
        var msa = Derivational(cache);
        ApplyDirect(cache, [Create(kind, msa)]);
        var other = kind == MoDerivAffMsaMsFeaturesOperationKinds.CreateToMsFeatures
            ? MoDerivAffMsaMsFeaturesOperationKinds.CreateFromMsFeatures : MoDerivAffMsaMsFeaturesOperationKinds.CreateToMsFeatures;
        Assert.Null(Slot(Get<IMoDerivAffMsa>(cache, msa), other));
        ApplyDirect(cache, [Create(other, msa)]);
        Assert.NotNull(Slot(Get<IMoDerivAffMsa>(cache, msa), other));
        Assert.NotNull(Slot(Get<IMoDerivAffMsa>(cache, msa), kind));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Create_RejectsAnyPayloadProperty(string kind)
    {
        var cache = shared.AcquireClean();
        var msa = Derivational(cache);
        Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(cache, Proposal([Create(kind, msa, after: new { type = "x" })])));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Create_OnAStemOrInflectionalMsa_NamesTheTypeMismatch(string kind)
    {
        var cache = shared.AcquireClean();
        var (_, stemMsa, _) = AddStemDirect(cache, "tu", _category);
        var (_, inflMsa, _) = AddInflectionalPrefixDirect(cache, "m", _category);

        foreach (var wrong in new[] { stemMsa, inflMsa })
        {
            var exception = Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache, Proposal([Create(kind, wrong)])));
            Assert.Contains("not a MoDerivAffMsa", exception.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Create_RefusesTheZeroIdentityReuseAndAWrongTypeCollision(string kind)
    {
        var cache = shared.AcquireClean();
        var msa = Derivational(cache);
        var other = Created(ApplyDirect(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent("qa",
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), "qa", Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, _category, _category)))),
            LexEntryMorphoSyntaxAnalysesOperationKinds.Create);
        var existing = Create(kind, other);
        ApplyDirect(cache, [existing]);

        var zero = Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache,
            Proposal([Create(kind, msa, CanonicalId.FromGuid(Guid.Empty))])));
        var reuse = Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache,
            Proposal([Create(kind, msa, existing.EntityId)])));
        var conflict = Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache,
            Proposal([Create(kind, msa, other)])));

        Assert.Contains("zero identity", zero.Message, StringComparison.Ordinal);
        Assert.Contains("overwrite/reuse", reuse.Message, StringComparison.Ordinal);
        Assert.Contains("semantic conflict", conflict.Message, StringComparison.Ordinal);
        Assert.Null(Slot(Get<IMoDerivAffMsa>(cache, msa), kind));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Create_RefusesStorageOverridesAndPlacement(string kind)
    {
        var cache = shared.AcquireClean();
        var msa = Derivational(cache);
        var overridden = new OperationEnvelope(CanonicalId.Mint(), kind, entityId: CanonicalId.Mint(), target: msa,
            after: JsonSerializer.SerializeToElement(new { }), storageIdOverride: CanonicalId.Mint());
        var placed = new OperationEnvelope(CanonicalId.Mint(), kind, entityId: CanonicalId.Mint(), target: msa,
            after: JsonSerializer.SerializeToElement(new { }), placement: new Placement(CanonicalId.Mint(), null));

        Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache, Proposal([overridden])));
        Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache, Proposal([placed])));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Create_TwiceInOneProposal_AddressesOneSlot(string kind)
    {
        var msa = CanonicalId.Mint();

        Assert.NotNull(ProposalOperationSlotValidator.FindConflict([Create(kind, msa), Create(kind, msa)]));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Create_ConflictsWhenTheSlotIsFilledBetweenDryRunAndApply(string kind)
    {
        using var cache = pristine.NewScratch();
        var msa = Derivational(cache);
        var proposal = Proposal([Create(kind, msa)]);
        var dryRun = ScratchDryRun.Of(cache, proposal);
        ApplyDirect(cache, [Create(kind, msa)]);

        Assert.ThrowsAny<Exception>(() => ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "deriv-features-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person));
        Assert.Equal(1, cache.ServiceLocator.GetInstance<IFsFeatStrucRepository>().AllInstances()
            .Count(structure => structure.Owner?.Guid == msa.ToGuid()));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void FailureAfterTheCreate_LeavesTheProjectAsItWas(string kind)
    {
        using var cache = pristine.NewScratch();
        var msa = Derivational(cache);
        var create = Create(kind, msa);
        var proposal = Proposal([create]);
        var dryRun = ScratchDryRun.Of(cache, proposal);
        var digest = BaselineSemanticDigest.Compute(cache);

        Assert.Throws<InvalidOperationException>(() => ProposalApplier.Apply(cache, proposal, dryRun.Anchor,
            "deriv-features-tests", string.Empty, SIL.Motif.Contract.Requests.ApplyModes.Person,
            afterOperation: (_, _) => throw new InvalidOperationException("injected after the create")));

        Assert.Null(Slot(Get<IMoDerivAffMsa>(cache, msa), kind));
        Assert.False(Exists(cache, create.EntityId!.Value));
        Assert.Equal(digest, BaselineSemanticDigest.Compute(cache));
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
        var msa = Derivational(cache);
        var operation = new OperationEnvelope(CanonicalId.Mint(), MoDerivAffMsaMsFeaturesOperationKinds.CreateToMsFeatures,
            target: scenario == "missing-target" ? null : scenario == "missing-object" ? CanonicalId.Mint() : msa,
            entityId: scenario == "missing-entity" ? null : CanonicalId.Mint(),
            after: scenario == "missing-after" ? null : JsonSerializer.SerializeToElement(scenario == "scalar-after" ? (object)42 : new { }));
        Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(cache, Proposal([operation])));
        Assert.Null(Get<IMoDerivAffMsa>(cache, msa).ToMsFeaturesOA);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ASelectionOfAFeatureOutsideTheMorphosyntacticSystemIsRefused(string kind)
    {
        var cache = shared.AcquireClean();
        var msa = Derivational(cache);
        var (feature, values) = AddFeatureDirect(cache, "case", "nominative");
        var structure = Create(kind, msa);
        ApplyDirect(cache, [structure]);
        MoveToPhonologicalSystem(cache, feature);

        var selection = Selection(structure.EntityId!.Value, feature, values[0]);
        Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(cache, Proposal(selection)));
    }

    private static void MoveToPhonologicalSystem(LcmCache cache, CanonicalId feature)
    {
        // Move the feature to the phonological system so it is outside the morphosyntactic one.
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.PhFeatureSystemOA ??= cache.ServiceLocator.GetInstance<IFsFeatureSystemFactory>().Create();
            cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(Get<IFsClosedFeature>(cache, feature));
        });
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void TwoSpecificationsOfOneFeatureAreRefused(string kind)
    {
        var cache = shared.AcquireClean();
        var msa = Derivational(cache);
        var (feature, values) = AddFeatureDirect(cache, "case", "nominative");
        var structure = Create(kind, msa);
        ApplyDirect(cache, [structure]);
        ApplyDirect(cache, Selection(structure.EntityId!.Value, feature, values[0]));

        Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(cache,
            Proposal(Selection(structure.EntityId!.Value, feature, values[0]))));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ADerivationalStructureAddsItsOwningLinkAndSpecificationsToMechanicalDiff(string kind)
    {
        var cache = shared.AcquireClean();
        var msa = Derivational(cache);
        var (feature, values) = AddFeatureDirect(cache, "case", "nominative");
        var before = InflectionSnapshots.Read(cache);
        var structure = Create(kind, msa);
        ApplyDirect(cache, [structure]);
        var created = InflectionSnapshots.Read(cache);
        var link = Assert.Single(SoundSystemSnapshots.Compare(before, created), effect => effect.Field == FieldOf(kind));
        Assert.Equal(msa, link.CanonicalId);
        Assert.Empty(link.Before);
        Assert.Equal(structure.EntityId!.Value.Value, link.After["ref"]);

        var selection = Selection(structure.EntityId!.Value, feature, values[0]);
        ApplyDirect(cache, selection);
        var effects = SoundSystemSnapshots.Compare(created, InflectionSnapshots.Read(cache));
        Assert.Contains(effects, effect => effect.Field == SnapshotFields.FsFeatStrucFeatureSpecs &&
            effect.After.Values.Contains(selection[0].EntityId!.Value.Value));
        Assert.Contains(effects, effect => effect.CanonicalId == selection[0].EntityId &&
            effect.Field == SnapshotFields.FsClosedValueValue && effect.After["ref"] == values[0].Value);
    }
}
