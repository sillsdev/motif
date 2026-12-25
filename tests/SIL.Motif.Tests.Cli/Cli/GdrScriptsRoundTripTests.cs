using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.RichText;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// Complex-script and right-to-left Grammar Guide text through the real path a grammar lead takes:
/// <c>guide show --format fw-md</c>, edit the file, <c>guide edit --from-file</c>, dry run and apply, then show again.
/// The runs are read back from LibLCM, not from Motif's own view.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class GdrScriptsRoundTripTests(PristineProjectFixture pristine) : GdrScriptsRoundTripBase(pristine)
{
    [Fact]
    public async Task RightToLeftAndMixedRunsATamilTableAndAnNfdTitleAndLineRoundTripThroughOneApply()
    {
        var path = Project();
        Assert.Contains("rightToLeft=1", await ShowAsync(path, "GDR-1"), StringComparison.Ordinal);
        // Two-part Tamil vowel signs are the letters whose NFC and NFD forms differ.
        var nfc = "கொ கோ கௌ".Normalize(NormalizationForm.FormC);
        var nfd = nfc.Normalize(NormalizationForm.FormD);
        Assert.NotEqual(nfc, nfd);
        var table = "| Form | Gloss |\n|---|---|\n| [புத்தகம்]{ws=ta} | kitabu |\n| [வினைச்சொல்]{ws=ta} | kitenzi |";
        var markdown = WithContent(await ShowAsync(path, "GDR-2"), nfd,
            "::: {rightToLeft=1}\n[مرحبا بالعالم]{ws=ar}\n:::\n\nEnglish [كتاب]{ws=ar} then [புத்தகம்]{ws=ta} and ASCII.\n\n"
            + table + "\n\n" + nfd);

        await EditAsync(path, "GDR-2", markdown);
        Apply(path);

        Same(C(markdown), await ShowAsync(path, "GDR-2"));
        var held = FromLcm(path, "GDR-2");
        // The NFD title and line are held decomposed.
        Same(nfd, held.Title);
        Same(nfd, held.Paragraphs[^1].Single().Split('|')[0]);
        // The right-to-left paragraph and the mixed run keep their order and writing systems.
        Assert.Equal(["مرحبا بالعالم|ar"], held.Paragraphs[0]);
        Assert.Equal(["English |en", "كتاب|ar", " then |en", D("புத்தகம்") + "|ta", " and ASCII.|en"], held.Paragraphs[1]);
        // The table keeps its styles and every cell.
        Assert.Equal(["Table Header", "Table Row", "Table Row"], held.Styles[2..5]);
        Assert.Contains(D("புத்தகம்") + "|ta", held.Paragraphs[3]);
        Assert.Contains(D("வினைச்சொல்") + "|ta", held.Paragraphs[4]);
        using var cache = new FwDataProjectLoader().LoadPrivateCache(path);
        var record = cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().AllInstances()
            .Single(item => item.Abbreviation.AnalysisDefaultWritingSystem.Text == "GDR-2");
        var paragraphs = record.DiscussionOA.ParagraphsOS.Cast<IStTxtPara>().ToArray();
        Assert.Equal(1, paragraphs[0].StyleRules.GetIntPropValues((int)FwTextPropType.ktptRightToLeft, out _));
        Assert.NotEqual(1, paragraphs[1].StyleRules?.GetIntPropValues((int)FwTextPropType.ktptRightToLeft, out _) ?? -1);
    }
}

