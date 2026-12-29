using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class SelectionSetupArgvTests : IClassFixture<SelectionSetupArgvTests.SharedFixture>, IDisposable
{
    public sealed class SharedFixture : IDisposable
    {
        private readonly TestTempDirectory _snapshotRoot = TestTempDirectory.Create("motif-selection-setup-snapshots-");
        private readonly string _workDir;
        private readonly string _workerRoot;
        private readonly string _projectPath;
        private readonly string _snapshotDir;
        private bool _built;

        public SharedFixture()
        {
            try
            {
                _workDir = _snapshotRoot.Combine("work");
                _workerRoot = _snapshotRoot.Combine("worker");
                _projectPath = Path.Combine(_workDir, "project.fwdata");
                _snapshotDir = _snapshotRoot.Combine("empty-snapshot");
                Directory.CreateDirectory(_workerRoot);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string WorkerRoot => _workerRoot;

        internal string RestoreEmptyProject()
        {
            EnsureBuilt();
            RestoreDirectory(_snapshotDir, _workDir);
            return _projectPath;
        }

        private void EnsureBuilt()
        {
            if (_built) return;
            try
            {
                var stores = CollectStorePaths(_workDir, _workDir);
                QuiesceAllDatabases(_workDir, stores);
                if (Directory.Exists(_workDir))
                    Directory.Delete(_workDir, recursive: true);
                foreach (var store in stores)
                    StoreFiles.DeleteOrphanSidecars(store);
                Directory.CreateDirectory(_workDir);
                File.WriteAllText(_projectPath, string.Empty);
                // Seed an empty migrated store once so each test skips full schema initialization.
                var opened = ProjectStoreCommand.Run(_projectPath, MotifProductVersion.CurrentText,
                    static (_, _) => SIL.Motif.Contract.Commands.CommandOutcome<string>.Success("ok"));
                Assert.True(opened.Succeeded, opened.Refusal?.Message);
                SnapshotDirectoryAtomic(_workDir, _snapshotDir);
                _built = true;
            }
            catch
            {
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_snapshotDir);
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
            QuiesceAllDatabases(_workerRoot);
            _snapshotRoot.Dispose();
        }
    }

    private readonly TestTempDirectory _scratch = TestTempDirectory.Create("motif-selection-setup-");
    private readonly SharedFixture _shared;
    private readonly string _project;

    public SelectionSetupArgvTests(SharedFixture shared)
    {
        _shared = shared;
        _project = shared.RestoreEmptyProject();
    }

    private string _root => _scratch.FullName;
    private string Project => _project;

    [Fact]
    public void TextInventoryWithoutABaselineRefusesWithBaselineMissingThroughTheCli()
    {
        var result = Run($"texts list --project \"{Project}\" --json");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("baseline.missing", result.Error);
        Assert.Contains("baseline capture", result.Error);
    }

    [Fact]
    public void AWordsFileWithCountsIsSavedWithTheSelectionAndShownBySource()
    {
        var file = Path.Combine(_root, "words.txt");
        File.WriteAllText(file, "motifa\t7\nmotifb\nmotifa\t3\n");

        var set = Run($"selection set-default --project \"{Project}\" --name Default --words-file \"{file}\" --json");
        Assert.Equal(0, set.ExitCode);
        var show = Run($"selection show --project \"{Project}\" --json");

        Assert.Equal(0, show.ExitCode);
        using var document = JsonDocument.Parse(show.Output);
        var list = document.RootElement.GetProperty("selection").GetProperty("wordList");
        Assert.Equal("words.txt", list.GetProperty("source").GetString());
        Assert.StartsWith("sha256:", list.GetProperty("sha256").GetString(), StringComparison.Ordinal);
        Assert.Equal(10, list.GetProperty("counts").GetProperty("motifa").GetInt32());
        Assert.False(list.GetProperty("counts").TryGetProperty("motifb", out _));
        var text = Run($"selection show --project \"{Project}\"");
        Assert.Contains("Word list:", text.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ExcludedTextsAreSavedShownAndClearedByASaveThatOmitsThem()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var set = Run($"selection set-default --project \"{Project}\" --name Default --exclude-texts {first:D},{second:D} --json");
        Assert.Equal(0, set.ExitCode);

        string revision;
        using (var document = JsonDocument.Parse(Run($"selection show --project \"{Project}\" --json").Output))
        {
            var selection = document.RootElement.GetProperty("selection");
            Assert.Empty(selection.GetProperty("textIds").EnumerateArray());
            var excluded = selection.GetProperty("excludedTextIds").EnumerateArray().Select(item => item.GetGuid()).ToArray();
            Assert.Equal(new[] { first, second }.OrderBy(id => id.ToString("D"), StringComparer.Ordinal), excluded);
            revision = selection.GetProperty("revision").GetString()!;
        }
        var text = Run($"selection show --project \"{Project}\"");
        Assert.Contains("every Text but the excluded", text.Output, StringComparison.Ordinal);
        Assert.Contains(first.ToString("D"), text.Output, StringComparison.Ordinal);

        var cleared = Run($"selection set-default --project \"{Project}\" --name Default --add-words motifa " +
                          $"--expected-revision {revision} --json");
        Assert.Equal(0, cleared.ExitCode);
        using var after = JsonDocument.Parse(Run($"selection show --project \"{Project}\" --json").Output);
        Assert.Empty(after.RootElement.GetProperty("selection").GetProperty("excludedTextIds").EnumerateArray());
    }

    [Fact]
    public void AnExcludedTextThatIsNotAGuidIsAUsageError()
    {
        var set = Run($"selection set-default --project \"{Project}\" --name Default --exclude-texts nonsense");

        Assert.NotEqual(0, set.ExitCode);
        Assert.Contains("--exclude-texts", set.Error + set.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void AWordsFileRowWithABadCountIsRefusedWithItsLineNumber()
    {
        var file = Path.Combine(_root, "bad.txt");
        File.WriteAllText(file, "motifa\t7\nmotifb\tmany\n");

        var set = Run($"selection set-default --project \"{Project}\" --name Default --words-file \"{file}\"");

        Assert.NotEqual(0, set.ExitCode);
        Assert.Contains("Line 2 of the words file", set.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void SetDefaultAndSetLimitsPersistTheCompleteSelectionPolicy()
    {
        var set = Run($"selection set-default --project \"{Project}\" --name Default --add-words motifa " +
                      "--time-mode explicit --time-limit-ms 750 --parser-work-limit 321 --json");

        Assert.Equal(0, set.ExitCode);
        var firstRead = Run($"selection show --project \"{Project}\" --json");

        Assert.Equal(0, firstRead.ExitCode);
        using var firstDocument = JsonDocument.Parse(firstRead.Output);
        var firstSelection = firstDocument.RootElement.GetProperty("selection");
        var firstRevision = firstSelection.GetProperty("revision").GetString()!;
        Assert.Equal("Explicit", firstSelection.GetProperty("limits").GetProperty("timeMode").GetString());
        Assert.Equal(750, firstSelection.GetProperty("limits").GetProperty("explicitPerWordLimitMs").GetInt32());
        Assert.Equal(321, firstSelection.GetProperty("limits").GetProperty("perWordParserWorkLimit")
            .GetProperty("work").GetInt64());

        var changed = Run($"selection set-limits --project \"{Project}\" --name Default " +
            $"--expected-revision {firstRevision} --parser-work-limit 654 --time-mode estimated --json");

        Assert.Equal(0, changed.ExitCode);
        using var changedDocument = JsonDocument.Parse(changed.Output);
        var updated = changedDocument.RootElement;
        Assert.Equal("Default", updated.GetProperty("name").GetString());
        Assert.Equal("Estimated", updated.GetProperty("limits").GetProperty("timeMode").GetString());
        Assert.False(updated.GetProperty("limits").TryGetProperty("explicitPerWordLimitMs", out _));
        Assert.Equal(654, updated.GetProperty("limits").GetProperty("perWordParserWorkLimit")
            .GetProperty("work").GetInt64());
        Assert.Equal(1, updated.GetProperty("addedWords").GetArrayLength());

        var stale = Run($"selection set-limits --project \"{Project}\" --name Default " +
            $"--expected-revision {firstRevision} --parser-work-limit 777 --time-mode estimated --json");
        Assert.NotEqual(0, stale.ExitCode);
        Assert.Contains("selection.revision-conflict", stale.Output + stale.Error, StringComparison.Ordinal);

        var finalRead = Run($"selection show --project \"{Project}\" --json");
        Assert.Equal(0, finalRead.ExitCode);
        using var finalDocument = JsonDocument.Parse(finalRead.Output);
        var finalSelection = finalDocument.RootElement.GetProperty("selection");
        Assert.Equal(654, finalSelection.GetProperty("limits").GetProperty("perWordParserWorkLimit")
            .GetProperty("work").GetInt64());
    }

    [Fact]
    public void ATimeLimitIsSavedWithNoParserWorkLimit()
    {
        var set = Run($"selection set-default --project \"{Project}\" --name Default --add-words motifa " +
                      "--time-mode explicit --time-limit-ms 750 --parser-work-limit none --json");

        Assert.True(set.ExitCode == 0, set.Output + set.Error);
        var show = Run($"selection show --project \"{Project}\" --json");
        using var document = JsonDocument.Parse(show.Output);
        var limits = document.RootElement.GetProperty("selection").GetProperty("limits");
        Assert.Equal(750, limits.GetProperty("explicitPerWordLimitMs").GetInt32());
        Assert.True(limits.GetProperty("perWordParserWorkLimit").GetProperty("isUnbounded").GetBoolean());
    }

    [Fact]
    public void TheParsimonySelectionIsSavedApartFromTheDefaultSelectionAndShownWithIt()
    {
        var text = Guid.NewGuid();
        Assert.Equal(0, Run($"selection set-default --project \"{Project}\" --name Default --add-words motifa --json").ExitCode);

        var set = Run($"selection set-parsimony --project \"{Project}\" --name Evidence --texts {text:D} --json");

        Assert.True(set.ExitCode == 0, set.Output + set.Error);
        var show = Run($"selection show --project \"{Project}\" --json");
        using var document = JsonDocument.Parse(show.Output);
        Assert.Equal("Default", document.RootElement.GetProperty("selection").GetProperty("name").GetString());
        var parsimony = document.RootElement.GetProperty("parsimonySelection");
        Assert.Equal("Evidence", parsimony.GetProperty("name").GetString());
        Assert.Equal(text, parsimony.GetProperty("textIds")[0].GetGuid());

        var clash = Run($"selection set-parsimony --project \"{Project}\" --name Default --texts {text:D} --json");
        Assert.NotEqual(0, clash.ExitCode);
        Assert.Contains("selection.parsimony-name-is-default", clash.Output + clash.Error, StringComparison.Ordinal);
        var reuse = Run($"selection set-parsimony --project \"{Project}\" --name Default --json");
        Assert.Equal(0, reuse.ExitCode);
        var absent = Run($"selection set-parsimony --project \"{Project}\" --name Nobody --json");
        Assert.Contains("selection.not-found", absent.Output + absent.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void SkippingSetupPersistsWithoutCreatingADefaultSelection()
    {
        var skipped = Run($"setup skip --project \"{Project}\" --json");

        Assert.True(skipped.ExitCode == 0, $"Expected exit code 0; got {skipped.ExitCode}.{Environment.NewLine}{skipped.Error}");
        var read = Run($"selection show --project \"{Project}\" --json");

        Assert.True(read.ExitCode == 0, $"Expected exit code 0; got {read.ExitCode}.{Environment.NewLine}{read.Error}");
        using var document = JsonDocument.Parse(read.Output);
        Assert.True(document.RootElement.TryGetProperty("setupSkipped", out var setupSkipped), read.Output);
        Assert.True(setupSkipped.GetBoolean());
        Assert.False(document.RootElement.TryGetProperty("selection", out _));
    }

    private CliProcessResult Run(string arguments)
    {
        var start = CliProcess.CreateStartInfo(_shared.WorkerRoot, null, false);
        start.Arguments = arguments;
        return CliInProcess.RunStart(start);
    }

    public void Dispose()
    {
        SharedFixture.QuiesceAllDatabases(_root);
        _scratch.Dispose();
    }
}
