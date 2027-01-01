using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries.Subjects;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Every verb that reads a Proposal's after grammar resolves it the same way: a Trial copy that is not current for the
/// Proposal is not read, a scratch build of the Proposal is, and the response says which.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class StaleTrialCopyVerbTests(
    PristineProjectFixture pristine,
    StaleTrialCopyVerbTests.SharedStaleTrialFixture shared)
    : IClassFixture<StaleTrialCopyVerbTests.SharedStaleTrialFixture>, IDisposable
{
    public sealed class SharedStaleTrialFixture : IDisposable
    {
        private readonly string? _snapshotRoot;
        private readonly string _plainWorkDir;
        private readonly string _plainManagedRoot;
        private readonly string _plainPreTrialWorkSnapshot;
        private readonly string _plainPreTrialManagedSnapshot;
        private readonly string _plainStaleWorkSnapshot;
        private readonly string _plainStaleManagedSnapshot;
        private string? _plainProjectPath;
        private string? _plainProposalId;
        private string? _plainStaleDecoy;
        private RemoveOnDispose? _plainStaleScratch;
        private bool _plainPreTrialBuilt;
        private bool _plainStaleBuilt;
        private bool _plainShowingStale;
        private bool _plainDirty;

        private readonly string _seededWorkDir;
        private readonly string _seededManagedRoot;
        private readonly string _seededStaleWorkSnapshot;
        private readonly string _seededStaleManagedSnapshot;
        private string? _seededProjectPath;
        private string? _seededProposalId;
        private string? _seededStaleDecoy;
        private RemoveOnDispose? _seededStaleScratch;
        private readonly Dictionary<string, string> _seededLexemeOf = [];
        private bool _seededStaleBuilt;

        public SharedStaleTrialFixture()
        {
            try
            {
                _snapshotRoot = MachineScope.UniqueScratch("motif-stale-trial-snapshots-");
                _plainWorkDir = Path.Combine(_snapshotRoot, "plain-work");
                _plainManagedRoot = Path.Combine(_snapshotRoot, "plain-managed");
                _plainPreTrialWorkSnapshot = Path.Combine(_snapshotRoot, "plain-pre-work-snap");
                _plainPreTrialManagedSnapshot = Path.Combine(_snapshotRoot, "plain-pre-managed-snap");
                _plainStaleWorkSnapshot = Path.Combine(_snapshotRoot, "plain-stale-work-snap");
                _plainStaleManagedSnapshot = Path.Combine(_snapshotRoot, "plain-stale-managed-snap");

                _seededWorkDir = Path.Combine(_snapshotRoot, "seeded-work");
                _seededManagedRoot = Path.Combine(_snapshotRoot, "seeded-managed");
                _seededStaleWorkSnapshot = Path.Combine(_snapshotRoot, "seeded-stale-work-snap");
                _seededStaleManagedSnapshot = Path.Combine(_snapshotRoot, "seeded-stale-managed-snap");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal (string Path, string ProposalId, string DecoyPath) GetPlainStaleReadOnly(PristineProjectFixture pristine)
        {
            EnsurePlainStaleBuilt(pristine);
            if (!_plainShowingStale || _plainDirty)
            {
                RestorePair(_plainStaleWorkSnapshot, _plainWorkDir, _plainProjectPath!,
                    _plainStaleManagedSnapshot, _plainManagedRoot);
                _plainShowingStale = true;
                _plainDirty = false;
            }
            return (_plainProjectPath!, _plainProposalId!, _plainStaleDecoy!);
        }

        internal (string Path, string ProposalId) RestorePlainPreTrialMutable(PristineProjectFixture pristine)
        {
            EnsurePlainPreTrialBuilt(pristine);
            RestorePair(_plainPreTrialWorkSnapshot, _plainWorkDir, _plainProjectPath!,
                _plainPreTrialManagedSnapshot, _plainManagedRoot);
            _plainShowingStale = false;
            _plainDirty = true;
            return (_plainProjectPath!, _plainProposalId!);
        }

        internal (string Path, string ProposalId, string DecoyPath, IReadOnlyDictionary<string, string> LexemeOf) GetSeededStaleReadOnly(
            PristineProjectFixture pristine)
        {
            EnsureSeededStaleBuilt(pristine);
            return (_seededProjectPath!, _seededProposalId!, _seededStaleDecoy!, _seededLexemeOf);
        }

        private void EnsurePlainPreTrialBuilt(PristineProjectFixture pristine)
        {
            if (_plainPreTrialBuilt) return;
            try
            {
                var (projectPath, proposalId) = BuildPreTrialProject(pristine, _plainWorkDir, _plainManagedRoot, null);
                SnapshotDirectoryAtomic(_plainWorkDir, projectPath, _plainPreTrialWorkSnapshot);
                SnapshotDirectoryAtomic(_plainManagedRoot, null, _plainPreTrialManagedSnapshot);
                _plainProjectPath = projectPath;
                _plainProposalId = proposalId;
                _plainPreTrialBuilt = true;
                _plainShowingStale = false;
                _plainDirty = false;
            }
            catch
            {
                QuiesceDatabasesUnder(_plainWorkDir);
                QuiesceDatabasesUnder(_plainManagedRoot);
                TryDeleteDirectory(_plainWorkDir);
                TryDeleteDirectory(_plainManagedRoot);
                TryDeleteDirectory(_plainPreTrialWorkSnapshot);
                TryDeleteDirectory(_plainPreTrialManagedSnapshot);
                _plainProjectPath = null;
                _plainProposalId = null;
                _plainPreTrialBuilt = false;
                _plainShowingStale = false;
                _plainDirty = false;
                throw;
            }
        }

        private void EnsurePlainStaleBuilt(PristineProjectFixture pristine)
        {
            if (_plainStaleBuilt) return;
            EnsurePlainPreTrialBuilt(pristine);
            try
            {
                if (_plainDirty)
                    RestorePair(_plainPreTrialWorkSnapshot, _plainWorkDir, _plainProjectPath!,
                        _plainPreTrialManagedSnapshot, _plainManagedRoot);
                var (scratch, decoy) = AddFailedStaleTrial(_plainProjectPath!, _plainProposalId!, limits: null, createDecoy: true);
                _plainStaleScratch = scratch;
                _plainStaleDecoy = decoy;
                SnapshotDirectoryAtomic(_plainWorkDir, _plainProjectPath!, _plainStaleWorkSnapshot);
                SnapshotDirectoryAtomic(_plainManagedRoot, null, _plainStaleManagedSnapshot);
                _plainStaleBuilt = true;
                _plainShowingStale = true;
                _plainDirty = false;
            }
            catch
            {
                _plainStaleScratch?.Dispose();
                _plainStaleScratch = null;
                _plainStaleDecoy = null;
                TryDeleteDirectory(_plainStaleWorkSnapshot);
                TryDeleteDirectory(_plainStaleManagedSnapshot);
                _plainStaleBuilt = false;
                _plainShowingStale = false;
                _plainDirty = true;
                throw;
            }
        }

        private void EnsureSeededStaleBuilt(PristineProjectFixture pristine)
        {
            if (_seededStaleBuilt) return;
            try
            {
                _seededLexemeOf.Clear();
                var (projectPath, proposalId) = BuildPreTrialProject(pristine, _seededWorkDir, _seededManagedRoot, _seededLexemeOf);
                var (scratch, decoy) = AddFailedStaleTrial(projectPath, proposalId, limits: null, createDecoy: true);
                _seededStaleScratch = scratch;
                _seededStaleDecoy = decoy;
                SnapshotDirectoryAtomic(_seededWorkDir, projectPath, _seededStaleWorkSnapshot);
                SnapshotDirectoryAtomic(_seededManagedRoot, null, _seededStaleManagedSnapshot);
                _seededProjectPath = projectPath;
                _seededProposalId = proposalId;
                _seededStaleBuilt = true;
            }
            catch
            {
                _seededStaleScratch?.Dispose();
                _seededStaleScratch = null;
                _seededStaleDecoy = null;
                _seededLexemeOf.Clear();
                QuiesceDatabasesUnder(_seededWorkDir);
                QuiesceDatabasesUnder(_seededManagedRoot);
                TryDeleteDirectory(_seededWorkDir);
                TryDeleteDirectory(_seededManagedRoot);
                TryDeleteDirectory(_seededStaleWorkSnapshot);
                TryDeleteDirectory(_seededStaleManagedSnapshot);
                _seededProjectPath = null;
                _seededProposalId = null;
                _seededStaleBuilt = false;
                throw;
            }
        }

        private static (string ProjectPath, string ProposalId) BuildPreTrialProject(
            PristineProjectFixture pristine, string workDir, string managedRoot, Dictionary<string, string>? lexemeOf)
        {
            var copied = pristine.CopyProjectFile();
            var sourceDir = Path.GetDirectoryName(copied)!;
            var fwDataName = Path.GetFileName(copied);
            QuiesceDatabasesUnder(workDir);
            QuiesceDatabasesUnder(managedRoot);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            if (Directory.Exists(managedRoot))
                Directory.Delete(managedRoot, recursive: true);
            CopyDirectory(sourceDir, workDir);
            Directory.CreateDirectory(managedRoot);
            var path = Path.Combine(workDir, fwDataName);
            string ws;
            using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
            {
                ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
                if (lexemeOf is not null)
                {
                    var services = cache.ServiceLocator;
                    NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                    {
                        var noun = services.GetInstance<IPartOfSpeechFactory>().Create();
                        cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(noun);
                        noun.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("Noun", cache.DefaultAnalWs));
                        var nineClass = services.GetInstance<IMoInflClassFactory>().Create();
                        noun.InflectionClassesOC.Add(nineClass);
                        nineClass.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("Class9", cache.DefaultAnalWs));
                        // Two homograph stems: the same form, told apart only by entry.
                        foreach (var gloss in new[] { "book", "ban" })
                        {
                            var entry = services.GetInstance<ILexEntryFactory>().Create();
                            var lexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
                            entry.LexemeFormOA = lexeme;
                            lexeme.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
                            lexeme.Form.set_String(cache.DefaultVernWs, "tabu");
                            lexemeOf[gloss] = lexeme.Guid.ToString();
                            var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                            entry.MorphoSyntaxAnalysesOC.Add(msa);
                            msa.PartOfSpeechRA = noun;
                            msa.InflectionClassRA = nineClass;
                            var sense = services.GetInstance<ILexSenseFactory>().Create();
                            entry.SensesOS.Add(sense);
                            sense.MorphoSyntaxAnalysisRA = msa;
                            sense.Gloss.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(gloss, cache.DefaultAnalWs));
                        }
                    });
                    new FwDataProjectLoader().SavePrivate(cache);
                }
            }
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), managedRoot).Succeeded);
            const string draft = "after-word";
            Assert.True(ProposalCommands.New(new(path, Version, draft, "Adds a word"), TestActors.Person).Succeeded);
            var input = JsonSerializer.Serialize(new
            {
                title = "After", ws,
                paragraphs = new[] { new { segments = new[] { new { text = Marker + ".", freeTranslation = "t", notes = Array.Empty<string>() } } } },
            });
            Assert.True(ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft, "compose-author-text", input), TestActors.Person).Succeeded);
            Assert.True(DraftRationale.Write(path, Version, draft, "A text that adds a wordform.").Succeeded);
            var finalized = DraftRationale.Finalize(new(path, Version, draft));
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
            return (path, finalized.Value!.ProposalId);
        }

        private static void RestorePair(string workSnap, string workDir, string projectPath, string managedSnap, string managedRoot)
        {
            var storePath = StorePathFor(projectPath);
            var machineDbPath = MotifDataPaths.MachineDatabase(MachineScope.FullPath(managedRoot));
            RestoreDirectory(workSnap, workDir, storePath);
            RestoreDirectory(managedSnap, managedRoot, machineDbPath);
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string? fwDataPath, string targetDir)
        {
            var extraDb = fwDataPath is null ? null : StorePathFor(fwDataPath);
            CheckpointDatabasesUnder(sourceDir, extraDb);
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
                if (Path.GetFileName(db).Equals("motif.db", StringComparison.OrdinalIgnoreCase))
                {
                    CheckpointMachineDatabase(db);
                }
                else
                {
                    StoreFiles.Quiesce(db);
                    MotifDatabase.CheckpointHeldExclusively(db);
                }
            }
        }

        private static void CheckpointMachineDatabase(string dbPath)
        {
            StoreFiles.Quiesce(dbPath);
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = 30,
            }.ToString();
            using (var connection = new SqliteConnection(cs))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                using var reader = command.ExecuteReader();
                // Columns: busy, log frames, checkpointed frames; last two are -1 outside WAL mode.
                if (!reader.Read() || reader.GetInt64(0) != 0 || reader.GetInt64(1) > 0)
                    throw new IOException($"The machine store WAL could not be checkpointed: {dbPath}");
            }
            StoreFiles.Quiesce(dbPath);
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
            _plainStaleScratch?.Dispose();
            _seededStaleScratch?.Dispose();
            if (_snapshotRoot is not null)
                TryDeleteDirectory(_snapshotRoot);
        }
    }

    private const string Marker = "zyxqword";
    private const string Version = "0.1.0";
    private const string Word = "sagd";
    private readonly string _root = MachineScope.Scratch("SIL.Motif.StaleTrialCopyVerbTests", Guid.NewGuid().ToString("N"));
    private readonly List<TestTempDirectory> _tempDirs = [];

    public void Dispose()
    {
        foreach (var temp in _tempDirs)
            temp.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private readonly Dictionary<string, string> _lexemeOf = [];

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }

    // A Proposal that adds a word, and a failed Trial of it whose copy lacks the word.
    private (string Path, string ProposalId, IDisposable Scratch, string DecoyPath) ProjectWithAStaleTrialCopy(TrialLimits? limits = null, bool seedLexicon = false)
    {
        if (seedLexicon)
        {
            var (seededPath, seededProposalId, seededDecoy, lexemeOf) = shared.GetSeededStaleReadOnly(pristine);
            foreach (var (gloss, guid) in lexemeOf)
                _lexemeOf[gloss] = guid;
            return (seededPath, seededProposalId, NoOpDisposable.Instance, seededDecoy);
        }
        if (limits is null)
        {
            var (plainPath, plainProposalId, plainDecoy) = shared.GetPlainStaleReadOnly(pristine);
            return (plainPath, plainProposalId, NoOpDisposable.Instance, plainDecoy);
        }
        var (path, proposalId) = shared.RestorePlainPreTrialMutable(pristine);
        var (scratch, decoy) = AddFailedStaleTrial(path, proposalId, limits, createDecoy: true);
        return (path, proposalId, scratch, decoy);
    }

    private (string Path, string ProposalId) MutablePlainProjectWithStaleRecord()
    {
        var (path, proposalId) = shared.RestorePlainPreTrialMutable(pristine);
        var _ = AddFailedStaleTrial(path, proposalId, limits: null, createDecoy: false);
        return (path, proposalId);
    }

    private static (RemoveOnDispose Scratch, string DecoyPath) AddFailedStaleTrial(
        string path, string proposalId, TrialLimits? limits, bool createDecoy)
    {
        var jobId = "stale-" + Guid.NewGuid().ToString("N");
        var scratch = new RemoveOnDispose(TrialScratchPath.ForJob(jobId));
        var decoy = Path.Combine(TrialScratchPath.ForJob(jobId), "copy.fwdata");
        if (createDecoy)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(decoy)!);
            File.Copy(path, decoy);
        }
        var recorded = ProjectStoreCommand.Run<string>(path, Version, (database, project) =>
        {
            var record = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
            var jobs = new JobRepository(database);
            var json = JsonSerializer.Serialize(new
            {
                proposal = StoredProposalRevision.Content(database, JobCommands.CanonicalProposalJson(record)), scope = (string?)null, words = new[] { Word },
                allWords = false, baselineAssessmentIds = (string[]?)null, sample = (string?)null, limits,
            }, MotifJson.CreateOptions());
            var job = jobs.Create(jobId, ProjectWorkspaceKey.Compute(project), TrialJobHandler.TrialKind, json,
                "2026-09-24T11:00:00Z");
            job = jobs.Transition(job.JobId, JobStatus.Running);
            jobs.Transition(job.JobId, JobStatus.Failed, job.Version, JobFailureCategory.Cancellation);
            return CommandOutcome<string>.Success(job.JobId);
        });
        Assert.True(recorded.Succeeded, recorded.Refusal?.Message);
        return (scratch, decoy);
    }

    private sealed class RemoveOnDispose(string directory) : IDisposable
    {
        public void Dispose()
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static FakeInvoker Recording() => new() { Respond = _ => new PanGlossOutcome.Unavailable("no parser in this test") };

    private static string GrammarOf(PanGlossRequest request) => request switch
    {
        PanGlossRequest.RejectionTrace trace => trace.GrammarPath,
        PanGlossRequest.WhyNot whyNot => whyNot.GrammarPath,
        PanGlossRequest.GenerateRequests generate => generate.GrammarPath,
        _ => throw new InvalidOperationException(request.GetType().Name),
    };

    private static void AssertScratchBuild(string described)
    {
        Assert.Contains("a scratch build of the Proposal", described, StringComparison.Ordinal);
    }

    // Parses every word as one morph spelling the whole word and records the grammar it was asked to read.
    private sealed class RecordingParse(List<TestTempDirectory> tempDirs) : IRealizesIndexBuilder
    {
        public string Identity => "recording-parse-01";

        public List<string> Grammars { get; } = [];

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Grammars.Add(grammarPath);
            var temp = TestTempDirectory.Create("recording-parse-");
            tempDirs.Add(temp);
            var path = Path.Combine(temp.FullName, "analyses.jsonl");
            File.WriteAllLines(path, words.Select((word, index) =>
                "{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":" + index + ",\"word\":\"" + word + "\",\"elapsedMs\":0,\"capped\":false,\"timedOut\":false,\"invalidShape\":false," +
                "\"analyses\":[{\"morphs\":[{\"form\":\"573d0f58-2271-409c-ba66-dac1d356373a\",\"msa\":\"568c4482-a8ab-46c5-8434-beadf5fcd625\",\"inflType\":null,\"guessedString\":null}]," +
                "\"morphSpans\":{\"morphemes\":[{\"item\":0,\"reason\":null,\"rule\":null,\"spans\":[{\"offsets\":[0," + word.Length + "],\"segments\":[0," + word.Length + "],\"text\":\"" + word + "\"}]}]," +
                "\"segmentCount\":" + word.Length + ",\"surface\":\"" + word + "\",\"unattributed\":[]}}],\"unavailable\":[]}"));
            return path;
        }
    }

    [Fact]
    public void QueryFormsAtAProposalWithAStaleCopyReadsAScratchBuildOfTheProposalAndSaysSo()
    {
        var (path, proposalId, scratch, decoy) = ProjectWithAStaleTrialCopy();
        using var _ = scratch;
        var builder = new RecordingParse(_tempDirs);
        var query = new QueryRecord(QuerySources.Forms, [], [], At: proposalId);
        var outcome = FormsQueryCommand.RunBuilt(new FormsQueryRequest(path, "test", query), TestActors.Person, null, null, builder,
            Path.Combine(_root, "parse-cache"));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var state = Assert.Single(outcome.Value!.Sides!.States);
        Assert.Equal(QuerySideNames.LabelScratch, state.Label);
        Assert.Contains("scratch build", state.Note, StringComparison.Ordinal);
        var resolved = CorpusStates.Resolve(path, proposalId, null, "next", CancellationToken.None);
        Assert.True(resolved.Succeeded, resolved.Refusal?.Message);
        using var states = resolved.Value!;
        Assert.NotEqual(decoy, states.At!.Path);
        Assert.Contains(Marker, File.ReadAllText(states.At.Path), StringComparison.Ordinal);
    }

    [Fact]
    public void TheSharedResolverBuildsTheAfterGrammarInsteadOfReadingTheStaleCopy()
    {
        var (path, proposalId, scratch, decoy) = ProjectWithAStaleTrialCopy();
        using var _ = scratch;

        var outcome = ProjectStoreCommand.Run<string>(path, Version, (database, project) =>
        {
            var resolved = TracedGrammar.Resolve(database, project, proposalId, CancellationToken.None);
            if (!resolved.Succeeded) return CommandOutcome<string>.Refused(resolved.Refusal!);
            using var traced = resolved.Value!;
            Assert.NotEqual(decoy, traced.FwDataPath);
            Assert.Contains(Marker, File.ReadAllText(traced.FwDataPath), StringComparison.Ordinal);
            Assert.Null(traced.TrialJobId);
            return CommandOutcome<string>.Success(traced.Described);
        });

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.StartsWith("after Proposal ", outcome.Value!, StringComparison.Ordinal);
        AssertScratchBuild(outcome.Value!);
        Assert.Contains("Incomplete", outcome.Value!, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseTraceDoesNotReadAStaleCopy()
    {
        var (path, proposalId, scratch, decoy) = ProjectWithAStaleTrialCopy();
        using var _ = scratch;
        var invoker = Recording();

        RejectionTraceQuery.Parse(new ParseTraceRequest(path, Word, proposalId), invoker, CancellationToken.None);

        AssertTracedAfterGrammar(invoker, decoy);
    }

    [Fact]
    public void WhyNotDoesNotReadAStaleCopy()
    {
        var (path, proposalId, scratch, decoy) = ProjectWithAStaleTrialCopy();
        using var _ = scratch;
        var invoker = Recording();

        WhyNotQuery.Explain(new WhyNotRequest(path, Word, [SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pristine.Seed.FirstEntryId).ToString()], proposalId), invoker, CancellationToken.None);

        AssertTracedAfterGrammar(invoker, decoy);
    }

    [Fact]
    public void GenerateBatchDoesNotReadAStaleCopy()
    {
        var (path, proposalId, scratch, decoy) = ProjectWithAStaleTrialCopy();
        using var _ = scratch;
        var invoker = Recording();
        Directory.CreateDirectory(_root);
        var batch = Path.Combine(_root, "batch.jsonl");
        File.WriteAllText(batch, "{\"id\":\"r1\",\"entry\":\"" + CanonicalId.FromGuid(Guid.NewGuid()).Value + "\"}\n");

        var outcome = GenerateBatchQuery.Run(new GenerateBatchRequest(path, batch, Path.Combine(_root, "out.jsonl"), proposalId),
            TestActors.Person, invoker, "test", CancellationToken.None);

        if (invoker.Requests.Count > 0) AssertTracedAfterGrammar(invoker, decoy);
        else Assert.DoesNotContain("trial copy", outcome.Refusal?.Message ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WhyLostDoesNotReadAStaleCopy()
    {
        var (path, proposalId, scratch, _) = ProjectWithAStaleTrialCopy();
        using var _ = scratch;
        var invoker = Recording();

        var outcome = WhyLostQuery.Compare(new WhyLostRequest(path, Word, proposalId), invoker, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.NotEqual("wordtrace.after-unavailable", outcome.Refusal!.Code);
    }

    [Fact]
    public void GrammarReadLexiconAndGroupDoNotReadAStaleCopy()
    {
        var (path, proposalId, scratch, _) = ProjectWithAStaleTrialCopy();
        using var _ = scratch;

        var grammar = SubjectQueryCommand.Run(new SubjectQueryRequest(path, "entries", At: proposalId), TestActors.Person);
        var lexicon = SubjectQueryCommand.Run(new SubjectQueryRequest(path, "msas", At: proposalId), TestActors.Person);

        Assert.True(grammar.Succeeded, grammar.Refusal?.Message);
        Assert.True(lexicon.Succeeded, lexicon.Refusal?.Message);
        Assert.Equal("after Proposal " + proposalId, grammar.Value!["at"]!.GetValue<string>());
        AssertScratchBuild(grammar.Value["atLabel"]!.GetValue<string>());
        Assert.Equal("after Proposal " + proposalId, lexicon.Value!["at"]!.GetValue<string>());
        AssertScratchBuild(lexicon.Value["atLabel"]!.GetValue<string>());
    }

    [Fact]
    public void AnUnknownProposalRefusesInsteadOfFallingBackToATrialCopy()
    {
        var (path, proposalId, scratch, _) = ProjectWithAStaleTrialCopy();
        using var _ = scratch;
        var unknown = proposalId[..^1] + (proposalId[^1] == 'a' ? 'b' : 'a');

        var outcome = ProjectStoreCommand.Run<string>(path, Version, (database, project) =>
        {
            var resolved = TracedGrammar.Resolve(database, project, unknown, CancellationToken.None);
            resolved.Value?.Dispose();
            return resolved.Succeeded ? CommandOutcome<string>.Success("resolved")
                : CommandOutcome<string>.Refused(resolved.Refusal!);
        });

        Assert.False(outcome.Succeeded);
    }

    // A Completed Trial whose pins are recorded against the Proposal as it is now.
    private (string JobId, string CopyPath, IDisposable Scratch) CompletedTrial(string path, string proposalId,
        string parserPath, FrozenProposalRevision? prerequisite = null, bool refusedListedStems = false)
    {
        var jobId = "done-" + Guid.NewGuid().ToString("N");
        var scratch = new RemoveOnDispose(TrialScratchPath.ForJob(jobId));
        var copy = Path.Combine(TrialScratchPath.ForJob(jobId), "copy.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(path, copy);
        var recorded = ProjectStoreCommand.Run<string>(path, Version, (database, project) =>
        {
            var record = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
            var proposalJson = JobCommands.CanonicalProposalJson(record);
            var digest = IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson));
            var token = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project))!.Token;
            var tokenJson = JsonSerializer.Serialize(token, MotifJson.CreateOptions());
            var parser = ListedStemGuesses.ParserKey(ParserIdentity.KeyOf(parserPath)!, refusedListedStems);
            BatchInvocationEvidence Invocation(string id) => new("invocation-" + id, "source", "source-hash", parser,
                "words", "words-hash", "tsv", "tsv-hash", "stderr", "stderr-hash", null, ParserWorkLimit.Default, 1);
            NewAssessmentRecord Record(string id, bool before) => new(
                AssessmentId: id, ProposalId: before ? null : CanonicalId.Parse(proposalId),
                ProposalIntentDigest: before ? null : digest, Assessor: "pangloss", Kind: AssessmentKinds.Coverage,
                ScopeJson: "{}", ScopeDigest: "sha256:scope",
                Subject: new AssessmentSubject.Words(Selection.Create("Default", [Word]), "whitespace", "1"),
                BaselineToken: tokenJson, OutcomeDigest: "sha256:outcome", SemanticDigest: "sha256:semantic",
                GrammarSourceSha256: "sha256:grammar", ModelFingerprint: "fingerprint", Pipeline: "pipeline",
                DiagnosticCount: 0,
                Material: new AssessmentRecordMaterial.Words([new AssessedWord(Word, "analysed", [])])
                    { Invocation = Invocation(id) },
                SavedUtc: before ? "2026-09-24T10:45:00Z" : "2026-09-24T11:00:00Z");
            var assessments = new AssessmentRepository(database);
            assessments.Record(Record(jobId + "-before", before: true));
            assessments.Record(Record(jobId + "-after", before: false));
            var jobs = new JobRepository(database);
            var input = JsonSerializer.Serialize(new
            {
                proposal = StoredProposalRevision.Content(database, proposalJson), scope = (string?)null, words = new[] { Word }, allWords = false,
                prerequisites = prerequisite is null ? null : new[]
                {
                    StoredProposalRevision.Content(database, prerequisite.ProposalJson),
                },
                baselineAssessmentIds = new[] { jobId + "-before" }, sample = (string?)null, limits = (TrialLimits?)null,
            }, MotifJson.CreateOptions());
            var job = jobs.Create(jobId, ProjectWorkspaceKey.Compute(project), TrialJobHandler.TrialKind, input,
                "2026-09-24T12:00:00Z");
            job = jobs.Transition(job.JobId, JobStatus.Running);
            var completion = JsonSerializer.Serialize(new
            {
                baselineToken = token, assessmentIds = new[] { jobId + "-after" }, allWords = false,
                droppedGrammar = new DroppedGrammar([], 0),
            }, MotifJson.CreateOptions());
            jobs.Transition(job.JobId, JobStatus.Completed, completion);
            return CommandOutcome<string>.Success(jobId);
        });
        Assert.True(recorded.Succeeded, recorded.Refusal?.Message);
        return (jobId, copy, scratch);
    }

    private string ProposalThatWillBeRedrafted(string path)
    {
        string ws;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
            ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        const string draft = "prerequisite";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "A prerequisite"), TestActors.Person).Succeeded);
        var input = JsonSerializer.Serialize(new
        {
            title = "Prerequisite", ws,
            paragraphs = new[] { new { segments = new[] { new { text = "qvxprereq.", freeTranslation = "t", notes = Array.Empty<string>() } } } },
        });
        Assert.True(ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft, "compose-author-text", input), TestActors.Person).Succeeded);
        Assert.True(DraftRationale.Write(path, Version, draft, "A prerequisite text.").Succeeded);
        var finalized = DraftRationale.Finalize(new(path, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        return finalized.Value!.ProposalId;
    }

    private string OtherParser()
    {
        Directory.CreateDirectory(_root);
        var other = Path.Combine(_root, "other-" + FakeParser.ExecutableFileName);
        File.Copy(FakeParser.ExecutablePath, other, overwrite: true);
        using (var stream = new FileStream(other, FileMode.Append, FileAccess.Write)) stream.WriteByte(0);
        return other;
    }

    private static CommandOutcome<ProposalAfterGrammarResult> ResolveWith(string path, string proposalId, string parserPath)
    {
        return ProjectStoreCommand.Run<ProposalAfterGrammarResult>(path, Version, (database, project) =>
        {
            var key = ProjectWorkspaceKey.Compute(project);
            var current = new BaselineRepository(database).GetCurrentPublished(key);
            var lookup = new ProposalAfterGrammar.TrialCopyLookup(
                Trials.LatestFor(database, project, proposalId, parserPath),
                jobId => TrialScratchPath.ProjectFile(TrialScratchPath.ForJob(jobId)));
            var resolved = ProposalAfterGrammar.Resolve(database, current, project, proposalId, lookup, CancellationToken.None);
            if (!resolved.Succeeded) return CommandOutcome<ProposalAfterGrammarResult>.Refused(resolved.Refusal!);
            using var after = resolved.Value!;
            return CommandOutcome<ProposalAfterGrammarResult>.Success(new ProposalAfterGrammarResult(
                after.IsTrialCopy, after.TrialJobId, after.BuiltFrom,
                lookup.Trial?.FreshnessReasons ?? [], after.FwDataPath));
        });
    }

    private sealed record ProposalAfterGrammarResult(bool IsTrialCopy, string? TrialJobId, string BuiltFrom,
        IReadOnlyList<string> Reasons, string FwDataPath);

    [Fact]
    public void ACompletedTrialThatIsCurrentIsReusedAndLabelledAsTheTrialCopy()
    {
        var (path, proposalId) = MutablePlainProjectWithStaleRecord();
        var (jobId, copy, scratch) = CompletedTrial(path, proposalId, FakeParser.ExecutablePath);
        using var _ = scratch;
        var invoker = Recording();

        RejectionTraceQuery.Parse(new ParseTraceRequest(path, Word, proposalId), invoker, CancellationToken.None);
        var grammar = SubjectQueryCommand.Run(new SubjectQueryRequest(path, "entries", At: proposalId), TestActors.Person);

        Assert.Equal(copy, GrammarOf(Assert.Single(invoker.Requests).Request));
        Assert.True(grammar.Succeeded, grammar.Refusal?.Message);
        Assert.Contains("the Trial copy of Trial " + jobId + ", which is current for this Proposal", grammar.Value!["atLabel"]!.GetValue<string>(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ACompletedTrialWhoseOnlyReasonIsAParserChangeIsStillReused()
    {
        var (path, proposalId) = MutablePlainProjectWithStaleRecord();
        var (jobId, _, scratch) = CompletedTrial(path, proposalId, OtherParser());
        using var _ = scratch;

        var outcome = ResolveWith(path, proposalId, FakeParser.ExecutablePath);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(["parser-changed"], outcome.Value!.Reasons);
        Assert.True(outcome.Value.IsTrialCopy);
        Assert.Equal(jobId, outcome.Value.TrialJobId);
    }

    [Fact]
    public void ATrialMadeWithTheOtherListedStemSettingNamesTheSettingAndNotTheParser()
    {
        var (path, proposalId) = MutablePlainProjectWithStaleRecord();
        var (jobId, _, scratch) = CompletedTrial(path, proposalId, FakeParser.ExecutablePath, refusedListedStems: true);
        using var _ = scratch;

        var outcome = ResolveWith(path, proposalId, FakeParser.ExecutablePath);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal([ListedStemGuesses.ChangedCode], outcome.Value!.Reasons);
        Assert.Equal(jobId, outcome.Value.TrialJobId);
    }

    [Fact]
    public void ACompletedTrialWhosePrerequisiteWasRedraftedIsNotReusedEvenBesideAParserChange()
    {
        var (path, proposalId) = MutablePlainProjectWithStaleRecord();
        var prerequisiteId = ProposalThatWillBeRedrafted(path);
        var frozen = FrozenProposalRevision.Create(JsonSerializer.Serialize(new
        {
            contractVersions = new Dictionary<string, string>(), proposalId = prerequisiteId,
            operations = Array.Empty<object>(),
        }));
        var (jobId, copy, scratch) = CompletedTrial(path, proposalId, OtherParser(), frozen);
        using var _ = scratch;

        var outcome = ResolveWith(path, proposalId, FakeParser.ExecutablePath);
        var viaVerbs = SubjectQueryCommand.Run(new SubjectQueryRequest(path, "entries", At: proposalId), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Contains("parser-changed", outcome.Value!.Reasons);
        Assert.Contains("prerequisite-changed", outcome.Value.Reasons);
        Assert.False(outcome.Value.IsTrialCopy);
        Assert.NotEqual(copy, outcome.Value.FwDataPath);
        AssertScratchBuild(outcome.Value.BuiltFrom);
        Assert.Contains("prerequisite-changed", outcome.Value.BuiltFrom, StringComparison.Ordinal);
        Assert.True(viaVerbs.Succeeded, viaVerbs.Refusal?.Message);
        AssertScratchBuild(viaVerbs.Value!["atLabel"]!.GetValue<string>());
        Assert.DoesNotContain(jobId + ", which is current", viaVerbs.Value["atLabel"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void AScratchBuildTracesUnderTheWorkLimitOfTheProposalsLatestTrial()
    {
        var (path, proposalId, scratch, _) = ProjectWithAStaleTrialCopy(new TrialLimits(null, new ParserWorkLimit(12345)));
        using var _ = scratch;

        var outcome = ProjectStoreCommand.Run<string>(path, Version, (database, project) =>
        {
            var resolved = TracedGrammar.Resolve(database, project, proposalId, CancellationToken.None);
            if (!resolved.Succeeded) return CommandOutcome<string>.Refused(resolved.Refusal!);
            using var traced = resolved.Value!;
            Assert.Null(traced.TrialJobId);
            Assert.NotNull(traced.LimitTrialJobId);
            var limit = ProjectWorkLimit.ForTrace(database, project, traced.LimitTrialJobId);
            return CommandOutcome<string>.Success(limit.Describe());
        });

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.StartsWith("12,345 work units (frozen by Trial job ", outcome.Value!, StringComparison.Ordinal);
    }

    private MorphLineOutcome ParseWithMorphLine(string gloss)
    {
        var (path, proposalId, scratch, _) = ProjectWithAStaleTrialCopy(seedLexicon: true);
        using var _ = scratch;
        LexiconAnalysis chosen = default;
        var invoker = new FakeInvoker
        {
            Respond = request =>
            {
                var lexicon = FwdataLexicon.Read(((PanGlossRequest.RejectionTrace)request).GrammarPath, withForms: true);
                chosen = lexicon.Analyses.Single(row => row.FirstGlossIn(lexicon.AnalysisWritingSystems.FirstOrDefault()) == gloss);
                return new PanGlossOutcome.Completed(AcceptedTrace(chosen.Entry, chosen.Msa, _lexemeOf[gloss]), string.Empty, TimeSpan.Zero);
            },
        };
        var outcome = RejectionTraceQuery.Parse(new ParseTraceRequest(path, Word, proposalId, 16, MorphLine: true), invoker, CancellationToken.None);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return new MorphLineOutcome(outcome.Value!, chosen);
    }

    private sealed record MorphLineOutcome(RejectionTraceResponse Response, LexiconAnalysis Chosen);

    [Fact]
    public void AWordThatParsesUnderAProposalShowsAMorphRowWithFormGlossIdsAndGrammarFromTheAfterGrammar()
    {
        var (response, chosen) = ParseWithMorphLine("book");

        var line = Assert.Single(response.MorphLine);
        var morph = Assert.Single(line.Morphs);
        Assert.Equal("book", morph.Gloss);
        Assert.Equal("tabu", morph.Form);
        Assert.Equal("tabu: book", line.Text);
        Assert.Equal(chosen.Kind, morph.Kind);
        Assert.Equal("Noun", morph.Category);
        Assert.Equal("Class9", morph.InflectionClass);
        Assert.Equal(CanonicalId.FromGuid(Guid.Parse(chosen.Msa)).Value, morph.Msa);
        Assert.Equal(CanonicalId.FromGuid(Guid.Parse(chosen.Entry)).Value, morph.Entry);
        Assert.Equal(1, response.Search.OutputCount);
    }

    [Fact]
    public void TwoHomographStemsAreToldApartByEntryId()
    {
        var book = Assert.Single(Assert.Single(ParseWithMorphLine("book").Response.MorphLine).Morphs);
        var ban = Assert.Single(Assert.Single(ParseWithMorphLine("ban").Response.MorphLine).Morphs);

        Assert.Equal(book.Form, ban.Form);
        Assert.NotNull(book.Entry);
        Assert.NotEqual(book.Entry, ban.Entry);
    }

    [Fact]
    public void AWordThatFailsToParseKeepsItsTraceAndGainsNoMorphLine()
    {
        var (path, proposalId, scratch, _) = ProjectWithAStaleTrialCopy(seedLexicon: true);
        using var _ = scratch;
        var invoker = new FakeInvoker { Respond = _ => new PanGlossOutcome.Completed(RejectedTrace(), string.Empty, TimeSpan.Zero) };

        var outcome = RejectionTraceQuery.Parse(new ParseTraceRequest(path, Word, proposalId, 16, MorphLine: true), invoker, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Empty(outcome.Value!.MorphLine);
        Assert.Equal(0, outcome.Value.Search.OutputCount);
        Assert.Contains(outcome.Value.Paths, trace => trace.Outcome == "rejected");
    }

    private static JsonObject TraceHeader() => new()
    {
        ["type"] = "header", ["schema"] = "pangloss.diagnostic", ["schemaVersion"] = 3, ["mode"] = "lineage", ["parserVersion"] = "0.27.0", ["parserBuild"] = "b0b0",
        ["grammar"] = new JsonObject { ["hash"] = "h1", ["semantics"] = "snapshot-semantic-sha256-v1" },
    };

    private static JsonObject TraceEnd(int outputs)
    {
        JsonObject Count() => new() { ["value"] = 0, ["accuracy"] = "exact" };
        return new()
        {
            ["type"] = "word_end", ["row"] = 0,
            ["search"] = new JsonObject { ["status"] = "complete", ["outputCensus"] = "complete", ["outputCount"] = outputs, ["workUnits"] = 10, ["stopReasons"] = new JsonArray(), ["error"] = null },
            ["capture"] = new JsonObject { ["coverage"] = "lineage", ["truncatedBy"] = new JsonArray(), ["omittedPaths"] = Count(), ["omittedEvents"] = Count(), ["omittedOutputs"] = Count(), ["omittedInputs"] = Count() },
        };
    }

    private static string Lines(IEnumerable<JsonObject> records) =>
        string.Join('\n', records.Append(new JsonObject { ["type"] = "footer", ["status"] = "complete", ["error"] = null }).Select(record => record.ToJsonString())) + "\n";

    private static string RejectedTrace() => Lines(
    [
        TraceHeader(),
        new() { ["type"] = "mapping", ["row"] = 0, ["object"] = new JsonObject { ["kind"] = "stratum", ["key"] = "b0b0:snapshot-semantic-sha256-v1:h1:stratum:0", ["quality"] = "synthetic", ["bindingStatus"] = "structural", ["sources"] = new JsonArray() } },
        new() { ["type"] = "path", ["row"] = 0, ["pathId"] = 0, ["outcome"] = "intermediate", ["depth"] = 0, ["parentPathId"] = null, ["parentStatus"] = "root", ["firstRejectEventId"] = null, ["outputId"] = null, ["outputStatus"] = "not_applicable" },
        new() { ["type"] = "path", ["row"] = 0, ["pathId"] = 1, ["outcome"] = "rejected", ["depth"] = 1, ["parentPathId"] = 0, ["parentStatus"] = "retained", ["firstRejectEventId"] = 0, ["outputId"] = null, ["outputStatus"] = "not_applicable" },
        new()
        {
            ["type"] = "event", ["row"] = 0, ["eventId"] = 0, ["pathId"] = 1, ["direction"] = "analysis", ["kind"] = "reject", ["stage"] = "lookup", ["reason"] = "lookup_no_seed",
            ["operands"] = new JsonObject { ["kind"] = "lookup", ["status"] = "captured", ["materializedCount"] = 0, ["root"] = null },
            ["objectRefs"] = new JsonArray(new JsonObject { ["role"] = "subject", ["kind"] = "stratum", ["key"] = "b0b0:snapshot-semantic-sha256-v1:h1:stratum:0" }),
        },
        TraceEnd(0),
    ]);

    private static string AcceptedTrace(string entry, string msa, string form)
    {
        JsonObject Mapping(string kind, string guid) => new()
        {
            ["type"] = "mapping", ["row"] = 0,
            ["object"] = new JsonObject
            {
                ["kind"] = kind, ["key"] = guid, ["quality"] = "authored", ["bindingStatus"] = "exact",
                ["sources"] = new JsonArray(new JsonObject { ["guid"] = guid, ["kind"] = kind, ["ordinal"] = 0, ["relation"] = "authored" }),
            },
        };
        return Lines(
        [
            TraceHeader(), Mapping("entry", entry), Mapping("msa", msa), Mapping("form", form),
            new() { ["type"] = "path", ["row"] = 0, ["pathId"] = 0, ["outcome"] = "intermediate", ["depth"] = 0, ["parentPathId"] = null, ["parentStatus"] = "root", ["firstRejectEventId"] = null, ["outputId"] = null, ["outputStatus"] = "not_applicable" },
            new() { ["type"] = "path", ["row"] = 0, ["pathId"] = 1, ["outcome"] = "accepted", ["depth"] = 1, ["parentPathId"] = 0, ["parentStatus"] = "retained", ["firstRejectEventId"] = null, ["outputId"] = 0, ["outputStatus"] = "retained" },
            new() { ["type"] = "output", ["row"] = 0, ["outputId"] = 0, ["surface"] = Word, ["rootIndex"] = 0, ["projection"] = "exact",
                ["morphs"] = new JsonArray(new JsonObject
                {
                    ["kind"] = "authored", ["senseResolution"] = "unique_association", ["associatedSenseGuids"] = new JsonArray(),
                    ["entry"] = new JsonObject { ["kind"] = "entry", ["key"] = entry }, ["msa"] = new JsonObject { ["kind"] = "msa", ["key"] = msa },
                    ["forms"] = new JsonArray(new JsonObject { ["kind"] = "form", ["key"] = form }),
                }) },
            TraceEnd(1),
        ]);
    }

    private static void AssertTracedAfterGrammar(FakeInvoker invoker, string decoy)
    {
        var request = Assert.Single(invoker.Requests).Request;
        var grammar = GrammarOf(request);
        Assert.NotEqual(decoy, grammar);
        Assert.DoesNotContain("trial-scratch", grammar, StringComparison.Ordinal);
    }
}