/// <summary>More of the Grammar Guide script round trips, split from <see cref="GdrScriptsRoundTripTests"/> so they run beside it.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class GdrScriptsRoundTripPart2Tests(
    PristineProjectFixture pristine,
    GdrScriptsRoundTripPart2Tests.SharedFixture shared)
    : GdrScriptsRoundTripBase(pristine), IClassFixture<GdrScriptsRoundTripPart2Tests.SharedFixture>
{
    public sealed class SharedFixture : IDisposable
    {
        private readonly PristineProjectFixture _pristine;
        private readonly string _root;
        private readonly string _baseGdrSnapshotDir;
        private readonly SnapshotSlot _scripts;
        private readonly SnapshotSlot _queryFail;
        private readonly SnapshotSlot _queryPass;
        private string? _fwDataName;

        public SharedFixture(PristineProjectFixture pristine)
        {
            _pristine = pristine;
            _root = MachineScope.UniqueScratch("motif-gdr-scripts-p2-");
            try
            {
                Directory.CreateDirectory(_root);
                _baseGdrSnapshotDir = Path.Combine(_root, "base-gdr-snapshot");
                _scripts = new SnapshotSlot(_root, "scripts");
                _queryFail = new SnapshotSlot(_root, "query-fail");
                _queryPass = new SnapshotSlot(_root, "query-pass");
                EnsureBaseGdr();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal (string Path, string WorkerRoot) PrepareScripts() =>
            PrepareCaptured(_scripts, SeedScriptsWithoutGdrs);

        internal (string Path, string WorkerRoot) PrepareQueryFail() =>
            PrepareCaptured(_queryFail, cache => AddQueryBlock(cache, ">=1000000"));

        internal (string Path, string WorkerRoot) PrepareQueryPass() =>
            PrepareCaptured(_queryPass, cache => AddQueryBlock(cache, ">=0"));

        private string EnsureBaseGdr()
        {
            if (_fwDataName is not null) return _fwDataName;
            string sourceDir;
            string fwDataName;
            using (var cache = _pristine.NewScratch())
            {
                SeededGdrs.Seed(cache);
                new FwDataProjectLoader().SavePrivate(cache);
                sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
                fwDataName = Path.GetFileName(cache.ProjectId.Path);
            }
            // Cache is disposed above so no .fwdata.lock is held while copying.
            try
            {
                SnapshotDirectoryAtomic(sourceDir, _baseGdrSnapshotDir);
            }
            catch
            {
                TryDeleteDirectory(_baseGdrSnapshotDir);
                throw;
            }
            _fwDataName = fwDataName;
            return fwDataName;
        }

        private (string Path, string WorkerRoot) PrepareCaptured(SnapshotSlot slot, Action<LcmCache> seedExtra)
        {
            var fwDataName = EnsureBaseGdr();
            RestoreDirectory(_baseGdrSnapshotDir, slot.WorkDir, fwDataName);
            ResetTargetDirectory(slot.WorkerRoot, fwDataName);
            var projectPath = Path.Combine(slot.WorkDir, fwDataName);
            try
            {
                using (var cache = new FwDataProjectLoader().LoadPrivateCache(projectPath))
                {
                    seedExtra(cache);
                    new FwDataProjectLoader().SavePrivate(cache);
                }
                // Cache is disposed above before baseline capture opens the project.
                var captured = BaselineCaptureCommand.Capture(
                    new BaselineCaptureRequest(projectPath), slot.WorkerRoot);
                Assert.True(captured.Succeeded, captured.Refusal?.Message);
                return (projectPath, slot.WorkerRoot);
            }
            catch
            {
                QuiesceAllDatabases(slot.WorkDir);
                QuiesceAllDatabases(slot.WorkerRoot);
                TryDeleteDirectory(slot.WorkDir);
                TryDeleteDirectory(slot.WorkerRoot);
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
            QuiesceAndDelete(stagingDir);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                QuiesceAndDelete(targetDir);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                QuiesceAllDatabases(stagingDir);
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static void RestoreDirectory(string snapshotDir, string targetDir, string fwDataName)
        {
            ResetTargetDirectory(targetDir, fwDataName);
            CopyDirectory(snapshotDir, targetDir);
        }

        private static void ResetTargetDirectory(string targetDir, string fwDataName)
        {
            var stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                StorePathFor(Path.Combine(targetDir, fwDataName)),
            };
            if (Directory.Exists(targetDir))
            {
                QuiesceAllDatabases(targetDir, stores);
                Directory.Delete(targetDir, recursive: true);
            }
            foreach (var store in stores)
                StoreFiles.DeleteOrphanSidecars(store);
        }

        private static void QuiesceAndDelete(string path)
        {
            QuiesceAllDatabases(path);
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }

        private static void QuiesceAndCheckpoint(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var databasePath in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                {
                    StoreFiles.Quiesce(databasePath);
                    if (!File.Exists(databasePath)) continue;
                    if (databasePath.EndsWith(".motif.db", StringComparison.OrdinalIgnoreCase))
                        MotifDatabase.CheckpointHeldExclusively(databasePath);
                    else
                        CheckpointMachineDatabase(databasePath);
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
                if (!reader.Read() || reader.GetInt32(0) != 0 || reader.GetInt32(1) != 0)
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

        public void Dispose()
        {
            QuiesceAllDatabases(_root);
            TryDeleteDirectory(_root);
        }

        private sealed class SnapshotSlot(string root, string name)
        {
            public string WorkDir { get; } = Path.Combine(root, name + "-work");
            public string WorkerRoot { get; } = Path.Combine(root, name + "-worker");
        }
    }

    [Fact]
    public async Task ATamilSectionWithSwahiliProseAppliesOnceKeepingItsWritingSystemsAndASecondEditStagesNothing()
    {
        var (path, workerRoot) = shared.PrepareScripts();
        var prose = "Kitenzi cha Kiswahili huchukua viambishi: *ni-na-soma*. Mfano wa Kitamil: [வினைச்சொல்]{ws=ta} (\"verb\").";
        var markdown = WithContent(await ShowInAsync(workerRoot, path, "GDR-2"), TamilTitle, prose + "\n\n" + Body);
        var before = await CliInProcess.RunAsync(workerRoot, null, true, "guide", "check", "--project", path, "--json", "--autonomous");

        var staged = await EditInAsync(workerRoot, path, "GDR-2", markdown);
        Assert.Contains("title", staged.Fields);
        Assert.Contains("discussion", staged.Fields);
        ApplyIn(workerRoot, path);

        // FieldWorks stores text decomposed, so it comes back as the NFD of what was written.
        Same(C(markdown), await ShowInAsync(workerRoot, path, "GDR-2"));
        var held = FromLcmWithDefaultVernacular(path, "GDR-2");
        Same(D(TamilTitle), held.Title);
        var runs = held.Paragraphs.SelectMany(p => p).ToArray();
        foreach (var conjunct in Conjuncts.Split(' '))
            Assert.Contains(D(conjunct) + "|ta", runs);
        Assert.Contains(D("புத்தகம்") + "|ta", runs);
        Assert.Contains("مرحبا بالعالم|ar", runs);
        Assert.Contains("كتاب|ar", runs);
        // The {.v} span is the project's default vernacular writing system, not the analysis language.
        Assert.Contains(D("வினைச்சொல்") + "|" + held.DefaultVernacular, runs);
        Assert.DoesNotContain(runs, run => run.EndsWith("|en", StringComparison.Ordinal) && run.Contains('க'));

        var check = await CliInProcess.RunAsync(workerRoot, null, true, "guide", "check", "--project", path, "--json", "--autonomous");
        Assert.True(check.ExitCode == 0, check.Error + check.Output);
        Assert.DoesNotContain("fwmd.", check.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("fwmd.", before.Output, StringComparison.Ordinal);

        var again = await EditInAsync(workerRoot, path, "GDR-2", markdown);
        Assert.Empty(again.Fields);
        Assert.Equal(0, again.OperationCount);
    }

    [Fact]
    public async Task GuideCheckExitsSevenWhenAQueryBlocksCountIsOutsideItsExpectAndZeroWhenItIsInside()
    {
        var (failPath, failWorkerRoot) = shared.PrepareQueryFail();
        var failing = await CliInProcess.RunAsync(failWorkerRoot, null, true, "guide", "check", "--project", failPath, "--json", "--autonomous");
        Assert.True(failing.ExitCode == 7, failing.FailureDetails);
        Assert.Contains("guide.query-count-mismatch", failing.Output, StringComparison.Ordinal);
        var (passPath, passWorkerRoot) = shared.PrepareQueryPass();
        var passing = await CliInProcess.RunAsync(passWorkerRoot, null, true, "guide", "check", "--project", passPath, "--json", "--autonomous");
        Assert.True(passing.ExitCode == 0, passing.FailureDetails);
        Assert.DoesNotContain("guide.query-count-mismatch", passing.Output, StringComparison.Ordinal);
    }
}
