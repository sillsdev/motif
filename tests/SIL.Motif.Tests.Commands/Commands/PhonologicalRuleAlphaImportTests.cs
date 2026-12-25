using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Records;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using SIL.TextEditing.Markdown.Records;
using SIL.TextEditing.Project;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Alpha variables in a regular rule's formula text become the rule's feature constraints: found or made once per feature, moved between contexts, and collected only when nothing refers to them.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class PhonologicalRuleAlphaImportTests(PhonologicalRuleAlphaImportTests.ProjectTemplates templates)
    : IClassFixture<PhonologicalRuleAlphaImportTests.ProjectTemplates>
{
    private const string Version = "0.1.0";
    private const string Collect = "grammar/phRegularRule/collectUnusedFeatConstraints";

    public sealed class ProjectTemplates : IDisposable
    {
        private readonly PristineProjectFixture _pristine;
        private readonly string _root = MachineScope.UniqueScratch("motif-alpha-import-template-");
        private readonly string _workDir;
        private readonly string _baseSnapshot;
        private readonly string _agreeSnapshot;
        private readonly string _sharedSnapshot;
        private readonly string _sequenceSnapshot;
        private string? _fwDataName;
        private Guid _ruleId;
        private Guid _sharedContextId;
        private bool _baseBuilt;
        private bool _agreeBuilt;
        private bool _sharedBuilt;
        private bool _sequenceBuilt;

        public ProjectTemplates(PristineProjectFixture pristine)
        {
            _pristine = pristine;
            _workDir = Path.Combine(_root, "work");
            _baseSnapshot = Path.Combine(_root, "base-snapshot");
            _agreeSnapshot = Path.Combine(_root, "agree-snapshot");
            _sharedSnapshot = Path.Combine(_root, "shared-snapshot");
            _sequenceSnapshot = Path.Combine(_root, "sequence-snapshot");
        }

        public string RestoreBase(out Guid ruleId)
        {
            EnsureBase();
            var path = RestoreSnapshot(_baseSnapshot);
            ruleId = _ruleId;
            return path;
        }

        public string RestoreAgree(out Guid ruleId)
        {
            EnsureAgree();
            var path = RestoreSnapshot(_agreeSnapshot);
            ruleId = _ruleId;
            return path;
        }

        public string RestoreSharedConstraint(out Guid ruleId, out Guid sharedContext)
        {
            EnsureShared();
            var path = RestoreSnapshot(_sharedSnapshot);
            ruleId = _ruleId;
            sharedContext = _sharedContextId;
            return path;
        }

        public string RestoreSequence(out Guid ruleId)
        {
            EnsureSequence();
            var path = RestoreSnapshot(_sequenceSnapshot);
            ruleId = _ruleId;
            return path;
        }

        private void EnsureBase()
        {
            if (_baseBuilt) return;
            try
            {
                QuiesceAndDelete(_workDir);
                Directory.CreateDirectory(_workDir);
                string sourceDir;
                using (var cache = _pristine.NewScratch())
                {
                    PhonologicalRuleRecordImportTests.Build(cache);
                    new FwDataProjectLoader().SavePrivate(cache);
                    _ruleId = cache.LangProject.PhonologicalDataOA.PhonRulesOS.OfType<IPhRegularRule>().Single().Guid;
                    _fwDataName = Path.GetFileName(cache.ProjectId.Path)!;
                    sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
                }
                PristineProjectFixture.CopyFieldWorksProjectFiles(sourceDir, _workDir);
                SnapshotDirectoryAtomic(_workDir, Path.Combine(_workDir, _fwDataName!), _baseSnapshot);
                _baseBuilt = true;
            }
            catch
            {
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_baseSnapshot);
                throw;
            }
        }

        private void EnsureAgree()
        {
            if (_agreeBuilt) return;
            EnsureBase();
            try
            {
                var path = RestoreSnapshot(_baseSnapshot);
                Edit(path, "agree", _ruleId, left: "[V voi:α]");
                SnapshotDirectoryAtomic(_workDir, path, _agreeSnapshot);
                _agreeBuilt = true;
            }
            catch
            {
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_agreeSnapshot);
                throw;
            }
        }

        private void EnsureShared()
        {
            if (_sharedBuilt) return;
            EnsureAgree();
            try
            {
                var path = RestoreSnapshot(_agreeSnapshot);
                var rule = _ruleId;
                Guid made = Guid.Empty;
                using (var cacheLease = ProjectApplyLease.TryAcquire(path)!)
                using (var cache = new FwDataProjectLoader().LoadCacheForWrite(path, cacheLease))
                {
                    NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                    {
                        var data = cache.LangProject.PhonologicalDataOA;
                        var copy = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
                        data.PhonRulesOS.Add(copy);
                        var rhs = cache.ServiceLocator.GetInstance<IPhSegRuleRHSFactory>().Create();
                        copy.RightHandSidesOS.Add(rhs);
                        var context = cache.ServiceLocator.GetInstance<IPhSimpleContextNCFactory>().Create();
                        data.ContextsOS.Add(context);
                        var original = Left(cache, rule);
                        context.FeatureStructureRA = original.FeatureStructureRA;
                        context.PlusConstrRS.Add(data.FeatConstraintsOS.Single());
                        rhs.LeftContextOA = context;
                        made = context.Guid;
                    });
                    new FwDataProjectLoader().Save(cache);
                }
                _sharedContextId = made;
                SnapshotDirectoryAtomic(_workDir, path, _sharedSnapshot);
                _sharedBuilt = true;
            }
            catch
            {
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_sharedSnapshot);
                throw;
            }
        }

        private void EnsureSequence()
        {
            if (_sequenceBuilt) return;
            EnsureBase();
            try
            {
                var path = RestoreSnapshot(_baseSnapshot);
                PhonologicalRuleRecordImportTests.Import(path, "sequence", _ruleId,
                    document => Rhs(document).Set("right-context", new RecordScalar("[V] a")));
                SnapshotDirectoryAtomic(_workDir, path, _sequenceSnapshot);
                _sequenceBuilt = true;
            }
            catch
            {
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_sequenceSnapshot);
                throw;
            }
        }

        private string RestoreSnapshot(string snapshotDir)
        {
            var workFwDataPath = Path.Combine(_workDir, _fwDataName!);
            var workStorePath = StorePathFor(workFwDataPath);
            QuiesceDatabasesUnder(_workDir);
            TryQuiesceStore(workStorePath);
            if (Directory.Exists(_workDir))
                Directory.Delete(_workDir, recursive: true);
            TryDeleteOrphanSidecars(workStorePath);
            CopyDirectory(snapshotDir, _workDir);
            return workFwDataPath;
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
            QuiesceDatabasesUnder(sourceDir);
            TryQuiesceStore(storePath);
            if (File.Exists(storePath))
                MotifDatabase.CheckpointHeldExclusively(storePath);
            var stagingDir = targetDir + ".staging";
            QuiesceAndDelete(stagingDir);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                QuiesceAndDelete(targetDir);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var target = Path.Combine(destination, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void TryQuiesceStore(string storePath)
        {
            try { StoreFiles.Quiesce(storePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void TryDeleteOrphanSidecars(string storePath)
        {
            try { StoreFiles.DeleteOrphanSidecars(storePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void QuiesceDatabasesUnder(string root)
        {
            if (!Directory.Exists(root)) return;
            try
            {
                foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                    foreach (var db in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                        TryQuiesceStore(db);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void QuiesceAndDelete(string path)
        {
            QuiesceDatabasesUnder(path);
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }

        private static void TryDeleteDirectory(string path)
        {
            QuiesceDatabasesUnder(path);
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose() => TryDeleteDirectory(_root);
    }

    private string Start(out Guid ruleId) => templates.RestoreBase(out ruleId);

    private string StartAgree(out Guid ruleId) => templates.RestoreAgree(out ruleId);

    private string StartWithSharedConstraint(out Guid ruleId, out Guid sharedContext) =>
        templates.RestoreSharedConstraint(out ruleId, out sharedContext);

    private string StartSequence(out Guid ruleId) => templates.RestoreSequence(out ruleId);

    private static RecordObject Rhs(RecordDocument document) => PhonologicalRuleRecordImportTests.Rhs(document);

    private static string[] Kinds(RecordLowering lowering) => lowering.Operations.Select(operation => operation.Kind).ToArray();

    private static string Text(LcmCache cache, Guid ruleId, RuleField field)
    {
        var rule = (IPhRegularRule)cache.ServiceLocator.GetObject(ruleId);
        return RuleNotation.Render(field == RuleField.StrucDesc ? rule : rule.RightHandSidesOS.Single(), field, cache);
    }

    private static IPhRegularRule Rule(LcmCache cache, Guid ruleId) => (IPhRegularRule)cache.ServiceLocator.GetObject(ruleId);

    private static IPhSimpleContextNC Left(LcmCache cache, Guid ruleId) =>
        (IPhSimpleContextNC)Rule(cache, ruleId).RightHandSidesOS.Single().LeftContextOA!;

    private static void Edit(string path, string draft, Guid ruleId, string? left = null, string? right = null, string? desc = null, string? change = null) =>
        PhonologicalRuleRecordImportTests.Import(path, draft, ruleId, document =>
        {
            if (left is not null) Rhs(document).Set("left-context", new RecordScalar(left));
            if (right is not null) Rhs(document).Set("right-context", new RecordScalar(right));
            if (change is not null) Rhs(document).Set("struc-change", new RecordScalar(change));
            if (desc is not null) document.Data.Set("struc-desc", new RecordScalar(desc));
        });

    private static RecordLowering Lower(LcmCache cache, Guid ruleId, string? left = null, string? right = null, string? desc = null) =>
        PhonologicalRuleRecordImportTests.Lower(cache, ruleId, document =>
        {
            if (left is not null) Rhs(document).Set("left-context", new RecordScalar(left));
            if (right is not null) Rhs(document).Set("right-context", new RecordScalar(right));
            if (desc is not null) document.Data.Set("struc-desc", new RecordScalar(desc));
        });

    private static void AssertNothingLeftToChange(LcmCache cache, Guid ruleId) =>
        Assert.Empty(PhonologicalRuleRecordImportTests.PlanEdit(cache, ruleId, _ => { }, out _).ChangeSet.Changes);

    private static IFsClosedFeature Feature(LcmCache cache, string abbreviation) =>
        cache.LangProject.PhFeatureSystemOA.FeaturesOC.OfType<IFsClosedFeature>()
            .Single(feature => feature.Abbreviation.get_String(cache.DefaultAnalWs).Text == abbreviation);

    [Fact]
    public void OneAlphaVariableInTwoFieldsMakesOneConstraintThatBothContextsReferTo()
    {
        var path = Start(out var ruleId);
        using (var cache = new FwDataProjectLoader().LoadCache(path))
        {
            Assert.Empty(cache.LangProject.PhonologicalDataOA.FeatConstraintsOS);
            var lowering = PhonologicalRuleRecordImportTests.Lower(cache, ruleId, document =>
            {
                document.Data.Set("struc-desc", new RecordScalar("[voi:α]"));
                Rhs(document).Set("left-context", new RecordScalar("[V voi:α]"));
            });
            Assert.Empty(lowering.Refusals);
            Assert.Single(Kinds(lowering), kind => kind == "grammar/phPhonData/createFeatConstraints");
            Assert.Single(Kinds(lowering), kind => kind == "grammar/phFeatureConstraint/setFeature");
            Assert.Equal(2, Kinds(lowering).Count(kind => kind == "grammar/phSimpleContextNC/addRefPlusConstr"));
            Assert.DoesNotContain(Collect, Kinds(lowering));
        }
        Edit(path, "alpha", ruleId, left: "[V voi:α]", desc: "[voi:α]");
        using var held = new FwDataProjectLoader().LoadCache(path);
        var constraint = cache0(held);
        Assert.Equal(Feature(held, "voi").Guid, constraint.FeatureRA.Guid);
        Assert.Contains(constraint, Left(held, ruleId).PlusConstrRS);
        Assert.Contains(constraint, ((IPhSimpleContextNC)Rule(held, ruleId).StrucDescOS.Single()).PlusConstrRS);
        Assert.Equal("[V voi:α]", Text(held, ruleId, RuleField.LeftContext));
        Assert.Equal("[voi:α]", Text(held, ruleId, RuleField.StrucDesc));
        Assert.Equal(new[] { constraint }, Rule(held, ruleId).FeatureConstraints.ToArray());
        AssertNothingLeftToChange(held, ruleId);

        static IPhFeatureConstraint cache0(LcmCache cache) => cache.LangProject.PhonologicalDataOA.FeatConstraintsOS.Single();
    }

    [Fact]
    public void ChangingAnAgreeingVariableToADisagreeingOneMovesTheReferenceAndKeepsTheContextAndTheConstraint()
    {
        var path = StartAgree(out var ruleId);
        Guid context, constraint;
        using (var cache = new FwDataProjectLoader().LoadCache(path))
        {
            (context, constraint) = (Left(cache, ruleId).Guid, cache.LangProject.PhonologicalDataOA.FeatConstraintsOS.Single().Guid);
            var lowering = Lower(cache, ruleId, left: "[V voi:-α]");
            Assert.Empty(lowering.Refusals);
            Assert.Equal(new[] { "grammar/phSimpleContextNC/addRefMinusConstr", "grammar/phSimpleContextNC/removeRefPlusConstr", Collect },
                Kinds(lowering).OrderBy(kind => kind == Collect).ThenBy(kind => kind, StringComparer.Ordinal).ToArray());
        }
        Edit(path, "disagree", ruleId, left: "[V voi:-α]");
        using var held = new FwDataProjectLoader().LoadCache(path);
        var left = Left(held, ruleId);
        Assert.Equal(context, left.Guid);
        Assert.Empty(left.PlusConstrRS);
        Assert.Equal(constraint, left.MinusConstrRS.Single().Guid);
        Assert.Equal(constraint, held.LangProject.PhonologicalDataOA.FeatConstraintsOS.Single().Guid);
        Assert.Equal("[V voi:-α]", Text(held, ruleId, RuleField.LeftContext));
        AssertNothingLeftToChange(held, ruleId);
    }

    [Fact]
    public void RemovingTheLastUseCollectsTheConstraintAndOnlyThatOne()
    {
        var path = StartAgree(out var ruleId);
        Guid orphan = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var stray = cache.ServiceLocator.GetInstance<IPhFeatureConstraintFactory>().Create();
                cache.LangProject.PhonologicalDataOA.FeatConstraintsOS.Add(stray);
                stray.FeatureRA = Feature(cache, "cons");
                orphan = stray.Guid;
            });
            new FwDataProjectLoader().Save(cache);
        }
        Edit(path, "plain", ruleId, left: "[V]");
        using var held = new FwDataProjectLoader().LoadCache(path);
        Assert.Equal(orphan, held.LangProject.PhonologicalDataOA.FeatConstraintsOS.Single().Guid);
        Assert.Empty(Left(held, ruleId).PlusConstrRS);
        Assert.Equal("[V]", Text(held, ruleId, RuleField.LeftContext));
        AssertNothingLeftToChange(held, ruleId);
    }

    [Fact]
    public void AConstraintAnotherRuleAlsoUsesIsKeptWhenThisRuleStopsUsingIt()
    {
        var path = StartWithSharedConstraint(out var ruleId, out var other);
        Guid constraint;
        using (var cache = new FwDataProjectLoader().LoadCache(path))
        {
            constraint = cache.LangProject.PhonologicalDataOA.FeatConstraintsOS.Single().Guid;
            Assert.Contains(Collect, Kinds(Lower(cache, ruleId, left: "[V]")));
        }
        Edit(path, "plain", ruleId, left: "[V]");
        using var held = new FwDataProjectLoader().LoadCache(path);
        var kept = held.LangProject.PhonologicalDataOA.FeatConstraintsOS.Single();
        Assert.Equal(constraint, kept.Guid);
        Assert.Equal(other, kept.ReferringObjects.Single().Guid);
        Assert.Empty(Left(held, ruleId).PlusConstrRS);
    }

    [Fact]
    public void ADeletedContextAndAConstraintAnotherRuleSharesLeaveTheConstraintInPlace()
    {
        var path = StartWithSharedConstraint(out var ruleId, out var other);
        Edit(path, "shape", ruleId, left: "a");
        using var held = new FwDataProjectLoader().LoadCache(path);
        var kept = held.LangProject.PhonologicalDataOA.FeatConstraintsOS.Single();
        Assert.Equal(other, kept.ReferringObjects.Single().Guid);
        Assert.Equal("a", Text(held, ruleId, RuleField.LeftContext));
    }

    [Fact]
    public void ASharedConstraintIsFoundNotMadeAgainWhenThisRuleUsesItsFeatureAnew()
    {
        var path = StartWithSharedConstraint(out var ruleId, out _);
        using var cache = new FwDataProjectLoader().LoadCache(path);
        var lowering = Lower(cache, ruleId, right: "[C voi:α]");
        Assert.Empty(lowering.Refusals);
        Assert.DoesNotContain("grammar/phPhonData/createFeatConstraints", Kinds(lowering));
        Assert.Equal(cache.LangProject.PhonologicalDataOA.FeatConstraintsOS.Single().Guid,
            lowering.Operations.Single(operation => operation.Kind == "grammar/phSimpleContextNC/addRefPlusConstr").After!.Value.GetProperty("member").GetString() is { } member
                ? CanonicalIdGuid(member) : Guid.Empty);
    }

    private static Guid CanonicalIdGuid(string value) => SIL.Motif.Contract.Ids.CanonicalId.Parse(value).ToGuid();

    [Fact]
    public void AConsistentButNonCanonicalLetteringIsAcceptedAndShownBackInTheProjectsOrder()
    {
        var path = Start(out var ruleId);
        Edit(path, "letters", ruleId, left: "[V voi:β]", right: "[C cons:α]");
        using var held = new FwDataProjectLoader().LoadCache(path);
        Assert.Equal(2, held.LangProject.PhonologicalDataOA.FeatConstraintsOS.Count);
        var left = Text(held, ruleId, RuleField.LeftContext);
        var right = Text(held, ruleId, RuleField.RightContext);
        Assert.Equal(2, new[] { left, right }.Select(text => text[^2]).Distinct().Count());
        Assert.Contains(left[^2], "αβ");
        Assert.Contains(right[^2], "αβ");
        AssertNothingLeftToChange(held, ruleId);
    }

    [Fact]
    public void ALetterForTwoFeaturesOrTwoLettersForOneFeatureAreRefusedAcrossTheRuleAsItWillStand()
    {
        var path = StartAgree(out var ruleId);
        using var cache = new FwDataProjectLoader().LoadCache(path);
        void Mismatch(Action<RecordDocument> edit, int refused)
        {
            var lowering = PhonologicalRuleRecordImportTests.Lower(cache, ruleId, edit);
            Assert.Empty(lowering.Operations);
            Assert.Equal(refused, lowering.Refusals.Count);
            Assert.All(lowering.Refusals, refusal => Assert.Equal(RefusalCodes.RuleNotationAlphaMismatch, refusal.Code));
        }
        Mismatch(document => Rhs(document).Set("right-context", new RecordScalar("[C cons:α]")), 1);
        Mismatch(document => Rhs(document).Set("right-context", new RecordScalar("[C voi:β]")), 1);
        Mismatch(document =>
        {
            Rhs(document).Set("left-context", new RecordScalar("[V cons:α]"));
            Rhs(document).Set("right-context", new RecordScalar("[C voi:α]"));
        }, 2);
        Assert.Empty(Lower(cache, ruleId, right: "[C cons:β]").Refusals);
    }

    [Fact]
    public void AnAlphaVariableInASequenceAndARepeatLowersAndReadsBack()
    {
        var path = Start(out var ruleId);
        Edit(path, "shapes", ruleId, right: "[C voi:α]{1,2} [V voi:-α] a");
        using (var held = new FwDataProjectLoader().LoadCache(path))
        {
            var constraint = held.LangProject.PhonologicalDataOA.FeatConstraintsOS.Single();
            var sequence = (IPhSequenceContext)Rule(held, ruleId).RightHandSidesOS.Single().RightContextOA!;
            var repeat = Assert.IsAssignableFrom<IPhIterationContext>(sequence.MembersRS[0]);
            Assert.Equal(constraint, ((IPhSimpleContextNC)repeat.MemberRA).PlusConstrRS.Single());
            Assert.Equal(constraint, ((IPhSimpleContextNC)sequence.MembersRS[1]).MinusConstrRS.Single());
            Assert.Equal("[C voi:α]{1,2} [V voi:-α] a", Text(held, ruleId, RuleField.RightContext));
            AssertNothingLeftToChange(held, ruleId);
        }
        Edit(path, "inner", ruleId, right: "[C voi:-α]{1,2} [V voi:-α] a");
        using var after = new FwDataProjectLoader().LoadCache(path);
        var again = (IPhSequenceContext)Rule(after, ruleId).RightHandSidesOS.Single().RightContextOA!;
        Assert.Single(after.LangProject.PhonologicalDataOA.FeatConstraintsOS);
        Assert.Empty(((IPhSimpleContextNC)((IPhIterationContext)again.MembersRS[0]).MemberRA).PlusConstrRS);
        AssertNothingLeftToChange(after, ruleId);
    }

    [Fact]
    public void AnAlphaOnlyBracketMakesAFeatureClassWithNoValueAndANamedClassTakesAlphaToo()
    {
        var path = Start(out var ruleId);
        Edit(path, "only", ruleId, change: "[voi:α]", left: "[V voi:α]");
        using var held = new FwDataProjectLoader().LoadCache(path);
        var change = (IPhSimpleContextNC)Rule(held, ruleId).RightHandSidesOS.Single().StrucChangeOS.Single();
        var features = Assert.IsAssignableFrom<IPhNCFeatures>(change.FeatureStructureRA);
        Assert.Empty(features.FeaturesOA.FeatureSpecsOC);
        Assert.Equal("[voi:α]", Text(held, ruleId, RuleField.StrucChange));
        Assert.Equal("[V voi:α]", Text(held, ruleId, RuleField.LeftContext));
        Assert.Single(held.LangProject.PhonologicalDataOA.FeatConstraintsOS);
        AssertNothingLeftToChange(held, ruleId);
    }

    [Fact]
    public void ANaturalClassIsNeverDeletedWhileAlphaVariablesChange()
    {
        var path = Start(out var ruleId);
        int classes;
        using (var cache = new FwDataProjectLoader().LoadCache(path))
            classes = cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Count;
        Edit(path, "a", ruleId, left: "[V voi:α]");
        Edit(path, "b", ruleId, left: "[C]");
        Edit(path, "c", ruleId, left: "[V cons:α]");
        using var held = new FwDataProjectLoader().LoadCache(path);
        Assert.Equal(classes, held.LangProject.PhonologicalDataOA.NaturalClassesOS.Count);
    }

    [Fact]
    public void AContextThatIsSharedWhenTheDeleteAppliesIsRefusedWithANamedCode()
    {
        var path = StartSequence(out var ruleId);
        using var cache = new FwDataProjectLoader().LoadCache(path);
        var lowering = Lower(cache, ruleId, right: "a");
        Assert.Empty(lowering.Refusals);
        var delete = lowering.Operations.Single(operation => operation.Kind == PhonologicalRuleDeleteOperationKinds.DeleteContexts);
        var member = ((IPhSequenceContext)Rule(cache, ruleId).RightHandSidesOS.Single().RightContextOA!).MembersRS[1];
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => AlsoUsedBy(cache, member));
        var refused = Assert.IsAssignableFrom<ProposalRefusalException>(Record.Exception(() => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            OperationHandlerRegistry.Resolve(delete.Kind, "apply-time guard test").ApplyAndCaptureEffect(cache, delete, []))));
        Assert.Equal(RefusalCodes.RuleNotationContextInUse, refused.Code);
        Assert.Equal(FailureReason.Refused, refused.Reason);
        Assert.NotNull(cache.ServiceLocator.GetObject(member.Guid));
    }

    [Fact]
    public void APooledMemberThatIsSharedWhenItsOwnDeleteAppliesIsRefusedWithTheSameCode()
    {
        var path = Start(out var ruleId);
        PhonologicalRuleRecordImportTests.Import(path, "sequence", ruleId, document => Rhs(document).Set("right-context", new RecordScalar("[V] a i")));
        using var cache = new FwDataProjectLoader().LoadCache(path);
        var lowering = Lower(cache, ruleId, right: "[V] a");
        Assert.Empty(lowering.Refusals);
        var delete = lowering.Operations.Single(operation => operation.Kind == AffixProcessMemberDeleteOperationKinds.DeleteContext);
        var sequence = (IPhSequenceContext)Rule(cache, ruleId).RightHandSidesOS.Single().RightContextOA!;
        var member = sequence.MembersRS[2];
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            AlsoUsedBy(cache, member);
            sequence.MembersRS.Remove(member);
        });
        var refused = Assert.IsAssignableFrom<ProposalRefusalException>(Record.Exception(() => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            OperationHandlerRegistry.Resolve(delete.Kind, "apply-time guard test").ApplyAndCaptureEffect(cache, delete, []))));
        Assert.Equal(RefusalCodes.RuleNotationContextInUse, refused.Code);
        Assert.NotNull(cache.ServiceLocator.GetObject(member.Guid));
    }

    [Fact]
    public void ADisagreeingVariableThatIsRemovedDropsTheMinusReferenceAndCollectsTheConstraint()
    {
        var path = Start(out var ruleId);
        Edit(path, "disagree", ruleId, left: "[V voi:-α]");
        using var cache = new FwDataProjectLoader().LoadCache(path);
        var lowering = Lower(cache, ruleId, left: "[V]");
        Assert.Empty(lowering.Refusals);
        Assert.Equal(new[] { "grammar/phSimpleContextNC/removeRefMinusConstr", Collect },
            Kinds(lowering).OrderBy(kind => kind == Collect).ThenBy(kind => kind, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void AContextThatIsSharedBetweenStagingAndApplyingIsRefusedThroughTheDraftPipeline()
    {
        var path = StartSequence(out var ruleId);
        const string draft = "shared";
        Guid member;
        using (var cache = new FwDataProjectLoader().LoadCache(path))
        {
            var plan = PhonologicalRuleRecordImportTests.PlanEdit(cache, ruleId, document => Rhs(document).Set("right-context", new RecordScalar("a")), out var schema);
            Assert.Empty(plan.ChangeSet.Refusals);
            Assert.True(ProposalCommands.New(new(path, Version, draft, "Record import"), TestActors.Person).Succeeded);
            Assert.True(ProposalCommands.StageRecordImport(path, draft, schema, plan, TestActors.Person).Succeeded);
        }
        using (var cacheLease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(path, cacheLease))
        {
            member = ((IPhSequenceContext)Rule(cache, ruleId).RightHandSidesOS.Single().RightContextOA!).MembersRS[0].Guid;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => AlsoUsedBy(cache, (IPhPhonContext)cache.ServiceLocator.GetObject(member)));
            new FwDataProjectLoader().Save(cache);
        }
        DraftRationale.Author(path, draft, "Imported record", "The record file was edited and imported.");
        var finalized = DraftRationale.Finalize(new(path, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dryRun = DryRunJobRunner.Run(path, Version, finalized.Value!.ProposalId, rebaseline: true);
        Assert.False(dryRun.Succeeded);
        Assert.Equal(RefusalCodes.RuleNotationContextInUse, dryRun.Refusal!.Code);
        var applied = ProposalCommands.Apply(new(path, Version, finalized.Value.ProposalId, TestActors.Person, Force: true));
        Assert.False(applied.Succeeded);
        using var held = new FwDataProjectLoader().LoadCache(path);
        Assert.NotNull(held.ServiceLocator.GetObject(member));
    }

    private static void AlsoUsedBy(LcmCache cache, IPhPhonContext member)
    {
        var other = cache.ServiceLocator.GetInstance<IPhSequenceContextFactory>().Create();
        cache.LangProject.PhonologicalDataOA.ContextsOS.Add(other);
        other.MembersRS.Add(member);
    }
}
