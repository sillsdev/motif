using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>The Source verbs that stage into the pending changes, as the command line runs them.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class SourceStageArgvTests(SourceStageArgvTests.SharedFixture shared)
    : IClassFixture<SourceStageArgvTests.SharedFixture>, IDisposable
{
    public sealed class SharedFixture : IDisposable
    {
        private enum SnapshotState { None, Base, UnknownAuthor, Dirty }

        private readonly PristineProjectFixture _pristine;
        private readonly TestTempDirectory _snapshotRoot = TestTempDirectory.Create("motif-source-stage-snapshots-");
        private readonly string _workDir;
        private readonly string _projectDir;
        private readonly string _workerRoot;
        private readonly string _baseSnapshotDir;
        private readonly string _unknownAuthorSnapshotDir;
        private string? _fwDataName;
        private string? _unknownAuthorChangeId;
        private bool _baseBuilt;
        private bool _unknownAuthorBuilt;
        private SnapshotState _state;

        public SharedFixture(PristineProjectFixture pristine)
        {
            _pristine = pristine;
            try
            {
                _workDir = _snapshotRoot.Combine("work");
                _projectDir = Path.Combine(_workDir, "project");
                _workerRoot = Path.Combine(_workDir, "worker");
                _baseSnapshotDir = _snapshotRoot.Combine("base-snapshot");
                _unknownAuthorSnapshotDir = _snapshotRoot.Combine("unknown-author-snapshot");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string WorkerRoot => _workerRoot;

        internal string BaseForRead()
        {
            EnsureBaseBuilt();
            if (_state != SnapshotState.Base)
            {
                _state = SnapshotState.Dirty;
                RestoreDirectory(_baseSnapshotDir, _workDir);
                _state = SnapshotState.Base;
            }
            return Path.Combine(_projectDir, _fwDataName!);
        }

        internal string RestoreBaseForMutation()
        {
            EnsureBaseBuilt();
            _state = SnapshotState.Dirty;
            RestoreDirectory(_baseSnapshotDir, _workDir);
            return Path.Combine(_projectDir, _fwDataName!);
        }

        internal (string Path, Dictionary<string, string> Ids) UnknownAuthorForRead()
        {
            EnsureUnknownAuthorBuilt();
            if (_state != SnapshotState.UnknownAuthor)
            {
                _state = SnapshotState.Dirty;
                RestoreDirectory(_unknownAuthorSnapshotDir, _workDir);
                _state = SnapshotState.UnknownAuthor;
            }
            return (Path.Combine(_projectDir, _fwDataName!), new Dictionary<string, string> { ["UNKNOWN"] = _unknownAuthorChangeId! });
        }

        internal (string Path, Dictionary<string, string> Ids) RestoreUnknownAuthorForMutation()
        {
            EnsureUnknownAuthorBuilt();
            _state = SnapshotState.Dirty;
            RestoreDirectory(_unknownAuthorSnapshotDir, _workDir);
            return (Path.Combine(_projectDir, _fwDataName!), new Dictionary<string, string> { ["UNKNOWN"] = _unknownAuthorChangeId! });
        }

        private void EnsureBaseBuilt()
        {
            if (_baseBuilt) return;
            try
            {
                ResetWorkDir(_workDir);
                Directory.CreateDirectory(_workerRoot);
                var copiedPath = _pristine.CopyProjectFile();
                var copiedDir = Path.GetDirectoryName(copiedPath)!;
                try
                {
                    PristineProjectFixture.CopyFieldWorksProjectFiles(copiedDir, _projectDir);
                }
                finally
                {
                    TryDeleteDirectory(copiedDir);
                }
                _fwDataName = Path.GetFileName(copiedPath);
                var workProject = Path.Combine(_projectDir, _fwDataName);
                Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(workProject), _workerRoot).Succeeded);
                SnapshotDirectoryAtomic(_workDir, _baseSnapshotDir);
                _baseBuilt = true;
                _state = SnapshotState.Base;
            }
            catch
            {
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_baseSnapshotDir);
                _fwDataName = null;
                _baseBuilt = false;
                _state = SnapshotState.None;
                throw;
            }
        }

        private void EnsureUnknownAuthorBuilt()
        {
            if (_unknownAuthorBuilt) return;
            EnsureBaseBuilt();
            try
            {
                _state = SnapshotState.Dirty;
                RestoreDirectory(_baseSnapshotDir, _workDir);
                var workProject = Path.Combine(_projectDir, _fwDataName!);
                var ids = StageAndBlankAuthors(workProject, [("UNKNOWN", true, true)]);
                SnapshotDirectoryAtomic(_workDir, _unknownAuthorSnapshotDir);
                _unknownAuthorChangeId = ids["UNKNOWN"];
                _unknownAuthorBuilt = true;
                _state = SnapshotState.UnknownAuthor;
            }
            catch
            {
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_unknownAuthorSnapshotDir);
                _unknownAuthorChangeId = null;
                _unknownAuthorBuilt = false;
                _state = SnapshotState.None;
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
            var stores = CollectStorePaths(workDir, workDir);
            QuiesceAllDatabases(workDir, stores);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            foreach (var store in stores)
                StoreFiles.DeleteOrphanSidecars(store);
        }

        private static HashSet<string> CollectStorePaths(string snapshotDir, string workDir)
        {
            var stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in new[] { snapshotDir, workDir })
            {
                if (!Directory.Exists(root)) continue;
                foreach (var pattern in new[] { "*.fwdata", "*.motif.db", "motif.db" })
                {
                    foreach (var file in Directory.GetFiles(root, pattern, SearchOption.AllDirectories))
                    {
                        var projected = root == snapshotDir
                            ? Path.Combine(workDir, Path.GetRelativePath(snapshotDir, file))
                            : file;
                        stores.Add(pattern == "*.fwdata" ? StorePathFor(projected) : projected);
                    }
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
            var fullPath = MachineScope.FullPath(databasePath);
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                   {
                       DataSource = fullPath,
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
                    throw new IOException($"SQLite checkpoint remained busy for {fullPath}.");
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

        internal static void QuiesceAllDatabases(string root, IEnumerable<string>? knownStores = null)
        {
            if (knownStores is not null)
            {
                foreach (var store in knownStores)
                {
                    try { StoreFiles.Quiesce(store); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
            {
                string[] paths;
                try { paths = Directory.GetFiles(root, pattern, SearchOption.AllDirectories); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (var databasePath in paths)
                {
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
            QuiesceAllDatabases(_workDir);
            _snapshotRoot.Dispose();
        }
    }

    private readonly TestTempDirectory _scratch = TestTempDirectory.Create("motif-source-stage-argv-");
    private readonly List<string> _drainingWorkerRoots = [];
    private string _root => shared.WorkerRoot;

    // Run Apply in a child process so the detached runner inherits its own root, namespace, and 1s idle timeout.
    private ProcessStartInfo CreateIsolatedRunnerStart(params string[] arguments)
    {
        var workerRoot = _scratch.Combine("worker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workerRoot);
        _drainingWorkerRoots.Add(workerRoot);
        var start = CliProcess.CreateStartInfo(workerRoot, null, true, arguments);
        start.Environment[RunnerOptions.NamespaceVariable] = "motif-test-" + Guid.NewGuid().ToString("N");
        start.Environment[RunnerOptions.IdleVariable] = "1";
        return start;
    }

    private string ProjectWithBaseline() => shared.RestoreBaseForMutation();
    private string ReadOnlyProjectWithBaseline() => shared.BaseForRead();

    private static int Invalid => FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument);

    [Fact]
    public async Task AddStagesARowInThePendingChangesAndWritesNothingToTheProject()
    {
        var path = ProjectWithBaseline();

        var add = await CliInProcess.RunAsync(_root, null, true, "source", "add", "--project", path, "WEB",
            "--name", "World English Bible", "--versification", "English", "--context", "MAT-JHN", "--json");
        Assert.True(add.ExitCode == 0, add.Error);
        var staged = ProjectionJson.Deserialize<SourceStageResponse>(add.Output)!;
        Assert.Equal("WEB", staged.Source);
        Assert.Single(staged.Operations);

        var pending = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!;
        Assert.Equal(["source-add"], pending.Changes.Select(change => change.Kind));
        var list = await CliInProcess.RunAsync(_root, null, true, "source", "list", "--project", path, "--all", "--json");
        Assert.Empty(ProjectionJson.Deserialize<SourceListResponse>(list.Output)!.Sources);
    }

    [Fact]
    public async Task MissingFlagsAndArgumentsAreUsageErrorsAndABadValueIsRefusedByItsCode()
    {
        var path = ProjectWithBaseline();

        Assert.Equal(Invalid, (await CliInProcess.RunAsync(_root, null, true, "source", "add", "--project", path, "WEB")).ExitCode);
        Assert.Equal(Invalid, (await CliInProcess.RunAsync(_root, null, true, "source", "remove", "--project", path)).ExitCode);

        var badVersification = await CliInProcess.RunAsync(_root, null, true, "source", "add", "--project", path, "WEB",
            "--name", "x", "--versification", "No such", "--context", "MAT", "--json");
        Assert.Equal(RefusalCodes.SourceVersificationUnknown, ProjectionJson.Deserialize<FailureEnvelope>(badVersification.Error)!.Code);
        var absentFolder = await CliInProcess.RunAsync(_root, null, true, "source", "add", "--project", path, "WEB",
            "--name", "x", "--versification", "English", "--context", "MAT", "--folder", Path.Combine(_scratch.FullName, "absent"), "--json");
        Assert.Equal(RefusalCodes.SourceFolderMissing, ProjectionJson.Deserialize<FailureEnvelope>(absentFolder.Error)!.Code);
    }

    [Fact]
    public async Task ApproveAndClearNeedTheirArgumentsAndAnUnknownSourceIsRefusedByItsCode()
    {
        var path = ProjectWithBaseline();

        Assert.Equal(Invalid, (await CliInProcess.RunAsync(_root, null, true, "source", "approve", "--project", path, "WEB")).ExitCode);
        Assert.Equal(Invalid, (await CliInProcess.RunAsync(_root, null, true, "source", "clear", "--project", path, "WEB")).ExitCode);
        var unknown = await CliInProcess.RunAsync(_root, null, true, "source", "approve", "--project", path, "NOPE", "MAT 1:1#2",
            "--analysis", CanonicalId.Mint().Value, "--json");
        Assert.Equal(RefusalCodes.SourceNotFound, ProjectionJson.Deserialize<FailureEnvelope>(unknown.Error)!.Code);
        var cleared = await CliInProcess.RunAsync(_root, null, true, "source", "clear", "--project", path, "NOPE", "MAT 1:1#2", "--json");
        Assert.Equal(RefusalCodes.SourceNotFound, ProjectionJson.Deserialize<FailureEnvelope>(cleared.Error)!.Code);
        Assert.Empty(PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes);
    }

    [Fact]
    public async Task ApplyIsABooleanFlagSoItDoesNotSwallowTheIdThatFollowsIt()
    {
        var path = ProjectWithBaseline();

        var run = await CliInProcess.RunAsync(_root, null, true, "source", "remove", "--project", path, "--apply", "WEB",
            "--autonomous", "--json");

        Assert.Equal(RefusalCodes.ApplyMessageRequired, ProjectionJson.Deserialize<FailureEnvelope>(run.Error)!.Code);
        Assert.Empty(PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes);
    }

    // Stages a Writing System add plus a new default, which loses words, so the autonomous gate stands on it.
    private static void StageGatedChangeInPendingChanges(string path)
    {
        ProjectStoreCommand.Run(path, "1.0", (database, _) =>
            CommandOutcome<string>.Success(PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database), TestActors.Person)));
        var composed = ProposalCommands.Compose(new(path, "1.0", PendingChanges.DraftName,
        [
            new("compose-add-vernacular-writing-system", JsonSerializer.SerializeToElement(new { ws = "ta-Latn" }), "add", null),
            new("compose-set-default-vernacular", JsonSerializer.SerializeToElement(new { ws = "ta-Latn" }), "default", null),
        ], null), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
    }

    // The CLI must be a process of its own: finalize opens no project there, and this one has already started SLDR.
    [Fact]
    public async Task AFreshProcessFinalizesAnAddWritingSystemDraft()
    {
        var path = ProjectWithBaseline();
        Assert.True(ProposalCommands.New(new(path, "1.0", "addws", "Add ws"), TestActors.Person).Succeeded);
        var composed = ProposalCommands.Compose(new(path, "1.0", "addws",
            [new("compose-add-vernacular-writing-system", JsonSerializer.SerializeToElement(new { ws = "ta-Latn" }), "add", null)],
            null), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        Assert.True(DraftRationale.Write(path, "1.0", "addws", "Adds ta-Latn for a phonemic script.").Succeeded);
        DraftRationale.Black(path, "addws");

        var run = await CliProcess.RunWithoutRunnerAsync(_root, null, false, "finalize", "--project", path, "--draft",
            "addws", "--json");

        Assert.True(run.ExitCode == 0, run.FailureDetails);
    }

    private static string WordList(string projectPath, string name)
    {
        var file = Path.Combine(Path.GetDirectoryName(projectPath)!, name + ".txt");
        File.WriteAllText(file, "alpha\nbeta\n");
        return file;
    }

    [Fact]
    public async Task ARefusedApplyLeavesNothingStagedAndEarlierPendingChangesAlone()
    {
        var path = ProjectWithBaseline();
        StageGatedChangeInPendingChanges(path);
        var before = PendingChanges.MarkPending(path)!;
        Assert.NotNull(before.Json);
        var start = CreateIsolatedRunnerStart("source", "add", "--project", path, "LIST",
            "--name", "Words", "--kind", "word-list", "--path", WordList(path, "list"), "--apply", "--autonomous",
            "--message", "Register the word list", "--json");
        var workerRoot = start.Environment[MotifSettings.WorkerRoot]!;

        var run = await CliProcess.RunAsync(start);

        var refusal = ProjectionJson.Deserialize<FailureEnvelope>(run.Error)!;
        Assert.NotEqual(0, run.ExitCode);
        Assert.StartsWith("apply.", refusal.Code);
        Assert.True(refusal.Message.Contains("Nothing was staged", StringComparison.Ordinal), refusal.Message);
        Assert.Equal(before.Json, PendingChanges.MarkPending(path)!.Json);
        IsolatedRunner.WaitUntilExited(workerRoot);
    }

    private static string[] StageOwnSource(string path, string root)
    {
        var folder = Path.Combine(root, "words.txt");
        File.WriteAllText(folder, "alpha\n");
        var staged = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "LIST", "Words", Kind: "word-list", Path: folder), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        return [.. staged.Value!.Operations.Select(operation => operation.OperationId)];
    }

    [Fact]
    public void AnAgentRemovesOnlyChangesAnAgentStagedAndAPersonRemovesAny()
    {
        var path = ProjectWithBaseline();
        var projectDir = Path.GetDirectoryName(path)!;
        string Stage(string id, bool agent)
        {
            var folder = Path.Combine(projectDir, id + ".txt");
            File.WriteAllText(folder, "alpha\n");
            var staged = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, id, id, Kind: "word-list", Path: folder),
                agent ? TestActors.Agent : TestActors.Person);
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
            return PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes
                .Single(change => change.Word == id).ChangeId;
        }
        CommandOutcome<PendingChangesSnapshot> Remove(string changeId, bool agent)
        {
            var revision = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Revision;
            return PendingChanges.Remove(new RemovePendingChangeRequest(path, "1.0", revision, changeId),
                agent ? TestActors.Agent : TestActors.Person);
        }

        var agentOne = Stage("AGENT1", true);
        var person = Stage("PERSON", false);
        var agentTwo = Stage("AGENT2", true);

        var refusedPerson = Remove(person, true);
        Assert.Equal(RefusalCodes.AgentHumanOnly, refusedPerson.Refusal?.Code);
        Assert.Contains(person, refusedPerson.Refusal!.Message);
        Assert.Equal(person, refusedPerson.Refusal.Facts[RefusalFactNames.PersonChangeIds]);
        Assert.Equal(3, PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes.Count);

        var removedOwn = Remove(agentOne, true);
        Assert.True(removedOwn.Succeeded, removedOwn.Refusal?.Message);

        using (var database = ProjectMotifDatabase.Open(path))
        {
            var repository = new ProposalRepository(database);
            var stored = JsonNode.Parse(repository.GetDraft(PendingChanges.DraftName).ProposalJson!)!;
            foreach (var entry in stored["composerProvenance"]!.AsArray())
                if (entry!["changeId"]?.GetValue<string>() == agentTwo)
                {
                    entry.AsObject().Remove("stagedBy");
                    entry.AsObject().Remove("stagedByAgent");
                }
            repository.SaveDraft(PendingChanges.DraftName, stored.ToJsonString());
        }
        var refusedUnknown = Remove(agentTwo, true);
        Assert.Equal(RefusalCodes.AgentHumanOnly, refusedUnknown.Refusal?.Code);
        Assert.Equal(agentTwo, refusedUnknown.Refusal!.Facts[RefusalFactNames.UnknownAuthorChangeIds]);
        Assert.Contains("No known author", refusedUnknown.Refusal.Message);

        Assert.True(Remove(person, false).Succeeded);
        var last = Remove(agentTwo, false);
        Assert.True(last.Succeeded, last.Refusal?.Message);
        Assert.Empty(last.Value!.Changes);
    }

    [Fact]
    public void ABulkRemovalIsAllOrNothingAndNamesTheChangesThatNeedAPerson()
    {
        var path = ProjectWithBaseline();
        var projectDir = Path.GetDirectoryName(path)!;
        string Stage(string id, bool agent)
        {
            var folder = Path.Combine(projectDir, id + ".txt");
            File.WriteAllText(folder, "alpha\n");
            var staged = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, id, id, Kind: "word-list", Path: folder),
                agent ? TestActors.Agent : TestActors.Person);
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
            return PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes
                .Single(change => change.Word == id).ChangeId;
        }
        CommandOutcome<PendingChangesSnapshot> Remove(bool agent, IReadOnlyList<string>? ids, bool all)
        {
            var revision = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Revision;
            return PendingChanges.Remove(new RemovePendingChangeRequest(path, "1.0", revision,
                ChangeIds: ids, AllAgentStaged: all), agent ? TestActors.Agent : TestActors.Person);
        }
        int Count() => PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes.Count;

        var agentOne = Stage("AGENT1", true);
        var person = Stage("PERSON", false);
        var agentTwo = Stage("AGENT2", true);

        var mixed = Remove(true, [agentOne, person], all: false);
        Assert.Equal(RefusalCodes.AgentHumanOnly, mixed.Refusal?.Code);
        Assert.Equal(person, mixed.Refusal!.Facts[RefusalFactNames.PersonChangeIds]);
        Assert.Contains("nothing was removed", mixed.Refusal.Message);
        var everything = Remove(true, null, all: true);
        Assert.Equal(RefusalCodes.AgentHumanOnly, everything.Refusal?.Code);
        Assert.Equal(person, everything.Refusal!.Facts[RefusalFactNames.PersonChangeIds]);
        var missing = Remove(true, [agentOne, "no-such-change"], all: false);
        Assert.Equal(RefusalCodes.ChangeNotFound, missing.Refusal?.Code);
        Assert.Equal(3, Count());

        var byPerson = Remove(false, null, all: true);
        Assert.True(byPerson.Succeeded, byPerson.Refusal?.Message);
        Assert.Equal([person], byPerson.Value!.Changes.Select(change => change.ChangeId));

        Assert.True(Remove(false, [person], all: false).Succeeded);
        Assert.Equal(0, Count());

        var first = Stage("AGENT3", true);
        var second = Stage("AGENT4", true);
        var own = Remove(true, [first, second], all: false);
        Assert.True(own.Succeeded, own.Refusal?.Message);
        Assert.Empty(own.Value!.Changes);

        Stage("AGENT5", true);
        Stage("AGENT6", true);
        var bulk = Remove(true, null, all: true);
        Assert.True(bulk.Succeeded, bulk.Refusal?.Message);
        Assert.Empty(bulk.Value!.Changes);
    }

    [Fact]
    public void RemovingTheLastChangeOfAGroupDropsItsContractVersionSoTheNextStageWorks()
    {
        var path = ProjectWithBaseline();
        string Stage(string id)
        {
            var folder = Path.Combine(_scratch.FullName, id + ".txt");
            File.WriteAllText(folder, "alpha\n");
            var staged = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, id, id, Kind: "word-list", Path: folder), TestActors.Person);
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
            return PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes
                .Single(change => change.Word == id).ChangeId;
        }
        var first = Stage("ONE");
        var snapshot = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!;
        var removed = PendingChanges.Remove(new RemovePendingChangeRequest(path, "1.0", snapshot.Revision, first),
            TestActors.Person);
        Assert.True(removed.Succeeded, removed.Refusal?.Message);

        using (var database = ProjectMotifDatabase.Open(path))
        {
            var stored = JsonNode.Parse(new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalJson!)!;
            Assert.Empty(stored["contractVersions"]!.AsObject());
        }
        Stage("TWO");
    }

    private static Dictionary<string, string> StageAndBlankAuthors(
        string path, (string Id, bool Agent, bool UnknownAuthor)[] changes)
    {
        var projectDir = Path.GetDirectoryName(path)!;
        var ids = new Dictionary<string, string>();
        foreach (var (id, agent, _) in changes)
        {
            var folder = Path.Combine(projectDir, id + ".txt");
            File.WriteAllText(folder, "alpha\n");
            var staged = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, id, id, Kind: "word-list", Path: folder),
                agent ? TestActors.Agent : TestActors.Person);
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
            ids[id] = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes
                .Single(change => change.Word == id).ChangeId;
        }
        using var database = ProjectMotifDatabase.Open(path);
        var repository = new ProposalRepository(database);
        var stored = JsonNode.Parse(repository.GetDraft(PendingChanges.DraftName).ProposalJson!)!;
        foreach (var entry in stored["composerProvenance"]!.AsArray())
            foreach (var (id, _, unknownAuthor) in changes)
                if (unknownAuthor && entry!["changeId"]?.GetValue<string>() == ids[id])
                {
                    entry.AsObject().Remove("stagedBy");
                    entry.AsObject().Remove("stagedByAgent");
                }
        repository.SaveDraft(PendingChanges.DraftName, stored.ToJsonString());
        return ids;
    }

    // Stages one word-list Source per id (as an agent or a person) and blanks the author of the ids named.
    private (string Path, Dictionary<string, string> Ids) StageForUnknownAuthor(
        (string Id, bool Agent, bool UnknownAuthor)[] changes)
    {
        if (changes is [("UNKNOWN", true, true)])
            return shared.RestoreUnknownAuthorForMutation();
        var path = ProjectWithBaseline();
        return (path, StageAndBlankAuthors(path, changes));
    }

    private static CommandOutcome<PendingChangesSnapshot> RemoveAs(string path, string changeId, bool agent)
    {
        var revision = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Revision;
        return PendingChanges.Remove(new RemovePendingChangeRequest(path, "1.0", revision, changeId),
            agent ? TestActors.Agent : TestActors.Person);
    }

    private static void SetMayRemoveUnknownAuthor(string path, string text) =>
        File.WriteAllText(Path.ChangeExtension(path, ".motif.toml"), text);

    [Fact]
    public void WithTheSettingOffAnAgentIsRefusedAnUnknownAuthorChangeAndTheRefusalNamesTheSetting()
    {
        var (path, ids) = shared.UnknownAuthorForRead();

        var refused = RemoveAs(path, ids["UNKNOWN"], agent: true);

        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Equal(ids["UNKNOWN"], refused.Refusal!.Facts[RefusalFactNames.UnknownAuthorChangeIds]);
        Assert.Equal(RefusalFactNames.MayRemoveUnknownAuthorSetting, refused.Refusal.Facts[RefusalFactNames.UnknownAuthorSetting]);
        Assert.Contains("may-remove-unknown-author", refused.Refusal.Message);
        Assert.Single(PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes);
    }

    [Fact]
    public void WithTheSettingOnAnAgentRemovesAnUnknownAuthorChangeAndTheSuccessNamesIt()
    {
        var (path, ids) = StageForUnknownAuthor([("UNKNOWN", true, true)]);
        SetMayRemoveUnknownAuthor(path, "[agents]\nmay-remove-unknown-author = true\n");

        var removed = RemoveAs(path, ids["UNKNOWN"], agent: true);

        Assert.True(removed.Succeeded, removed.Refusal?.Message);
        Assert.Empty(removed.Value!.Changes);
        Assert.Equal([ids["UNKNOWN"]], removed.Value.RemovedUnknownAuthorChangeIds);
        JsonAssert.HasKey(ProjectionJson.Serialize(removed.Value), "removedUnknownAuthorChangeIds");
    }

    private static (string ProposalId, IReadOnlyList<ProposalCommentRecord> Comments) HistoryOf(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        var id = new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalId;
        return (id.Value, new ProposalDiscussionRepository(database).ListComments(id));
    }

    [Fact]
    public async Task AnAgentsUseOfTheGrantIsRecordedAsAnUneditableNoteAndAnOrdinaryRemovalIsNot()
    {
        var (path, ids) = StageForUnknownAuthor([("OWN", true, false), ("UNKNOWN", true, true), ("KEEP", true, false)]);
        SetMayRemoveUnknownAuthor(path, "[agents]\nmay-remove-unknown-author = true\n");

        Assert.True(RemoveAs(path, ids["OWN"], agent: true).Succeeded);
        Assert.Empty(HistoryOf(path).Comments);

        Assert.True(RemoveAs(path, ids["UNKNOWN"], agent: true).Succeeded);
        var (proposalId, comments) = HistoryOf(path);
        var note = Assert.Single(comments);
        Assert.Equal("system", note.Kind);
        Assert.Equal("Motif", note.Author.Label);
        Assert.Equal(
            $"An agent used [agents] may-remove-unknown-author = true, removing 1 unknown-author change(s): {ids["UNKNOWN"]}.",
            note.Text);

        // The history read shows it.
        var shown = ProposalCommands.Show(new ShowProposalRequest(path, "1.0", proposalId), TestActors.Person);
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var viewed = Assert.Single(shown.Value!.Comments!);
        Assert.Equal(note.Text, viewed.Markdown);
        Assert.Equal("Motif", viewed.AuthorLabel);
        var text = await CliInProcess.RunAsync(_root, null, true, "show", proposalId, "--project", path);
        Assert.Contains(ids["UNKNOWN"], text.Output);

        // Nobody edits or deletes it: not at the command layer, not from the CLI, not as an agent.
        var edit = ProposalComments.Edit(new EditCommentRequest(path, "1.0", proposalId, note.CommentId, "x"));
        Assert.Equal(RefusalCodes.ProposalCommentSystem, edit.Refusal?.Code);
        var delete = ProposalComments.Delete(new DeleteCommentRequest(path, "1.0", proposalId, note.CommentId));
        Assert.Equal(RefusalCodes.ProposalCommentSystem, delete.Refusal?.Code);
        foreach (var autonomous in new[] { false, true })
        {
            var extra = autonomous ? new[] { "--autonomous" } : [];
            var cliEdit = await CliInProcess.RunAsync(_root, null, true, ["proposal", "comment", "edit", proposalId,
                note.CommentId.ToString(), "--project", path, "--text", "x", "--json", .. extra]);
            Assert.NotEqual(0, cliEdit.ExitCode);
            Assert.Contains(RefusalCodes.ProposalCommentSystem, cliEdit.Output + cliEdit.Error);
            var cliDelete = await CliInProcess.RunAsync(_root, null, true, ["proposal", "comment", "delete", proposalId,
                note.CommentId.ToString(), "--project", path, "--json", .. extra]);
            Assert.NotEqual(0, cliDelete.ExitCode);
            Assert.Contains(RefusalCodes.ProposalCommentSystem, cliDelete.Output + cliDelete.Error);
        }
        Assert.Equal(note.Text, Assert.Single(HistoryOf(path).Comments).Text);
    }

    [Fact]
    public void WhenTheRecordCannotBeWrittenTheGrantedRemovalDoesNotHappen()
    {
        var (path, ids) = StageForUnknownAuthor([("UNKNOWN", true, true)]);
        SetMayRemoveUnknownAuthor(path, "[agents]\nmay-remove-unknown-author = true\n");
        var revision = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Revision;
        using var _hook1 = PendingChanges.NoteWriteForTests.Set(() => new CommentWrite(CommentWriteOutcome.Closed));
        {
            var refused = PendingChanges.Remove(new RemovePendingChangeRequest(path, "1.0", revision, ids["UNKNOWN"]),
                TestActors.Agent);

            Assert.Equal(RefusalCodes.ChangeHistoryUnwritable, refused.Refusal?.Code);
        }
        Assert.Single(PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes);
    }

    [Fact]
    public void WhenTheSaveFailsAfterTheNoteTheNoteIsTakenBackAndAFailedRetractIsReported()
    {
        var (path, ids) = StageForUnknownAuthor([("UNKNOWN", true, true), ("KEEP", true, false)]);
        SetMayRemoveUnknownAuthor(path, "[agents]\nmay-remove-unknown-author = true\n");
        var revision = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Revision;
        using var failedSave = PendingChanges.SaveResultForTests.Set(false);
        {
            var request = new RemovePendingChangeRequest(path, "1.0", revision, ids["UNKNOWN"]);

            var conflict = PendingChanges.Remove(request, TestActors.Agent);
            Assert.Equal(RefusalCodes.ChangeRevisionConflict, conflict.Refusal?.Code);
            Assert.Empty(HistoryOf(path).Comments);

            using var _hook2 = PendingChanges.RetractHook.Set(() => throw new InvalidOperationException("retract broke"));
            var unretracted = PendingChanges.Remove(request, TestActors.Agent);
            Assert.Equal(RefusalCodes.ChangeRevisionConflict, unretracted.Refusal?.Code);
            Assert.Contains("could not be taken back", unretracted.Refusal!.Message);
            Assert.Contains("retract broke", unretracted.Refusal.Message);
            Assert.Single(HistoryOf(path).Comments);
        }
        Assert.Equal(2, PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes.Count);
    }

    [Fact]
    public async Task TheCliTextOfAnAgentsUnknownAuthorRemovalNamesTheChangeAndConfigShowTextShowsTheSetting()
    {
        var (path, ids) = StageForUnknownAuthor([("UNKNOWN", true, true)]);
        SetMayRemoveUnknownAuthor(path, "[agents]\nmay-remove-unknown-author = true\n");
        var revision = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Revision;

        var run = await CliInProcess.RunAsync(_root, null, true, "remove-pending-change", "--project", path,
            "--expected-revision", revision, "--change-id", ids["UNKNOWN"], "--autonomous");
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("may-remove-unknown-author", run.Output);
        Assert.Contains(ids["UNKNOWN"], run.Output);

        var show = await CliInProcess.RunAsync(_root, null, true, "config", "show", "--project", path);
        Assert.Contains("may-remove-unknown-author", show.Output);
        Assert.Contains("on", show.Output.Split('\n').Single(line => line.Contains("may-remove-unknown-author")));
    }

    [Fact]
    public void WithTheSettingOnAnAgentIsStillRefusedAPersonsChangeAndTheRefusalDoesNotOfferTheSetting()
    {
        var (path, ids) = StageForUnknownAuthor([("PERSON", false, false)]);
        SetMayRemoveUnknownAuthor(path, "[agents]\nmay-remove-unknown-author = true\n");

        var refused = RemoveAs(path, ids["PERSON"], agent: true);

        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Equal(ids["PERSON"], refused.Refusal!.Facts[RefusalFactNames.PersonChangeIds]);
        Assert.False(refused.Refusal.Facts.ContainsKey(RefusalFactNames.UnknownAuthorSetting));
        Assert.DoesNotContain("may-remove-unknown-author", refused.Refusal.Message);
        Assert.Single(PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes);
    }

    [Fact]
    public void WithTheSettingOnAnAgentRemovesAnAgentsChangeAndOnlyAnUnknownAuthorOneIsNamed()
    {
        var (path, ids) = StageForUnknownAuthor([("OWN", true, false), ("UNKNOWN", true, true), ("PERSON", false, false)]);
        SetMayRemoveUnknownAuthor(path, "[agents]\nmay-remove-unknown-author = true\n");

        var own = RemoveAs(path, ids["OWN"], agent: true);
        Assert.True(own.Succeeded, own.Refusal?.Message);
        Assert.Null(own.Value!.RemovedUnknownAuthorChangeIds);

        var unknown = RemoveAs(path, ids["UNKNOWN"], agent: true);
        Assert.True(unknown.Succeeded, unknown.Refusal?.Message);
        Assert.Equal([ids["UNKNOWN"]], unknown.Value!.RemovedUnknownAuthorChangeIds);

        var person = RemoveAs(path, ids["PERSON"], agent: true);
        Assert.Equal(RefusalCodes.AgentHumanOnly, person.Refusal?.Code);
        Assert.Single(PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes);
    }

    [Fact]
    public void AnAgentWithAMalformedConfigIsRefusedAnUnknownAuthorChangeAsConfigInvalidAndAPersonIsNot()
    {
        var (path, ids) = StageForUnknownAuthor([("UNKNOWN", true, true)]);
        SetMayRemoveUnknownAuthor(path, "[agents]\nmay-remove-unknown-author = maybe\n");

        Assert.Equal("config.invalid", RemoveAs(path, ids["UNKNOWN"], agent: true).Refusal?.Code);
        Assert.True(RemoveAs(path, ids["UNKNOWN"], agent: false).Succeeded);
    }

    [Fact]
    public void EverySourceStagingRouteStampsAnMcpCallerAndItRemovesItsOwnButNotAPersons()
    {
        var path = ProjectWithBaseline();
        var sessionActor = TestActors.McpAs("lane/agent/session");
        void AsMcp(Func<CommandOutcome<SourceStageResponse>> stage)
        {
            var staged = stage();
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
        }
        AsMcp(() => ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "LIST", "Words", "English", "MAT-JHN"), sessionActor));

        using (var database = ProjectMotifDatabase.Open(path))
        {
            var stored = JsonNode.Parse(new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalJson!)!;
            var rows = stored["composerProvenance"]!.AsArray().Where(entry => entry!["changeId"] is not null).ToArray();
            Assert.NotEmpty(rows);
            Assert.All(rows, entry => Assert.True(entry!["stagedByAgent"]!.GetValue<bool>()));
        }
        var changes = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes;
        var revision = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Revision;
        var removed = PendingChanges.Remove(new RemovePendingChangeRequest(path, "1.0", revision, changes[0].ChangeId),
            TestActors.McpAs("lane/agent/session"));
        Assert.True(removed.Succeeded, removed.Refusal?.Message);
    }

    [Fact]
    public void AnMcpCallerIsRefusedAPersonsSourceChangeWithAMessageItCanActOn()
    {
        var path = ProjectWithBaseline();
        var folder = Path.Combine(_scratch.FullName, "words.txt");
        File.WriteAllText(folder, "alpha\n");
        Assert.True(ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "LIST", "Words", Kind: "word-list", Path: folder), TestActors.Person).Succeeded);
        var pending = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!;

        var refused = PendingChanges.Remove(new RemovePendingChangeRequest(path, "1.0", pending.Revision,
            pending.Changes[0].ChangeId), TestActors.McpAs("lane/agent/session"));

        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Equal(pending.Changes[0].ChangeId, refused.Refusal!.Facts[RefusalFactNames.PersonChangeIds]);
        Assert.EndsWith("Ask the person to remove it.", refused.Refusal.Message);
        Assert.DoesNotContain("--autonomous", refused.Refusal.Message);
        Assert.Equal(NextStep.AskPerson, RefusalCatalog.Specs[RefusalCodes.AgentHumanOnly].Next?.Command);
    }

    [Fact]
    public void ExplicitActorControlsAuthorshipWhenStagingSources()
    {
        var path = ProjectWithBaseline();
        var explicitAgent = TestActors.McpAs("explicit-agent");
        var explicitPerson = TestActors.PersonAs("explicit-person");

        Assert.True(ProposalCommands.StageSourceAdd(
            new SourceAddRequest(path, "AGNT", "Agent list", "English", "MAT-JHN"), explicitAgent).Succeeded);
        Assert.True(ProposalCommands.StageSourceAdd(
            new SourceAddRequest(path, "PRSN", "Person list", "English", "MAT-JHN"), explicitPerson).Succeeded);

        using var database = ProjectMotifDatabase.Open(path);
        var stored = JsonNode.Parse(new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalJson!)!;
        var byWord = stored["composerProvenance"]!.AsArray()
            .Where(entry => entry!["word"] is not null)
            .ToDictionary(entry => entry!["word"]!.GetValue<string>(),
                entry => (By: entry!["stagedBy"]!.GetValue<string>(), Agent: entry!["stagedByAgent"]!.GetValue<bool>()));
        Assert.Equal((explicitAgent.Identity, true), byWord["AGNT"]);
        Assert.Equal((explicitPerson.Identity, false), byWord["PRSN"]);
    }

    [Fact]
    public void UndoTakesBackOnlyTheCallsOwnOperations()
    {
        var path = ProjectWithBaseline();
        StageGatedChangeInPendingChanges(path);
        var before = PendingChanges.MarkPending(path);
        var own = StageOwnSource(path, _scratch.FullName);
        var after = PendingChanges.MarkPending(path);

        Assert.Equal(PendingChanges.StagingUndo.Undone, PendingChanges.UndoStaging(path, before, after, own));
        Assert.Equal(before!.Json, PendingChanges.MarkPending(path)!.Json);
    }

    [Fact]
    public void UndoLeavesTheDraftAloneWhenSomeoneElseStagedBetweenTheReads()
    {
        var path = ProjectWithBaseline();
        var before = PendingChanges.MarkPending(path);
        StageGatedChangeInPendingChanges(path); // another writer, after the before read and before the after read
        var own = StageOwnSource(path, _scratch.FullName);
        var after = PendingChanges.MarkPending(path);

        Assert.Equal(PendingChanges.StagingUndo.Left, PendingChanges.UndoStaging(path, before, after, own));
        Assert.Equal(after!.Json, PendingChanges.MarkPending(path)!.Json);
    }

    [Fact]
    public void UndoSaysUnknownWhenAMarkCouldNotBeReadAndNothingStagedWhenTheStageChangedNothing()
    {
        var path = ReadOnlyProjectWithBaseline();
        var mark = PendingChanges.MarkPending(path);

        Assert.Equal(PendingChanges.StagingUndo.Unknown, PendingChanges.UndoStaging(path, null, mark, ["x"]));
        Assert.Equal(PendingChanges.StagingUndo.Unknown, PendingChanges.UndoStaging(path, mark, null, ["x"]));
        Assert.Equal(PendingChanges.StagingUndo.NothingStaged, PendingChanges.UndoStaging(path, mark, mark, []));
    }

    [Fact]
    public async Task AnAutonomousSourceRegistrationAppliesWithoutATrial()
    {
        var path = ProjectWithBaseline();
        var start = CreateIsolatedRunnerStart("source", "add", "--project", path, "LIST",
            "--name", "Words", "--kind", "word-list", "--path", WordList(path, "list"), "--apply", "--autonomous",
            "--message", "Register the word list", "--json");
        var workerRoot = start.Environment[MotifSettings.WorkerRoot]!;

        var run = await CliProcess.RunAsync(start);

        Assert.True(run.ExitCode == 0, run.Error);
        Assert.Empty(PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes);
        IsolatedRunner.WaitUntilExited(workerRoot);
    }

    public void Dispose()
    {
        foreach (var workerRoot in _drainingWorkerRoots)
        {
            IsolatedRunner.TryWaitUntilExited(workerRoot);
            SharedFixture.QuiesceAllDatabases(workerRoot);
        }
        _scratch.Dispose();
    }
}
