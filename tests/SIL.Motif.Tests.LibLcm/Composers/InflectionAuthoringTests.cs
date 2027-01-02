using SIL.Motif.Contract.Commands;
using SIL.Motif.Runner.Execution;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Snapshotting;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(LcmCacheParallelCollections.Group0)]
public sealed class InflectionAuthoringTests(PristineProjectFixture pristine, InflectionAuthoringTests.SharedCache shared)
    : IClassFixture<InflectionAuthoringTests.SharedCache>
{
    /// <summary>One initialized project cache reset in memory before each test to avoid per-test copies.</summary>
    public sealed class SharedCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly IPartOfSpeech _category;
        private readonly IMoInflClass? _initialDefaultClass;
        private readonly HashSet<Guid> _initialPos;
        private readonly HashSet<Guid> _initialMsFeatures;
        private readonly HashSet<Guid> _initialPhFeatures;
        private readonly HashSet<Guid> _initialInflClasses;
        private readonly HashSet<Guid> _initialStemNames;
        private readonly HashSet<Guid> _initialResources;
        private bool _dirty;

        internal CanonicalId CategoryId { get; }

        public SharedCache(PristineProjectFixture pristine)
        {
            _cache = pristine.NewScratch();
            try
            {
                CategoryId = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
                _category = (IPartOfSpeech)_cache.ServiceLocator.GetInstance<ICmObjectRepository>()
                    .GetObject(pristine.Seed.PartOfSpeechId);
                _initialDefaultClass = _category.DefaultInflectionClassRA;
                _initialPos = _cache.LangProject.PartsOfSpeechOA.PossibilitiesOS
                    .Select(item => item.Guid).ToHashSet();
                _initialMsFeatures = _cache.LangProject.MsFeatureSystemOA.FeaturesOC
                    .Select(item => item.Guid).ToHashSet();
                _initialPhFeatures = _cache.LangProject.PhFeatureSystemOA.FeaturesOC
                    .Select(item => item.Guid).ToHashSet();
                _initialInflClasses = _category.InflectionClassesOC
                    .Select(item => item.Guid).ToHashSet();
                _initialStemNames = _category.StemNamesOC
                    .Select(item => item.Guid).ToHashSet();
                _initialResources = _cache.LangProject.LexDbOA.ResourcesOC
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
            if (_dirty) Reset();
            _dirty = true;
            return _cache;
        }

        private void Reset()
        {
            var extraPos = _cache.LangProject.PartsOfSpeechOA.PossibilitiesOS
                .Where(item => !_initialPos.Contains(item.Guid)).ToArray();
            var extraMsFeatures = _cache.LangProject.MsFeatureSystemOA.FeaturesOC
                .Where(item => !_initialMsFeatures.Contains(item.Guid)).ToArray();
            var extraPhFeatures = _cache.LangProject.PhFeatureSystemOA.FeaturesOC
                .Where(item => !_initialPhFeatures.Contains(item.Guid)).ToArray();
            var extraClasses = _category.InflectionClassesOC
                .Where(item => !_initialInflClasses.Contains(item.Guid)).ToArray();
            var extraStemNames = _category.StemNamesOC
                .Where(item => !_initialStemNames.Contains(item.Guid)).ToArray();
            var extraResources = _cache.LangProject.LexDbOA.ResourcesOC
                .Where(item => !_initialResources.Contains(item.Guid)).ToArray();

            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            {
                _category.DefaultInflectionClassRA = _initialDefaultClass;
                foreach (var item in extraStemNames) item.Delete();
                foreach (var item in extraClasses) item.Delete();
                foreach (var item in extraMsFeatures) item.Delete();
                foreach (var item in extraPhFeatures) item.Delete();
                foreach (var item in extraPos) item.Delete();
                foreach (var item in extraResources) item.Delete();
            });
        }

        public void Dispose()
        {
            if (!_cache.IsDisposed) _cache.Dispose();
        }
    }

    private LcmCache _cache = null!;
    private CanonicalId _category;
    private string Ws => _cache.WritingSystemFactory.GetStrFromWs(_cache.DefaultAnalWs);
    private ICmObjectRepository Objects => _cache.ServiceLocator.GetInstance<ICmObjectRepository>();

    private void UseCache()
    {
        _cache = shared.AcquireClean();
        _category = shared.CategoryId;
    }

    [Fact]
    public void ClosedFeatureValuesAndNormalizedNamesRoundTripWithExplicitDependencies()
    {
        UseCache();
        var before = _cache.LangProject.MsFeatureSystemOA.FeaturesOC.Count;
        var operations = AuthorInflectionFeatureComposer.Build(_cache,
            new("Numéro", Ws, [new("Singular", "sg"), new("Plural", "pl")], "num"));
        var featureId = Created(operations, FsFeatureSystemFeaturesOperationKinds.Create);
        Assert.Equal(before, _cache.LangProject.MsFeatureSystemOA.FeaturesOC.Count);
        var proposal = Proposal(operations.Reverse().ToArray());
        var dryRun = DryRunOf(_cache, proposal);
        Assert.Contains(dryRun.ExpectedEffects, effect => effect.Field == SnapshotFields.FsFeatureSystemFeatures);
        Assert.Contains(dryRun.ExpectedEffects, effect => effect.Field == SnapshotFields.FsClosedFeatureValues);
        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "inflection-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        var feature = Assert.IsAssignableFrom<IFsClosedFeature>(Objects.GetObject(featureId.ToGuid()));
        Assert.Equal(_cache.LangProject.MsFeatureSystemOA.Guid, feature.Owner?.Guid);
        Assert.Equal("num", feature.Abbreviation.get_String(_cache.DefaultAnalWs).Text);
        Assert.Equal(2, feature.ValuesOC.Count);
        Assert.Equal("Nume\u0301ro", FsFeatDefnAuthoringSnapshotter.Snapshot(_cache, feature)
            .AlternativesFields[SnapshotFields.FsFeatDefnName][Ws]);
        Assert.All(feature.ValuesOC, value => Assert.Equal(feature.Guid, value.Owner?.Guid));
        new FwDataProjectLoader().SavePrivate(_cache);
        using var reopened = new FwDataProjectLoader().LoadScratchCopy(_cache.ProjectId.Path);
        var stored = Assert.IsAssignableFrom<IFsClosedFeature>(reopened.ServiceLocator.GetInstance<ICmObjectRepository>()
            .GetObject(featureId.ToGuid()));
        Assert.Equal(["Plural", "Singular"], stored.ValuesOC.Select(value => value.Name.get_String(reopened.DefaultAnalWs).Text)
            .Order(StringComparer.Ordinal));
    }

    [Fact]
    public void InflectionClassesAndSubclassesRoundTripWithoutChangingTheDefault()
    {
        UseCache();
        var category = (IPartOfSpeech)Objects.GetObject(_category.ToGuid());
        var defaultId = category.DefaultInflectionClassRA?.Guid;
        var parent = ApplyDirect(AuthorInflectionClassComposer.Build(_cache, new(_category, "Class Seven", Ws, "seven")));
        var parentId = Created(parent.Operations, PartOfSpeechInflectionClassesOperationKinds.Create);
        var child = Apply(AuthorInflectionClassComposer.Build(_cache, new(_category, "Subclass", Ws, Parent: parentId)));
        var childId = Created(child.Operations, MoInflClassSubclassesOperationKinds.Create);
        Assert.Equal(defaultId, category.DefaultInflectionClassRA?.Guid);
        Assert.Equal(parentId.ToGuid(), Objects.GetObject(childId.ToGuid()).Owner?.Guid);
        new FwDataProjectLoader().SavePrivate(_cache);
        using var reopened = new FwDataProjectLoader().LoadScratchCopy(_cache.ProjectId.Path);
        var classes = reopened.ServiceLocator.GetInstance<ICmObjectRepository>();
        Assert.Equal(parentId.ToGuid(), classes.GetObject(childId.ToGuid()).Owner?.Guid);
        Assert.Equal("Subclass", ((IMoInflClass)classes.GetObject(childId.ToGuid())).Name.get_String(reopened.DefaultAnalWs).Text);
        Assert.Throws<InvalidOperationException>(() => AuthorInflectionClassComposer.Build(_cache,
            new(_category, "Subclass", Ws)));
    }

    [Fact]
    public void StemNameRegionsCarryExactFeatureChoicesAndReopenWithTheirOwner()
    {
        UseCache();
        var (feature, value) = Feature();
        var operations = AuthorStemNameComposer.Build(_cache,
            new(_category, "Plural stem", Ws, [[new(feature, value)]], "plural"));
        var proposal = Apply(operations.Reverse().ToArray());
        var id = Created(proposal.Operations, PartOfSpeechStemNamesOperationKinds.Create);
        var name = Assert.IsAssignableFrom<IMoStemName>(Objects.GetObject(id.ToGuid()));
        Assert.Equal(_category.ToGuid(), name.Owner?.Guid);
        var region = Assert.Single(name.RegionsOC);
        var spec = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(region.FeatureSpecsOC));
        Assert.Equal(feature.ToGuid(), spec.FeatureRA?.Guid);
        Assert.Equal(value.ToGuid(), spec.ValueRA?.Guid);
        new FwDataProjectLoader().SavePrivate(_cache);
        using var reopened = new FwDataProjectLoader().LoadScratchCopy(_cache.ProjectId.Path);
        var stored = (IMoStemName)reopened.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(id.ToGuid());
        Assert.Equal(_category.ToGuid(), stored.Owner?.Guid);
        Assert.Equal(value.ToGuid(), ((IFsClosedValue)Assert.Single(Assert.Single(stored.RegionsOC).FeatureSpecsOC)).ValueRA?.Guid);
    }

    [Fact]
    public void InvalidNamesWritingSystemsValuesAndRegionsAreRefusedBeforeMutation()
    {
        UseCache();
        Assert.Throws<InvalidOperationException>(() => AuthorInflectionFeatureComposer.Build(_cache, new("Empty", Ws, [])));
        Assert.Throws<InvalidOperationException>(() => AuthorInflectionFeatureComposer.Build(_cache,
            new("Duplicate", Ws, [new("é"), new("e\u0301")])));
        Assert.Throws<InvalidOperationException>(() => AuthorInflectionFeatureComposer.Build(_cache,
            new("Unknown", "qaa-x-nowhere", [new("Value")])));
        var (feature, value) = Feature();
        Assert.Throws<InvalidOperationException>(() => AuthorInflectionFeatureComposer.Build(_cache,
            new("Number", Ws, [new("Other")])));
        Assert.Throws<InvalidOperationException>(() => AuthorStemNameComposer.Build(_cache, new(_category, "Empty", Ws, [])));
        Assert.Throws<InvalidOperationException>(() => AuthorStemNameComposer.Build(_cache, new(_category, "Empty region", Ws, [[]])));
        Assert.Throws<InvalidOperationException>(() => AuthorStemNameComposer.Build(_cache,
            new(_category, "Duplicate feature", Ws, [[new(feature, value), new(feature, value)]])));
        Assert.ThrowsAny<Exception>(() => AuthorStemNameComposer.Build(_cache,
            new(_category, "Wrong value", Ws, [[new(feature, _category)]])));
        var otherFeature = ApplyDirect(AuthorInflectionFeatureComposer.Build(_cache, new("Gender", Ws, [new("Other")])));
        var foreign = Created(otherFeature.Operations, FsClosedFeatureValuesOperationKinds.Create);
        var foreignRefusal = Assert.ThrowsAny<ProposalRefusalException>(() => AuthorStemNameComposer.Build(_cache,
            new(_category, "Foreign value", Ws, [[new(feature, foreign)]])));
        Assert.Equal(RefusalCodes.InflectionUnknownFeatureValue, foreignRefusal.Code);
        Assert.DoesNotContain(((IPartOfSpeech)Objects.GetObject(_category.ToGuid())).StemNamesOC, item => item.Name.get_String(_cache.DefaultAnalWs).Text == "Foreign value");
        Assert.ThrowsAny<Exception>(() => AuthorInflectionClassComposer.Build(_cache,
            new(_category, "Wrong parent", Ws, Parent: feature)));
    }

    [Theory]
    [InlineData(FsFeatureSystemFeaturesOperationKinds.Create, "FsClosedFeature")]
    [InlineData(FsClosedFeatureValuesOperationKinds.Create, "")]
    [InlineData(PartOfSpeechInflectionClassesOperationKinds.Create, "")]
    [InlineData(MoInflClassSubclassesOperationKinds.Create, "")]
    [InlineData(PartOfSpeechStemNamesOperationKinds.Create, "")]
    [InlineData(MoStemNameRegionsOperationKinds.Create, "")]
    public void EachCreateRefusesUnknownPayloadsCollisionsAndDuplicateMemberSlots(string kind, string concreteClass)
    {
        UseCache();
        var (feature, value) = Feature();
        var parent = ApplyDirect(AuthorInflectionClassComposer.Build(_cache, new(_category, "Parent", Ws)));
        var parentId = Created(parent.Operations, PartOfSpeechInflectionClassesOperationKinds.Create);
        var stem = ApplyDirect(AuthorStemNameComposer.Build(_cache, new(_category, "Stem", Ws, [[new(feature, value)]])));
        var stemId = Created(stem.Operations, PartOfSpeechStemNamesOperationKinds.Create);
        var stemName = (IMoStemName)Objects.GetObject(stemId.ToGuid());
        var (owner, existing) = kind switch
        {
            FsFeatureSystemFeaturesOperationKinds.Create => (CanonicalId.FromGuid(_cache.LangProject.MsFeatureSystemOA.Guid), feature),
            FsClosedFeatureValuesOperationKinds.Create => (feature, value),
            PartOfSpeechInflectionClassesOperationKinds.Create => (_category, parentId),
            MoInflClassSubclassesOperationKinds.Create => (parentId, Created(ApplyDirect(AuthorInflectionClassComposer.Build(_cache,
                new(_category, "Child", Ws, Parent: parentId))).Operations, MoInflClassSubclassesOperationKinds.Create)),
            PartOfSpeechStemNamesOperationKinds.Create => (_category, stemId),
            _ => (stemId, CanonicalId.FromGuid(Assert.Single(stemName.RegionsOC).Guid)),
        };
        var payload = concreteClass.Length == 0 ? JsonSerializer.SerializeToElement(new { }) :
            JsonSerializer.SerializeToElement(new { @class = concreteClass });
        OperationEnvelope Create(CanonicalId id, JsonElement after) => new(CanonicalId.Mint(), kind, target: owner,
            entityId: id, after: after);
        // Save once before the read-only refusal dry runs against this setup state.
        new FwDataProjectLoader().SavePrivate(_cache);
        var reuse = Assert.Throws<InvalidOperationException>(() => DryRunOf(_cache, Proposal([Create(existing, payload)]), save: false));
        Assert.Contains("overwrite/reuse", reuse.Message, StringComparison.Ordinal);
        var wrong = Assert.Throws<InvalidOperationException>(() => DryRunOf(_cache, Proposal([Create(_category, payload)]), save: false));
        Assert.Contains("semantic conflict", wrong.Message, StringComparison.Ordinal);
        Assert.Throws<ContractParseException>(() => DryRunOf(_cache,
            Proposal([Create(CanonicalId.Mint(), JsonSerializer.SerializeToElement(new { unknown = "bad" }))]), save: false));
        Assert.Throws<InvalidOperationException>(() => DryRunOf(_cache, Proposal([
            new(CanonicalId.Mint(), kind, target: owner, entityId: CanonicalId.Mint(), after: payload,
                placement: new Placement(existing, null))]), save: false));
        Assert.Throws<InvalidOperationException>(() => DryRunOf(_cache, Proposal([
            new(CanonicalId.Mint(), kind, target: owner, entityId: CanonicalId.Mint(), after: payload,
                storageIdOverride: CanonicalId.Mint())]), save: false));
        if (concreteClass.Length != 0)
            Assert.Throws<InvalidOperationException>(() => DryRunOf(_cache, Proposal([
                Create(CanonicalId.Mint(), JsonSerializer.SerializeToElement(new { @class = "FsOpenFeature" }))]), save: false));
        var member = CanonicalId.Mint();
        Assert.NotNull(ProposalOperationSlotValidator.FindConflict([Create(member, payload), Create(member, payload)]));
    }

    [Theory]
    [InlineData(FsFeatDefnNameOperationKinds.SetName, FsFeatDefnNameOperationKinds.ClearName)]
    [InlineData(FsSymFeatValNameOperationKinds.SetName, FsSymFeatValNameOperationKinds.ClearName)]
    [InlineData(MoInflClassNameOperationKinds.SetName, MoInflClassNameOperationKinds.ClearName)]
    [InlineData(MoStemNameNameOperationKinds.SetName, MoStemNameNameOperationKinds.ClearName)]
    public void NameWritesUseOneSlotPerWritingSystemAndClearAppearsInDiff(string setKind, string clearKind)
    {
        UseCache();
        var (feature, value) = Feature();
        var cls = Created(ApplyDirect(AuthorInflectionClassComposer.Build(_cache, new(_category, "Class", Ws))).Operations,
            PartOfSpeechInflectionClassesOperationKinds.Create);
        var stem = Created(ApplyDirect(AuthorStemNameComposer.Build(_cache, new(_category, "Stem", Ws, [[new(feature, value)]]))).Operations,
            PartOfSpeechStemNamesOperationKinds.Create);
        var id = setKind switch
        {
            FsFeatDefnNameOperationKinds.SetName => feature,
            FsSymFeatValNameOperationKinds.SetName => value,
            MoInflClassNameOperationKinds.SetName => cls,
            _ => stem,
        };
        var set = new OperationEnvelope(CanonicalId.Mint(), setKind, target: id,
            after: JsonSerializer.SerializeToElement(new { ws = Ws, text = "Changed" }));
        var clear = new OperationEnvelope(CanonicalId.Mint(), clearKind, target: id,
            after: JsonSerializer.SerializeToElement(new { ws = Ws }));
        Assert.NotNull(ProposalOperationSlotValidator.FindConflict([set, clear]));
        var other = new OperationEnvelope(CanonicalId.Mint(), setKind, target: id,
            after: JsonSerializer.SerializeToElement(new { ws = "fr", text = "Other" }));
        Assert.Null(ProposalOperationSlotValidator.FindConflict([set, other]));
        var before = OperationHandlerRegistry.Resolve(clearKind, "inflection-tests").ReadCurrentFootprint(_cache, clear);
        ApplyDirect([clear]);
        var after = OperationHandlerRegistry.Resolve(clearKind, "inflection-tests").ReadCurrentFootprint(_cache, clear);
        Assert.NotEmpty(before.Before);
        Assert.Empty(after.After);
        IReadOnlyDictionary<CanonicalId, ObjectSnapshot> Snapshot(ExpectedEffect effect) =>
            new Dictionary<CanonicalId, ObjectSnapshot>
            { [id] = new(id, new Dictionary<string, IReadOnlyDictionary<string, string>> { [effect.Field] = effect.Before }) };
        Assert.Equal(before.Field, Assert.Single(SoundSystemSnapshots.Compare(Snapshot(before), Snapshot(after))).Field);
    }

    [Theory]
    [InlineData(FsFeatDefnNameOperationKinds.SetName)]
    [InlineData(FsSymFeatValNameOperationKinds.SetName)]
    [InlineData(MoInflClassNameOperationKinds.SetName)]
    [InlineData(MoStemNameNameOperationKinds.SetName)]
    public void ChangedNamesRequireFreshEvidenceWithoutChangingAuthoredIntent(string kind)
    {
        UseCache();
        var (feature, value) = Feature();
        var cls = Created(ApplyDirect(AuthorInflectionClassComposer.Build(_cache, new(_category, "Class", Ws))).Operations,
            PartOfSpeechInflectionClassesOperationKinds.Create);
        var stem = Created(ApplyDirect(AuthorStemNameComposer.Build(_cache, new(_category, "Stem", Ws, [[new(feature, value)]]))).Operations,
            PartOfSpeechStemNamesOperationKinds.Create);
        var id = kind switch
        {
            FsFeatDefnNameOperationKinds.SetName => feature,
            FsSymFeatValNameOperationKinds.SetName => value,
            MoInflClassNameOperationKinds.SetName => cls,
            _ => stem,
        };
        OperationEnvelope Rename(string text) => new(CanonicalId.Mint(), kind, target: id,
            after: JsonSerializer.SerializeToElement(new { ws = Ws, text }));
        var proposal = Proposal([Rename("Authored")]);
        var evidence = DryRunOf(_cache, proposal);
        ApplyDirect([Rename("Concurrent")]);
        Assert.Throws<PreconditionRefusal>(() => ProposalApplier.Apply(_cache, proposal, evidence.Anchor, "inflection-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person));
        var current = OperationHandlerRegistry.Resolve(kind, "inflection-tests")
            .ReadCurrentFootprint(_cache, proposal.Operations[0]);
        Assert.Equal("Concurrent", current.Before[Ws]);
        var digest = SIL.Motif.Contract.Canonicalization.IntentDigest.Compute(proposal);
        ProposalApplier.Apply(_cache, proposal, DryRunOf(_cache, proposal).Anchor, "inflection-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.Equal(digest, SIL.Motif.Contract.Canonicalization.IntentDigest.Compute(proposal));
        Assert.Equal("Authored", OperationHandlerRegistry.Resolve(kind, "inflection-tests")
            .ReadCurrentFootprint(_cache, proposal.Operations[0]).Before[Ws]);
    }

    [Fact]
    public void FailureMidSubclassRollsBackItsWholeGraph()
    {
        using var cache = pristine.NewScratch();
        _cache = cache;
        _category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var parent = Created(ApplyDirect(AuthorInflectionClassComposer.Build(_cache, new(_category, "Parent", Ws))).Operations,
            PartOfSpeechInflectionClassesOperationKinds.Create);
        var operations = AuthorInflectionClassComposer.Build(_cache, new(_category, "Rollback child", Ws, "child", parent));
        var child = Created(operations, MoInflClassSubclassesOperationKinds.Create);
        var proposal = Proposal(operations);
        Assert.Throws<InvalidOperationException>(() => ProposalApplier.Apply(_cache, proposal,
            DryRunOf(_cache, proposal).Anchor, "inflection-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person, (_, op) =>
            { if (op.Kind == MoInflClassAbbreviationOperationKinds.SetAbbreviation) throw new InvalidOperationException("injected"); }));
        Assert.False(Objects.IsValidObjectId(child.ToGuid()));
        Assert.Empty(((IMoInflClass)Objects.GetObject(parent.ToGuid())).SubclassesOC);
    }

    [Fact]
    public void ForeignClassParentsAndPhonologicalFeaturesAreRefused()
    {
        UseCache();
        var other = Created(ApplyDirect(AuthorPartOfSpeechComposer.Build(_cache, new("Other category", Ws))).Operations,
            CmPossibilityListPossibilitiesOperationKinds.Create);
        var cls = Created(ApplyDirect(AuthorInflectionClassComposer.Build(_cache, new(other, "Foreign class", Ws))).Operations,
            PartOfSpeechInflectionClassesOperationKinds.Create);
        Assert.Throws<InvalidOperationException>(() => AuthorInflectionClassComposer.Build(_cache,
            new(_category, "Child", Ws, Parent: cls)));
        var (feature, value) = Feature();
        var obj = (IFsClosedFeature)Objects.GetObject(feature.ToGuid());
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            _cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(obj));
        Assert.Throws<InvalidOperationException>(() => AuthorStemNameComposer.Build(_cache,
            new(_category, "Wrong system", Ws, [[new(feature, value)]])));
    }

    [Fact]
    public void InflectionGraphDiffIncludesEveryCreateAndItsExactOwningMembership()
    {
        UseCache();
        var before = InflectionSnapshots.Read(_cache);
        var feature = ApplyDirect(AuthorInflectionFeatureComposer.Build(_cache, new("Number", Ws, [new("Plural", "pl")])));
        var featureId = Created(feature.Operations, FsFeatureSystemFeaturesOperationKinds.Create);
        var valueId = Created(feature.Operations, FsClosedFeatureValuesOperationKinds.Create);
        var parent = Created(ApplyDirect(AuthorInflectionClassComposer.Build(_cache, new(_category, "Class", Ws))).Operations,
            PartOfSpeechInflectionClassesOperationKinds.Create);
        var child = Created(ApplyDirect(AuthorInflectionClassComposer.Build(_cache, new(_category, "Subclass", Ws, Parent: parent))).Operations,
            MoInflClassSubclassesOperationKinds.Create);
        var stem = ApplyDirect(AuthorStemNameComposer.Build(_cache, new(_category, "Stem", Ws, [[new(featureId, valueId)]])));
        var after = InflectionSnapshots.Read(_cache);
        var effects = SoundSystemSnapshots.Compare(before, after);
        foreach (var field in new[] { SnapshotFields.FsFeatureSystemFeatures, SnapshotFields.FsClosedFeatureValues,
                     SnapshotFields.PartOfSpeechInflectionClasses, SnapshotFields.MoInflClassSubclasses,
                     SnapshotFields.PartOfSpeechStemNames, SnapshotFields.MoStemNameRegions, SnapshotFields.FsFeatStrucFeatureSpecs,
                     SnapshotFields.FsFeatureSpecificationFeature, SnapshotFields.FsClosedValueValue,
                     SnapshotFields.FsFeatDefnName, SnapshotFields.FsSymFeatValName, SnapshotFields.MoInflClassName, SnapshotFields.MoStemNameName })
            Assert.Contains(effects, effect => effect.Field == field);
        var childSnapshot = after[child];
        Assert.Equal(parent.Value, childSnapshot.AlternativesFields["owner"]["ref"]);
        foreach (var create in feature.Operations.Concat(stem.Operations).Where(op => op.EntityId is not null))
            Assert.Contains(create.EntityId!.Value, after.Keys);
        Assert.Equal(new[] { valueId.Value }, after[featureId].AlternativesFields[SnapshotFields.FsClosedFeatureValues].Values);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARegionRefusesChoicesThatChangedOwnershipAfterItsDryRun(bool moveFeature)
    {
        UseCache();
        var (feature, value) = Feature();
        var other = Created(ApplyDirect(AuthorInflectionFeatureComposer.Build(_cache, new("Gender", Ws, [new("Common")]))).Operations,
            FsFeatureSystemFeaturesOperationKinds.Create);
        var operations = AuthorStemNameComposer.Build(_cache, new(_category, "Stem", Ws, [[new(feature, value)]]));
        var proposal = Proposal(operations);
        var evidence = DryRunOf(_cache, proposal);
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            if (moveFeature) _cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add((IFsClosedFeature)Objects.GetObject(feature.ToGuid()));
            else ((IFsClosedFeature)Objects.GetObject(other.ToGuid())).ValuesOC.Add((IFsSymFeatVal)Objects.GetObject(value.ToGuid()));
        });
        var refusal = Assert.Throws<PreconditionRefusal>(() => ProposalApplier.Apply(_cache, proposal, evidence.Anchor, "inflection-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person));
        Assert.Contains("Footprint drift", refusal.Message, StringComparison.Ordinal);
        Assert.All(operations.Where(op => op.EntityId is not null), op => Assert.False(Objects.IsValidObjectId(op.EntityId!.Value.ToGuid())));
    }

    [Fact]
    public void DryRunAlsoRefusesAValueMovedAfterComposition()
    {
        UseCache();
        var (feature, value) = Feature();
        var other = Created(ApplyDirect(AuthorInflectionFeatureComposer.Build(_cache, new("Gender", Ws, [new("Common")]))).Operations,
            FsFeatureSystemFeaturesOperationKinds.Create);
        var operations = AuthorStemNameComposer.Build(_cache, new(_category, "Stem", Ws, [[new(feature, value)]]));
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            ((IFsClosedFeature)Objects.GetObject(other.ToGuid())).ValuesOC.Add((IFsSymFeatVal)Objects.GetObject(value.ToGuid())));
        var refusal = Assert.Throws<InvalidOperationException>(() => DryRunOf(_cache, Proposal(operations)));
        Assert.Contains("morphosyntactic feature", refusal.Message, StringComparison.Ordinal);
        Assert.All(operations.Where(op => op.EntityId is not null), op => Assert.False(Objects.IsValidObjectId(op.EntityId!.Value.ToGuid())));
    }

    [Fact]
    public void MovingAValueBetweenFeaturesChangesTheBaselineDigest()
    {
        UseCache();
        var (feature, value) = Feature();
        var other = Created(ApplyDirect(AuthorInflectionFeatureComposer.Build(_cache, new("Gender", Ws, [new("Common")]))).Operations,
            FsFeatureSystemFeaturesOperationKinds.Create);
        var before = SIL.Motif.LiveHost.Baselines.BaselineSemanticDigest.Compute(_cache);
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            ((IFsClosedFeature)Objects.GetObject(other.ToGuid())).ValuesOC.Add((IFsSymFeatVal)Objects.GetObject(value.ToGuid())));
        Assert.NotEqual(before, SIL.Motif.LiveHost.Baselines.BaselineSemanticDigest.Compute(_cache));
        Assert.DoesNotContain(((IFsClosedFeature)Objects.GetObject(feature.ToGuid())).ValuesOC, item => item.Guid == value.ToGuid());
    }

    [Fact]
    public void FailureMidFeatureRollsBackEveryCreatedMember()
    {
        using var cache = pristine.NewScratch();
        _cache = cache;
        _category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var featureOps = AuthorInflectionFeatureComposer.Build(_cache, new("Rollback", Ws, [new("Value")]));
        var featureId = Created(featureOps, FsFeatureSystemFeaturesOperationKinds.Create);
        var featureProposal = Proposal(featureOps);
        Assert.Throws<InvalidOperationException>(() => ProposalApplier.Apply(_cache, featureProposal,
            DryRunOf(_cache, featureProposal).Anchor, "inflection-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person, (_, op) =>
            { if (op.Kind == FsSymFeatValNameOperationKinds.SetName) throw new InvalidOperationException("injected"); }));
        Assert.False(Objects.IsValidObjectId(featureId.ToGuid()));
        Assert.All(featureOps.Where(op => op.EntityId is not null), op => Assert.False(Objects.IsValidObjectId(op.EntityId!.Value.ToGuid())));
    }

    [Fact]
    public void FailureMidRegionRollsBackTheStemNameAndItsSpecifications()
    {
        using var cache = pristine.NewScratch();
        _cache = cache;
        _category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var (feature, value) = Feature();
        var nameOps = AuthorStemNameComposer.Build(_cache, new(_category, "Rollback stem", Ws, [[new(feature, value)]]));
        var stemId = Created(nameOps, PartOfSpeechStemNamesOperationKinds.Create);
        var proposal = Proposal(nameOps);
        Assert.Throws<InvalidOperationException>(() => ProposalApplier.Apply(_cache, proposal,
            DryRunOf(_cache, proposal).Anchor, "inflection-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person, (_, op) =>
            { if (op.Kind == FsClosedValueValueOperationKinds.SetValue) throw new InvalidOperationException("injected"); }));
        Assert.False(Objects.IsValidObjectId(stemId.ToGuid()));
        Assert.All(nameOps.Where(op => op.EntityId is not null), op => Assert.False(Objects.IsValidObjectId(op.EntityId!.Value.ToGuid())));
    }

    [Theory]
    [InlineData("feature", "{\"name\":\"X\",\"ws\":\"en\",\"values\":[{\"name\":\"Y\",\"extra\":true}]}")]
    [InlineData("class", "{\"category\":\"AAAAAAAAAAAAAAAAAAAAAA\",\"name\":\"X\",\"ws\":\"en\",\"extra\":true}")]
    [InlineData("stem", "{\"category\":\"AAAAAAAAAAAAAAAAAAAAAA\",\"name\":\"X\",\"ws\":\"en\",\"regions\":[[{\"feature\":\"AAAAAAAAAAAAAAAAAAAAAA\",\"value\":\"AAAAAAAAAAAAAAAAAAAAAA\",\"extra\":true}]]}")]
    public void IntentParsersRejectUnknownPropertiesAtEveryDepth(string parser, string json)
    {
        using var input = JsonDocument.Parse(json);
        Assert.Throws<ContractParseException>(() =>
        {
            if (parser == "feature") AuthorInflectionFeatureIntentParser.Parse(input.RootElement);
            else if (parser == "class") AuthorInflectionClassIntentParser.Parse(input.RootElement);
            else AuthorStemNameIntentParser.Parse(input.RootElement);
        });
    }

    [Fact]
    public void FeatureAndValueCatalogSourceIds_AreTrimmedPersistedAndValidated()
    {
        UseCache();
        var operations = AuthorInflectionFeatureComposer.Build(_cache, new(
            "Tense",
            Ws,
            [new("Past", "pst", "  vPst  "), new("Present", "prs")],
            "tns",
            CatalogSourceId: "  fTense  "));
        var featureId = Created(operations, FsFeatureSystemFeaturesOperationKinds.Create);
        var setOps = operations.Where(op => op.Kind == CatalogSourceIdOperationKinds.Set).ToArray();
        Assert.Equal(2, setOps.Length);
        Assert.Contains(setOps, op => op.Target == featureId);

        Apply(operations);
        var feature = (IFsClosedFeature)Objects.GetObject(featureId.ToGuid());
        Assert.Equal("fTense", feature.CatalogSourceId);
        var past = Assert.Single(feature.ValuesOC, v => v.Name.get_String(_cache.DefaultAnalWs).Text == "Past");
        Assert.Equal("vPst", past.CatalogSourceId);
        var present = Assert.Single(feature.ValuesOC, v => v.Name.get_String(_cache.DefaultAnalWs).Text == "Present");
        Assert.True(string.IsNullOrEmpty(present.CatalogSourceId));

        var withoutTags = AuthorInflectionFeatureComposer.Build(_cache, new(
            "Aspect", Ws, [new("Perfect", "pfv")], "asp"));
        Assert.DoesNotContain(withoutTags, op => op.Kind == CatalogSourceIdOperationKinds.Set);

        Assert.Throws<InvalidOperationException>(() => AuthorInflectionFeatureComposer.Build(_cache, new(
            "Mood", Ws, [new("Indicative", "ind")], CatalogSourceId: "   ")));
        Assert.Throws<InvalidOperationException>(() => AuthorInflectionFeatureComposer.Build(_cache, new(
            "Mood", Ws, [new("Indicative", "ind", "   ")])));

        using var parsed = JsonDocument.Parse(
            """{"name":"Case","ws":"en","catalogSourceId":"fCase","values":[{"name":"Nom","catalogSourceId":"vNom"},{"name":"Acc"}]}""");
        var intent = AuthorInflectionFeatureIntentParser.Parse(parsed.RootElement);
        Assert.Equal("fCase", intent.CatalogSourceId);
        Assert.Equal("vNom", intent.Values[0].CatalogSourceId);
        Assert.Null(intent.Values[1].CatalogSourceId);

        using var nullFeatureTag = JsonDocument.Parse(
            """{"name":"Case","ws":"en","catalogSourceId":null,"values":[{"name":"Nom"}]}""");
        Assert.Throws<ContractParseException>(() => AuthorInflectionFeatureIntentParser.Parse(nullFeatureTag.RootElement));

        using var nullValueTag = JsonDocument.Parse(
            """{"name":"Case","ws":"en","values":[{"name":"Nom","catalogSourceId":null}]}""");
        Assert.Throws<ContractParseException>(() => AuthorInflectionFeatureIntentParser.Parse(nullValueTag.RootElement));
    }

    private (CanonicalId Feature, CanonicalId Value) Feature()
    {
        var proposal = ApplyDirect(AuthorInflectionFeatureComposer.Build(_cache, new("Number", Ws, [new("Plural", "pl")], "num")));
        return (Created(proposal.Operations, FsFeatureSystemFeaturesOperationKinds.Create),
            Created(proposal.Operations, FsClosedFeatureValuesOperationKinds.Create));
    }

    // Execute setup operations directly; DryRunOf and ProposalApplier still run for tested paths.
    private Proposal ApplyDirect(IReadOnlyList<OperationEnvelope> operations)
    {
        SoundSystemComposerTests.ExecuteHandlers(_cache, operations);
        return Proposal(operations);
    }

    private Proposal Apply(IReadOnlyList<OperationEnvelope> operations)
    {
        var proposal = Proposal(operations);
        ProposalApplier.Apply(_cache, proposal, DryRunOf(_cache, proposal).Anchor, "inflection-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        return proposal;
    }

    // Dry-run on a file copy without repeating TrialCandidateParity's extra apply cache.
    private static SIL.Motif.Model.DryRun.DryRun DryRunOf(LcmCache cache, Proposal proposal, bool save = true)
    {
        var fwDataPath = cache.ProjectId.Path;
        if (string.IsNullOrWhiteSpace(fwDataPath) || !File.Exists(fwDataPath))
        {
            throw new InvalidOperationException(
                $"Cannot build a scratch from this cache: its ProjectId.Path is '{fwDataPath}', which is " +
                "not a file on disk. Only file-backed projects can be copied (ADR 0017).");
        }

        if (save) new FwDataProjectLoader().SavePrivate(cache);
        var scratchRoot = MachineScope.Scratch("SIL.Motif.Tests.Scratch", Guid.NewGuid().ToString("N"));
        LcmCache scratchCache;
        try
        {
            scratchCache = new ScratchCacheFactory().CreateFromFileCopy(fwDataPath, scratchRoot);
        }
        catch
        {
            try { if (Directory.Exists(scratchRoot)) Directory.Delete(scratchRoot, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }

        using var scratch = DryRunScratch.Adopt(
            scratchCache,
            $"test file copy of {fwDataPath}",
            onDisposed: () =>
            {
                try { Directory.Delete(scratchRoot, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            });

        var appliedProposalIds = ProjectAppliedLog.ReadAll(cache)
            .Select(entry => entry.ProposalId)
            .ToArray();
        var plan = PrerequisiteExecutionPlan.Create(proposal, Array.Empty<Proposal>(), appliedProposalIds);
        return ProposalDryRunner.Run(scratch, plan);
    }

    private static CanonicalId Created(IReadOnlyList<OperationEnvelope> operations, string kind) =>
        Assert.Single(operations, op => op.Kind == kind).EntityId!.Value;

    private static Proposal Proposal(IReadOnlyList<OperationEnvelope> operations) => new(
        new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, operations);
}
