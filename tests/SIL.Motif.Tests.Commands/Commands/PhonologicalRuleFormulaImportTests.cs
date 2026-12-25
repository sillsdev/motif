using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Records;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using SIL.TextEditing.Markdown.Records;
using SIL.TextEditing.Project;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A regular rule's structural description, change and contexts import as rule-formula text, position by position, keeping the objects whose kind is unchanged.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class PhonologicalRuleFormulaImportTests(
    PristineProjectFixture pristine,
    PhonologicalRuleFormulaImportTests.SharedPhonologicalRuleFixture fixture)
    : IClassFixture<PhonologicalRuleFormulaImportTests.SharedPhonologicalRuleFixture>
{
    public sealed class SharedPhonologicalRuleFixture : IDisposable
    {
        private readonly TestTempDirectory _snapshotRoot = TestTempDirectory.Create("motif-ph-rule-formula-");
        private readonly string _workDir;
        private readonly string _baseDir;
        private readonly string _rightSeq3Dir;
        private string? _projectPath;
        private Guid _ruleId;
        private Guid _swapId;
        private bool _baseBuilt;
        private bool _rightSeq3Built;

        public SharedPhonologicalRuleFixture()
        {
            try
            {
                _workDir = _snapshotRoot.Combine("work");
                _baseDir = _snapshotRoot.Combine("base");
                _rightSeq3Dir = _snapshotRoot.Combine("right-seq-3");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string RestoreBase(PristineProjectFixture pristine, out Guid ruleId, out Guid swapId)
        {
            EnsureBaseBuilt(pristine);
            RestoreDirectory(_baseDir, _workDir);
            ruleId = _ruleId;
            swapId = _swapId;
            return _projectPath!;
        }

        internal string RestoreRightSeq3(PristineProjectFixture pristine, out Guid ruleId)
        {
            EnsureRightSeq3Built(pristine);
            RestoreDirectory(_rightSeq3Dir, _workDir);
            ruleId = _ruleId;
            return _projectPath!;
        }

        private void EnsureBaseBuilt(PristineProjectFixture pristine)
        {
            if (_baseBuilt) return;
            try
            {
                var copied = pristine.CopyProjectFile();
                var sourceDir = Path.GetDirectoryName(copied)!;
                var fwDataName = Path.GetFileName(copied);
                var projectDir = Path.Combine(_workDir, Path.GetFileName(sourceDir));
                ResetWorkDir(_workDir);
                CopyDirectory(sourceDir, projectDir);
                var path = Path.Combine(projectDir, fwDataName);
                Guid ruleId;
                Guid swapId;
                using (var cache = new FwDataProjectLoader().LoadPrivateCache(path))
                {
                    PhonologicalRuleRecordImportTests.Build(cache);
                    new FwDataProjectLoader().SavePrivate(cache);
                    ruleId = cache.LangProject.PhonologicalDataOA.PhonRulesOS.OfType<IPhRegularRule>().Single().Guid;
                    swapId = cache.LangProject.PhonologicalDataOA.PhonRulesOS.OfType<IPhMetathesisRule>().Single().Guid;
                }
                SnapshotDirectoryAtomic(_workDir, _baseDir);
                _projectPath = path;
                _ruleId = ruleId;
                _swapId = swapId;
                _baseBuilt = true;
            }
            catch
            {
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_baseDir);
                _projectPath = null;
                _ruleId = Guid.Empty;
                _swapId = Guid.Empty;
                _baseBuilt = false;
                throw;
            }
        }

        private void EnsureRightSeq3Built(PristineProjectFixture pristine)
        {
            if (_rightSeq3Built) return;
            EnsureBaseBuilt(pristine);
            try
            {
                RestoreDirectory(_baseDir, _workDir);
                var path = _projectPath!;
                using (var cache = new FwDataProjectLoader().LoadPrivateCache(path))
                {
                    ApplyFormulaEdit(cache, _ruleId, document => Rhs(document).Set("right-context", new RecordScalar("[V] a i")));
                    new FwDataProjectLoader().SavePrivate(cache);
                }
                SnapshotDirectoryAtomic(_workDir, _rightSeq3Dir);
                _rightSeq3Built = true;
            }
            catch
            {
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_rightSeq3Dir);
                _rightSeq3Built = false;
                throw;
            }
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string targetDir)
        {
            QuiesceAndCheckpoint(sourceDir);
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

        private static void RestoreDirectory(string snapshotDir, string workDir)
        {
            var stores = CollectStorePaths(snapshotDir, workDir);
            QuiesceAllDatabases(workDir, stores);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            foreach (var store in stores)
                StoreFiles.DeleteOrphanSidecars(store);
            CopyDirectory(snapshotDir, workDir);
        }

        private static void ResetWorkDir(string workDir)
        {
            var stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            QuiesceAllDatabases(workDir, stores);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            foreach (var store in stores)
                StoreFiles.DeleteOrphanSidecars(store);
        }

        private static HashSet<string> CollectStorePaths(string snapshotDir, string workDir)
        {
            var stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pattern in new[] { "*.fwdata", "*.motif.db", "motif.db" })
            {
                foreach (var file in Directory.GetFiles(snapshotDir, pattern, SearchOption.AllDirectories))
                {
                    var projected = Path.Combine(workDir, Path.GetRelativePath(snapshotDir, file));
                    stores.Add(pattern == "*.fwdata" ? StorePathFor(projected) : projected);
                }
            }
            return stores;
        }

        private static void QuiesceAndCheckpoint(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
            {
                foreach (var databasePath in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                {
                    StoreFiles.Quiesce(databasePath);
                    if (!File.Exists(databasePath)) continue;
                    if (databasePath.EndsWith(".motif.db", StringComparison.OrdinalIgnoreCase))
                    {
                        MotifDatabase.CheckpointHeldExclusively(databasePath);
                        StoreFiles.Quiesce(databasePath);
                    }
                    else
                    {
                        CheckpointMachineDatabase(databasePath);
                    }
                }
            }
        }

        private static void CheckpointMachineDatabase(string databasePath)
        {
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                   {
                       DataSource = databasePath,
                       Mode = SqliteOpenMode.ReadWrite,
                       Pooling = false,
                       DefaultTimeout = 30,
                   }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                using var reader = command.ExecuteReader();
                // Columns: busy, log frames, checkpointed frames; the last two are -1 outside WAL mode.
                if (!reader.Read() || reader.GetInt64(0) != 0 || reader.GetInt64(1) > 0)
                    throw new IOException($"SQLite checkpoint remained busy for {databasePath}.");
            }
            StoreFiles.Quiesce(databasePath);
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (IsSkippedCopyFile(file)) continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
                File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(file));
            }
        }

        private static bool IsSkippedCopyFile(string file) =>
            file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-journal", StringComparison.OrdinalIgnoreCase);

        private static void QuiesceAllDatabases(string root, HashSet<string>? collected = null)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
            {
                string[] paths;
                try { paths = Directory.GetFiles(root, pattern, SearchOption.AllDirectories); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (var databasePath in paths)
                {
                    collected?.Add(databasePath);
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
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
            QuiesceAllDatabases(_snapshotRoot.FullName);
            _snapshotRoot.Dispose();
        }
    }

    private string Start(out Guid ruleId, out Guid swapId) =>
        fixture.RestoreBase(pristine, out ruleId, out swapId);

    private static RecordObject Rhs(RecordDocument document) => PhonologicalRuleRecordImportTests.Rhs(document);

    private static string[] Kinds(RecordLowering lowering) => lowering.Operations.Select(operation => operation.Kind).ToArray();

    private static string Text(LcmCache cache, Guid ruleId, RuleField field)
    {
        var rule = (IPhRegularRule)cache.ServiceLocator.GetObject(ruleId);
        return RuleNotation.Render(field == RuleField.StrucDesc ? rule : rule.RightHandSidesOS.Single(), field, cache);
    }

    private static void ApplyFormulaEdit(LcmCache cache, Guid ruleId, Action<RecordDocument> edit)
    {
        var lowering = PhonologicalRuleRecordImportTests.Lower(cache, ruleId, edit);
        Assert.Empty(lowering.PlanRefusals);
        Assert.Empty(lowering.Refusals);
        if (lowering.Operations.Count == 0) return;
        var proposal = new Proposal(
            new Dictionary<string, string> { ["grammar"] = "1.0", ["lexical"] = "1.0", ["text"] = "1.0" },
            CanonicalId.Mint(), null, lowering.Operations);
        ProposalOperationSlotValidator.Validate(proposal);
        var ordered = OperationExecutionOrder.Sort(lowering.Operations);
        OperationRegistryBootstrap.Initialize();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var operation in ordered)
                OperationHandlerRegistry.Resolve(operation.Kind, "formula-import-test")
                    .ApplyAndCaptureEffect(cache, operation, []);
        });
        RuleContextSemanticValidator.ValidateProposal(cache, lowering.Operations);
    }

    private static void ImportRight(string path, string draft, Guid ruleId, string? text) =>
        PhonologicalRuleRecordImportTests.Import(path, draft, ruleId, document =>
        {
            if (text is null) Rhs(document)["right-context"] = null;
            else Rhs(document).Set("right-context", new RecordScalar(text));
        });

    private static void ApplyRight(LcmCache cache, Guid ruleId, string? text) =>
        ApplyFormulaEdit(cache, ruleId, document =>
        {
            if (text is null) Rhs(document)["right-context"] = null;
            else Rhs(document).Set("right-context", new RecordScalar(text));
        });

    private static void AssertNothingLeftToChange(LcmCache cache, Guid ruleId) =>
        Assert.Empty(PhonologicalRuleRecordImportTests.PlanEdit(cache, ruleId, _ => { }, out _).ChangeSet.Changes);

    [Fact]
    public void AFeatureEditKeepsTheObjectAndAnAppendKeepsTheEarlierOnes()
    {
        var path = Start(out var ruleId, out _);
        Guid first;
        using (var cache = new FwDataProjectLoader().LoadCache(path))
        {
            first = ((IPhRegularRule)cache.ServiceLocator.GetObject(ruleId)).StrucDescOS.Single().Guid;
            var lowering = PhonologicalRuleRecordImportTests.Lower(cache, ruleId, document => document.Data.Set("struc-desc", new RecordScalar("t")));
            Assert.Empty(lowering.Refusals);
            Assert.Equal(new[] { "grammar/phSimpleContextSeg/setFeatureStructure" }, Kinds(lowering));
            Assert.Equal(first, lowering.Operations.Single().Target!.Value.ToGuid());
        }
        PhonologicalRuleRecordImportTests.Import(path, "edit", ruleId, document => document.Data.Set("struc-desc", new RecordScalar("t")));
        PhonologicalRuleRecordImportTests.Import(path, "append", ruleId, document => document.Data.Set("struc-desc", new RecordScalar("t k")));
        using var held = new FwDataProjectLoader().LoadCache(path);
        var rule = (IPhRegularRule)held.ServiceLocator.GetObject(ruleId);
        Assert.Equal(2, rule.StrucDescOS.Count);
        Assert.Equal(first, rule.StrucDescOS[0].Guid);
        Assert.Equal("t k", Text(held, ruleId, RuleField.StrucDesc));
        AssertNothingLeftToChange(held, ruleId);
    }

    [Fact]
    public void AKindChangeAtOnePositionRecreatesOnlyThatContext()
    {
        var path = Start(out var ruleId, out _);
        using var cache = new FwDataProjectLoader().LoadCache(path);
        ApplyFormulaEdit(cache, ruleId, document => document.Data.Set("struc-desc", new RecordScalar("p t")));
        var rule = (IPhRegularRule)cache.ServiceLocator.GetObject(ruleId);
        var (first, second) = (rule.StrucDescOS[0].Guid, rule.StrucDescOS[1].Guid);
        Assert.Equal(new[] { "grammar/phSegmentRule/createStrucDesc", "grammar/phSegmentRule/deleteContexts", "grammar/phSimpleContextNC/setFeatureStructure" },
            Kinds(PhonologicalRuleRecordImportTests.Lower(cache, ruleId, document => document.Data.Set("struc-desc", new RecordScalar("[C] t")))).Order(StringComparer.Ordinal));
        ApplyFormulaEdit(cache, ruleId, document => document.Data.Set("struc-desc", new RecordScalar("[C] t")));
        var after = ((IPhRegularRule)cache.ServiceLocator.GetObject(ruleId)).StrucDescOS;
        Assert.IsAssignableFrom<IPhSimpleContextNC>(after[0]);
        Assert.NotEqual(first, after[0].Guid);
        Assert.Equal(second, after[1].Guid);
        Assert.Null(cache.ServiceLocator.ObjectRepository.TryGetObject(first, out _) ? "alive" : null);
        AssertNothingLeftToChange(cache, ruleId);
    }

    [Fact]
    public void ABracketWithNewFeaturesIsAFreshClassAndNoClassIsEverDeleted()
    {
        var path = Start(out var ruleId, out _);
        int classes;
        Guid change;
        using (var cache = new FwDataProjectLoader().LoadCache(path))
        {
            classes = cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Count;
            change = ((IPhRegularRule)cache.ServiceLocator.GetObject(ruleId)).RightHandSidesOS.Single().StrucChangeOS.Single().Guid;
        }
        PhonologicalRuleRecordImportTests.Import(path, "plus", ruleId, document => Rhs(document).Set("struc-change", new RecordScalar("[voi:+]")));
        PhonologicalRuleRecordImportTests.Import(path, "minus", ruleId, document => Rhs(document).Set("struc-change", new RecordScalar("[voi:-]")));
        using var held = new FwDataProjectLoader().LoadCache(path);
        var data = held.LangProject.PhonologicalDataOA;
        Assert.Equal(classes + 2, data.NaturalClassesOS.Count);
        Assert.Equal("[voi:-]", Text(held, ruleId, RuleField.StrucChange));
        var kept = ((IPhRegularRule)held.ServiceLocator.GetObject(ruleId)).RightHandSidesOS.Single().StrucChangeOS.Single();
        Assert.IsAssignableFrom<IPhSimpleContextNC>(kept);
        Assert.NotEqual(change, kept.Guid);
        var fresh = data.NaturalClassesOS.OfType<IPhNCFeatures>().Where(item => item.Name.get_String(held.DefaultAnalWs).Text?.StartsWith("Created automatically for rule \"Voicing\"") == true).ToList();
        Assert.Equal(2, fresh.Count);
        var lowering = PhonologicalRuleRecordImportTests.Lower(held, ruleId, document => Rhs(document).Set("struc-change", new RecordScalar("[voi:+]")));
        Assert.Empty(lowering.Refusals);
        Assert.DoesNotContain(Kinds(lowering), kind => kind.Contains("delete", StringComparison.OrdinalIgnoreCase) && kind.Contains("NaturalClass", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(new[] { "grammar/phSimpleContextNC/setFeatureStructure" }, Kinds(lowering).Where(kind => kind.StartsWith("grammar/phSimpleContext")).ToArray());
        AssertNothingLeftToChange(held, ruleId);
    }

    [Fact]
    public void SequenceAndRepeatEditsKeepWhatTheirKindsKeepAndLeaveNoOrphanedContext()
    {
        var path = Start(out var ruleId, out _);
        ImportRight(path, "sequence", ruleId, "[V] a");
        Guid sequence, member0, member1, iteration;
        using (var cache = new FwDataProjectLoader().LoadPrivateCache(path))
        {
            var held = (IPhSequenceContext)((IPhRegularRule)cache.ServiceLocator.GetObject(ruleId)).RightHandSidesOS.Single().RightContextOA!;
            (sequence, member0, member1) = (held.Guid, held.MembersRS[0].Guid, held.MembersRS[1].Guid);
            Assert.Equal("[V] a", Text(cache, ruleId, RuleField.RightContext));
            Assert.Equal(2, cache.LangProject.PhonologicalDataOA.ContextsOS.Count);
            Assert.Equal(new[] { "grammar/phSimpleContextSeg/setFeatureStructure" },
                Kinds(PhonologicalRuleRecordImportTests.Lower(cache, ruleId, document => Rhs(document).Set("right-context", new RecordScalar("[V] i")))));
            ApplyRight(cache, ruleId, "[V] i");
            ApplyRight(cache, ruleId, "[V] i u");
            ApplyRight(cache, ruleId, "[C]{1,3} i u");
            held = (IPhSequenceContext)((IPhRegularRule)cache.ServiceLocator.GetObject(ruleId)).RightHandSidesOS.Single().RightContextOA!;
            Assert.Equal(sequence, held.Guid);
            Assert.Equal(3, held.MembersRS.Count);
            var repeated = Assert.IsAssignableFrom<IPhIterationContext>(held.MembersRS[0]);
            iteration = repeated.Guid;
            Assert.NotEqual(member0, iteration);
            Assert.Equal(member1, held.MembersRS[1].Guid);
            Assert.Equal("[C]{1,3} i u", Text(cache, ruleId, RuleField.RightContext));
            Assert.Equal(new[] { "grammar/phIterationContext/setBounds" },
                Kinds(PhonologicalRuleRecordImportTests.Lower(cache, ruleId, document => Rhs(document).Set("right-context", new RecordScalar("[C]{2,3} i u")))));
            new FwDataProjectLoader().SavePrivate(cache);
        }
        ImportRight(path, "bounds", ruleId, "[C]{2,3} i u");
        using (var cache = new FwDataProjectLoader().LoadPrivateCache(path))
        {
            var held = (IPhSequenceContext)((IPhRegularRule)cache.ServiceLocator.GetObject(ruleId)).RightHandSidesOS.Single().RightContextOA!;
            Assert.Equal(iteration, held.MembersRS[0].Guid);
            Assert.Equal(2, ((IPhIterationContext)held.MembersRS[0]).Minimum);
            ApplyRight(cache, ruleId, "[C]{2,3} i");
            ApplyRight(cache, ruleId, "i");
            var bare = ((IPhRegularRule)cache.ServiceLocator.GetObject(ruleId)).RightHandSidesOS.Single().RightContextOA!;
            Assert.IsAssignableFrom<IPhSimpleContextSeg>(bare);
            Assert.NotEqual(sequence, bare.Guid);
            Assert.Empty(cache.LangProject.PhonologicalDataOA.ContextsOS);
            ApplyRight(cache, ruleId, "(i)");
            var optional = Assert.IsAssignableFrom<IPhIterationContext>(((IPhRegularRule)cache.ServiceLocator.GetObject(ruleId)).RightHandSidesOS.Single().RightContextOA);
            Assert.Equal((0, 1), (optional.Minimum, optional.Maximum));
            Assert.Single(cache.LangProject.PhonologicalDataOA.ContextsOS);
            Assert.Equal("(i)", Text(cache, ruleId, RuleField.RightContext));
            AssertNothingLeftToChange(cache, ruleId);
            new FwDataProjectLoader().SavePrivate(cache);
        }
        ImportRight(path, "clear", ruleId, null);
        using var cleared = new FwDataProjectLoader().LoadCache(path);
        Assert.Null(((IPhRegularRule)cleared.ServiceLocator.GetObject(ruleId)).RightHandSidesOS.Single().RightContextOA);
        Assert.Empty(cleared.LangProject.PhonologicalDataOA.ContextsOS);
        Assert.Equal(string.Empty, Text(cleared, ruleId, RuleField.RightContext));
    }

    [Fact]
    public void AWordBoundaryInAStructuralChangeAndARepeatedBoundaryAreRefusedAndTheirSiblingsWithThem()
    {
        var path = Start(out var ruleId, out _);
        using var cache = new FwDataProjectLoader().LoadCache(path);
        void Refused(string code, Action<RecordDocument> edit)
        {
            var lowering = PhonologicalRuleRecordImportTests.Lower(cache, ruleId, edit);
            Assert.Empty(lowering.Operations);
            Assert.Equal(code, lowering.Refusals.First().Code);
        }
        Refused(RefusalCodes.RuleNotationContextNotAllowed, document => document.Data.Set("struc-desc", new RecordScalar("p #")));
        Refused(RefusalCodes.RuleNotationContextNotAllowed, document => Rhs(document).Set("struc-change", new RecordScalar("# b")));
        Refused(RefusalCodes.RuleNotationContextNotAllowed, document => Rhs(document).Set("right-context", new RecordScalar("+{0,1}")));
        Refused(RefusalCodes.RuleNotationContextNotAllowed, document => Rhs(document).Set("right-context", new RecordScalar("(+)")));
        Refused(RefusalCodes.RuleNotationLimitExceeded, document => Rhs(document).Set("right-context", new RecordScalar("a a a a a a a a a")));
        var sibling = PhonologicalRuleRecordImportTests.Lower(cache, ruleId, document =>
        {
            document.Data.Set("struc-desc", new RecordScalar("t"));
            Rhs(document).Set("right-context", new RecordScalar("+{0,1}"));
        });
        Assert.Empty(sibling.Operations);
        Assert.Equal(2, sibling.Refusals.Count);
        Assert.Contains(sibling.Refusals, refusal => refusal.Field == "struc-desc");
        Assert.All(sibling.Refusals, refusal => Assert.Equal(RefusalCodes.RuleNotationContextNotAllowed, refusal.Code));
        var word = PhonologicalRuleRecordImportTests.Lower(cache, ruleId, document => Rhs(document).Set("right-context", new RecordScalar("a #")));
        Assert.Empty(word.Refusals);
    }

    [Fact]
    public void AStaleFieldIsRefusedAndAMetathesisFormulaIsNotOffered()
    {
        var path = Start(out var ruleId, out _);
        using var cache = new FwDataProjectLoader().LoadCache(path);
        var plan = PhonologicalRuleRecordImportTests.PlanEdit(cache, ruleId, document => document.Data.Set("struc-desc", new RecordScalar("t")), out var schema);
        var lowerer = new RecordChangeSetLowerer(schema, new RecordWritableFields(schema));
        Assert.Empty(lowerer.Lower(cache, plan).Refusals);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var rule = (IPhRegularRule)cache.ServiceLocator.GetObject(ruleId);
            rule.StrucDescOS.OfType<IPhSimpleContextSeg>().Single().FeatureStructureRA = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC
                .First(item => item.CodesOS[0].Representation.get_String(cache.DefaultVernWs).Text == "k");
        });
        Assert.Equal(RefusalCodes.RecordImportValueStale, lowerer.Lower(cache, plan).Refusals.Single().Code);
        var catalog = new RecordWritableFields(schema);
        Assert.IsType<WritableFieldResolution.Covered>(catalog.Resolve("PhRegularRule", "struc-desc", RecordWriteVerb.Set, "PhSimpleContextSeg"));
        Assert.IsType<WritableFieldResolution.Uncovered>(catalog.Resolve("PhMetathesisRule", "struc-desc", RecordWriteVerb.Set, "PhSimpleContextSeg"));
    }

    [Fact]
    public void ANamedContextIsKeptThroughAnEditOfItsKindAndRefusedWhenTheEditWouldDeleteIt()
    {
        var path = Start(out var ruleId, out _);
        using var held = new FwDataProjectLoader().LoadCache(path);
        NonUndoableUnitOfWorkHelper.Do(held.ActionHandlerAccessor, () =>
            ((IPhRegularRule)held.ServiceLocator.GetObject(ruleId)).RightHandSidesOS.Single().LeftContextOA!.Name
                .set_String(held.DefaultAnalWs, TsStringUtils.MakeString("near", held.DefaultAnalWs)));
        var shape = PhonologicalRuleRecordImportTests.Lower(held, ruleId, document => Rhs(document).Set("left-context", new RecordScalar("a i")));
        Assert.Empty(shape.Operations);
        Assert.Equal(RefusalCodes.RuleNotationContextHasData, shape.Refusals.Single().Code);
        var kind = PhonologicalRuleRecordImportTests.Lower(held, ruleId, document => Rhs(document).Set("left-context", new RecordScalar("a")));
        Assert.Equal(RefusalCodes.RuleNotationContextHasData, kind.Refusals.Single().Code);
        var kept = PhonologicalRuleRecordImportTests.Lower(held, ruleId, document => Rhs(document).Set("left-context", new RecordScalar("[C]")));
        Assert.Empty(kept.Refusals);
        Assert.Equal(new[] { "grammar/phSimpleContextNC/setFeatureStructure" }, Kinds(kept));
    }

    [Fact]
    public void AContextAnotherObjectReferencesIsNotChanged()
    {
        var path = Start(out var ruleId, out _);
        using var held = new FwDataProjectLoader().LoadCache(path);
        NonUndoableUnitOfWorkHelper.Do(held.ActionHandlerAccessor, () =>
        {
            var data = held.LangProject.PhonologicalDataOA;
            var other = held.ServiceLocator.GetInstance<IPhSequenceContextFactory>().Create();
            data.ContextsOS.Add(other);
            other.MembersRS.Add(((IPhRegularRule)held.ServiceLocator.GetObject(ruleId)).RightHandSidesOS.Single().LeftContextOA!);
        });
        var lowering = PhonologicalRuleRecordImportTests.Lower(held, ruleId, document => Rhs(document).Set("left-context", new RecordScalar("[C]")));
        Assert.Empty(lowering.Operations);
        Assert.Equal(RefusalCodes.RuleNotationSharedClass, lowering.Refusals.Single().Code);
    }

    private static IPhSequenceContext RightSequence(LcmCache cache, Guid ruleId) =>
        (IPhSequenceContext)((IPhRegularRule)cache.ServiceLocator.GetObject(ruleId)).RightHandSidesOS.Single().RightContextOA!;

    private static void AlsoUsedBy(LcmCache cache, IPhPhonContext member)
    {
        var other = cache.ServiceLocator.GetInstance<IPhSequenceContextFactory>().Create();
        cache.LangProject.PhonologicalDataOA.ContextsOS.Add(other);
        other.MembersRS.Add(member);
    }

    private static void Named(LcmCache cache, IPhPhonContext member) =>
        member.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("kept", cache.DefaultAnalWs));

    [Theory]
    [InlineData(true, "a", RefusalCodes.RuleNotationSharedClass)]
    [InlineData(true, "[V] a", RefusalCodes.RuleNotationSharedClass)]
    [InlineData(false, "a", RefusalCodes.RuleNotationContextHasData)]
    [InlineData(false, "[V] a", RefusalCodes.RuleNotationContextHasData)]
    public void ASharedOrNamedPooledMemberIsSparedWhenAShapeChangeOrADroppedMemberWouldDeleteIt(bool shared, string edited, string code)
    {
        var path = fixture.RestoreRightSeq3(pristine, out var ruleId);
        using var cache = new FwDataProjectLoader().LoadCache(path);
        var last = RightSequence(cache, ruleId).MembersRS[2];
        var member = last.Guid;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => (shared ? (Action<LcmCache, IPhPhonContext>)AlsoUsedBy : Named)(cache, last));
        var lowering = PhonologicalRuleRecordImportTests.Lower(cache, ruleId, document => Rhs(document).Set("right-context", new RecordScalar(edited)));
        Assert.Empty(lowering.Operations);
        Assert.Equal(code, lowering.Refusals.First().Code);
        var survivor = cache.ServiceLocator.GetObject(member);
        Assert.IsAssignableFrom<IPhSimpleContextSeg>(survivor);
        Assert.Equal(member, RightSequence(cache, ruleId).MembersRS[2].Guid);
    }

    [Fact]
    public void AMemberThatBecomesSharedAfterLoweringIsNotDeletedWhenTheOperationApplies()
    {
        var path = Start(out var ruleId, out _);
        using var cache = new FwDataProjectLoader().LoadCache(path);
        ApplyRight(cache, ruleId, "[V] a");
        var lowering = PhonologicalRuleRecordImportTests.Lower(cache, ruleId, document => Rhs(document).Set("right-context", new RecordScalar("a")));
        Assert.Empty(lowering.Refusals);
        var delete = lowering.Operations.Single(operation => operation.Kind == PhonologicalRuleDeleteOperationKinds.DeleteContexts);
        var member = RightSequence(cache, ruleId).MembersRS[1];
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => AlsoUsedBy(cache, member));
        var refused = Assert.IsAssignableFrom<SIL.Motif.Runner.Execution.ProposalRefusalException>(Record.Exception(() => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            OperationHandlerRegistry.Resolve(delete.Kind, "apply-time guard test").ApplyAndCaptureEffect(cache, delete, []))));
        Assert.Equal(RefusalCodes.RuleNotationContextInUse, refused.Code);
        Assert.Contains("still used", refused.Message);
        Assert.NotNull(cache.ServiceLocator.GetObject(member.Guid));
        Assert.Equal(2, RightSequence(cache, ruleId).MembersRS.Count);
    }

    [Fact]
    public void ALeftContextAddedWhereThereWasNoneIsCreatedAsAFreshContext()
    {
        var path = Start(out var ruleId, out _);
        PhonologicalRuleRecordImportTests.Import(path, "clear-left", ruleId, document => Rhs(document)["left-context"] = null);
        using (var cache = new FwDataProjectLoader().LoadCache(path))
        {
            Assert.Null(((IPhRegularRule)cache.ServiceLocator.GetObject(ruleId)).RightHandSidesOS.Single().LeftContextOA);
            var lowering = PhonologicalRuleRecordImportTests.Lower(cache, ruleId, document => Rhs(document).Set("left-context", new RecordScalar("[C] a")));
            Assert.Empty(lowering.Refusals);
            Assert.Contains("grammar/phSegRuleRHS/createLeftContext", Kinds(lowering));
        }
        PhonologicalRuleRecordImportTests.Import(path, "add-left", ruleId, document => Rhs(document).Set("left-context", new RecordScalar("[C] a")));
        using var after = new FwDataProjectLoader().LoadCache(path);
        Assert.Equal("[C] a", Text(after, ruleId, RuleField.LeftContext));
        AssertNothingLeftToChange(after, ruleId);
    }
}
