using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>An authored Text and a misspelling decision replay to the same operations on any copy of a project.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class AuthorTextIdentityTests(
    PristineProjectFixture pristine,
    AuthorTextIdentityTests.SharedAuthorTextFixture shared)
    : IClassFixture<AuthorTextIdentityTests.SharedAuthorTextFixture>
{
    public sealed class SharedAuthorTextFixture : IDisposable
    {
        private readonly TestTempDirectory _snapshotRoot = TestTempDirectory.Create("motif-author-text-snapshots-");
        private readonly string _workDirA;
        private readonly string _workDirB;
        private readonly string _baseSnapshotDir;
        private readonly string _heldSnapshotDir;
        private readonly string _kaunSnapshotDir;
        private string? _fwDataName;
        private string? _vernacularWs;
        private string? _analysisWs;
        private CanonicalId _heldTextId;
        private CanonicalId _kaunEntryId;
        private string? _kaunWordform;
        private string? _kaunForm;
        private string? _kaunMsa;
        private bool _baseBuilt;
        private bool _heldBuilt;
        private bool _kaunBuilt;

        public SharedAuthorTextFixture()
        {
            try
            {
                _workDirA = _snapshotRoot.Combine("work-a");
                _workDirB = _snapshotRoot.Combine("work-b");
                _baseSnapshotDir = _snapshotRoot.Combine("base-sita");
                _heldSnapshotDir = _snapshotRoot.Combine("held-applied");
                _kaunSnapshotDir = _snapshotRoot.Combine("kaun-applied");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal (string Path, string Ws, string AnalysisWs) RestorePrimary(PristineProjectFixture pristine)
        {
            EnsureBaseBuilt(pristine);
            var path = RestoreDirectory(_baseSnapshotDir, _workDirA, _fwDataName!);
            return (path, _vernacularWs!, _analysisWs!);
        }

        internal (string Path, string Ws, string AnalysisWs) RestoreSecondary(PristineProjectFixture pristine)
        {
            EnsureBaseBuilt(pristine);
            var path = RestoreDirectory(_baseSnapshotDir, _workDirB, _fwDataName!);
            return (path, _vernacularWs!, _analysisWs!);
        }

        internal (string Path, string Ws, CanonicalId TextId) RestoreHeldApplied(PristineProjectFixture pristine)
        {
            EnsureBaseBuilt(pristine);
            if (!_heldBuilt)
            {
                try
                {
                    var path = RestoreDirectory(_baseSnapshotDir, _workDirA, _fwDataName!);
                    var intent = Text(_vernacularWs!, "Held title", "novaform kitu", "a note");
                    Assert.True(ProposalCommands.New(new(path, Version, "held", "Synthetic held"), TestActors.Person).Succeeded);
                    Assert.True(Compose(path, "held", TextVerb, intent).Succeeded);
                    var proposal = LoadProposal(path, "held");
                    var id = proposal.Operations.Single(operation => operation.Kind == LangProjectTextsOperationKinds.Create).EntityId!.Value;
                    ApplyProposalToProject(path, "held", proposal);
                    SnapshotDirectoryAtomic(_workDirA, _heldSnapshotDir);
                    _heldTextId = id;
                    _heldBuilt = true;
                }
                catch
                {
                    QuiesceAllDatabases(_workDirA);
                    TryDeleteDirectory(_workDirA);
                    TryDeleteDirectory(_heldSnapshotDir);
                    _heldBuilt = false;
                    throw;
                }
            }
            var restored = RestoreDirectory(_heldSnapshotDir, _workDirA, _fwDataName!);
            return (restored, _vernacularWs!, _heldTextId);
        }

        internal (string Path, string VernacularWs, string AnalysisWs, CanonicalId EntryId, string Wordform, string Form, string Msa)
            RestoreKaunApplied(PristineProjectFixture pristine)
        {
            EnsureBaseBuilt(pristine);
            if (!_kaunBuilt)
            {
                try
                {
                    var path = RestoreDirectory(_baseSnapshotDir, _workDirA, _fwDataName!);
                    var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;
                    var stem = new
                    {
                        form = "kaun",
                        formWs = _vernacularWs!,
                        morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
                        gloss = "eat",
                        analysisWs = _analysisWs!,
                        msa = new { kind = "stem", category },
                    };
                    Assert.True(ProposalCommands.New(new(path, Version, "entry", "Synthetic"), TestActors.Person).Succeeded);
                    var composed = Compose(path, "entry", "compose-author-lexical-entry", stem);
                    Assert.True(composed.Succeeded, composed.Refusal?.Message);
                    var created = LoadProposal(path, "entry").Operations
                        .First(operation => operation.Kind == "lexical/lexDb/createEntries").EntityId!.Value;
                    ApplyDraft(path, "entry");
                    using (var cache = new FwDataProjectLoader().LoadPrivateCache(path))
                    {
                        _kaunWordform = CanonicalId.FromGuid(
                            cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances().Single().Guid).Value;
                        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                            .Single(item => item.LexemeFormOA is not null && item.MorphoSyntaxAnalysesOC.Any() &&
                                item.LexemeFormOA.Form.VernacularDefaultWritingSystem?.Text == "kaun");
                        _kaunForm = CanonicalId.FromGuid(entry.LexemeFormOA.Guid).Value;
                        _kaunMsa = CanonicalId.FromGuid(entry.MorphoSyntaxAnalysesOC.First().Guid).Value;
                    }
                    SnapshotDirectoryAtomic(_workDirA, _kaunSnapshotDir);
                    _kaunEntryId = created;
                    _kaunBuilt = true;
                }
                catch
                {
                    QuiesceAllDatabases(_workDirA);
                    TryDeleteDirectory(_workDirA);
                    TryDeleteDirectory(_kaunSnapshotDir);
                    _kaunBuilt = false;
                    throw;
                }
            }
            var restored = RestoreDirectory(_kaunSnapshotDir, _workDirA, _fwDataName!);
            return (restored, _vernacularWs!, _analysisWs!, _kaunEntryId, _kaunWordform!, _kaunForm!, _kaunMsa!);
        }

        private void EnsureBaseBuilt(PristineProjectFixture pristine)
        {
            if (_baseBuilt) return;
            try
            {
                string sourceDir, fwDataName, vernacularWs, analysisWs;
                using (var cache = pristine.NewScratch())
                {
                    NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                        cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(
                            TsStringUtils.MakeString("sita", cache.DefaultVernWs)));
                    new FwDataProjectLoader().SavePrivate(cache);
                    sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
                    fwDataName = Path.GetFileName(cache.ProjectId.Path);
                    vernacularWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
                    analysisWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
                }
                SnapshotDirectoryAtomic(sourceDir, _baseSnapshotDir);
                _fwDataName = fwDataName;
                _vernacularWs = vernacularWs;
                _analysisWs = analysisWs;
                _baseBuilt = true;
            }
            catch
            {
                TryDeleteDirectory(_baseSnapshotDir);
                _baseBuilt = false;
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
            TryDeleteDirectory(stagingDir);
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

        private static string RestoreDirectory(string snapshotDir, string workDir, string fwDataName)
        {
            var workFwDataPath = Path.Combine(workDir, fwDataName);
            var stores = CollectStorePaths(snapshotDir, workDir, workFwDataPath);
            QuiesceAllDatabases(workDir, stores);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            foreach (var store in stores)
                StoreFiles.DeleteOrphanSidecars(store);
            CopyDirectory(snapshotDir, workDir);
            return workFwDataPath;
        }

        private static HashSet<string> CollectStorePaths(string snapshotDir, string workDir, string workFwDataPath)
        {
            var stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { StorePathFor(workFwDataPath) };
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
            {
                foreach (var file in Directory.GetFiles(snapshotDir, pattern, SearchOption.AllDirectories))
                    stores.Add(Path.Combine(workDir, Path.GetRelativePath(snapshotDir, file)));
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

    private const string Version = "0.1.0";
    private const string TextVerb = "compose-author-text";
    private const string DecisionVerb = "compose-edit-analysis-decision";

    [Fact]
    public void TheSameTextComposedOnTwoCopiesGivesTheSameOperationsAndDigest()
    {
        var (first, ws, _) = shared.RestorePrimary(pristine);
        var (second, _, _) = shared.RestoreSecondary(pristine);
        var stored = new List<IReadOnlyList<OperationEnvelope>>();
        var digests = new List<string>();
        foreach (var path in new[] { first, second })
        {
            Assert.True(ProposalCommands.New(new(path, Version, "replay", "Synthetic replay"), TestActors.Person).Succeeded);
            var result = Compose(path, "replay", TextVerb, Text(ws, "Title", "novaform kitu", "novaform"));
            Assert.True(result.Succeeded, result.Refusal?.Message);
            stored.Add(Envelopes(path, "replay"));
            digests.Add(IntentDigest.Compute(LoadProposal(path, "replay")));
        }

        Assert.Equal(3, stored[0].Count);
        Assert.Equal(stored[0].Select(Describe), stored[1].Select(Describe));
        Assert.Equal(digests[0], digests[1]);
    }

    [Fact]
    public void TheSameComposeStepsOnTwoCopiesGiveTheSameDigest()
    {
        var entry = CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value;
        var digests = new List<string>();
        foreach (var (path, ws, _) in new[] { shared.RestorePrimary(pristine), shared.RestoreSecondary(pristine) })
        {
            Assert.True(ProposalCommands.New(new(path, Version, "pair", "Synthetic pair"), TestActors.Person).Succeeded);
            var result = ProposalCommands.ComposeBatch(new(path, Version, "pair", JsonSerializer.Serialize(new
            {
                intents = new object[]
                {
                    new { verb = "compose-delete-lexical-entry", intent = new { entry } },
                    new { verb = TextVerb, intent = Text(ws, "Title", "novaform kitu", "novaform") },
                },
            })), TestActors.Person);
            Assert.True(result.Succeeded, result.Refusal?.Message);
            var digest = IntentDigest.Compute(LoadProposal(path, "pair"));
            digests.Add(digest);
        }

        Assert.Equal(digests[0], digests[1]);
    }

    [Fact]
    public void TheEntityCreatingVerbsOfALaneBatchGiveTheSameDigestOnTwoCopiesAndHomographsStayApart()
    {
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;
        var entry = CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value;
        var digests = new List<string>();
        var ids = new List<string>();
        foreach (var (path, vernacular, ws) in new[] { shared.RestorePrimary(pristine), shared.RestoreSecondary(pristine) })
        {
            var stem = new { form = "kaun", formWs = vernacular, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
                gloss = "eat", analysisWs = ws, msa = new { kind = "stem", category } };
            var other = new { stem.form, stem.formWs, stem.morphType, gloss = "eat more", stem.analysisWs, stem.msa };
            var third = new { stem.form, stem.formWs, stem.morphType, gloss = "eat most", stem.analysisWs, stem.msa };
            Assert.True(ProposalCommands.New(new(path, Version, "lane", "Synthetic lane"), TestActors.Person).Succeeded);
            var first = ProposalCommands.ComposeBatch(new(path, Version, "lane", JsonSerializer.Serialize(new
            {
                intents = new object[]
                {
                    new { verb = "compose-author-exception-feature", intent = new { name = "Loan stem", ws } },
                    new { verb = "compose-author-lexical-entry", intent = stem },
                    new { verb = "compose-author-lexical-entry", intent = other },
                    new { verb = "compose-add-sense", intent = new { entry, gloss = "another", analysisWs = ws } },
                    new { verb = "compose-author-alternate-form", intent = new { entry, form = "kauni", formWs = vernacular,
                        morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value } },
                    new { verb = "compose-author-affix-slot", intent = new { category, name = "Tense", ws, optional = true }, @as = "slot" },
                    new { verb = "compose-author-compound-rule", intent = new { kind = "endocentric", name = "N+N", left = category, right = category } },
                },
            })), TestActors.Person);
            Assert.True(first.Succeeded, first.Refusal?.Message);
            var second = Compose(path, "lane", "compose-author-lexical-entry", third);
            Assert.True(second.Succeeded, second.Refusal?.Message);
            var operations = Envelopes(path, "lane");
            Assert.Equal(operations.Count, operations.Select(operation => operation.OperationId).Distinct().Count());
            Assert.Equal(operations.Count(operation => operation.EntityId is not null),
                operations.Where(operation => operation.EntityId is not null).Select(operation => operation.EntityId).Distinct().Count());
            digests.Add(IntentDigest.Compute(LoadProposal(path, "lane")));
            ids.Add(string.Join(",", operations.Select(Describe)));
        }

        Assert.Equal(digests[0], digests[1]);
        Assert.Equal(ids[0], ids[1]);
    }

    [Fact]
    public void AnIntentRepeatedInAFreshDraftAfterAnApplyIsRefusedAsADuplicate()
    {
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;
        var (path, vernacular, ws, _, _, _, _) = shared.RestoreKaunApplied(pristine);
        var stem = new { form = "kaun", formWs = vernacular, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
            gloss = "eat", analysisWs = ws, msa = new { kind = "stem", category } };
        Assert.True(ProposalCommands.New(new(path, Version, "again", "Synthetic"), TestActors.Person).Succeeded);

        var again = Compose(path, "again", "compose-author-lexical-entry", stem);

        Assert.False(again.Succeeded);
        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, again.Refusal!.Code);
        Assert.Equal("the project", again.Refusal.Facts["origin"]);
    }

    [Fact]
    public void AnUnrelatedApplyOnTheLiveCopyBetweenTheScratchAndLiveComposeLeavesTheIdsTheSame()
    {
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;
        var (scratch, vernacular, ws) = shared.RestorePrimary(pristine);
        var (live, _, _) = shared.RestoreSecondary(pristine);
        object Entry(string form) => new { form, formWs = vernacular, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
            gloss = "eat", analysisWs = ws, msa = new { kind = "stem", category } };

        Assert.True(ProposalCommands.New(new(scratch, Version, "mine", "Synthetic"), TestActors.Person).Succeeded);
        Assert.True(Compose(scratch, "mine", "compose-author-lexical-entry", Entry("kaun")).Succeeded);

        Assert.True(ProposalCommands.New(new(live, Version, "other", "Synthetic"), TestActors.Person).Succeeded);
        Assert.True(Compose(live, "other", "compose-author-lexical-entry", Entry("zzzz")).Succeeded);
        var other = LoadProposal(live, "other");
        ApplyProposalToProject(live, "other", other);
        Assert.True(ProposalCommands.New(new(live, Version, "mine", "Synthetic"), TestActors.Person).Succeeded);
        Assert.True(Compose(live, "mine", "compose-author-lexical-entry", Entry("kaun")).Succeeded);

        Assert.Equal(string.Join(",", Envelopes(scratch, "mine").Select(Describe)),
            string.Join(",", Envelopes(live, "mine").Select(Describe)));
        Assert.Equal(IntentDigest.Compute(LoadProposal(scratch, "mine")), IntentDigest.Compute(LoadProposal(live, "mine")));
    }

    [Fact]
    public void AnEntryAppliedThenDeletedIsNotGivenItsIdentityAgainByTheSameIntent()
    {
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;
        var (path, vernacular, ws, created, _, _, _) = shared.RestoreKaunApplied(pristine);
        var stem = new { form = "kaun", formWs = vernacular, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
            gloss = "eat", analysisWs = ws, msa = new { kind = "stem", category } };

        Assert.True(ProposalCommands.New(new(path, Version, "gone", "Synthetic"), TestActors.Person).Succeeded);
        var deleted = Compose(path, "gone", "compose-delete-lexical-entry", new { entry = created.Value });
        Assert.True(deleted.Succeeded, deleted.Refusal?.Message);
        ApplyDraft(path, "gone");

        Assert.True(ProposalCommands.New(new(path, Version, "again", "Synthetic"), TestActors.Person).Succeeded);
        Assert.True(Compose(path, "again", "compose-author-lexical-entry", stem).Succeeded);
        var recreated = LoadProposal(path, "again").Operations.First(operation => operation.Kind == "lexical/lexDb/createEntries").EntityId!.Value;
        Assert.NotEqual(created, recreated);
    }

    [Fact]
    public void AnAnalysisAppliedThenDeletedIsNotGivenItsIdentityAgainByTheSameDecision()
    {
        var (path, _, _, _, wordform, form, msa) = shared.RestoreKaunApplied(pristine);
        var reading = new { decision = "add-reading", wordform, morphs = new[] { new { form, msa } } };

        Assert.True(ProposalCommands.New(new(path, Version, "add", "Synthetic"), TestActors.Person).Succeeded);
        var added = Compose(path, "add", DecisionVerb, reading);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var created = LoadProposal(path, "add").Operations.Single(operation => operation.Kind == WfiAnalysisOperationKinds.CreateAnalysis).EntityId!.Value;
        ApplyDraft(path, "add");

        // The analysis is deleted from the project; the applied Proposal that created it still names its id.
        using (var cache = new FwDataProjectLoader().LoadPrivateCache(path))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<IWfiAnalysisRepository>().GetObject(created.ToGuid()).Delete());
            new FwDataProjectLoader().SavePrivate(cache);
        }

        Assert.True(ProposalCommands.New(new(path, Version, "again", "Synthetic"), TestActors.Person).Succeeded);
        var again = Compose(path, "again", DecisionVerb, reading);
        Assert.True(again.Succeeded, again.Refusal?.Message);
        var recreated = LoadProposal(path, "again").Operations.Single(operation => operation.Kind == WfiAnalysisOperationKinds.CreateAnalysis).EntityId!.Value;
        Assert.NotEqual(created, recreated);
    }

    [Fact]
    public void ADifferentTextOrTitleGetsDifferentIdentitiesSoTwoTextsMayShareATitle()
    {
        var (path, ws, _) = shared.RestorePrimary(pristine);
        Assert.True(ProposalCommands.New(new(path, Version, "distinct", "Synthetic distinct"), TestActors.Person).Succeeded);
        Assert.True(Compose(path, "distinct", TextVerb, Text(ws, "Title", "novaform kitu", "one note")).Succeeded);
        Assert.True(Compose(path, "distinct", TextVerb, Text(ws, "Title", "novaform kitu", "another note")).Succeeded);
        Assert.True(Compose(path, "distinct", TextVerb, Text(ws, "Other title", "novaform kitu", "one note")).Succeeded);

        var creations = Envelopes(path, "distinct").Where(operation => operation.Kind == LangProjectTextsOperationKinds.Create).ToArray();
        Assert.Equal(3, creations.Length);
        Assert.Equal(3, creations.Select(operation => operation.EntityId).Distinct().Count());
        Assert.Equal(3, creations.Select(operation => operation.OperationId).Distinct().Count());
        var all = Envelopes(path, "distinct");
        Assert.Equal(all.Count, all.Select(operation => operation.OperationId).Distinct().Count());
    }

    [Fact]
    public void ComposingATextTheDraftOrTheProjectAlreadyHoldsStagesNothingMore()
    {
        var (path, ws, _) = shared.RestorePrimary(pristine);
        const string draft = "twice";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Synthetic twice"), TestActors.Person).Succeeded);
        var intent = Text(ws, "Title", "novaform kitu", "a note");
        Assert.True(Compose(path, draft, TextVerb, intent).Succeeded);
        var before = Envelopes(path, draft).Select(Describe).ToArray();

        var again = Compose(path, draft, TextVerb, intent);

        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.Equal(before, Envelopes(path, draft).Select(Describe));
        Assert.Equal(before.Length, Envelopes(path, draft).Select(operation => operation.OperationId).Distinct().Count());
    }

    [Fact]
    public void AWordformThenATextUsingItThenAMisspellingDecisionReplayWithoutRenumbering()
    {
        var (first, ws, _) = shared.RestorePrimary(pristine);
        var (second, _, _) = shared.RestoreSecondary(pristine);
        var stored = new List<IReadOnlyList<OperationEnvelope>>();
        var digests = new List<string>();
        foreach (var path in new[] { first, second })
        {
            Assert.True(ProposalCommands.New(new(path, Version, "whole", "Synthetic whole"), TestActors.Person).Succeeded);
            Assert.True(Compose(path, "whole", "compose-author-wordform", new { form = "novaform", writingSystem = ws }).Succeeded);
            var text = Compose(path, "whole", TextVerb, Text(ws, "Title", "novaform kitu", "a note"));
            Assert.True(text.Succeeded, text.Refusal?.Message);
            var marked = Compose(path, "whole", DecisionVerb, new
            {
                decision = "misspelled", wordform = $"lookup:wordform:novaform|{ws}",
                intendedForm = new { form = "novoform", writingSystem = ws }, note = "typo",
            });
            Assert.True(marked.Succeeded, marked.Refusal?.Message);
            stored.Add(Envelopes(path, "whole"));
            digests.Add(IntentDigest.Compute(LoadProposal(path, "whole")));
        }

        var wordformCreations = stored[0].Where(operation => operation.Kind == LangProjectWordformsOperationKinds.Create).ToArray();
        Assert.Equal(2, wordformCreations.Length);
        Assert.Contains(stored[0], operation => operation.Kind == WfiWordformSpellingStatusOperationKinds.SetSpellingStatus);
        Assert.Equal(stored[0].Select(Describe), stored[1].Select(Describe));
        Assert.Equal(digests[0], digests[1]);
    }

    [Fact]
    public void ASecondWriteToTheSpellingSlotIsRefusedSoADerivedDecisionIdNeverRepeatsInADraft()
    {
        var (path, ws, _) = shared.RestorePrimary(pristine);
        Assert.True(ProposalCommands.New(new(path, Version, "toggle", "Synthetic toggle"), TestActors.Person).Succeeded);
        Assert.True(Compose(path, "toggle", "compose-author-wordform", new { form = "novaform", writingSystem = ws }).Succeeded);
        object mark = new
        {
            decision = "misspelled", wordform = $"lookup:wordform:novaform|{ws}",
            intendedForm = new { form = "novoform", writingSystem = ws },
        };
        Assert.True(Compose(path, "toggle", DecisionVerb, mark).Succeeded);

        var repeated = Compose(path, "toggle", DecisionVerb, mark);
        var cleared = Compose(path, "toggle", DecisionVerb, new { decision = "clear-misspelled", wordform = $"lookup:wordform:novaform|{ws}" });

        Assert.False(repeated.Succeeded);
        Assert.False(cleared.Succeeded);
        var operations = Envelopes(path, "toggle");
        Assert.Equal(operations.Count, operations.Select(operation => operation.OperationId).Distinct().Count());
    }

    [Fact]
    public void ARepeatNamesTheTextAsAlreadyAuthored()
    {
        var (path, ws, _) = shared.RestorePrimary(pristine);
        const string draft = "held";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Synthetic held"), TestActors.Person).Succeeded);
        var intent = Text(ws, "Held title", "novaform kitu", "a note");
        Assert.True(Compose(path, draft, TextVerb, intent).Succeeded);

        var again = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft, "compose-author-text", JsonSerializer.Serialize(intent)), TestActors.Person);

        Assert.True(again.Succeeded, again.Refusal?.Message);
        var held = Assert.Single(again.Value!.RelatedObjects!);
        Assert.StartsWith("already authored: Held title ", held.Name, StringComparison.Ordinal);
    }

    [Fact]
    public void ATextEditedInFieldWorksSinceIsRefusedNamingTheDifference() =>
        AssertRefusedAfterEditing("notes differ", (cache, text) =>
        {
            var analysis = cache.DefaultAnalWs;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                ((IStTxtPara)text.ContentsOA!.ParagraphsOS[0]).SegmentsOS[0].NotesOS[0].Content
                    .set_String(analysis, TsStringUtils.MakeString("changed", analysis)));
        });

    [Fact]
    public void ANoteChangedInASecondWritingSystemIsRefused() =>
        AssertRefusedAfterEditing("another writing system", (cache, text) =>
        {
            var vernacular = cache.DefaultVernWs;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                ((IStTxtPara)text.ContentsOA!.ParagraphsOS[0]).SegmentsOS[0].NotesOS[0].Content
                    .set_String(vernacular, TsStringUtils.MakeString("extra", vernacular)));
        });

    [Fact]
    public void ASegmentSplitInFieldWorksIsRefused() =>
        AssertRefusedAfterEditing("segments", (cache, text) =>
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var paragraph = (IStTxtPara)text.ContentsOA!.ParagraphsOS[0];
                var extra = cache.ServiceLocator.GetInstance<ISegmentFactory>().Create();
                paragraph.SegmentsOS.Add(extra);
            }));

    // Restores an applied Text, changes it as FieldWorks could, then composes the same intent again.
    private void AssertRefusedAfterEditing(string expected, Action<LcmCache, IText> edit)
    {
        var (path, ws, id) = shared.RestoreHeldApplied(pristine);
        var intent = Text(ws, "Held title", "novaform kitu", "a note");
        using (var cache = new FwDataProjectLoader().LoadPrivateCache(path))
        {
            edit(cache, (IText)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(id.ToGuid()));
            new FwDataProjectLoader().SavePrivate(cache);
        }

        Assert.True(ProposalCommands.New(new(path, Version, "later", "Synthetic later"), TestActors.Person).Succeeded);
        var refused = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, "later", "compose-author-text", JsonSerializer.Serialize(intent)), TestActors.Person);
        Assert.False(refused.Succeeded);
        Assert.Contains("Held title", refused.Refusal!.Message, StringComparison.Ordinal);
        Assert.Contains(expected, refused.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DerivedIdsForAFixedIntentArePinnedSoTheirInputShapeCannotChangeThemSilently()
    {
        var intent = new AuthorTextIntent("Pinned", "qaa-x-pin", [new AuthorTextParagraph([new AuthorTextSegment("one two", Notes: ["n"])])]);
        var text = AuthorTextComposer.IdentityOf("qaa-x-pin", "en", intent);

        Assert.Equal("1uAEX6hvg2ad56gY7c-qrg", text.Value);
        Assert.Equal("xIJrobRugLe8GDLPE5nefg", AuthorWordformComposer.IdentityOf("qaa-x-pin", "novaform").Value);
        Assert.Equal("UAFmbqLHi9GTkQX34zdtrA", AuthorWordformComposer.OperationIdOf(AuthorWordformComposer.IdentityOf("qaa-x-pin", "novaform")).Value);
    }

    private static string Describe(OperationEnvelope operation) =>
        $"{operation.OperationId.Value}|{operation.Kind}|{operation.EntityId?.Value}|{operation.Target?.Value}|{operation.After?.GetRawText()}";

    private static object Text(string ws, string title, string baseline, string note) => new
    {
        title, ws,
        paragraphs = new[] { new { segments = new object[] { new { text = baseline, notes = new[] { note } } } } },
    };

    private static void ApplyProposalToProject(string path, string name, Proposal proposal)
    {
        using var cache = new FwDataProjectLoader().LoadPrivateCache(path);
        using (var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadPrivateCache(path), name))
            ProposalApplier.Apply(cache, proposal, ProposalDryRunner.Run(scratch, proposal).Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        new FwDataProjectLoader().SavePrivate(cache);
    }

    private static void ApplyDraft(string path, string name)
    {
        var proposal = LoadProposal(path, name);
        ApplyProposalToProject(path, name, proposal);
        using var database = ProjectMotifDatabase.Open(path);
        var repository = new ProposalRepository(database);
        var record = repository.GetDraft(name);
        repository.SaveRevision(new ProposalRevisionRecord(record.ProposalId, IntentDigest.Compute(proposal),
            ProposalCommands.BuildProposalJson(ProposalCommands.DeserializeDraft(record.ProposalJson!)), "applied", null, null, null), TestActors.Person.Identity);
        repository.SetStatus(record.ProposalId, "applied", null);
    }

    private static CommandOutcome<ComposedBatchResponse> Compose(string path, string draft, string verb, object intent) =>
        ProposalCommands.ComposeBatch(new(path, Version, draft,
            JsonSerializer.Serialize(new { intents = new object[] { new { verb, intent } } })), TestActors.Person);

    private static Proposal LoadProposal(string path, string name)
    {
        using var database = ProjectMotifDatabase.Open(path);
        var document = ProposalCommands.DeserializeDraft(new ProposalRepository(database).GetDraft(name).ProposalJson!);
        return ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(document));
    }

    private static IReadOnlyList<OperationEnvelope> Envelopes(string path, string name) => LoadProposal(path, name).Operations;
}
