using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Snapshotting;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;
using static SIL.Motif.Tests.Composers.InflFeatsTestSupport;
using DryRunModel = SIL.Motif.Model.DryRun.DryRun;

namespace SIL.Motif.Tests.Composers;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class InflFeatsSafetyTests(InflFeatsSafetyTests.Templates templates)
    : IClassFixture<InflFeatsSafetyTests.Templates>
{
    public sealed class Templates : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-infl-feats-safety-");
        private readonly string _fwDataName;
        private int _next;

        internal CanonicalId Category { get; }
        internal PrefixIds Ki { get; }
        internal PrefixIds Vi { get; }
        internal FeatureIds Nc { get; }
        internal FeatureIds Other { get; }
        internal CanonicalId StructureId { get; }
        internal CanonicalId TypeId { get; }
        internal string PrefixDir { get; }
        internal string PrefixAndFeatureDir { get; }
        internal string PrefixAndStructureDir { get; }
        internal string PrefixFeatureStructureDir { get; }
        internal string CompleteRawGraphDir { get; }
        internal string OwnerMoveDir { get; }
        internal string DriftStagedDir { get; }
        internal string DriftAppliedDir { get; }
        internal DriftPlan DriftStagedPlan { get; }
        internal DriftPlan DriftAppliedPlan { get; }
        internal StagedPlan AllStagedPlan { get; }
        internal RollbackPlan FailureRollbackPlan { get; }

        public Templates(PristineProjectFixture pristine)
        {
            Category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);

            // Build cumulative snapshots via ExecuteHandlers so setup skips redundant dry runs.
            string prefixSource;
            using (var cache = pristine.NewScratch())
            {
                Ki = AddPrefixDirect(cache, "ki", Category);
                new FwDataProjectLoader().SavePrivate(cache);
                _fwDataName = Path.GetFileName(cache.ProjectId.Path);
                prefixSource = Path.GetDirectoryName(cache.ProjectId.Path)!;
            }
            PrefixDir = SaveSnapshot(prefixSource, "prefix");

            PrefixAndStructureDir = BuildDerived(PrefixDir, "prefix-structure", cache =>
                _ = AddStructureDirect(cache, Ki.Msa));

            FeatureIds nc = default;
            PrefixAndFeatureDir = BuildDerived(PrefixDir, "prefix-feature", cache =>
                nc = AddFeatureDirect(cache, "nc", "seven"));
            Nc = nc;

            CanonicalId structureId = default;
            PrefixFeatureStructureDir = BuildDerived(PrefixAndFeatureDir, "prefix-feature-structure", cache =>
                structureId = AddStructureDirect(cache, Ki.Msa));
            StructureId = structureId;

            FeatureIds other = default;
            CompleteRawGraphDir = BuildDerived(PrefixFeatureStructureDir, "complete-raw-graph", cache =>
                other = AddFeatureDirect(cache, "other", "other-value"));
            Other = other;

            PrefixIds vi = default;
            OwnerMoveDir = BuildDerived(PrefixFeatureStructureDir, "owner-move", cache =>
                vi = AddPrefixDirect(cache, "vi", Category));
            Vi = vi;

            CanonicalId stagedViMsa = default;
            FeatureIds stagedOther = default;
            DriftStagedDir = BuildDerived(PrefixAndFeatureDir, "drift-staged", cache =>
            {
                stagedViMsa = AddPrefixDirect(cache, "vi", Category).Msa;
                _ = AddStemDirect(cache, "root", Category);
                _ = AddCategory(cache, "other-category");
                stagedOther = AddFeatureDirect(cache, "other", "other-value");
            });

            var stagedCreate = Structure(Ki.Msa);
            var stagedSelection = Selection(stagedCreate.EntityId!.Value, Nc.Feature, Nc.Values[0], stagedCreate.OperationId);
            var stagedProposal = Proposal(stagedSelection.Prepend(stagedCreate).ToArray());
            using (var dryRunCache = OpenCopy(DriftStagedDir))
            {
                var stagedDryRun = ScratchDryRun.Of(dryRunCache, stagedProposal);
                DriftStagedPlan = new DriftPlan(stagedProposal, stagedCreate, stagedSelection, stagedDryRun,
                    stagedViMsa, stagedOther);
            }

            CanonicalId appliedStructureId = default;
            CanonicalId typeId = default;
            DriftAppliedDir = BuildDerived(DriftStagedDir, "drift-applied", cache =>
            {
                appliedStructureId = AddStructureDirect(cache, Ki.Msa);
                IFsFeatStrucType type = null!;
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    type = cache.ServiceLocator.GetInstance<IFsFeatStrucTypeFactory>().Create();
                    cache.LangProject.MsFeatureSystemOA.TypesOC.Add(type);
                    type.FeaturesRS.Add(Get<IFsClosedFeature>(cache, Nc.Feature));
                    Get<IMoInflAffMsa>(cache, Ki.Msa).InflFeatsOA!.TypeRA = type;
                });
                typeId = Id(type);
            });
            TypeId = typeId;

            var appliedCreate = new OperationEnvelope(CanonicalId.Mint(),
                MoInflAffMsaInflFeatsOperationKinds.CreateInflFeats, target: Ki.Msa,
                entityId: appliedStructureId, after: JsonSerializer.SerializeToElement(new { }));
            var appliedSelection = Selection(appliedStructureId, Nc.Feature, Nc.Values[0]);
            var appliedProposal = Proposal(appliedSelection);
            using (var dryRunCache = OpenCopy(DriftAppliedDir))
            {
                var appliedDryRun = ScratchDryRun.Of(dryRunCache, appliedProposal);
                DriftAppliedPlan = new DriftPlan(appliedProposal, appliedCreate, appliedSelection, appliedDryRun,
                    stagedViMsa, stagedOther);
            }

            // Precompute shared dry runs for read-only multi-scenario theories.
            using (var dryRunCache = OpenCopy(PrefixDir))
            {
                var featureOps = AuthorInflectionFeatureComposer.Build(
                    dryRunCache, new("staged-nc", Anal(dryRunCache), [new("seven")]));
                var featureCreate = featureOps.Single(op => op.Kind == FsFeatureSystemFeaturesOperationKinds.Create);
                var valueCreate = featureOps.Single(op => op.Kind == FsClosedFeatureValuesOperationKinds.Create);
                var msaCreate = new OperationEnvelope(CanonicalId.Mint(), LexEntryMorphoSyntaxAnalysesOperationKinds.Create,
                    target: Ki.Entry, entityId: CanonicalId.Mint(),
                    after: JsonSerializer.SerializeToElement(new { @class = "MoInflAffMsa" }));
                var categoryLink = new OperationEnvelope(CanonicalId.Mint(), MoInflAffMsaPartOfSpeechOperationKinds.SetPartOfSpeech,
                    target: msaCreate.EntityId, after: JsonSerializer.SerializeToElement(new { @ref = Category.Value }),
                    dependsOn: [new(msaCreate.OperationId)]);
                var structure = new OperationEnvelope(CanonicalId.Mint(), MoInflAffMsaInflFeatsOperationKinds.CreateInflFeats,
                    target: msaCreate.EntityId, entityId: CanonicalId.Mint(), after: JsonSerializer.SerializeToElement(new { }),
                    dependsOn: [new(msaCreate.OperationId)]);
                var selection = Selection(structure.EntityId!.Value, featureCreate.EntityId, valueCreate.EntityId, structure.OperationId);
                var featureLink = new OperationEnvelope(selection[1].OperationId, selection[1].Kind,
                    target: selection[1].Target, after: selection[1].After,
                    dependsOn: [new(selection[0].OperationId), new(featureCreate.OperationId)]);
                var valueLink = new OperationEnvelope(selection[2].OperationId, selection[2].Kind,
                    target: selection[2].Target, after: selection[2].After,
                    dependsOn: [new(selection[0].OperationId), new(valueCreate.OperationId)]);
                var proposal = Proposal(featureOps.Concat([msaCreate, categoryLink, structure, selection[0], featureLink, valueLink]).Reverse().ToArray());
                var dryRun = ScratchDryRun.Of(dryRunCache, proposal);
                AllStagedPlan = new StagedPlan(proposal, dryRun, featureCreate.EntityId!.Value,
                    msaCreate.EntityId!.Value, structure.EntityId!.Value, selection[0].EntityId!.Value);
            }

            using (var dryRunCache = OpenCopy(PrefixAndFeatureDir))
            {
                var create = Structure(Ki.Msa);
                var selection = Selection(create.EntityId!.Value, Nc.Feature, Nc.Values[0], create.OperationId);
                var proposal = Proposal(selection.Prepend(create).ToArray());
                var dryRun = ScratchDryRun.Of(dryRunCache, proposal);
                FailureRollbackPlan = new RollbackPlan(proposal, create, selection, dryRun);
            }
        }

        internal LcmCache OpenCopy(string templateDir)
        {
            var dir = Path.Combine(_root, "copy-" + Interlocked.Increment(ref _next));
            PristineProjectFixture.CopyFieldWorksProjectFiles(templateDir, dir);
            return new FwDataProjectLoader().LoadPrivateCache(Path.Combine(dir, _fwDataName));
        }

        private string BuildDerived(string sourceTemplateDir, string name, Action<LcmCache> seed)
        {
            var buildDir = Path.Combine(_root, "build-" + name);
            string sourceDir;
            using (var cache = OpenInto(sourceTemplateDir, buildDir))
            {
                seed(cache);
                new FwDataProjectLoader().SavePrivate(cache);
                sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
            }
            return SaveSnapshot(sourceDir, name);
        }

        private LcmCache OpenInto(string templateDir, string destDir)
        {
            PristineProjectFixture.CopyFieldWorksProjectFiles(templateDir, destDir);
            return new FwDataProjectLoader().LoadPrivateCache(Path.Combine(destDir, _fwDataName));
        }

        private string SaveSnapshot(string sourceDir, string name)
        {
            var snapshotDir = Path.Combine(_root, "tpl-" + name);
            var stagingDir = snapshotDir + ".staging";
            // Copy only after disposing the cache so Windows does not hit a lock on .fwdata.
            try
            {
                PristineProjectFixture.CopyFieldWorksProjectFiles(sourceDir, stagingDir);
                Directory.Move(stagingDir, snapshotDir);
                return snapshotDir;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        public void Dispose() => TryDeleteDirectory(_root);

        private static void TryDeleteDirectory(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
        }
    }

    internal readonly record struct PrefixIds(CanonicalId Entry, CanonicalId Msa, CanonicalId Form);
    internal readonly record struct FeatureIds(CanonicalId Feature, CanonicalId[] Values);
    internal sealed record DriftPlan(Proposal Proposal, OperationEnvelope Create, OperationEnvelope[] Selection,
        DryRunModel DryRun, CanonicalId OtherMsa, FeatureIds OtherFeature);
    internal sealed record StagedPlan(Proposal Proposal, DryRunModel DryRun, CanonicalId FeatureId,
        CanonicalId MsaId, CanonicalId StructureId, CanonicalId SpecId);
    internal sealed record RollbackPlan(Proposal Proposal, OperationEnvelope Create, OperationEnvelope[] Selection,
        DryRunModel DryRun);

    private static PrefixIds AddPrefixDirect(LcmCache cache, string form, CanonicalId category)
    {
        var ops = AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, category)));
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);
        var proposal = Proposal(ops);
        return new(Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create),
            Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm));
    }

    private static CanonicalId AddStemDirect(LcmCache cache, string form, CanonicalId category)
    {
        var ops = AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphStem), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, category)));
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);
        return Created(Proposal(ops), LexDbEntriesOperationKinds.Create);
    }

    private static FeatureIds AddFeatureDirect(LcmCache cache, string name, params string[] values)
    {
        var ops = AuthorInflectionFeatureComposer.Build(cache,
            new(name, Anal(cache), values.Select(value => new InflectionFeatureOption(value)).ToArray()));
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);
        return new(ops.Single(op => op.Kind == FsFeatureSystemFeaturesOperationKinds.Create).EntityId!.Value,
            ops.Where(op => op.Kind == FsClosedFeatureValuesOperationKinds.Create)
                .Select(op => op.EntityId!.Value).ToArray());
    }

    private static CanonicalId AddStructureDirect(LcmCache cache, CanonicalId msa)
    {
        var create = Structure(msa);
        SoundSystemComposerTests.ExecuteHandlers(cache, [create]);
        return create.EntityId!.Value;
    }

    [Fact]
    public void ComposerChoosesInflectionalOwningSlotAndRefusesBeforeMintingWhenOccupied()
    {
        using var cache = templates.OpenCopy(templates.PrefixDir);
        var msa = templates.Ki.Msa;
        var operation = Assert.Single(AuthorFeatureStructureComposer.Build(cache, new(msa)));
        Assert.Equal(MoInflAffMsaInflFeatsOperationKinds.CreateInflFeats, operation.Kind);
        ApplyOps(cache, [operation]);
        var minted = 0;
        Assert.Throws<InvalidOperationException>(() => AuthorFeatureStructureComposer.Build(cache, new(msa), () =>
        {
            minted++;
            return CanonicalId.Mint();
        }));
        Assert.Equal(0, minted);
        Assert.Equal(operation.EntityId!.Value.ToGuid(), Get<IMoInflAffMsa>(cache, msa).InflFeatsOA!.Guid);
    }

    [Theory]
    [InlineData("phonological")]
    [InlineData("foreign-value")]
    [InlineData("foreign-type")]
    [InlineData("type-membership")]
    [InlineData("duplicate-feature")]
    [InlineData("value-without-feature")]
    public void CompleteRawGraphRefusesInvalidInflFeatsAndLeavesLiveGraphUnchanged(string scenario)
    {
        using var cache = templates.OpenCopy(templates.CompleteRawGraphDir);
        var msa = templates.Ki.Msa;
        var feature = templates.Nc.Feature;
        var values = templates.Nc.Values;
        var otherValues = templates.Other.Values;
        var structureId = templates.StructureId;
        var nativeStructure = Get<IMoInflAffMsa>(cache, msa).InflFeatsOA!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            if (scenario == "phonological")
                cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(Get<IFsClosedFeature>(cache, feature));
            if (scenario is "foreign-type" or "type-membership")
            {
                var type = cache.ServiceLocator.GetInstance<IFsFeatStrucTypeFactory>().Create();
                (scenario == "foreign-type" ? cache.LangProject.PhFeatureSystemOA : cache.LangProject.MsFeatureSystemOA)
                    .TypesOC.Add(type);
                if (scenario == "foreign-type") type.FeaturesRS.Add(Get<IFsClosedFeature>(cache, feature));
                nativeStructure.TypeRA = type;
            }
        });
        var selection = Selection(structureId,
            scenario == "value-without-feature" ? null : feature,
            scenario == "foreign-value" ? otherValues[0] : values[0]);
        if (scenario == "duplicate-feature")
            selection = selection.Concat(Selection(structureId, feature, values[0])).ToArray();
        var proposal = Proposal(selection);
        new FwDataProjectLoader().SavePrivate(cache);
        var before = BaselineSemanticDigest.Compute(cache);
        Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache, proposal));
        Assert.Empty(nativeStructure.FeatureSpecsOC);
        Assert.Equal(before, BaselineSemanticDigest.Compute(cache));
    }

    [Fact]
    public void ComposerRefusesPhonologicalFeatureOnlyOnInflFeats()
    {
        using var cache = templates.OpenCopy(templates.PrefixAndStructureDir);
        var structureId = Id(Get<IMoInflAffMsa>(cache, templates.Ki.Msa).InflFeatsOA!);
        var feature = AddFeatureDirect(cache, "voice", "voiced").Feature;
        IPhPhoneme phoneme = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(Get<IFsClosedFeature>(cache, feature));
            var set = cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(set);
            phoneme = cache.ServiceLocator.GetInstance<IPhPhonemeFactory>().Create();
            set.PhonemesOC.Add(phoneme);
            phoneme.FeaturesOA = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
        });
        Assert.Throws<InvalidOperationException>(() => AuthorFeatureValueComposer.Build(cache,
            new(structureId, feature)));
        var phonological = AuthorFeatureValueComposer.Build(cache, new(Id(phoneme.FeaturesOA), feature));
        ApplyOps(cache, phonological);
        Assert.Equal(feature.ToGuid(), Assert.Single(phoneme.FeaturesOA.FeatureSpecsOC).FeatureRA.Guid);
    }

    [Fact]
    public void FeatureOnlySelectionRemainsValidAndPersistsExactSpecWithoutAValue()
    {
        using var cache = templates.OpenCopy(templates.PrefixAndFeatureDir);
        var msa = templates.Ki.Msa;
        var create = Structure(msa);
        var feature = templates.Nc.Feature;
        var selection = Selection(create.EntityId!.Value, feature, structureCreator: create.OperationId);
        var proposal = Proposal(selection.Prepend(create).Reverse().ToArray());
        var dryRun = ScratchDryRun.Of(cache, proposal);
        Assert.Null(Get<IMoInflAffMsa>(cache, msa).InflFeatsOA);
        Assert.Equal(3, dryRun.ExpectedEffects.Count);
        ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "feature-only-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        new FwDataProjectLoader().SavePrivate(cache);
        using var reopened = new FwDataProjectLoader().LoadScratchCopy(cache.ProjectId.Path);
        var structure = Get<IMoInflAffMsa>(reopened, msa).InflFeatsOA!;
        var spec = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(structure.FeatureSpecsOC));
        Assert.Equal(create.EntityId.Value.ToGuid(), structure.Guid);
        Assert.Equal(selection[0].EntityId!.Value.ToGuid(), spec.Guid);
        Assert.Equal(feature.ToGuid(), spec.FeatureRA.Guid);
        Assert.Null(spec.ValueRA);
    }

    [Theory]
    [InlineData("feature-owner", false)]
    [InlineData("value-owner", false)]
    [InlineData("msa-owner", false)]
    [InlineData("structure-owner", false)]
    [InlineData("category", false)]
    [InlineData("type-membership", false)]
    [InlineData("type-owner", false)]
    [InlineData("definition", false)]
    [InlineData("feature-removed", false)]
    [InlineData("collision", false)]
    [InlineData("feature-owner", true)]
    [InlineData("value-owner", true)]
    [InlineData("category", true)]
    [InlineData("collision", true)]
    public void ReadonlyPrerequisiteDriftRefusesApplyBeforeMutation(string scenario, bool stagedStructure)
    {
        var templateDir = stagedStructure ? templates.DriftStagedDir : templates.DriftAppliedDir;
        var plan = stagedStructure ? templates.DriftStagedPlan : templates.DriftAppliedPlan;
        using var cache = templates.OpenCopy(templateDir);
        var entry = templates.Ki.Entry;
        var msa = templates.Ki.Msa;
        var otherMsa = plan.OtherMsa;
        var otherEntry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
            .Single(e => e.LexemeFormOA.Form.BestVernacularAlternative.Text == "root").Guid;
        var otherCategory = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS
            .Single(p => p.Name.BestAnalysisAlternative.Text == "other-category").Guid;
        var feature = templates.Nc.Feature;
        var values = templates.Nc.Values;
        var otherFeature = plan.OtherFeature.Feature;
        var create = plan.Create;
        var type = stagedStructure ? null! : Get<IFsFeatStrucType>(cache, templates.TypeId);
        var selection = plan.Selection;
        var proposal = plan.Proposal;
        var dryRun = plan.DryRun;
        Assert.DoesNotContain(dryRun.ExpectedEffects, effect => effect.CanonicalId == feature || effect.CanonicalId == values[0]);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            switch (scenario)
            {
                case "feature-owner": cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(Get<IFsClosedFeature>(cache, feature)); break;
                case "value-owner": Get<IFsClosedFeature>(cache, otherFeature).ValuesOC.Add(Get<IFsSymFeatVal>(cache, values[0])); break;
                case "msa-owner":
                    cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(otherEntry)
                        .MorphoSyntaxAnalysesOC.Add(Get<IMoInflAffMsa>(cache, msa));
                    break;
                case "structure-owner": Get<IMoInflAffMsa>(cache, otherMsa).InflFeatsOA = Get<IMoInflAffMsa>(cache, msa).InflFeatsOA; break;
                case "category":
                    Get<IMoInflAffMsa>(cache, msa).PartOfSpeechRA =
                        cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(otherCategory);
                    break;
                case "type-membership": type.FeaturesRS.Clear(); break;
                case "type-owner": cache.LangProject.PhFeatureSystemOA.TypesOC.Add(type); break;
                case "definition": Get<IFsClosedFeature>(cache, feature).Abbreviation.set_String(cache.DefaultAnalWs, "changed"); break;
                case "feature-removed": Get<IFsClosedFeature>(cache, feature).Delete(); break;
                case "collision":
                    var colliding = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create(selection[0].EntityId!.Value.ToGuid());
                    Get<IFsClosedFeature>(cache, otherFeature).DefaultOA = colliding;
                    break;
            }
        });
        if (scenario == "category" && !stagedStructure)
            Assert.False(Exists(cache, create.EntityId!.Value));
        var before = BaselineSemanticDigest.Compute(cache);
        Assert.Throws<PreconditionRefusal>(() => ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "feature-drift-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person));
        Assert.Equal(before, BaselineSemanticDigest.Compute(cache));
        if (scenario != "collision") Assert.False(Exists(cache, selection[0].EntityId!.Value));
        if (stagedStructure) Assert.Null(Get<IMoInflAffMsa>(cache, msa).InflFeatsOA);
        Assert.True(Exists(cache, entry));
        Assert.DoesNotContain(ProjectAppliedLog.ReadAll(cache), applied => applied.ProposalId == proposal.ProposalId.ToGuid());
    }

    [Fact]
    public void UnrelatedLexicalEditSurvivesFeatureApply()
    {
        using var cache = templates.OpenCopy(templates.PrefixAndFeatureDir);
        var msa = templates.Ki.Msa;
        var feature = templates.Nc.Feature;
        var values = templates.Nc.Values;
        var create = Structure(msa);
        var selection = Selection(create.EntityId!.Value, feature, values[0], create.OperationId);
        var proposal = Proposal(selection.Prepend(create).ToArray());
        var dryRun = ScratchDryRun.Of(cache, proposal);
        var otherEntry = AddStemDirect(cache, "unrelated", templates.Category);
        ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "feature-unrelated-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.True(Exists(cache, otherEntry));
        Assert.Equal(values[0].ToGuid(), Assert.IsAssignableFrom<IFsClosedValue>(
            Assert.Single(Get<IMoInflAffMsa>(cache, msa).InflFeatsOA!.FeatureSpecsOC)).ValueRA.Guid);
    }

    [Fact]
    public void DuplicateRawReferenceIsRefusedAtDryRunEntrypoint()
    {
        using var cache = templates.OpenCopy(templates.PrefixAndFeatureDir);
        var msa = templates.Ki.Msa;
        var feature = templates.Nc.Feature;
        var create = Structure(msa);
        var selection = Selection(create.EntityId!.Value, feature, structureCreator: create.OperationId);
        using var payload = JsonDocument.Parse($$"""{"ref":"{{feature.Value}}","ref":"{{feature.Value}}"}""");
        var duplicate = new OperationEnvelope(selection[1].OperationId, selection[1].Kind,
            target: selection[1].Target, after: payload.RootElement.Clone(), dependsOn: selection[1].DependsOn);
        Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(cache, Proposal([create, selection[0], duplicate])));
        Assert.Null(Get<IMoInflAffMsa>(cache, msa).InflFeatsOA);
    }

    [Theory]
    [InlineData("system-replaced")]
    [InlineData("category-definition")]
    [InlineData("feature-collision")]
    [InlineData("structure-collision")]
    public void AllStagedFeatureTargetsStillBindExistingExternalAnchorsAndCollisions(string scenario)
    {
        using var cache = templates.OpenCopy(templates.PrefixDir);
        var category = templates.Category;
        var plan = templates.AllStagedPlan;
        var proposal = plan.Proposal;
        var dryRun = plan.DryRun;
        var collisionMsa = scenario == "structure-collision" ? AddPrefixDirect(cache, "other", category).Msa : default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            switch (scenario)
            {
                case "system-replaced":
                    cache.LangProject.MsFeatureSystemOA = cache.ServiceLocator.GetInstance<IFsFeatureSystemFactory>().Create();
                    break;
                case "category-definition":
                    Get<IPartOfSpeech>(cache, category).Abbreviation.set_String(cache.DefaultAnalWs, "changed");
                    break;
                case "feature-collision":
                    var collision = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create(plan.FeatureId.ToGuid());
                    cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(collision);
                    break;
                case "structure-collision":
                    MoInflAffMsaInflFeatsCreateLowering.Apply(cache, Get<IMoInflAffMsa>(cache, collisionMsa), plan.StructureId.ToGuid());
                    break;
            }
        });
        var before = BaselineSemanticDigest.Compute(cache);
        Assert.Throws<PreconditionRefusal>(() => ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "staged-feature-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person));
        Assert.Equal(before, BaselineSemanticDigest.Compute(cache));
        Assert.False(Exists(cache, plan.MsaId));
        Assert.False(Exists(cache, plan.SpecId));
        Assert.DoesNotContain(ProjectAppliedLog.ReadAll(cache), applied => applied.ProposalId == proposal.ProposalId.ToGuid());
    }

    [Theory]
    [InlineData("structure")]
    [InlineData("spec")]
    [InlineData("value")]
    [InlineData("final-validation")]
    public void FailureAfterCreationOrSelectionRollsBackOneCompleteProposal(string stage)
    {
        using var cache = templates.OpenCopy(templates.PrefixAndFeatureDir);
        var entry = templates.Ki.Entry;
        var msa = templates.Ki.Msa;
        var form = templates.Ki.Form;
        var feature = templates.Nc.Feature;
        var plan = templates.FailureRollbackPlan;
        var create = plan.Create;
        var selection = plan.Selection;
        var proposal = plan.Proposal;
        var dryRun = plan.DryRun;
        var before = BaselineSemanticDigest.Compute(cache);
        var failKind = stage switch
        {
            "structure" => create.Kind,
            "spec" => selection[0].Kind,
            _ => FsClosedValueValueOperationKinds.SetValue,
        };
        Assert.Throws<InvalidOperationException>(() => ProposalApplier.Apply(cache, proposal, dryRun.Anchor,
            "feature-rollback-tests", string.Empty, SIL.Motif.Contract.Requests.ApplyModes.Person, (_, operation) =>
            {
                if (operation.Kind != failKind) return;
                if (stage == "final-validation")
                    cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(Get<IFsClosedFeature>(cache, feature));
                else throw new InvalidOperationException("injected failure after selected write");
            }));
        Assert.Equal(before, BaselineSemanticDigest.Compute(cache));
        Assert.Null(Get<IMoInflAffMsa>(cache, msa).InflFeatsOA);
        Assert.False(Exists(cache, create.EntityId!.Value));
        Assert.False(Exists(cache, selection[0].EntityId!.Value));
        Assert.True(Exists(cache, entry));
        Assert.Equal(form.ToGuid(), Get<ILexEntry>(cache, entry).LexemeFormOA.Guid);
        Assert.DoesNotContain(ProjectAppliedLog.ReadAll(cache), applied => applied.ProposalId == proposal.ProposalId.ToGuid());
    }

    [Fact]
    public void CompositionToDryRunFeatureDomainDriftRefusesTheCompletedGraph()
    {
        using var cache = templates.OpenCopy(templates.PrefixFeatureStructureDir);
        var msa = templates.Ki.Msa;
        var feature = templates.Nc.Feature;
        var values = templates.Nc.Values;
        var structureId = templates.StructureId;
        var operations = AuthorFeatureValueComposer.Build(cache, new(structureId, feature, values[0]));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(Get<IFsClosedFeature>(cache, feature)));
        Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache, Proposal(operations)));
        Assert.Empty(Get<IMoInflAffMsa>(cache, msa).InflFeatsOA!.FeatureSpecsOC);
    }

    [Fact]
    public void EquivalentStagedTargetSpellingPreservesAuthoredIdentityAndDeclaredDependencies()
    {
        using var cache = templates.OpenCopy(templates.PrefixAndFeatureDir);
        var msa = templates.Ki.Msa;
        var feature = templates.Nc.Feature;
        var structureId = CanonicalId.Mint("structure:");
        var create = new OperationEnvelope(CanonicalId.Mint(), MoInflAffMsaInflFeatsOperationKinds.CreateInflFeats,
            target: msa, entityId: structureId, after: JsonSerializer.SerializeToElement(new { }));
        var selection = Selection(CanonicalId.FromGuid(structureId.ToGuid()), feature, structureCreator: create.OperationId);
        var proposal = Proposal(selection.Prepend(create).Reverse().ToArray());
        var dryRun = ScratchDryRun.Of(cache, proposal);
        ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "feature-identity-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.Equal(structureId.ToGuid(), Get<IMoInflAffMsa>(cache, msa).InflFeatsOA!.Guid);
        Assert.True(structureId.SpellingEquals(create.EntityId!.Value));
    }

    [Fact]
    public void CompositionToDryRunValidOwnerMovePreservesTheExactStructureTarget()
    {
        using var cache = templates.OpenCopy(templates.OwnerMoveDir);
        var msa = templates.Ki.Msa;
        var otherMsa = templates.Vi.Msa;
        var feature = templates.Nc.Feature;
        var values = templates.Nc.Values;
        var structureId = templates.StructureId;
        var structure = Get<IMoInflAffMsa>(cache, msa).InflFeatsOA!;
        var operations = AuthorFeatureValueComposer.Build(cache, new(Id(structure), feature, values[0]));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            Get<IMoInflAffMsa>(cache, otherMsa).InflFeatsOA = structure);
        var proposal = Proposal(operations);
        var dryRun = ScratchDryRun.Of(cache, proposal);
        Assert.Empty(structure.FeatureSpecsOC);
        Assert.All(operations.Where(operation => operation.EntityId is not null),
            operation => Assert.Equal(Id(structure), operation.Target));
        ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "feature-owner-move-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.Null(Get<IMoInflAffMsa>(cache, msa).InflFeatsOA);
        Assert.Equal(structureId.ToGuid(), Get<IMoInflAffMsa>(cache, otherMsa).InflFeatsOA!.Guid);
        var spec = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(structure.FeatureSpecsOC));
        Assert.Equal(feature.ToGuid(), spec.FeatureRA.Guid);
        Assert.Equal(values[0].ToGuid(), spec.ValueRA.Guid);
    }

    [Fact]
    public void PriorProjectionEvidenceRefusesFeatureApplyAndFreshDryRunReplacesIt()
    {
        using var cache = templates.OpenCopy(templates.PrefixAndFeatureDir);
        var msa = templates.Ki.Msa;
        var create = Structure(msa);
        var feature = templates.Nc.Feature;
        var values = templates.Nc.Values;
        var selection = Selection(create.EntityId!.Value, feature, values[0], create.OperationId);
        var proposal = Proposal(selection.Prepend(create).ToArray());
        var evaluated = ScratchDryRun.Of(cache, proposal);
        Assert.Equal(SnapshotFields.ProjectionVersion, evaluated.Anchor.ProjectionVersion);
        var obsolete = evaluated.Anchor with { ProjectionVersion = "7" };
        var before = BaselineSemanticDigest.Compute(cache);
        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(cache, proposal, obsolete, "feature-projection-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person));
        Assert.Contains("projection version 7", refusal.Message);
        Assert.Contains("version " + SnapshotFields.ProjectionVersion, refusal.Message);
        Assert.Contains("fresh Dry Run", refusal.Message);
        Assert.Equal(before, BaselineSemanticDigest.Compute(cache));
        Assert.Null(Get<IMoInflAffMsa>(cache, msa).InflFeatsOA);
        Assert.False(Exists(cache, selection[0].EntityId!.Value));
        Assert.DoesNotContain(ProjectAppliedLog.ReadAll(cache), applied => applied.ProposalId == proposal.ProposalId.ToGuid());
        var recaptured = ScratchDryRun.Of(cache, proposal);
        Assert.Equal(SnapshotFields.ProjectionVersion, recaptured.Anchor.ProjectionVersion);
        ProposalApplier.Apply(cache, proposal, recaptured.Anchor, "feature-projection-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.Equal(create.EntityId.Value.ToGuid(), Get<IMoInflAffMsa>(cache, msa).InflFeatsOA!.Guid);
        Assert.Equal(selection[0].EntityId!.Value.ToGuid(), Assert.Single(Get<IMoInflAffMsa>(cache, msa).InflFeatsOA!.FeatureSpecsOC).Guid);
    }
}
