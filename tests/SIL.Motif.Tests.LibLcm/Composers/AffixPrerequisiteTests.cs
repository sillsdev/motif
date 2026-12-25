using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;
using DryRunModel = SIL.Motif.Model.DryRun.DryRun;

namespace SIL.Motif.Tests.Composers;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class AffixPrerequisiteTests(
    PristineProjectFixture pristine,
    AffixPrerequisiteTests.SharedAffixPrerequisiteFixture shared)
    : IClassFixture<AffixPrerequisiteTests.SharedAffixPrerequisiteFixture>
{
    /// <summary>Builds shared prerequisite snapshots once via direct handlers and restores them safely.</summary>
    public sealed class SharedAffixPrerequisiteFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-affix-prerequisite-");
        private readonly string _workDir;
        private readonly string _referencesSnapshotDir;
        private readonly string _existingSoundSnapshotDir;
        private readonly string _stagedSoundSnapshotDir;
        private ReferencesSnapshot? _references;
        private SoundSnapshot? _existingSound;
        private SoundSnapshot? _stagedSound;

        public SharedAffixPrerequisiteFixture()
        {
            _workDir = Path.Combine(_root, "work");
            _referencesSnapshotDir = Path.Combine(_root, "references-snapshot");
            _existingSoundSnapshotDir = Path.Combine(_root, "sound-existing-snapshot");
            _stagedSoundSnapshotDir = Path.Combine(_root, "sound-staged-snapshot");
        }

        internal (LcmCache Cache, ReferencesSnapshot State) OpenReferences(PristineProjectFixture pristine)
        {
            if (_references is null)
                _references = BuildReferencesSnapshot(pristine, _referencesSnapshotDir);
            var cache = RestoreAndOpen(_referencesSnapshotDir, _references.FwDataName);
            return (cache, _references);
        }

        internal (LcmCache Cache, SoundSnapshot State) OpenSound(PristineProjectFixture pristine, bool staged)
        {
            var snapshotDir = staged ? _stagedSoundSnapshotDir : _existingSoundSnapshotDir;
            var state = staged ? _stagedSound : _existingSound;
            if (state is null)
            {
                state = BuildSoundSnapshot(pristine, staged, snapshotDir);
                if (staged) _stagedSound = state;
                else _existingSound = state;
            }
            var cache = RestoreAndOpen(snapshotDir, state.FwDataName);
            return (cache, state);
        }

        private ReferencesSnapshot BuildReferencesSnapshot(
            PristineProjectFixture pristine,
            string snapshotDir)
        {
            string sourceDir;
            string fwDataName;
            CanonicalId category;
            CanonicalId cls;
            CanonicalId env;
            IReadOnlyList<OperationEnvelope> operations;
            Proposal proposal;
            DryRunModel dryRun;
            using (var cache = pristine.NewScratch())
            {
                category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
                cls = AddInflectionClassDirect(cache, category, "one");
                env = AddEnvironment(cache, "context");
                operations = AuthorLexicalEntryComposer.Build(cache, new("m", Vern(cache),
                    MorphType(MoMorphTypeTags.kguidMorphPrefix), "one", Anal(cache),
                    new(LexicalEntryMsaKind.Inflectional, category),
                    InflectionClasses: [cls], Environments: [env]));
                proposal = Proposal(operations);
                dryRun = ScratchDryRun.Of(cache, proposal);
                sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
                fwDataName = Path.GetFileName(cache.ProjectId.Path);
            }
            // Cache is disposed above so no .fwdata.lock is held when snapshotting.
            SnapshotDirectoryAtomic(sourceDir, snapshotDir);
            return new ReferencesSnapshot(fwDataName, category, cls, env, operations, proposal, dryRun);
        }

        private SoundSnapshot BuildSoundSnapshot(
            PristineProjectFixture pristine,
            bool staged,
            string snapshotDir)
        {
            string sourceDir;
            string fwDataName;
            CanonicalId phone;
            CanonicalId other;
            CanonicalId cls;
            CanonicalId env;
            CanonicalId entry;
            Proposal proposal;
            DryRunModel dryRun;
            using (var cache = pristine.NewScratch())
            {
                var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
                phone = Created(ApplyDirect(cache, AuthorPhonemeComposer.Build(cache,
                    new("vowel", ["a"]))), PhPhonemeSetPhonemesOperationKinds.Create);
                other = Created(ApplyDirect(cache, AuthorPhonemeComposer.Build(cache,
                    new("other vowel", ["i"]))), PhPhonemeSetPhonemesOperationKinds.Create);
                cls = Created(ApplyDirect(cache, AuthorNaturalClassComposer.Build(cache,
                    new("vowels", "V", [phone]))), PhPhonDataNaturalClassesOperationKinds.Create);
                var envOps = AuthorEnvironmentComposer.Build(cache,
                    new("after vowel", [new(NaturalClass: cls)], []));
                env = envOps.Single(operation =>
                    operation.Kind == PhPhonDataEnvironmentsOperationKinds.Create).EntityId!.Value;
                if (!staged) ExecuteDirect(cache, envOps);
                (entry, _, _) = AddInflectionalPrefixDirect(cache, "m", category);
                if (staged)
                {
                    var form = CanonicalId.Mint();
                    var create = new OperationEnvelope(CanonicalId.Mint(),
                        LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms,
                        target: entry, entityId: form,
                        after: JsonSerializer.SerializeToElement(new
                        {
                            morphType = MorphType(MoMorphTypeTags.kguidMorphPrefix).Value,
                            ws = Vern(cache),
                            text = "mw"
                        }));
                    var link = new OperationEnvelope(CanonicalId.Mint(),
                        MoAffixAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv, target: form,
                        after: JsonSerializer.SerializeToElement(new { member = env.Value }),
                        dependsOn: [new(create.OperationId), new(envOps[0].OperationId)]);
                    proposal = Proposal(envOps.Concat([create, link]).ToArray());
                }
                else
                {
                    proposal = Proposal(AuthorAlternateFormComposer.Build(cache,
                        new(entry, "mw", Vern(cache),
                            MorphType(MoMorphTypeTags.kguidMorphPrefix), [env])));
                }
                dryRun = ScratchDryRun.Of(cache, proposal);
                sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
                fwDataName = Path.GetFileName(cache.ProjectId.Path);
            }
            // Cache is disposed above so no .fwdata.lock is held when snapshotting.
            SnapshotDirectoryAtomic(sourceDir, snapshotDir);
            return new SoundSnapshot(fwDataName, phone, other, cls, env, entry, proposal, dryRun);
        }

        private LcmCache RestoreAndOpen(string snapshotDir, string fwDataName)
        {
            QuiesceAllDatabases(_workDir);
            if (Directory.Exists(_workDir))
                Directory.Delete(_workDir, recursive: true);
            DeleteOrphanSidecarsIn(snapshotDir, _workDir);
            CopyDirectory(snapshotDir, _workDir);
            return new FwDataProjectLoader().LoadPrivateCache(Path.Combine(_workDir, fwDataName));
        }

        private static void DeleteOrphanSidecarsIn(string snapshotDir, string workDir)
        {
            foreach (var sourceDb in Directory.EnumerateFiles(
                         snapshotDir, "*.motif.db", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(snapshotDir, sourceDb);
                StoreFiles.DeleteOrphanSidecars(Path.Combine(workDir, relative));
            }
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string targetDir)
        {
            CheckpointMotifDatabases(sourceDir);
            var stagingDir = targetDir + ".staging";
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                if (Directory.Exists(targetDir))
                    Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static void CheckpointMotifDatabases(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var databasePath in Directory.EnumerateFiles(
                             root, pattern, SearchOption.AllDirectories))
                {
                    StoreFiles.Quiesce(databasePath);
                    if (databasePath.EndsWith(".motif.db", StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(databasePath))
                        MotifDatabase.CheckpointHeldExclusively(databasePath);
                }
        }

        private static void QuiesceAllDatabases(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var databasePath in Directory.EnumerateFiles(
                             root, pattern, SearchOption.AllDirectories))
                {
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            QuiesceAllDatabases(_root);
            TryDeleteDirectory(_root);
        }
    }

    internal sealed record ReferencesSnapshot(
        string FwDataName,
        CanonicalId Category,
        CanonicalId InflectionClass,
        CanonicalId Environment,
        IReadOnlyList<OperationEnvelope> Operations,
        Proposal Proposal,
        DryRunModel DryRun);

    internal sealed record SoundSnapshot(
        string FwDataName,
        CanonicalId Phone,
        CanonicalId Other,
        CanonicalId NaturalClass,
        CanonicalId Environment,
        CanonicalId Entry,
        Proposal Proposal,
        DryRunModel DryRun);

    [Theory]
    [InlineData("class")]
    [InlineData("category")]
    [InlineData("environment")]
    public void ReferencesOnNewTargetsBindTheirExistingPrerequisites(string changed)
    {
        var (cache, state) = shared.OpenReferences(pristine);
        using var _ = cache;
        var category = state.Category;
        var cls = state.InflectionClass;
        var env = state.Environment;
        var operations = state.Operations;
        var proposal = state.Proposal;
        var dryRun = state.DryRun;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            switch (changed)
            {
                case "class": Get<IMoInflClass>(cache, cls).Name.set_String(cache.DefaultAnalWs, "two"); break;
                case "category": Get<IPartOfSpeech>(cache, category).Name.set_String(cache.DefaultAnalWs, "changed"); break;
                default: Get<IPhEnvironment>(cache, env).Name.set_String(cache.DefaultAnalWs, "changed"); break;
            }
        });
        var digest = BaselineSemanticDigest.Compute(cache);
        Assert.Throws<PreconditionRefusal>(() => ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "prerequisite-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person));
        Assert.Equal(digest, BaselineSemanticDigest.Compute(cache));
        Assert.False(Exists(cache, Created(proposal, LexDbEntriesOperationKinds.Create)));
        ApplyOps(cache, operations);
    }

    [Fact]
    public void UnrelatedLexicalEditDoesNotInvalidateAnAlternate()
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var (entry, _, _) = AddInflectionalPrefixDirect(cache, "m", category);
        var (other, _, _) = AddStemDirect(cache, "tu", category);
        var proposal = Proposal(AuthorAlternateFormComposer.Build(cache,
            new(entry, "mw", Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix))));
        var dryRun = ScratchDryRun.Of(cache, proposal);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            Get<ILexEntry>(cache, other).LexemeFormOA.Form.set_String(cache.DefaultVernWs, "new"));
        ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "prerequisite-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.Equal("new", Get<ILexEntry>(cache, other).LexemeFormOA.Form.get_String(cache.DefaultVernWs).Text);
    }
    [Theory]
    [InlineData("membership", false)]
    [InlineData("code", false)]
    [InlineData("pattern", false)]
    [InlineData("firstSet", false)]
    [InlineData("defaultVernacular", false)]
    [InlineData("membership", true)]
    [InlineData("code", true)]
    public void SoundMeaningChangesInvalidateExistingOrStagedConditions(string changed, bool staged)
    {
        var (cache, state) = shared.OpenSound(pristine, staged);
        using var _ = cache;
        var phone = state.Phone;
        var other = state.Other;
        var cls = state.NaturalClass;
        var env = state.Environment;
        var entry = state.Entry;
        var proposal = state.Proposal;
        var dryRun = state.DryRun;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            switch (changed)
            {
                case "membership": Get<IPhNCSegments>(cache, cls).SegmentsRC.Add(Get<IPhPhoneme>(cache, other)); break;
                case "code": Get<IPhPhoneme>(cache, phone).CodesOS[0].Representation.set_String(cache.DefaultVernWs, "e"); break;
                case "pattern": Get<IPhEnvironment>(cache, env).StringRepresentation =
                    SIL.LCModel.Core.Text.TsStringUtils.MakeString("/ _ [V]", cache.DefaultVernWs); break;
                case "defaultVernacular":
                    cache.ServiceLocator.WritingSystemManager.GetOrSet("qaa-x-other", out var writingSystem);
                    cache.ServiceLocator.WritingSystems.VernacularWritingSystems.Add(writingSystem);
                    cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.Insert(0, writingSystem);
                    break;
                default:
                    var set = cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create();
                    cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Insert(0, set);
                    break;
            }
        });
        Assert.Throws<PreconditionRefusal>(() => ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "sound-prerequisite-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person));
        Assert.Empty(Get<ILexEntry>(cache, entry).AlternateFormsOS);
    }

    [Fact]
    public void FeatureValuesInvalidateExistingAndStagedEnvironmentPrerequisites()
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var (selected, otherValue) = AddPhonologicalFeatureValues(cache);
        var phonemeProposal = ApplyDirect(cache, AuthorPhonemeComposer.Build(cache,
            new("feature-bearing phoneme", ["a"], [selected])));
        var phoneme = Created(phonemeProposal, PhPhonemeSetPhonemesOperationKinds.Create);
        var classProposal = ApplyDirect(cache, AuthorNaturalClassComposer.Build(cache,
            new("feature class", "V", Features: [selected])));
        var naturalClass = Created(classProposal, PhPhonDataNaturalClassesOperationKinds.Create);
        AssertClosedValue(Get<IPhPhoneme>(cache, phoneme).FeaturesOA!, selected.Feature, selected.Value);
        AssertClosedValue(Get<IPhNCFeatures>(cache, naturalClass).FeaturesOA!, selected.Feature, selected.Value);

        var existingEnvironmentProposal = ApplyDirect(cache, AuthorEnvironmentComposer.Build(cache,
            new("existing feature-class environment", [new(NaturalClass: naturalClass)], [])));
        var existingEnvironment = Created(existingEnvironmentProposal, PhPhonDataEnvironmentsOperationKinds.Create);
        var (existingEntry, _, _) = AddInflectionalPrefixDirect(cache, "m", category);
        var existingProposal = Proposal(AuthorAlternateFormComposer.Build(cache,
            new(existingEntry, "mw", Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), [existingEnvironment])));
        var existingForm = Created(existingProposal, LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms);
        var existingDryRun = ScratchDryRun.Of(cache, existingProposal);
        ChangeClosedValue(cache, Get<IPhNCFeatures>(cache, naturalClass).FeaturesOA!, selected.Feature, otherValue);
        var beforeExistingRefusal = BaselineSemanticDigest.Compute(cache);
        Assert.Throws<PreconditionRefusal>(() => ProposalApplier.Apply(cache, existingProposal,
            existingDryRun.Anchor, "feature-prerequisite-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person));
        Assert.Equal(beforeExistingRefusal, BaselineSemanticDigest.Compute(cache));
        Assert.False(Exists(cache, existingForm));
        Assert.Empty(Get<ILexEntry>(cache, existingEntry).AlternateFormsOS);
        var freshExistingDryRun = ScratchDryRun.Of(cache, existingProposal);
        Assert.Equal(beforeExistingRefusal, BaselineSemanticDigest.Compute(cache));
        Assert.False(ProposalApplier.Apply(cache, existingProposal, freshExistingDryRun.Anchor,
            "feature-prerequisite-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person).AlreadyApplied);
        AssertAlternateReadback(cache, existingEntry, existingForm, existingEnvironment, "mw");
        AssertClosedValue(Get<IPhNCFeatures>(cache, naturalClass).FeaturesOA!, selected.Feature, otherValue);

        var (stagedEntry, _, _) = AddInflectionalPrefixDirect(cache, "n", category);
        var stagedEnvironmentOperations = AuthorEnvironmentComposer.Build(cache,
            new("staged feature-class environment", [new(NaturalClass: naturalClass)], []));
        var stagedEnvironmentCreate = Assert.Single(stagedEnvironmentOperations,
            operation => operation.Kind == PhPhonDataEnvironmentsOperationKinds.Create);
        var stagedEnvironment = stagedEnvironmentCreate.EntityId!.Value;
        var stagedAlternateOperations = AuthorAlternateFormComposer.Build(cache,
            new(stagedEntry, "nw", Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix)));
        var stagedAlternateCreate = Assert.Single(stagedAlternateOperations,
            operation => operation.Kind == LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms);
        var stagedForm = stagedAlternateCreate.EntityId!.Value;
        var environmentLink = new SIL.Motif.Contract.Model.OperationEnvelope(CanonicalId.Mint(),
            MoAffixAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv, target: stagedForm,
            after: JsonSerializer.SerializeToElement(new { member = stagedEnvironment.Value }),
            dependsOn: [new(stagedAlternateCreate.OperationId), new(stagedEnvironmentCreate.OperationId)]);
        var stagedProposal = Proposal(stagedEnvironmentOperations
            .Concat(stagedAlternateOperations).Append(environmentLink).ToArray());
        var stagedDryRun = ScratchDryRun.Of(cache, stagedProposal);
        ChangeClosedValue(cache, Get<IPhPhoneme>(cache, phoneme).FeaturesOA!, selected.Feature, otherValue);
        var beforeStagedRefusal = BaselineSemanticDigest.Compute(cache);
        Assert.Throws<PreconditionRefusal>(() => ProposalApplier.Apply(cache, stagedProposal,
            stagedDryRun.Anchor, "feature-prerequisite-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person));
        Assert.Equal(beforeStagedRefusal, BaselineSemanticDigest.Compute(cache));
        Assert.False(Exists(cache, stagedEnvironment));
        Assert.False(Exists(cache, stagedForm));
        Assert.Empty(Get<ILexEntry>(cache, stagedEntry).AlternateFormsOS);
        var freshStagedDryRun = ScratchDryRun.Of(cache, stagedProposal);
        Assert.Equal(beforeStagedRefusal, BaselineSemanticDigest.Compute(cache));
        Assert.False(ProposalApplier.Apply(cache, stagedProposal, freshStagedDryRun.Anchor,
            "feature-prerequisite-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person).AlreadyApplied);
        AssertAlternateReadback(cache, stagedEntry, stagedForm, stagedEnvironment, "nw");
        Assert.Equal("/ [V] _", Get<IPhEnvironment>(cache, stagedEnvironment).StringRepresentation.Text);
        AssertClosedValue(Get<IPhPhoneme>(cache, phoneme).FeaturesOA!, selected.Feature, otherValue);
    }

    [Fact]
    public void AnIncumbentRestrictionDefinitionIsBoundWhenAddingAnUnrestrictedAlternate()
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var cls = AddInflectionClassDirect(cache, category, "one");
        var entry = Created(ApplyDirect(cache, AuthorLexicalEntryComposer.Build(cache, new("m", Vern(cache),
            MorphType(MoMorphTypeTags.kguidMorphPrefix), "one", Anal(cache),
            new(LexicalEntryMsaKind.Inflectional, category), InflectionClasses: [cls]))), LexDbEntriesOperationKinds.Create);
        var proposal = Proposal(AuthorAlternateFormComposer.Build(cache,
            new(entry, "mw", Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix))));
        var dryRun = ScratchDryRun.Of(cache, proposal);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            Get<IMoInflClass>(cache, cls).Name.set_String(cache.DefaultAnalWs, "changed"));
        Assert.Throws<PreconditionRefusal>(() => ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "incumbent-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person));
        Assert.Empty(Get<ILexEntry>(cache, entry).AlternateFormsOS);
    }

    private static void ExecuteDirect(LcmCache cache, IReadOnlyList<OperationEnvelope> operations) =>
        SoundSystemComposerTests.ExecuteHandlers(cache, operations);

    private static Proposal ApplyDirect(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var proposal = Proposal(operations);
        ExecuteDirect(cache, operations);
        return proposal;
    }

    private static CanonicalId AddInflectionClassDirect(LcmCache cache, CanonicalId category, string name) =>
        Created(ApplyDirect(cache, AuthorInflectionClassComposer.Build(cache, new(category, name, Anal(cache)))),
            PartOfSpeechInflectionClassesOperationKinds.Create);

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

    private static (PhonologicalFeatureValue Selected, CanonicalId OtherValue) AddPhonologicalFeatureValues(
        LcmCache cache)
    {
        IFsClosedFeature feature = null!;
        IFsSymFeatVal selected = null!;
        IFsSymFeatVal other = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            feature = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(feature);
            selected = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            other = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(selected);
            feature.ValuesOC.Add(other);
        });
        return (new(CanonicalId.FromGuid(feature.Guid), CanonicalId.FromGuid(selected.Guid)),
            CanonicalId.FromGuid(other.Guid));
    }

    private static void AssertClosedValue(IFsFeatStruc structure, CanonicalId feature,
        CanonicalId value)
    {
        var specification = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(structure.FeatureSpecsOC));
        Assert.Equal(feature.ToGuid(), specification.FeatureRA.Guid);
        Assert.Equal(value.ToGuid(), specification.ValueRA.Guid);
    }

    private static void ChangeClosedValue(LcmCache cache, IFsFeatStruc structure, CanonicalId feature,
        CanonicalId value)
    {
        var specification = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(structure.FeatureSpecsOC));
        var featureGuid = specification.FeatureRA.Guid;
        var specificationGuid = specification.Guid;
        Assert.Equal(feature.ToGuid(), featureGuid);
        var newValue = Get<IFsSymFeatVal>(cache, value);
        Assert.NotNull(newValue.Owner);
        Assert.Equal(featureGuid, newValue.Owner!.Guid);
        Assert.NotEqual(specification.ValueRA.Guid, newValue.Guid);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            specification.ValueRA = newValue);
        Assert.Equal(featureGuid, specification.FeatureRA.Guid);
        Assert.Equal(specificationGuid, specification.Guid);
        Assert.Equal(value.ToGuid(), specification.ValueRA.Guid);
    }

    private static void AssertAlternateReadback(LcmCache cache, CanonicalId entryId, CanonicalId formId,
        CanonicalId environmentId, string expectedForm)
    {
        var alternate = Assert.IsAssignableFrom<IMoAffixAllomorph>(
            Assert.Single(Get<ILexEntry>(cache, entryId).AlternateFormsOS));
        Assert.Equal(formId.ToGuid(), alternate.Guid);
        Assert.Equal(expectedForm, alternate.Form.get_String(cache.DefaultVernWs)?.Text);
        Assert.Equal(environmentId.ToGuid(), Assert.Single(alternate.PhoneEnvRC).Guid);
    }

}
