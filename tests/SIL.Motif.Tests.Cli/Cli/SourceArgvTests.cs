using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Scripture;
using SIL.Motif.Tests.Scripture;
using SIL.Motif.Tests.Scripture.Fixtures;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class SourceArgvTests(PristineProjectFixture pristine, SourceArgvTests.SharedFixture shared)
    : IClassFixture<SourceArgvTests.SharedFixture>, IDisposable
{
    public sealed class SharedFixture : IDisposable
    {
        private enum SnapshotState { None, Seeded, Dirty }

        private readonly PristineProjectFixture _pristine;
        private readonly TestTempDirectory _snapshotRoot = TestTempDirectory.Create("motif-source-argv-snapshots-");
        private readonly string _workDir;
        private readonly string _projectDir;
        private readonly string _workerRoot;
        private readonly string _seededSnapshotDir;
        private string? _fwDataName;
        private string? _workspaceKey;
        private bool _built;
        private SnapshotState _state;

        public SharedFixture(PristineProjectFixture pristine)
        {
            _pristine = pristine;
            try
            {
                _workDir = _snapshotRoot.Combine("work");
                _projectDir = Path.Combine(_workDir, "project");
                _workerRoot = Path.Combine(_workDir, "worker");
                _seededSnapshotDir = _snapshotRoot.Combine("seeded-snapshot");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal (string Path, string WorkerRoot, string WorkspaceKey) SeededForRead()
        {
            EnsureBuilt();
            if (_state != SnapshotState.Seeded)
            {
                _state = SnapshotState.Dirty;
                RestoreDirectory(_seededSnapshotDir, _workDir);
                _state = SnapshotState.Seeded;
            }
            ClearLocalState();
            return (Path.Combine(_projectDir, _fwDataName!), _workerRoot, _workspaceKey!);
        }

        internal (string Path, string WorkerRoot, string WorkspaceKey) RestoreSeededForMutation()
        {
            EnsureBuilt();
            _state = SnapshotState.Dirty;
            RestoreDirectory(_seededSnapshotDir, _workDir);
            ClearLocalState();
            return (Path.Combine(_projectDir, _fwDataName!), _workerRoot, _workspaceKey!);
        }

        internal void ClearLocalState()
        {
            if (_workspaceKey is null) return;
            var store = ScriptureLocalStore.ForInstallation();
            store.ClearCurrent(_workspaceKey, "WEB");
            store.ClearSourcePath(_workspaceKey, "WEB");
        }

        private void EnsureBuilt()
        {
            if (_built) return;
            try
            {
                ResetWorkDir(_workDir);
                Directory.CreateDirectory(_workerRoot);
                string scratchPath;
                using (var cache = _pristine.NewScratch())
                {
                    SeededSourceList.AddList(cache,
                        new("WEB", "World English Bible", "GEN-ROM; 1CO 13-15", "Paratext", "English"),
                        new("OLD", "Old", "GEN", "Paratext", "English", "Removed"));
                    new FwDataProjectLoader().SavePrivate(cache);
                    scratchPath = cache.ProjectId.Path;
                }
                var scratchDir = Path.GetDirectoryName(scratchPath)!;
                CopyDirectory(scratchDir, _projectDir);
                _fwDataName = Path.GetFileName(scratchPath);
                var workProject = Path.Combine(_projectDir, _fwDataName);
                var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(workProject), _workerRoot);
                Assert.True(captured.Succeeded, captured.Refusal?.Message);
                _workspaceKey = ProjectStoreCommand.Run<string>(workProject, MotifProductVersion.CurrentText,
                    (_, project) => CommandOutcome<string>.Success(ProjectWorkspaceKey.Compute(project))).Value!;
                SnapshotDirectoryAtomic(_workDir, _seededSnapshotDir);
                _built = true;
                _state = SnapshotState.Seeded;
            }
            catch
            {
                ClearLocalState();
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_seededSnapshotDir);
                _fwDataName = null;
                _workspaceKey = null;
                _built = false;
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

        internal static void TryDeleteDirectory(string path)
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
            ClearLocalState();
            QuiesceAllDatabases(_workDir);
            _snapshotRoot.Dispose();
        }
    }

    private readonly TestTempDirectory _scratch = TestTempDirectory.Create("motif-source-argv-");

    [Fact]
    public async Task ListShowAndWhereAgreeWithTheQueriesInJsonAndReadAsTextForAPerson()
    {
        var (path, workerRoot, _) = shared.SeededForRead();

        var list = await CliInProcess.RunAsync(workerRoot, null, true, "source", "list", "--project", path, "--json");
        Assert.True(list.ExitCode == 0, list.Error);
        Assert.Equal(ProjectionJson.Serialize(SourceQuery.List(new SourceListRequest(path)).Value),
            ProjectionJson.Serialize(ProjectionJson.Deserialize<SourceListResponse>(list.Output)));
        Assert.Equal(["WEB"], ProjectionJson.Deserialize<SourceListResponse>(list.Output)!.Sources.Select(source => source.Id));

        var all = await CliInProcess.RunAsync(workerRoot, null, true, "source", "list", "--project", path, "--all", "--json");
        Assert.Equal(["WEB", "OLD"], ProjectionJson.Deserialize<SourceListResponse>(all.Output)!.Sources.Select(source => source.Id));

        var show = await CliInProcess.RunAsync(workerRoot, null, true, "source", "show", "--project", path, "WEB", "--json");
        Assert.True(show.ExitCode == 0, show.Error);
        Assert.Equal(ProjectionJson.Serialize(SourceQuery.Show(new SourceShowRequest(path, "WEB")).Value),
            ProjectionJson.Serialize(ProjectionJson.Deserialize<SourceShowResponse>(show.Output)));

        var where = await CliInProcess.RunAsync(workerRoot, null, true, "source", "where", "--project", path, "MAT 5", "--source", "WEB", "--json");
        Assert.True(where.ExitCode == 0, where.Error);
        Assert.Equal("InContext", Assert.Single(ProjectionJson.Deserialize<SourceWhereResponse>(where.Output)!.Places).Place);

        var text = await CliInProcess.RunAsync(workerRoot, null, true, "source", "list", "--project", path);
        Assert.True(text.ExitCode == 0, text.Error);
        Assert.Contains("WEB  World English Bible  [Active]  GEN-ROM; 1CO 13-15", text.Output);
        Assert.DoesNotContain("OLD", text.Output);
    }

    [Fact]
    public async Task PassagePagesMatchTheSharedQueryAndRejectInvalidOptions()
    {
        var (path, workerRoot, key) = shared.RestoreSeededForMutation();
        using var tiny = TinyProject.Create();
        using (var database = ProjectMotifDatabase.Open(path))
        {
            ScriptureLocalStore.ForInstallation().SetSourcePath(key, "WEB", tiny.Folder);
            SIL.Motif.Worker.Sources.SourceIndexRefresh.Run(database);
        }
        var cli = await CliInProcess.RunAsync(workerRoot, null, true, "source", "passage", "--project", path,
            "--source", "WEB", "--ref", "MAT 1", "--limit", "1", "--json");
        Assert.True(cli.ExitCode == 0, cli.Error + cli.Output);
        var page = ProjectionJson.Deserialize<SourcePassageResponse>(cli.Output)!;
        Assert.Equal("MAT 1:1#1", Assert.Single(page.Places).Anchor);
        var next = await CliInProcess.RunAsync(workerRoot, null, true, "source", "passage", "--project", path,
            "--source", "WEB", "--ref", "MAT 1", "--limit", "1", "--cursor", page.NextCursor!, "--json");
        Assert.True(next.ExitCode == 0, next.Error + next.Output);
        Assert.Equal("MAT 1:1#2", Assert.Single(ProjectionJson.Deserialize<SourcePassageResponse>(next.Output)!.Places).Anchor);
        var text = await CliInProcess.RunAsync(workerRoot, null, true, "source", "passage", "--project", path,
            "--source", "WEB", "--ref", "MAT 1", "--limit", "1");
        Assert.True(text.ExitCode == 0, text.Error + text.Output);
        Assert.Contains("Approved state: available", text.Output);
        var invalid = await CliInProcess.RunAsync(workerRoot, null, true, "source", "passage", "--project", path,
            "--source", "WEB", "--ref", "MAT 1", "--unknown", "yes", "--json");
        Assert.Equal(1, invalid.ExitCode);
    }

    [Fact]
    public async Task CurrentGetReadsTheLocalFileThisProcessIsPointedAt()
    {
        var (path, workerRoot, key) = shared.SeededForRead();
        var none = await CliInProcess.RunAsync(workerRoot, null, true, "current", "get", "--project", path);
        Assert.True(none.ExitCode == 0, none.Error);
        Assert.Contains("No Current chapter", none.Output);

        ScriptureLocalStore.ForInstallation().SetCurrent(key, "WEB", new ChapterRef("MAT", 5));

        var set = await CliInProcess.RunAsync(workerRoot, null, true, "current", "get", "--project", path, "--json");
        var current = Assert.Single(ProjectionJson.Deserialize<CurrentGetResponse>(set.Output)!.Current);
        Assert.Equal(("WEB", "MAT 5", "InContext"), (current.Source, current.Chapter, current.Place));
    }

    [Fact]
    public async Task MissingArgumentsAreUsageErrorsAndAnUnknownSourceOrChapterIsRefused()
    {
        var (path, workerRoot, _) = shared.SeededForRead();

        var noId = await CliInProcess.RunAsync(workerRoot, null, true, "source", "show", "--project", path);
        Assert.True(noId.ExitCode == FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), noId.Error);
        var noVerb = await CliInProcess.RunAsync(workerRoot, null, true, "source", "--project", path);
        Assert.True(noVerb.ExitCode == FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), noVerb.Error);

        var unknown = await CliInProcess.RunAsync(workerRoot, null, true, "source", "show", "--project", path, "NOPE");
        Assert.True(unknown.ExitCode == FailureEnvelope.ExitCodeFor(FailureReason.NotFound), unknown.Error);
        var badRef = await CliInProcess.RunAsync(workerRoot, null, true, "source", "where", "--project", path, "MAT");
        Assert.True(badRef.ExitCode == FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), badRef.Error);
    }

    [Fact]
    public async Task SetFolderAndCurrentSetThenClearRoundTripThroughTheLocalFileInJsonAndText()
    {
        var (path, workerRoot, key) = shared.RestoreSeededForMutation();
        using var tiny = TinyProject.Create();
        var store = ScriptureLocalStore.ForInstallation();

        var folder = await CliInProcess.RunAsync(workerRoot, null, true, "source", "set-folder", "--project", path, "web", tiny.Folder, "--json");
        Assert.True(folder.ExitCode == 0, folder.Error);
        Assert.Equal(("WEB", Path.GetFullPath(tiny.Folder)), (ProjectionJson.Deserialize<SourceLocalResponse>(folder.Output)!.Source,
            ProjectionJson.Deserialize<SourceLocalResponse>(folder.Output)!.Folder));
        Assert.Equal(Path.GetFullPath(tiny.Folder), store.Read(key).SourcePaths["WEB"]);

        var set = await CliInProcess.RunAsync(workerRoot, null, true, "current", "set", "--project", path, "WEB", "GEN 2");
        Assert.True(set.ExitCode == 0, set.Error);
        Assert.Contains("current: GEN 2", set.Output);
        Assert.Equal(new ChapterRef("GEN", 2), store.Read(key).Current["WEB"]);

        var tooFar = await CliInProcess.RunAsync(workerRoot, null, true, "current", "set", "--project", path, "WEB", "MAT 99");
        Assert.True(tooFar.ExitCode == FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), tooFar.Error);

        var clearCurrent = await CliInProcess.RunAsync(workerRoot, null, true, "current", "set", "--project", path, "WEB", "--clear");
        Assert.True(clearCurrent.ExitCode == 0, clearCurrent.Error);
        Assert.Empty(store.Read(key).Current);
        var clearFolder = await CliInProcess.RunAsync(workerRoot, null, true, "source", "clear-folder", "--project", path, "WEB");
        Assert.True(clearFolder.ExitCode == 0, clearFolder.Error);
        Assert.Empty(store.Read(key).SourcePaths);
    }

    [Fact]
    public async Task LocalSettersRefuseAnUnknownSourceAMissingFolderAndIncompleteArguments()
    {
        var (path, workerRoot, _) = shared.SeededForRead();

        var unknown = await CliInProcess.RunAsync(workerRoot, null, true, "source", "set-folder", "--project", path, "NOPE", _scratch.FullName);
        Assert.True(unknown.ExitCode == FailureEnvelope.ExitCodeFor(FailureReason.NotFound), unknown.Error);
        var absent = await CliInProcess.RunAsync(workerRoot, null, true, "source", "set-folder", "--project", path, "WEB", Path.Combine(_scratch.FullName, "absent"));
        Assert.True(absent.ExitCode == FailureEnvelope.ExitCodeFor(FailureReason.NotFound), absent.Error);
        var noPath = await CliInProcess.RunAsync(workerRoot, null, true, "source", "set-folder", "--project", path, "WEB");
        Assert.True(noPath.ExitCode == FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), noPath.Error);
        var noRef = await CliInProcess.RunAsync(workerRoot, null, true, "current", "set", "--project", path, "WEB");
        Assert.True(noRef.ExitCode == FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), noRef.Error);
        var badRef = await CliInProcess.RunAsync(workerRoot, null, true, "current", "set", "--project", path, "WEB", "MAT");
        Assert.True(badRef.ExitCode == FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), badRef.Error);
    }

    [Fact]
    public async Task ListWithoutABaselineReturnsEmptyInJsonAndTextAndMissingBaselineNextDoesNotRepeatCapture()
    {
        var projectDir = _scratch.Combine("project");
        var workerRoot = _scratch.Combine("worker");
        Directory.CreateDirectory(workerRoot);
        var copiedPath = pristine.CopyProjectFile();
        var copiedDir = Path.GetDirectoryName(copiedPath)!;
        try
        {
            PristineProjectFixture.CopyFieldWorksProjectFiles(copiedDir, projectDir);
        }
        finally
        {
            SharedFixture.TryDeleteDirectory(copiedDir);
        }
        var path = Path.Combine(projectDir, Path.GetFileName(copiedPath));

        var json = await CliInProcess.RunAsync(workerRoot, null, true, "source", "list", "--project", path, "--json");
        Assert.True(json.ExitCode == 0, json.Error);
        var response = ProjectionJson.Deserialize<SourceListResponse>(json.Output)!;
        Assert.Empty(response.Sources);
        Assert.Null(response.Baseline);
        Assert.Equal(0, response.Total);

        var text = await CliInProcess.RunAsync(workerRoot, null, true, "source", "list", "--project", path);
        Assert.True(text.ExitCode == 0, text.Error);
        Assert.Contains("No Baseline yet", response.Reason);
        Assert.Contains("No Baseline yet", text.Output);
        Assert.DoesNotContain("This project has no Sources.", text.Output);

        var missing = await CliInProcess.RunAsync(workerRoot, null, true, "current", "get", "--project", path, "--json");
        Assert.NotEqual(0, missing.ExitCode);
        var envelope = ProjectionJson.Deserialize<FailureEnvelope>(missing.Error)!;
        Assert.Equal(RefusalCodes.BaselineMissing, envelope.Code);
        Assert.Equal(1, envelope.Next!.Split("motif baseline capture", StringSplitOptions.None).Length - 1);
    }

    public void Dispose()
    {
        shared.ClearLocalState();
        SharedFixture.QuiesceAllDatabases(_scratch.FullName);
        _scratch.Dispose();
    }
}
