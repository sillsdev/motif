using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class RewriteLexemeFormPatternTests(
    PristineProjectFixture pristine,
    RewriteLexemeFormPatternTests.SharedRewriteFixture shared)
    : IClassFixture<RewriteLexemeFormPatternTests.SharedRewriteFixture>
{
    public sealed class SharedRewriteFixture : IDisposable
    {
        private readonly string? _snapshotRoot;
        private readonly string _workDir;
        private readonly string _snapshotDir;
        private string? _projectPath;
        private bool _built;

        public SharedRewriteFixture()
        {
            try
            {
                _snapshotRoot = MachineScope.UniqueScratch("motif-rewrite-lexeme-snapshots-");
                _workDir = Path.Combine(_snapshotRoot, "work");
                _snapshotDir = Path.Combine(_snapshotRoot, "snapshot");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string RestoreBaseProject(PristineProjectFixture pristine)
        {
            EnsureBuilt(pristine);
            var storePath = StorePathFor(_projectPath!);
            RestoreDirectory(_snapshotDir, _workDir, storePath);
            return _projectPath!;
        }

        private void EnsureBuilt(PristineProjectFixture pristine)
        {
            if (_built) return;
            try
            {
                var copied = pristine.CopyProjectFile();
                var sourceDir = Path.GetDirectoryName(copied)!;
                var fwDataName = Path.GetFileName(copied);
                QuiesceDatabasesUnder(_workDir);
                if (Directory.Exists(_workDir))
                    Directory.Delete(_workDir, recursive: true);
                CopyDirectory(sourceDir, _workDir);
                var projectPath = Path.Combine(_workDir, fwDataName);
                // Initialize the sibling project store schema once so each test skips schema creation.
                var opened = ProjectStoreCommand.Run(projectPath, Version,
                    (_, _) => CommandOutcome<string>.Success("ok"));
                Assert.True(opened.Succeeded, opened.Refusal?.Message);
                SnapshotDirectoryAtomic(_workDir, projectPath, _snapshotDir);
                _projectPath = projectPath;
                _built = true;
            }
            catch
            {
                QuiesceDatabasesUnder(_workDir);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_snapshotDir);
                _projectPath = null;
                _built = false;
                throw;
            }
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
            CheckpointDatabasesUnder(sourceDir, storePath);
            var stagingDir = targetDir + ".staging";
            QuiesceDatabasesUnder(stagingDir);
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                QuiesceDatabasesUnder(targetDir);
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

        private static void RestoreDirectory(string snapshotDir, string workDir, string extraDbPath)
        {
            var databases = CollectDatabasesUnder(workDir, extraDbPath);
            QuiesceDatabasesUnder(workDir);
            TryQuiesceStore(extraDbPath);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            foreach (var db in databases)
                StoreFiles.DeleteOrphanSidecars(db);
            CopyDirectory(snapshotDir, workDir);
        }

        private static HashSet<string> CollectDatabasesUnder(string root, string? extraDbPath = null)
        {
            var dbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (extraDbPath is not null) dbs.Add(extraDbPath);
            if (!Directory.Exists(root)) return dbs;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var db in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                    dbs.Add(db);
            return dbs;
        }

        private static void CheckpointDatabasesUnder(string root, string? extraDbPath = null)
        {
            foreach (var db in CollectDatabasesUnder(root, extraDbPath))
            {
                if (!File.Exists(db)) continue;
                StoreFiles.Quiesce(db);
                MotifDatabase.CheckpointHeldExclusively(db);
            }
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                if (ShouldSkipCopyFile(file)) continue;
                var target = Path.Combine(destination, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
                File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(file));
            }
        }

        private static bool ShouldSkipCopyFile(string file) =>
            file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-journal", StringComparison.OrdinalIgnoreCase);

        private static void TryQuiesceStore(string storePath)
        {
            try { StoreFiles.Quiesce(storePath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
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
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void TryDeleteDirectory(string path)
        {
            QuiesceDatabasesUnder(path);
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            if (_snapshotRoot is not null)
                TryDeleteDirectory(_snapshotRoot);
        }
    }

    private const string Version = "0.1.0";
    private const string Verb = "compose-rewrite-lexeme-form";
    private const string Marked = " ** (w)";

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private sealed record World(string Path, string Ws, EmptySenseSeed[] Seeds);

    private World Seed(params (string Form, string? Gloss)[] forms) => Seed(null, forms);

    private World Seed(Action<LcmCache>? extra, params (string Form, string? Gloss)[] forms)
    {
        var path = shared.RestoreBaseProject(pristine);
        using var cache = new FwDataProjectLoader().LoadPrivateCache(path);
        var seeds = AddEntriesInOneUnitOfWork(cache, forms);
        extra?.Invoke(cache);
        new FwDataProjectLoader().SavePrivate(cache);
        return new(cache.ProjectId.Path, cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id, seeds);
    }

    // One unit of work avoids committing once per entry when seeding large batches.
    private static EmptySenseSeed[] AddEntriesInOneUnitOfWork(LcmCache cache, (string Form, string? Gloss)[] forms)
    {
        var seeds = new EmptySenseSeed[forms.Length];
        if (forms.Length == 0) return seeds;
        var services = cache.ServiceLocator;
        var entryFactory = services.GetInstance<ILexEntryFactory>();
        var formFactory = services.GetInstance<IMoStemAllomorphFactory>();
        var morphType = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
        var msaFactory = services.GetInstance<IMoStemMsaFactory>();
        var senseFactory = services.GetInstance<ILexSenseFactory>();
        var vernWs = cache.DefaultVernWs;
        var analWs = cache.DefaultAnalWs;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            for (var i = 0; i < forms.Length; i++)
            {
                var (form, gloss) = forms[i];
                var entry = entryFactory.Create();
                var lexemeForm = formFactory.Create();
                entry.LexemeFormOA = lexemeForm;
                lexemeForm.MorphTypeRA = morphType;
                lexemeForm.Form.set_String(vernWs, form);
                var msa = msaFactory.Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                var sense = senseFactory.Create();
                entry.SensesOS.Add(sense);
                sense.MorphoSyntaxAnalysisRA = msa;
                if (gloss is not null)
                    sense.Gloss.set_String(analWs, gloss);
                seeds[i] = new EmptySenseSeed(entry.Guid, sense.Guid, msa.Guid);
            }
        });
        return seeds;
    }

    private static CommandOutcome<ComposedOperationsResponse> Compose(World world, string draft, object intent) =>
        ProposalCommands.ComposeIntent(new(world.Path, Version, draft, Verb, Json(intent)), TestActors.Person);

    private static Proposal Final(World world, string draft)
    {
        Assert.True(DraftRationale.Write(world.Path, Version, draft, "Remove the legacy marker.").Succeeded);
        var finalized = DraftRationale.Finalize(new(world.Path, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        return ProjectStoreCommand.Run<Proposal>(world.Path, Version, (database, _) =>
            CommandOutcome<Proposal>.Success(ProposalJsonParser.Parse(new ProposalRepository(database)
                .Get(CanonicalId.Parse(finalized.Value!.ProposalId)).ProposalJson!))).Value!;
    }

    private static string[] FinalTexts(World world, string draft) =>
        [.. Final(world, draft).Operations.Where(op => op.Kind == MoFormFormOperationKinds.SetForm)
            .Select(op => op.After!.Value.GetProperty("text").GetString()!).Order(StringComparer.Ordinal)];

    // Adds a glossed entry: a stem or an affix, with its lexeme form missing or its form unset.
    private static void AddRaw(LcmCache cache, string? form, Guid? morphType = null, bool lexemeForm = true)
    {
        var services = cache.ServiceLocator;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            if (lexemeForm)
            {
                IMoForm moForm = morphType is null
                    ? services.GetInstance<IMoStemAllomorphFactory>().Create()
                    : services.GetInstance<IMoAffixAllomorphFactory>().Create();
                entry.LexemeFormOA = moForm;
                moForm.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(morphType ?? MoMorphTypeTags.kguidMorphStem);
                if (form is not null) moForm.Form.set_String(cache.DefaultVernWs, form);
            }
            var sense = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.Gloss.set_String(cache.DefaultAnalWs, "strip");
        });
    }

    private static (string Before, string After)[] DryRunPairs(World world, Proposal proposal)
    {
        using var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadScratchCopy(world.Path), "pairs");
        var dry = ProposalDryRunner.Run(scratch, proposal);
        return [.. dry.ExpectedEffects.Select(effect => (string.Join("|", effect.Before.Values), string.Join("|", effect.After.Values)))
            .OrderBy(pair => pair.Item1, StringComparer.Ordinal)];
    }

    private static object Strip(World world, string where = "gloss is \"strip\"") =>
        new { where, writingSystem = world.Ws, pattern = @" \*\* \(w\)$", replacement = "" };

    [Fact]
    public void AWhereSelectsEntriesAndEachEditIsGuardedByTheFormItHoldsNow()
    {
        var world = Seed(("ba" + Marked, "strip"), ("da" + Marked, "strip"), ("ga" + Marked, "keep"), ("ka", "strip"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Strip marks"), TestActors.Person).Succeeded);

        var staged = Compose(world, "d", Strip(world));

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(2, staged.Value!.Operations.Count(op => op.Kind == MoFormFormOperationKinds.SetForm));
        Assert.Equal(["ba", "da"], FinalTexts(world, "d"));

        var intent = RewriteLexemeFormIntentParser.Parse(JsonSerializer.SerializeToElement(Strip(world)));
        var ids = world.Seeds.Select(seed => CanonicalId.FromGuid(seed.EntryId)).ToArray();
        using var cache = new FwDataProjectLoader().LoadScratchCopy(world.Path);
        var rewrites = LexemeFormPatternExpander.Expand(cache, intent.Pattern!, ids);
        Assert.Equal(3, rewrites.Count);
        Assert.All(rewrites, rewrite => Assert.EndsWith(Marked, rewrite.ExpectedForm, StringComparison.Ordinal));
    }

    [Fact]
    public void TheDryRunListsExactlyTheChangedPairs()
    {
        var world = Seed(("ba" + Marked, "strip"), ("da" + Marked, "strip"), ("ga" + Marked, "keep"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Strip marks"), TestActors.Person).Succeeded);
        Assert.True(Compose(world, "d", Strip(world)).Succeeded);

        var pairs = DryRunPairs(world, Final(world, "d"));

        Assert.Equal([("ba" + Marked, "ba"), ("da" + Marked, "da")], pairs);
    }

    [Fact]
    public void AFormChangedAfterTheDryRunIsRefusedAtApply()
    {
        var world = Seed(("ba" + Marked, "strip"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Strip marks"), TestActors.Person).Succeeded);
        Assert.True(Compose(world, "d", Strip(world)).Succeeded);
        var proposal = Final(world, "d");
        using var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadScratchCopy(world.Path), "drift");
        var dry = ProposalDryRunner.Run(scratch, proposal);

        using var live = new FwDataProjectLoader().LoadScratchCopy(world.Path);
        var entry = live.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(world.Seeds[0].EntryId);
        NonUndoableUnitOfWorkHelper.Do(live.ActionHandlerAccessor, () =>
            entry.LexemeFormOA.Form.set_String(live.DefaultVernWs, "changed behind the draft"));

        var refused = Assert.Throws<PreconditionRefusal>(() => ProposalApplier.Apply(live, proposal, dry.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person));
        Assert.Equal(RefusalCodes.ApplyPreconditionFailed, refused.Code);
    }

    [Fact]
    public void EntriesWithoutAFormInTheWritingSystemAreSkippedAndHomographsAreAllRewritten()
    {
        var world = Seed(cache =>
        {
            AddRaw(cache, null, lexemeForm: false);
            AddRaw(cache, null);
            AddRaw(cache, "-ka" + Marked, MoMorphTypeTags.kguidMorphSuffix);
        }, ("ba" + Marked, "strip"), ("ba" + Marked, "strip"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Skips"), TestActors.Person).Succeeded);

        var staged = Compose(world, "d", Strip(world));

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(["-ka", "ba", "ba"], FinalTexts(world, "d"));
    }

    [Fact]
    public void ADollarGroupInTheReplacementIsExpanded()
    {
        var world = Seed(("ba" + Marked, "strip"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Group"), TestActors.Person).Succeeded);

        Assert.True(Compose(world, "d", new { where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = "^(b)(a).*$", replacement = "$2$1" }).Succeeded);

        Assert.Equal(["ab"], FinalTexts(world, "d"));
    }

    [Fact]
    public void AFormThatOnlyNeedsNfcIsNotStaged()
    {
        var world = Seed(("e\u0301a", "strip"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Nfc only"), TestActors.Person).Succeeded);

        var refused = Compose(world, "d", new { where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = "a$", replacement = "a" });

        Assert.Equal(RefusalCodes.RewriteLexemeFormPatternMatchesNothing, refused.Refusal!.Code);
    }

    [Fact]
    public void ASlowPatternRefusesTheWholeBatchNamingTheForm()
    {
        var world = Seed(("ba", "strip"), (new string('a', 40) + "b", "strip"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Slow"), TestActors.Person).Succeeded);

        var refused = Compose(world, "d", new { where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = "^(a+)+$", replacement = "x" });

        Assert.Equal(RefusalCodes.RewriteLexemeFormPatternTimeout, refused.Refusal!.Code);
        Assert.Contains(new string('a', 40) + "b", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("nothing was staged", refused.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryBlankedFormIsReportedOnceWithTheCount()
    {
        var world = Seed(Enumerable.Range(0, 12).Select(i => ($"zz{i}", (string?)"strip")).Append(("ok", "strip")).ToArray());
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Blank"), TestActors.Person).Succeeded);

        var refused = Compose(world, "d", new { where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = "^zz\\d+$", replacement = "" });

        Assert.Equal(RefusalCodes.RewriteLexemeFormEmptyForm, refused.Refusal!.Code);
        Assert.Contains("12 lexeme form(s)", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("and 2 more", refused.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ABadRequestIsRefusedWithACodeAndANextStep()
    {
        var world = Seed(("ba" + Marked, "strip"), ("xa", "other"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Refusals"), TestActors.Person).Succeeded);
        var entry = new { entryGuid = CanonicalId.FromGuid(world.Seeds[0].EntryId).Value, writingSystem = world.Ws, expectedForm = "ba" + Marked, newForm = "ba" };

        void Refused(object intent, string code, string? factContains = null)
        {
            var outcome = Compose(world, "d", intent);
            Assert.False(outcome.Succeeded);
            Assert.Equal(code, outcome.Refusal!.Code);
            Assert.True(RefusalCatalog.Specs[code].Next is not null);
            if (factContains is not null) Assert.Contains(factContains, outcome.Refusal.Facts["next"], StringComparison.Ordinal);
        }

        Refused(new { entries = new[] { entry }, where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = "a", replacement = "b" },
            RefusalCodes.RewriteLexemeFormChooseOne);
        Refused(new { setEmptyCitationForm = true }, RefusalCodes.RewriteLexemeFormChooseOne);
        Refused(new { where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = "(unclosed", replacement = "" },
            RefusalCodes.RewriteLexemeFormPatternInvalid);
        Refused(new { where = "nonsense is \"x\"", writingSystem = world.Ws, pattern = "a", replacement = "b" },
            RefusalCodes.RewriteLexemeFormWhereInvalid);
        Refused(new { where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = "zzz", replacement = "" },
            RefusalCodes.RewriteLexemeFormPatternMatchesNothing, "motif query entries");
        Refused(new { where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = ".*", replacement = "" },
            RefusalCodes.RewriteLexemeFormEmptyForm);
    }

    [Fact]
    public void FormsAreMatchedAndWrittenInNfc()
    {
        var decomposed = "éba" + Marked;
        var world = Seed((decomposed, "strip"), ("öka" + Marked, "strip"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Nfc"), TestActors.Person).Succeeded);

        var staged = Compose(world, "d", new { where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = @"éba \*\* \(w\)$|ö", replacement = "X" });

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var texts = FinalTexts(world, "d");
        Assert.Equal(["X", "Xka ** (w)"], texts);
        Assert.All(texts, text => Assert.True(text.IsNormalized(System.Text.NormalizationForm.FormC)));
    }

    [Fact]
    public void ThirteenHundredEntriesAreRewrittenAndTheDryRunListsEveryPair()
    {
        long StagingBytes(int count, int stripped, out World world, out CommandOutcome<ComposedOperationsResponse> staged)
        {
            world = Seed(Enumerable.Range(0, count).Select(i => ($"w{i}" + Marked, (string?)(i < stripped ? "strip" : "keep"))).ToArray());
            Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Many"), TestActors.Person).Succeeded);
            var owned = world;
            // The caller's thread does the staging; other threads would only add to the count.
            var (result, bytes) = WorkBudget.Measure(() => Compose(owned, "d", Strip(owned)));
            staged = result;
            return bytes;
        }
        var smallBytes = StagingBytes(350, 336, out _, out _);
        var allocated = StagingBytes(1400, 1343, out var world, out var staged);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var proposal = Final(world, "d");
        Assert.Equal(1343, proposal.Operations.Count(op => op.Kind == MoFormFormOperationKinds.SetForm));
        // A quadratic rewrite grows 16 times for 4 times the entries; linear allows 6.
        WorkBudget.AssertGrowth(smallBytes, 350, allocated, 1400, "staging the rewrite");
        var pairs = DryRunPairs(world, proposal);
        Assert.Equal(1343, pairs.Length);
        Assert.All(pairs, pair => Assert.Equal(pair.Before[..^Marked.Length], pair.After));
    }
}
