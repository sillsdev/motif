using SIL.Motif.Host;
using SIL.Motif.Runner.Execution;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Model.Receipts;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;
using static SIL.Motif.Tests.Composers.InflFeatsTestSupport;
using DryRunModel = SIL.Motif.Model.DryRun.DryRun;

namespace SIL.Motif.Tests.Composers;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class InflFeatsReviewSafetyTests(
    PristineProjectFixture pristine,
    InflFeatsReviewSafetyTests.Templates templates)
    : IClassFixture<InflFeatsReviewSafetyTests.Templates>
{
    /// <summary>Builds shared FieldWorks snapshots and precomputed dry-run plans once per class.</summary>
    public sealed class Templates : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-inflfeats-review-");
        private readonly PristineProjectFixture _pristine;
        private readonly CanonicalId _category;
        private int _next;

        private ClosedDomainPlan? _closedDomainStaged;
        private ClosedDomainPlan? _closedDomainApplied;
        private NativeComplexBase? _nativeComplexBase;
        private ClosedSiblingPlan? _closedSiblingCreate;
        private ClosedSiblingPlan? _closedSiblingSelected;
        private InvalidSelectionFixture? _invalidSelection;

        public Templates(PristineProjectFixture pristine)
        {
            _pristine = pristine;
            _category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
            Directory.CreateDirectory(_root);
        }

        internal CanonicalId Category => _category;

        internal ClosedDomainPlan GetClosedDomain(bool stagedStructure)
        {
            if (_closedDomainStaged is null)
            {
                var cache = _pristine.NewScratch();
                try
                {
                    var (_, msa, _) = AddPrefixDirect(cache, "ki", _category);
                    var (feature, values) = AddFeatureDirect(cache, "nc", "seven", "eight");
                    var create = Structure(msa);
                    var selection = Selection(create.EntityId!.Value, feature, structureCreator: create.OperationId);
                    var proposal = Proposal(selection.Prepend(create).ToArray());
                    var dryRun = ScratchDryRun.Of(cache, proposal);
                    var fwDataName = SaveAndSnapshot(cache, "closed-domain-staged");
                    _closedDomainStaged = new(Path.Combine(_root, "closed-domain-staged"), fwDataName,
                        msa, feature, values, create, selection, proposal, dryRun);
                }
                catch
                {
                    if (!cache.IsDisposed) cache.Dispose();
                    throw;
                }
            }

            if (stagedStructure) return _closedDomainStaged;

            if (_closedDomainApplied is null)
            {
                var staged = _closedDomainStaged;
                var cache = OpenCopy(staged.TemplateDir, staged.FwDataName);
                try
                {
                    SoundSystemComposerTests.ExecuteHandlers(cache, [staged.Create]);
                    var selection = AuthorFeatureValueComposer.Build(
                        cache, new(staged.Create.EntityId!.Value, staged.Feature)).ToArray();
                    var proposal = Proposal(selection);
                    var dryRun = ScratchDryRun.Of(cache, proposal);
                    var fwDataName = SaveAndSnapshot(cache, "closed-domain-applied");
                    _closedDomainApplied = new(Path.Combine(_root, "closed-domain-applied"), fwDataName,
                        staged.Msa, staged.Feature, staged.Values, staged.Create, selection, proposal, dryRun);
                }
                catch
                {
                    if (!cache.IsDisposed) cache.Dispose();
                    throw;
                }
            }

            return _closedDomainApplied;
        }

        internal NativeComplexBase GetNativeComplexBase()
        {
            if (_nativeComplexBase is not null) return _nativeComplexBase;
            var cache = _pristine.NewScratch();
            try
            {
                var (entry, msa, form) = AddPrefixDirect(cache, "ki", _category);
                var (feature, values) = AddFeatureDirect(cache, "nc", "seven");
                var incumbent = AddNativeComplexRequirement(cache, msa, feature, values[0]);
                var fwDataName = SaveAndSnapshot(cache, "native-complex-base");
                _nativeComplexBase = new(Path.Combine(_root, "native-complex-base"), fwDataName,
                    entry, msa, form, feature, values, incumbent);
                return _nativeComplexBase;
            }
            catch
            {
                if (!cache.IsDisposed) cache.Dispose();
                throw;
            }
        }

        internal ClosedSiblingPlan GetClosedSibling(bool preselected)
        {
            if (_closedSiblingCreate is null)
            {
                var cache = _pristine.NewScratch();
                try
                {
                    var (_, msa, _) = AddPrefixDirect(cache, "ki", _category);
                    var (nestedFeature, nestedValues) = AddFeatureDirect(cache, "nc", "seven");
                    var (feature, values) = AddFeatureDirect(cache, "number", "singular", "plural");
                    var create = Structure(msa);
                    SoundSystemComposerTests.ExecuteHandlers(cache, [create]);
                    var selection = Selection(create.EntityId!.Value, feature, values[0]);
                    var incumbent = AddNativeComplexRequirement(cache, msa, nestedFeature, nestedValues[0]);
                    var fwDataName = SaveAndSnapshot(cache, "closed-sibling-create");
                    _closedSiblingCreate = new(Path.Combine(_root, "closed-sibling-create"), fwDataName,
                        msa, nestedFeature, nestedValues, feature, values, create, selection, incumbent);
                }
                catch
                {
                    if (!cache.IsDisposed) cache.Dispose();
                    throw;
                }
            }

            if (!preselected) return _closedSiblingCreate;

            if (_closedSiblingSelected is null)
            {
                var basis = _closedSiblingCreate;
                var cache = OpenCopy(basis.TemplateDir, basis.FwDataName);
                try
                {
                    SoundSystemComposerTests.ExecuteHandlers(cache, basis.Selection);
                    var fwDataName = SaveAndSnapshot(cache, "closed-sibling-selected");
                    _closedSiblingSelected = basis with
                    {
                        TemplateDir = Path.Combine(_root, "closed-sibling-selected"),
                        FwDataName = fwDataName,
                    };
                }
                catch
                {
                    if (!cache.IsDisposed) cache.Dispose();
                    throw;
                }
            }

            return _closedSiblingSelected;
        }

        internal InvalidSelectionFixture GetInvalidSelection()
        {
            if (_invalidSelection is not null) return _invalidSelection;
            var cache = _pristine.NewScratch();
            try
            {
                var (_, msa, _) = AddPrefixDirect(cache, "ki", _category);
                var (feature, values) = AddFeatureDirect(cache, "nc", "seven");
                var (otherFeature, otherValues) = AddFeatureDirect(cache, "number", "plural");
                var incumbent = AddNativeComplexRequirement(cache, msa, feature, values[0]);
                _invalidSelection = new(cache, msa, feature, values, otherFeature, otherValues, incumbent);
                return _invalidSelection;
            }
            catch
            {
                if (!cache.IsDisposed) cache.Dispose();
                throw;
            }
        }

        internal LcmCache OpenCopy(string templateDir, string fwDataName)
        {
            var dir = Path.Combine(_root, "copy-" + Interlocked.Increment(ref _next));
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            PristineProjectFixture.CopyFieldWorksProjectFiles(templateDir, dir);
            return new FwDataProjectLoader().LoadPrivateCache(Path.Combine(dir, fwDataName));
        }

        private string SaveAndSnapshot(LcmCache cache, string templateKey)
        {
            new FwDataProjectLoader().SavePrivate(cache);
            var fwDataName = Path.GetFileName(cache.ProjectId.Path);
            var sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
            cache.Dispose();
            // Copy only after disposing the cache so Windows hits no lock on .fwdata.
            var targetDir = Path.Combine(_root, templateKey);
            var stagingDir = targetDir + ".staging";
            if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true);
            try
            {
                PristineProjectFixture.CopyFieldWorksProjectFiles(sourceDir, stagingDir);
                if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
            return fwDataName;
        }

        private static void TryDeleteDirectory(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            if (_invalidSelection is { Cache.IsDisposed: false } invalid)
                invalid.Cache.Dispose();
            TryDeleteDirectory(_root);
        }
    }

    internal sealed record ClosedDomainPlan(
        string TemplateDir, string FwDataName, CanonicalId Msa, CanonicalId Feature, CanonicalId[] Values,
        OperationEnvelope Create, OperationEnvelope[] Selection, Proposal Proposal, DryRunModel DryRun);

    internal sealed record NativeComplexBase(
        string TemplateDir, string FwDataName, CanonicalId Entry, CanonicalId Msa, CanonicalId Form,
        CanonicalId Feature, CanonicalId[] Values, NativeComplexRequirement Incumbent);

    internal sealed record ClosedSiblingPlan(
        string TemplateDir, string FwDataName, CanonicalId Msa, CanonicalId NestedFeature,
        CanonicalId[] NestedValues, CanonicalId Feature, CanonicalId[] Values,
        OperationEnvelope Create, OperationEnvelope[] Selection, NativeComplexRequirement Incumbent);

    internal sealed record InvalidSelectionFixture(
        LcmCache Cache, CanonicalId Msa, CanonicalId Feature, CanonicalId[] Values,
        CanonicalId OtherFeature, CanonicalId[] OtherValues, NativeComplexRequirement Incumbent);

    [Theory]
    [InlineData("value-added", false)]
    [InlineData("value-removed", false)]
    [InlineData("value-abbreviation", false)]
    [InlineData("value-name", false)]
    [InlineData("value-added", true)]
    [InlineData("value-removed", true)]
    [InlineData("value-abbreviation", true)]
    [InlineData("value-name", true)]
    public void FeatureOnlySelectionBindsTheWholeClosedDomainUntilFreshDryRun(string drift, bool stagedStructure)
    {
        var plan = templates.GetClosedDomain(stagedStructure);
        using var cache = templates.OpenCopy(plan.TemplateDir, plan.FwDataName);
        var (msa, feature, values, selection, proposal, dryRun) =
            (plan.Msa, plan.Feature, plan.Values, plan.Selection, plan.Proposal, plan.DryRun);
        Assert.DoesNotContain(dryRun.ExpectedEffects, effect =>
            effect.CanonicalId == feature || values.Contains(effect.CanonicalId));
        var domain = Get<IFsClosedFeature>(cache, feature);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            switch (drift)
            {
                case "value-added":
                    var added = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
                    domain.ValuesOC.Add(added);
                    added.Name.set_String(cache.DefaultAnalWs, "nine");
                    added.Abbreviation.set_String(cache.DefaultAnalWs, "nine");
                    break;
                case "value-removed": Get<IFsSymFeatVal>(cache, values[1]).Delete(); break;
                case "value-abbreviation":
                    Get<IFsSymFeatVal>(cache, values[1]).Abbreviation.set_String(cache.DefaultAnalWs, "changed");
                    break;
                case "value-name":
                    Get<IFsSymFeatVal>(cache, values[1]).Name.set_String(cache.DefaultAnalWs, "changed");
                    break;
            }
        });
        var postDriftDigest = BaselineSemanticDigest.Compute(cache);
        var postDriftMembers = domain.ValuesOC.Select(value => value.Guid).Order().ToArray();
        var appliedBefore = ProjectAppliedLog.ReadAll(cache).ToArray();
        Receipt? receipt = null;
        Assert.Throws<PreconditionRefusal>(() =>
        {
            receipt = ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "closed-domain-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        });
        Assert.Null(receipt);
        Assert.Equal(postDriftDigest, BaselineSemanticDigest.Compute(cache));
        Assert.Equal(postDriftMembers, domain.ValuesOC.Select(value => value.Guid).Order().ToArray());
        Assert.Equal(appliedBefore, ProjectAppliedLog.ReadAll(cache).ToArray());
        Assert.False(Exists(cache, selection[0].EntityId!.Value));
        if (stagedStructure) Assert.Null(Get<IMoInflAffMsa>(cache, msa).InflFeatsOA);
        else Assert.Empty(Get<IMoInflAffMsa>(cache, msa).InflFeatsOA!.FeatureSpecsOC);

        var fresh = ScratchDryRun.Of(cache, proposal);
        var applied = ProposalApplier.Apply(cache, proposal, fresh.Anchor, "closed-domain-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.False(applied.AlreadyApplied);
        Assert.DoesNotContain(applied.ActualEffects, effect =>
            effect.CanonicalId == feature || domain.ValuesOC.Any(value => value.Guid == effect.CanonicalId.ToGuid()));
        Assert.Equal(postDriftMembers, domain.ValuesOC.Select(value => value.Guid).Order().ToArray());
        var spec = Assert.IsAssignableFrom<IFsClosedValue>(
            Assert.Single(Get<IMoInflAffMsa>(cache, msa).InflFeatsOA!.FeatureSpecsOC));
        Assert.Equal(selection[0].EntityId!.Value.ToGuid(), spec.Guid);
        Assert.Equal(feature.ToGuid(), spec.FeatureRA.Guid);
        Assert.Null(spec.ValueRA);
        Assert.Single(ProjectAppliedLog.ReadAll(cache), entry => entry.ProposalId == proposal.ProposalId.ToGuid());
    }

    [Theory]
    [InlineData("category-abbreviation")]
    [InlineData("category-name")]
    [InlineData("entry-citation-form")]
    public void UnrelatedCopyEditPreservesNativeComplexInflectionalRequirements(string edit)
    {
        var basis = templates.GetNativeComplexBase();
        using var cache = templates.OpenCopy(basis.TemplateDir, basis.FwDataName);
        var (entry, msa, form, feature, values, incumbent) =
            (basis.Entry, basis.Msa, basis.Form, basis.Feature, basis.Values, basis.Incumbent);
        var operation = edit switch
        {
            "category-abbreviation" => Text(cache, CmPossibilityAbbreviationOperationKinds.SetAbbreviation, templates.Category),
            "category-name" => Text(cache, CmPossibilityNameOperationKinds.SetName, templates.Category),
            _ => Text(cache, LexEntryCitationFormOperationKinds.SetCitationForm, entry),
        };
        var proposal = Proposal([operation]);
        var dryRun = ScratchDryRun.Of(cache, proposal);
        AssertNativeComplexRequirement(cache, msa, incumbent, feature, values[0]);
        var receipt = ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "native-complex-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.Single(receipt.ActualEffects);
        Assert.Equal(operation.Target!.Value, receipt.ActualEffects[0].CanonicalId);
        var editedText = edit switch
        {
            "category-abbreviation" => Get<IPartOfSpeech>(cache, templates.Category).Abbreviation.get_String(cache.DefaultAnalWs).Text,
            "category-name" => Get<IPartOfSpeech>(cache, templates.Category).Name.get_String(cache.DefaultAnalWs).Text,
            _ => Get<ILexEntry>(cache, entry).CitationForm.get_String(cache.DefaultAnalWs).Text,
        };
        Assert.Equal("changed", editedText);
        Assert.Equal(form.ToGuid(), Get<ILexEntry>(cache, entry).LexemeFormOA.Guid);
        new FwDataProjectLoader().SavePrivate(cache);
        using var reopened = new FwDataProjectLoader().LoadScratchCopy(cache.ProjectId.Path);
        AssertNativeComplexRequirement(reopened, msa, incumbent, feature, values[0]);
    }

    [Theory]
    [InlineData("create-selection")]
    [InlineData("set-value")]
    [InlineData("clear-value")]
    public void ClosedSelectionEditPreservesTheNativeComplexSibling(string edit)
    {
        var plan = templates.GetClosedSibling(edit != "create-selection");
        using var cache = templates.OpenCopy(plan.TemplateDir, plan.FwDataName);
        var (msa, nestedFeature, nestedValues, feature, values, create, selection, incumbent) = (
            plan.Msa, plan.NestedFeature, plan.NestedValues, plan.Feature, plan.Values,
            plan.Create, plan.Selection, plan.Incumbent);
        IReadOnlyList<OperationEnvelope> operations = edit switch
        {
            "create-selection" => AuthorFeatureValueComposer.Build(cache, new(create.EntityId!.Value, feature, values[1])),
            "set-value" => new[] { Reference(FsClosedValueValueOperationKinds.SetValue, selection[0].EntityId!.Value, values[1]) },
            _ => new[] { new OperationEnvelope(CanonicalId.Mint(), FsClosedValueValueOperationKinds.ClearValue,
                target: selection[0].EntityId, after: JsonSerializer.SerializeToElement(new { })) },
        };
        var proposal = Proposal(operations);
        var dryRun = ScratchDryRun.Of(cache, proposal);
        AssertNativeComplexRequirement(cache, msa, incumbent, nestedFeature, nestedValues[0]);
        ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "native-complex-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        var closed = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(
            Get<IMoInflAffMsa>(cache, msa).InflFeatsOA!.FeatureSpecsOC, spec => spec.FeatureRA.Guid == feature.ToGuid()));
        Assert.Equal(feature.ToGuid(), closed.FeatureRA.Guid);
        if (edit == "clear-value") Assert.Null(closed.ValueRA);
        else Assert.Equal(values[1].ToGuid(), closed.ValueRA.Guid);
        new FwDataProjectLoader().SavePrivate(cache);
        using var reopened = new FwDataProjectLoader().LoadScratchCopy(cache.ProjectId.Path);
        AssertNativeComplexRequirement(reopened, msa, incumbent, nestedFeature, nestedValues[0]);
        var reopenedClosed = Get<IFsClosedValue>(reopened, Id(closed));
        if (edit == "clear-value") Assert.Null(reopenedClosed.ValueRA);
        else Assert.Equal(values[1].ToGuid(), reopenedClosed.ValueRA.Guid);
    }

    [Theory]
    [InlineData("foreign-value", "value must belong to its exact closed feature")]
    [InlineData("duplicate-feature", "feature may occur only once")]
    [InlineData("complex-definition", "requires a closed feature")]
    public void InvalidClosedSelectionBesideNativeComplexRequirementStillRefuses(string scenario, string reason)
    {
        var fixture = templates.GetInvalidSelection();
        var cache = fixture.Cache;
        var (msa, feature, values, otherFeature, otherValues, incumbent) = (
            fixture.Msa, fixture.Feature, fixture.Values, fixture.OtherFeature, fixture.OtherValues, fixture.Incumbent);
        var selection = Selection(incumbent.Structure,
            scenario == "complex-definition" ? incumbent.Feature : otherFeature,
            scenario == "foreign-value" ? values[0] : otherValues[0]);
        if (scenario == "duplicate-feature")
            selection = selection.Concat(Selection(incumbent.Structure, otherFeature, otherValues[0])).ToArray();
        var proposal = Proposal(selection);
        var before = BaselineSemanticDigest.Compute(cache);
        var appliedBefore = ProjectAppliedLog.ReadAll(cache).ToArray();
        var refusal = Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache, proposal));
        Assert.Contains(reason, refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, BaselineSemanticDigest.Compute(cache));
        Assert.Equal(appliedBefore, ProjectAppliedLog.ReadAll(cache).ToArray());
        AssertNativeComplexRequirement(cache, msa, incumbent, feature, values[0]);
        Assert.Single(Get<IMoInflAffMsa>(cache, msa).InflFeatsOA!.FeatureSpecsOC);
    }

    [Fact]
    public void RemovingDeclaredClosedDomainMembershipRefusesWithoutChangingNativeComplexSibling()
    {
        using var cache = pristine.NewScratch();
        var (_, msa, _) = AddPrefixDirect(cache, "ki", templates.Category);
        var (feature, values) = AddFeatureDirect(cache, "nc", "seven");
        var (closedFeature, closedValues) = AddFeatureDirect(cache, "number", "singular");
        var create = Structure(msa);
        SoundSystemComposerTests.ExecuteHandlers(cache, [create]);
        SoundSystemComposerTests.ExecuteHandlers(cache, Selection(create.EntityId!.Value, closedFeature, closedValues[0]));
        var incumbent = AddNativeComplexRequirement(cache, msa, feature, values[0]);
        IFsFeatStrucType type = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            type = cache.ServiceLocator.GetInstance<IFsFeatStrucTypeFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.TypesOC.Add(type);
            type.FeaturesRS.Add(Get<IFsFeatDefn>(cache, incumbent.Feature));
            type.FeaturesRS.Add(Get<IFsClosedFeature>(cache, closedFeature));
            Get<IFsFeatStruc>(cache, incumbent.Structure).TypeRA = type;
        });
        var remove = new OperationEnvelope(CanonicalId.Mint(), FsFeatStrucTypeFeaturesOperationKinds.RemoveRefFeatures,
            target: Id(type), after: JsonSerializer.SerializeToElement(new { member = closedFeature.Value }));
        var proposal = Proposal([remove]);
        var before = BaselineSemanticDigest.Compute(cache);
        var refusal = Assert.Throws<InvalidOperationException>(() => ScratchDryRun.Of(cache, proposal));
        Assert.Contains("type containing the selected feature", refusal.Message);
        Assert.Equal(before, BaselineSemanticDigest.Compute(cache));
        Assert.Contains(Get<IFsClosedFeature>(cache, closedFeature), type.FeaturesRS);
        AssertNativeComplexRequirement(cache, msa, incumbent, feature, values[0]);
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

    private static (CanonicalId Feature, CanonicalId[] Values) AddFeatureDirect(
        LcmCache cache, string name, params string[] values)
    {
        var ops = AuthorInflectionFeatureComposer.Build(cache,
            new(name, Anal(cache), values.Select(value => new InflectionFeatureOption(value)).ToArray()));
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);
        return (ops.Single(operation => operation.Kind == FsFeatureSystemFeaturesOperationKinds.Create).EntityId!.Value,
            ops.Where(operation => operation.Kind == FsClosedFeatureValuesOperationKinds.Create)
                .Select(operation => operation.EntityId!.Value).ToArray());
    }

    private static OperationEnvelope Text(LcmCache cache, string kind, CanonicalId target) =>
        new(CanonicalId.Mint(), kind, target: target,
            after: JsonSerializer.SerializeToElement(new { ws = Anal(cache), text = "changed" }));

    private static OperationEnvelope Reference(string kind, CanonicalId target, CanonicalId reference) =>
        new(CanonicalId.Mint(), kind, target: target, after: JsonSerializer.SerializeToElement(new { @ref = reference.Value }));

    private static NativeComplexRequirement AddNativeComplexRequirement(
        LcmCache cache, CanonicalId msa, CanonicalId feature, CanonicalId value)
    {
        NativeComplexRequirement result = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var nativeMsa = Get<IMoInflAffMsa>(cache, msa);
            nativeMsa.InflFeatsOA ??= cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            var type = cache.ServiceLocator.GetInstance<IFsFeatStrucTypeFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.TypesOC.Add(type);
            type.FeaturesRS.Add(Get<IFsClosedFeature>(cache, feature));
            var complexFeature = cache.ServiceLocator.GetInstance<IFsComplexFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(complexFeature);
            complexFeature.Name.set_String(cache.DefaultAnalWs, "agreement");
            complexFeature.Abbreviation.set_String(cache.DefaultAnalWs, "agr");
            complexFeature.TypeRA = type;
            var complex = cache.ServiceLocator.GetInstance<IFsComplexValueFactory>().Create();
            nativeMsa.InflFeatsOA.FeatureSpecsOC.Add(complex);
            complex.FeatureRA = complexFeature;
            var nested = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            complex.ValueOA = nested;
            nested.TypeRA = type;
            var closed = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
            nested.FeatureSpecsOC.Add(closed);
            closed.FeatureRA = Get<IFsClosedFeature>(cache, feature);
            closed.ValueRA = Get<IFsSymFeatVal>(cache, value);
            result = new(Id(nativeMsa.InflFeatsOA), Id(complex), Id(complexFeature), Id(type), Id(nested), Id(closed));
        });
        return result;
    }

    private static void AssertNativeComplexRequirement(LcmCache cache, CanonicalId msa, NativeComplexRequirement expected,
        CanonicalId feature, CanonicalId value)
    {
        var structure = Get<IMoInflAffMsa>(cache, msa).InflFeatsOA!;
        Assert.Equal(expected.Structure.ToGuid(), structure.Guid);
        var complex = Assert.IsAssignableFrom<IFsComplexValue>(
            Assert.Single(structure.FeatureSpecsOC, spec => spec.Guid == expected.Spec.ToGuid()));
        Assert.Equal(structure.Guid, complex.Owner.Guid);
        Assert.Equal(expected.Feature.ToGuid(), complex.FeatureRA.Guid);
        var definition = Assert.IsAssignableFrom<IFsComplexFeature>(complex.FeatureRA);
        Assert.Equal(cache.LangProject.MsFeatureSystemOA.Guid, definition.Owner.Guid);
        Assert.Equal(expected.Type.ToGuid(), definition.TypeRA.Guid);
        var nested = Assert.IsAssignableFrom<IFsFeatStruc>(complex.ValueOA);
        Assert.Equal(expected.NestedStructure.ToGuid(), nested.Guid);
        Assert.Equal(complex.Guid, nested.Owner.Guid);
        Assert.Equal(expected.Type.ToGuid(), nested.TypeRA.Guid);
        Assert.Contains(Get<IFsClosedFeature>(cache, feature), nested.TypeRA.FeaturesRS);
        var closed = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(nested.FeatureSpecsOC));
        Assert.Equal(expected.NestedSpec.ToGuid(), closed.Guid);
        Assert.Equal(nested.Guid, closed.Owner.Guid);
        Assert.Equal(feature.ToGuid(), closed.FeatureRA.Guid);
        Assert.Equal(value.ToGuid(), closed.ValueRA.Guid);
    }

    internal sealed record NativeComplexRequirement(CanonicalId Structure, CanonicalId Spec, CanonicalId Feature,
        CanonicalId Type, CanonicalId NestedStructure, CanonicalId NestedSpec);
}
