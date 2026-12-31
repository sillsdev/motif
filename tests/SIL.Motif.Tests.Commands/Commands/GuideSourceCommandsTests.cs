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
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Typed sources (#1280): staged as Proposal operations, written to the "Guide Sources" list in FieldWorks, cited by a linked line.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class GuideSourceCommandsTests(
    PristineProjectFixture pristine,
    GuideSourceCommandsTests.SharedGuideSourceFixture shared)
    : IClassFixture<GuideSourceCommandsTests.SharedGuideSourceFixture>
{
    public sealed class SharedGuideSourceFixture : IDisposable
    {
        private readonly TestTempDirectory _snapshotRoot = TestTempDirectory.Create("motif-guide-source-snapshots-");
        private readonly string _workDir;
        private readonly string _baseDir;
        private readonly string _oneGrammarDir;
        private readonly string _twoGrammarsDir;
        private string? _projectPath;
        private bool _baseBuilt;
        private bool _oneGrammarBuilt;
        private bool _twoGrammarsBuilt;

        public SharedGuideSourceFixture()
        {
            try
            {
                _workDir = _snapshotRoot.Combine("work");
                _baseDir = _snapshotRoot.Combine("base");
                _oneGrammarDir = _snapshotRoot.Combine("one-grammar");
                _twoGrammarsDir = _snapshotRoot.Combine("two-grammars");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string RestoreBase(PristineProjectFixture pristine)
        {
            EnsureBaseBuilt(pristine);
            RestoreDirectory(_baseDir, _workDir);
            return _projectPath!;
        }

        internal string RestoreOneGrammarApplied(PristineProjectFixture pristine)
        {
            EnsureOneGrammarBuilt(pristine);
            RestoreDirectory(_oneGrammarDir, _workDir);
            return _projectPath!;
        }

        internal string RestoreTwoGrammarsApplied(PristineProjectFixture pristine)
        {
            EnsureTwoGrammarsBuilt(pristine);
            RestoreDirectory(_twoGrammarsDir, _workDir);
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
                var projectPath = Path.Combine(projectDir, fwDataName);
                using (var cache = new FwDataProjectLoader().LoadPrivateCache(projectPath))
                {
                    AddGuideStyles(cache);
                    SeededGdrs.Seed(cache);
                    new FwDataProjectLoader().SavePrivate(cache);
                }
                Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(projectPath), RootFor(projectPath)).Succeeded);
                SnapshotDirectoryAtomic(_workDir, _baseDir);
                _projectPath = projectPath;
                _baseBuilt = true;
            }
            catch
            {
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_baseDir);
                _projectPath = null;
                _baseBuilt = false;
                throw;
            }
        }

        private void EnsureOneGrammarBuilt(PristineProjectFixture pristine)
        {
            if (_oneGrammarBuilt) return;
            EnsureBaseBuilt(pristine);
            try
            {
                RestoreDirectory(_baseDir, _workDir);
                var path = _projectPath!;
                Staged(GuideSourceCommands.Add(Grammar(path), TestActors.Person));
                Applied(path);
                SnapshotDirectoryAtomic(_workDir, _oneGrammarDir);
                _oneGrammarBuilt = true;
            }
            catch
            {
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_oneGrammarDir);
                _oneGrammarBuilt = false;
                throw;
            }
        }

        private void EnsureTwoGrammarsBuilt(PristineProjectFixture pristine)
        {
            if (_twoGrammarsBuilt) return;
            EnsureBaseBuilt(pristine);
            try
            {
                RestoreDirectory(_baseDir, _workDir);
                var path = _projectPath!;
                Staged(GuideSourceCommands.Add(Grammar(path, "A Grammar of Koro"), TestActors.Person));
                Staged(GuideSourceCommands.Add(Grammar(path, "A Second Grammar"), TestActors.Person));
                Applied(path);
                SnapshotDirectoryAtomic(_workDir, _twoGrammarsDir);
                _twoGrammarsBuilt = true;
            }
            catch
            {
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_twoGrammarsDir);
                _twoGrammarsBuilt = false;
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

        internal static void QuiesceAllDatabases(string root, HashSet<string>? collected = null)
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

    private string Project() => shared.RestoreBase(pristine);
    private string ProjectWithGrammarApplied() => shared.RestoreOneGrammarApplied(pristine);
    private string ProjectWithTwoGrammarsApplied() => shared.RestoreTwoGrammarsApplied(pristine);

    private static GuideSourceAddRequest Grammar(string path, string title = "A Grammar of Koro") =>
        new(path, "grammar", title, Citation: "Smith 1998, 2nd ed.", Edition: "2");

    private static T Staged<T>(CommandOutcome<T> outcome) where T : class
    {
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome.Value!;
    }

    [Fact]
    public void AddingASourceMakesTheListTheKindAndTheItemAndTheyReadBackAfterAnApply()
    {
        var path = Project();
        var added = Staged(GuideSourceCommands.Add(new GuideSourceAddRequest(path, "grammar", "A Grammar of Koro",
            Citation: "Smith 1998", Url: "https://example.org/koro", Author: "Smith", Edition: "2", License: "CC-BY"), TestActors.Person));
        Assert.True(added.ListCreated);
        Assert.True(added.KindCreated);
        Assert.Equal(1, added.OperationCount);
        Assert.Empty(Staged(GuideSourceCommands.List(new GuideSourceListRequest(path))).Items);
        Applied(path);

        var listed = Staged(GuideSourceCommands.List(new GuideSourceListRequest(path)));
        var source = Assert.Single(listed.Items);
        Assert.Equal(added.Id, source.Id);
        Assert.Equal("grammar", source.Kind);
        Assert.Equal("A Grammar of Koro", source.Title);
        Assert.Equal(("Smith 1998", "https://example.org/koro", "Smith", "2", "CC-BY"),
            (source.Citation, source.Url, source.Author, source.Edition, source.License));
        Assert.Matches("^cli(:|$)", source.By!);
        Assert.Equal(GuidePatternBlock.PersonClass, source.Class);
        Assert.Null(source.Problem);

        using var reader = BaselineReadCache.Open(BaselineFile(path));
        var list = Assert.Single(reader.Cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>().AllInstances(), GdrSectionSupport.IsSourcesList);
        Assert.Null(list.Owner);
        var kind = Assert.Single(list.PossibilitiesOS);
        Assert.Equal("Published grammar", kind.Name.BestAnalysisAlternative.Text);
        Assert.Equal(CanonicalId.Parse(added.Id).ToGuid(), Assert.Single(kind.SubPossibilitiesOS).Guid);
    }

    [Fact]
    public void AnAddAfterTheListExistsReusesTheListAndTheKindItem()
    {
        var path = ProjectWithGrammarApplied();
        var second = Staged(GuideSourceCommands.Add(Grammar(path, "A Second Grammar"), TestActors.Person));
        Assert.False(second.ListCreated);
        Assert.False(second.KindCreated);
        var third = Staged(GuideSourceCommands.Add(new GuideSourceAddRequest(path, "analyser", "Koro FST", Repo: "https://example.org/fst", Revision: "4f2a9c1"), TestActors.Person));
        Assert.False(third.ListCreated);
        Assert.True(third.KindCreated);
        Applied(path);

        Assert.Equal(["analyser", "grammar", "grammar"], Staged(GuideSourceCommands.List(new GuideSourceListRequest(path))).Items.Select(s => s.Kind).Order());
        var analyser = Staged(GuideSourceCommands.List(new GuideSourceListRequest(path, Kind: "analyser"))).Items.Single();
        Assert.Equal(("https://example.org/fst", "4f2a9c1"), (analyser.Repo, analyser.Revision));
    }

    [Fact]
    public void LinkingASectionToASourceCitesItFromTheSection()
    {
        var path = Project();
        var added = Staged(GuideSourceCommands.Add(Grammar(path), TestActors.Person));
        // The source is only staged, and the link in the same pending changes already finds it by title.
        var linked = Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-2", "A Grammar of Koro", At: "p. 214"), TestActors.Person));
        Assert.Equal("staged", linked.Result);
        Assert.Equal(added.Id, linked.Source);
        Assert.Equal("GDR-2", linked.Abbreviation);
        Applied(path);

        using (var reader = BaselineReadCache.Open(BaselineFile(path)))
        {
            var section = GdrSectionLookup.FindSection(reader.Cache, "GDR-2")!;
            Assert.Contains("Source: A Grammar of Koro, at: p. 214",
                section.DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Select(p => p.Contents.Text));
        }
        var listed = Staged(GuideSourceCommands.List(new GuideSourceListRequest(path, Section: "GDR-2"))).Items.Single();
        var citedBy = Assert.Single(listed.CitedBy);
        Assert.Equal(("GDR-2", "p. 214"), (citedBy.Abbreviation, citedBy.At));
        Assert.Empty(Staged(GuideSourceCommands.List(new GuideSourceListRequest(path, Section: "GDR-1"))).Items);
    }

    [Fact]
    public void LinkingTheSameSourceAtTheSamePlaceTwiceIsUnchangedAndAnotherPlaceAddsALine()
    {
        var path = Project();
        Staged(GuideSourceCommands.Add(Grammar(path), TestActors.Person));
        Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-2", "A Grammar of Koro", At: "p. 214"), TestActors.Person));
        Applied(path);

        var again = Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-2", "A Grammar of Koro", At: "p. 214"), TestActors.Person));
        Assert.Equal("unchanged", again.Result);
        Assert.Null(again.DraftName);
        var other = Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-2", "A Grammar of Koro", At: "p. 300"), TestActors.Person));
        Assert.Equal("staged", other.Result);
        Applied(path);

        var cited = Staged(GuideSourceCommands.List(new GuideSourceListRequest(path))).Items.Single().CitedBy;
        Assert.Equal(["p. 214", "p. 300"], cited.Select(c => c.At).Order());
    }

    [Theory]
    [InlineData("link,link")]
    [InlineData("edit,link")]
    [InlineData("edit,link,link")]
    [InlineData("link,edit,link")]
    public void LinksAndEditsOfOneSectionInOneDraftKeepEveryLine(string order)
    {
        var path = ProjectWithTwoGrammarsApplied();
        var sources = new[] { "A Grammar of Koro", "A Second Grammar" };
        var before = DiscussionOf(path, "GDR-2");
        var expected = before.ToList();
        var next = 0;
        foreach (var step in order.Split(','))
        {
            if (step == "edit")
            {
                EditByAddingALine(path, "GDR-2", "Edited by hand.");
                expected.Add("Edited by hand.");
                continue;
            }
            var linked = Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-2", sources[next]), TestActors.Person));
            Assert.Equal("staged", linked.Result);
            Assert.NotNull(linked.OperationId);
            expected.Add("Source: " + sources[next++]);
        }
        Applied(path);

        Assert.Equal(expected, DiscussionOf(path, "GDR-2"));
    }

    [Fact]
    public void LinkingTheSameSourceTwiceInOneDraftIsUnchangedAndKeepsTheFirstOperation()
    {
        var path = ProjectWithGrammarApplied();
        var before = DiscussionOf(path, "GDR-2");
        var request = new GuideSourceLinkRequest(path, "GDR-2", "A Grammar of Koro", At: "p. 214");
        var first = Staged(GuideSourceCommands.Link(request, TestActors.Person));

        var again = Staged(GuideSourceCommands.Link(request, TestActors.Person));

        Assert.Equal(("unchanged", null, 0, null), (again.Result, again.DraftName, again.OperationCount, again.OperationId));
        Assert.Equal([first.OperationId!], PendingTextOperations(path));
        Applied(path);
        Assert.Equal([.. before, "Source: A Grammar of Koro, at: p. 214"], DiscussionOf(path, "GDR-2"));
    }

    private static GuideSourceLinkRow Cite(int row, string section, string source, string? at = null) => new(row, section, source, at);

    [Fact]
    public void ABatchStoresTheSameTextAsTheSameCallsMadeOneByOne()
    {
        var sources = new[] { "A Grammar of Koro", "A Second Grammar" };
        GuideSourceLinkRow[] rows =
        [
            Cite(1, "GDR-2", sources[0]), Cite(2, "GDR-1", sources[0], "p. 1"), Cite(3, "GDR-2", sources[1]),
            Cite(4, "GDR-2", sources[0]), Cite(5, "GDR-2", sources[0], "p. 2"),
        ];
        // The Draft already edits one section's text and already cites a source in another.
        string Prepared()
        {
            var prepared = ProjectWithTwoGrammarsApplied();
            Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(prepared, "GDR-1", sources[1]), TestActors.Person));
            EditByAddingALine(prepared, "GDR-2", "Edited by hand.");
            return prepared;
        }

        var path = Prepared();
        var oneByOne = rows.Select(row => Staged(GuideSourceCommands.Link(
            new GuideSourceLinkRequest(path, row.Section, row.Source, row.At), TestActors.Person)).Result).ToArray();
        Applied(path);
        var expected = new[] { DiscussionOf(path, "GDR-1"), DiscussionOf(path, "GDR-2") };

        path = Prepared();
        var batch = Staged(GuideSourceCommands.LinkBatch(new GuideSourceLinkBatchRequest(path, rows), TestActors.Person));
        Assert.Equal(PendingChanges.DraftName, batch.DraftName);
        Assert.Equal(2, batch.OperationCount);
        Assert.Equal(["changed", "changed", "changed", "unchanged", "changed"], batch.Rows.Select(row => row.Result));
        Assert.Equal(oneByOne.Select(result => result == "staged" ? "changed" : result), batch.Rows.Select(row => row.Result));
        Assert.Equal([1, 2, 3, 4, 5], batch.Rows.Select(row => row.Row));
        Applied(path);

        Assert.Equal(expected[0], DiscussionOf(path, "GDR-1"));
        Assert.Equal(expected[1], DiscussionOf(path, "GDR-2"));
    }

    [Fact]
    public void ABatchLoadsTheSavedProjectOnce()
    {
        var path = ProjectWithTwoGrammarsApplied();
        var loads = 0;
        BaselineReadCache.LoadedForTests.Value = () => loads++;
        try
        {
            Staged(GuideSourceCommands.LinkBatch(new GuideSourceLinkBatchRequest(path,
                [Cite(1, "GDR-1", "A Grammar of Koro"), Cite(2, "GDR-2", "A Second Grammar")]), TestActors.Person));
            var two = loads;
            loads = 0;
            Staged(GuideSourceCommands.LinkBatch(new GuideSourceLinkBatchRequest(path,
                [Cite(1, "GDR-1", "A Second Grammar"), Cite(2, "GDR-2", "A Grammar of Koro"), Cite(3, "GDR-2", "A Grammar of Koro", "p. 3")]),
                TestActors.Person));
            Assert.Equal(two, loads);
        }
        finally
        {
            BaselineReadCache.LoadedForTests.Value = null;
        }
    }

    [Fact]
    public void ABatchReadsNoSectionsCitationsMoreOftenWhenItCitesFourTimesTheSections()
    {
        var path = ProjectWithTwoGrammarsApplied();
        var sections = Enumerable.Range(0, 10).Select(index =>
            Staged(GdrAddCommands.Add(new GdrAddRequest(path, $"Topic {index}", Markdown: "Text."), TestActors.Person)).Abbreviation).ToArray();
        Applied(path);

        var two = CitationReadsOfABatch(path, sections[..2]);
        var eight = CitationReadsOfABatch(path, sections[2..]);

        Assert.True(two == (2, 1) && eight == (8, 1),
            $"Citing 2 sections read {two.Sections} sections' citations, up to {two.Most} times each; " +
            $"citing 8 read {eight.Sections}, up to {eight.Most} times each.");
    }

    private static (int Sections, int Most) CitationReadsOfABatch(string path, string[] sections)
    {
        var reads = new Dictionary<Guid, int>();
        GdrSourceReader.CitationsReadForTests.Value = section => reads[section] = reads.GetValueOrDefault(section) + 1;
        try
        {
            Staged(GuideSourceCommands.LinkBatch(new GuideSourceLinkBatchRequest(path,
                sections.Select((section, index) => Cite(index + 1, section, "A Grammar of Koro")).ToArray()), TestActors.Person));
        }
        finally
        {
            GdrSourceReader.CitationsReadForTests.Value = null;
        }
        return (reads.Count, reads.Values.DefaultIfEmpty().Max());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"section\":\"GDR-1\"}")]
    public void AnUnknownSourceOnAnEarlierLineIsNamedBeforeALineThatCannotBeUsed(string later)
    {
        var path = ProjectWithTwoGrammarsApplied();

        var parsed = GuideSourceCommands.ParseLinkBatch("{\"section\":\"GDR-1\",\"source\":\"No such source\"}\n" + later);
        var refusal = parsed.Succeeded
            ? GuideSourceCommands.LinkBatch(new GuideSourceLinkBatchRequest(path, parsed.Value!), TestActors.Person).Refusal!
            : parsed.Refusal!;

        Assert.Equal((RefusalCodes.GuideSourceNotFound, "1"), (refusal.Code, refusal.Facts["row"]));
        Assert.StartsWith("Line 1: ", refusal.Message, StringComparison.Ordinal);
        Assert.Empty(PendingTextOperations(path));
    }

    [Fact]
    public void ABatchKeepsTheDraftEditOfASectionItAddsNothingTo()
    {
        var path = ProjectWithTwoGrammarsApplied();
        var before = DiscussionOf(path, "GDR-2");
        var first = Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-2", "A Grammar of Koro"), TestActors.Person));

        var batch = Staged(GuideSourceCommands.LinkBatch(new GuideSourceLinkBatchRequest(path,
            [Cite(1, "GDR-2", "A Grammar of Koro"), Cite(2, "GDR-1", "A Second Grammar")]), TestActors.Person));

        Assert.Equal(["unchanged", "changed"], batch.Rows.Select(row => row.Result));
        Assert.Equal(1, batch.OperationCount);
        Assert.Contains(first.OperationId!, PendingTextOperations(path));
        Applied(path);
        Assert.Equal([.. before, "Source: A Grammar of Koro"], DiscussionOf(path, "GDR-2"));
        Assert.Contains("Source: A Second Grammar", DiscussionOf(path, "GDR-1"));
    }

    [Fact]
    public void ABatchThatAddsNothingStagesNothing()
    {
        var path = ProjectWithTwoGrammarsApplied();
        var first = Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-2", "A Grammar of Koro"), TestActors.Person));

        var batch = Staged(GuideSourceCommands.LinkBatch(new GuideSourceLinkBatchRequest(path,
            [Cite(1, "GDR-2", "A Grammar of Koro")]), TestActors.Person));

        Assert.Null(batch.DraftName);
        Assert.Equal(0, batch.OperationCount);
        Assert.Equal("unchanged", Assert.Single(batch.Rows).Result);
        Assert.Equal([first.OperationId!], PendingTextOperations(path));
    }

    [Fact]
    public void ABatchCountsSourcesAndSectionsStagedEarlierInTheDraft()
    {
        var path = Project();
        Staged(GuideSourceCommands.Add(Grammar(path), TestActors.Person));
        var added = Staged(GdrAddCommands.Add(new GdrAddRequest(path, "Sandhi", Markdown: "Vowels merge."), TestActors.Person));

        Staged(GuideSourceCommands.LinkBatch(new GuideSourceLinkBatchRequest(path,
            [Cite(1, added.Abbreviation, "A Grammar of Koro"), Cite(2, "GDR-2", "A Grammar of Koro")]), TestActors.Person));
        Applied(path);

        Assert.Equal(["Vowels merge.", "Source: A Grammar of Koro"], DiscussionOf(path, added.Abbreviation));
        Assert.Contains("Source: A Grammar of Koro", DiscussionOf(path, "GDR-2"));
    }

    [Theory]
    [InlineData("GDR-99", "A Grammar of Koro", RefusalCodes.GdrNotFound)]
    [InlineData("GDR-1", "No such source", RefusalCodes.GuideSourceNotFound)]
    [InlineData("GDR-1", " ", RefusalCodes.GuideSourceInvalid)]
    public void ABadLineRefusesTheWholeBatchAndNamesTheFirstOne(string section, string source, string code)
    {
        var path = ProjectWithGrammarApplied();
        var first = Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-2", "A Grammar of Koro", At: "p. 1"), TestActors.Person));

        var refused = GuideSourceCommands.LinkBatch(new GuideSourceLinkBatchRequest(path,
            [Cite(1, "GDR-2", "A Grammar of Koro"), Cite(3, section, source), Cite(4, "GDR-2", "Another missing source")]), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Equal(code, refused.Refusal!.Code);
        Assert.Equal("3", refused.Refusal.Facts["row"]);
        Assert.StartsWith("Line 3: ", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was staged.", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal([first.OperationId!], PendingTextOperations(path));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1]")]
    [InlineData("{\"section\":\"GDR-1\",\"source\":\"x\",\"page\":\"2\"}")]
    [InlineData("{\"section\":\"GDR-1\",\"source\":7}")]
    public void ALinkBatchLineThatCannotBeReadIsRefusedWithItsNumber(string bad)
    {
        var parsed = GuideSourceCommands.ParseLinkBatch(bad + "\n{\"section\":\"GDR-1\",\"source\":\"x\"}");

        var row = Assert.Single(parsed.Value!);
        var refused = GuideSourceCommands.LinkBatch(new GuideSourceLinkBatchRequest("unused.fwdata", [row with { Row = 3 }]), TestActors.Person);
        Assert.Equal((RefusalCodes.GuideSourceInvalid, "3"), (refused.Refusal!.Code, refused.Refusal.Facts["row"]));
        Assert.StartsWith("Line 3: ", refused.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ALinkBatchFileReadsSectionSourceAndAnOptionalPlace()
    {
        var parsed = GuideSourceCommands.ParseLinkBatch(
            "\uFEFF{\"section\":\"GDR-1\",\"source\":\"x\"}\r\n{\"section\":\"GDR-2\",\"source\":\"y\",\"at\":\"p. 2\"}\n");

        Assert.True(parsed.Succeeded, parsed.Refusal?.Message);
        Assert.Equal([new GuideSourceLinkRow(1, "GDR-1", "x"), new GuideSourceLinkRow(2, "GDR-2", "y", "p. 2")], parsed.Value!);
    }

    [Fact]
    public void ASectionTheDraftAddsTakesTwoSources()
    {
        var path = ProjectWithTwoGrammarsApplied();
        var sources = new[] { "A Grammar of Koro", "A Second Grammar" };
        var added = Staged(GdrAddCommands.Add(new GdrAddRequest(path, "Sandhi", Markdown: "Vowels merge."), TestActors.Person));

        foreach (var title in sources) Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(path, added.Abbreviation, title), TestActors.Person));
        Applied(path);

        Assert.Equal(["Vowels merge.", .. sources.Select(title => "Source: " + title)], DiscussionOf(path, added.Abbreviation));
    }

    [Fact]
    public void ASectionSavedSinceTheBaselineTakesTwoSources()
    {
        var path = Project();
        var sources = new[] { "A Grammar of Koro", "A Second Grammar" };
        foreach (var title in sources) Staged(GuideSourceCommands.Add(Grammar(path, title), TestActors.Person));
        Staged(GdrAddCommands.Add(new GdrAddRequest(path, "Stress", Markdown: "Stress is final."), TestActors.Person));
        Applied(path);
        var section = SaveASectionAsFieldWorksDoes(path, "Sandhi");

        foreach (var title in sources) Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(path, section, title), TestActors.Person));
        Assert.Single(PendingTextOperations(path));
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
        Applied(path);

        Assert.Equal([.. sources.Select(title => "Source: " + title)], DiscussionOf(path, section));
    }

    private static string SaveASectionAsFieldWorksDoes(string path, string title)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        var id = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var item = cache.ServiceLocator.GetInstance<ICmCustomItemFactory>().Create();
            var list = GdrSectionSupport.FindList(cache, "test")!;
            list.WsSelector = WritingSystemServices.kwsAnals;
            list.PossibilitiesOS.Add(item);
            item.Name.SetAnalysisDefaultWritingSystem(title);
            id = item.Guid;
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return CanonicalId.FromGuid(id).Value;
    }

    private static void EditByAddingALine(string path, string section, string line)
    {
        var asOf = PendingChangesStaged(path) ? PendingChanges.DraftName : null;
        var shown = Staged(GdrQuery.ShowMarkdown(new GdrShowRequest(path, section, AsOf: asOf), Path.GetFileNameWithoutExtension(path), TestActors.Person));
        Staged(GdrEditCommands.Edit(new GdrEditRequest(path, section, WithLastParagraph(shown, line)), TestActors.Person));
    }

    private static string WithLastParagraph(string markdown, string line)
    {
        var close = markdown.LastIndexOf("\n:::", StringComparison.Ordinal);
        Assert.True(close > 0, markdown);
        return markdown[..close] + "\n\n" + line + markdown[close..];
    }

    private static IReadOnlyList<string> PendingTextOperations(string path)
    {
        var ids = new List<string>();
        var read = ProjectStoreCommand.ReadExisting(path, CommandOutcome<string>.Success(""), (database, _) =>
        {
            var operations = ProposalCommands.OperationsOf(database, PendingChanges.DraftName);
            ids.AddRange(operations.Value!.Where(operation => operation.Kind == TextParagraphsOperationKinds.Set).Select(operation => operation.OperationId.Value));
            return CommandOutcome<string>.Success("");
        });
        Assert.True(read.Succeeded);
        return ids;
    }

    private static IReadOnlyList<string> DiscussionOf(string path, string section)
    {
        using var reader = BaselineReadCache.Open(BaselineFile(path));
        return GdrSectionLookup.FindSection(reader.Cache, section)!.DiscussionOA?.ParagraphsOS.OfType<IStTxtPara>()
            .Select(p => p.Contents.Text ?? "").ToArray() ?? [];
    }

    [Fact]
    public void AddRefusesAnUnknownKindMissingFieldsBadTextAndADuplicate()
    {
        var path = Project();
        Assert.Equal(RefusalCodes.GuideSourceKindUnknown, GuideSourceCommands.Add(new GuideSourceAddRequest(path, "oracle", "X", Citation: "c"), TestActors.Person).Refusal!.Code);
        var noRevision = GuideSourceCommands.Add(new GuideSourceAddRequest(path, "analyser", "Koro FST", Repo: "https://example.org/fst"), TestActors.Person);
        Assert.Equal(RefusalCodes.GuideSourceFieldMissing, noRevision.Refusal!.Code);
        Assert.Contains("--revision", noRevision.Refusal.Message);
        Assert.Equal(RefusalCodes.GuideSourceFieldMissing, GuideSourceCommands.Add(new GuideSourceAddRequest(path, "grammar", "No place to find it"), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.GuideSourceFieldMissing, GuideSourceCommands.Add(new GuideSourceAddRequest(path, "person", "Native speaker", Url: "https://x.example"), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.GuideSourceInvalid, GuideSourceCommands.Add(new GuideSourceAddRequest(path, "grammar", "two\nlines", Citation: "c"), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.GuideSourceInvalid, GuideSourceCommands.Add(new GuideSourceAddRequest(path, "grammar", "T", Citation: new string('x', 501)), TestActors.Person).Refusal!.Code);
        Assert.False(PendingChangesStaged(path));

        Staged(GuideSourceCommands.Add(Grammar(path), TestActors.Person));
        Assert.Equal(RefusalCodes.GuideSourceExists, GuideSourceCommands.Add(Grammar(path), TestActors.Person).Refusal!.Code);
        Applied(path);
        var applied = GuideSourceCommands.Add(Grammar(path), TestActors.Person);
        Assert.Equal(RefusalCodes.GuideSourceExists, applied.Refusal!.Code);
        Assert.NotNull(RefusalCatalog.Specs[RefusalCodes.GuideSourceExists].Next);
        Assert.Single(Staged(GuideSourceCommands.List(new GuideSourceListRequest(path))).Items);
    }

    [Fact]
    public void LinkRefusesAnUnknownSectionAndAnUnknownOrAmbiguousSource()
    {
        var path = Project();
        Staged(GuideSourceCommands.Add(Grammar(path, "Shared title"), TestActors.Person));
        Staged(GuideSourceCommands.Add(new GuideSourceAddRequest(path, "article", "Shared title", Url: "https://example.org/a"), TestActors.Person));
        Applied(path);

        Assert.Equal(RefusalCodes.GdrNotFound, GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-99", "Shared title"), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.GuideSourceNotFound, GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-2", "No such"), TestActors.Person).Refusal!.Code);
        var ambiguous = GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-2", "Shared title"), TestActors.Person);
        Assert.Equal(RefusalCodes.GuideSourceAmbiguous, ambiguous.Refusal!.Code);
        Assert.NotNull(RefusalCatalog.Specs[RefusalCodes.GuideSourceAmbiguous].Next);
        var id = Staged(GuideSourceCommands.List(new GuideSourceListRequest(path, Kind: "article"))).Items.Single().Id;
        Assert.Equal("staged", Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-2", id), TestActors.Person)).Result);
        Assert.Equal(RefusalCodes.GuideSourceNotFound, GuideSourceCommands.List(new GuideSourceListRequest(path, Source: "No such")).Refusal!.Code);
        Assert.Equal(RefusalCodes.PagingInvalid, GuideSourceCommands.List(new GuideSourceListRequest(path, Cursor: "zz!")).Refusal!.Code);
    }

    [Fact]
    public void AnAgentMayStageASourceAndALinkAndTheyAreRecordedAsAgentRows()
    {
        var path = Project();
        Staged(GuideSourceCommands.Add(Grammar(path), TestActors.McpAs("agent-a")));
        Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-2", "A Grammar of Koro"), TestActors.McpAs("agent-a")));
        Applied(path);
        var source = Staged(GuideSourceCommands.List(new GuideSourceListRequest(path))).Items.Single();
        Assert.Equal(GuidePatternBlock.AgentClass, source.Class);
        Assert.Contains("agent-a", source.By);
        Assert.Single(source.CitedBy);
    }

    [Fact]
    public void ASourceThePersonMadeByHandInFieldWorksIsListedWithAProblemAndStillCountsAsTyped()
    {
        var path = ProjectWith(cache =>
        {
            SeededGdrs.Seed(cache);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var analysis = cache.DefaultAnalWs;
                var list = services.GetInstance<ICmPossibilityListFactory>().CreateUnowned("Guide Sources", analysis);
                var kind = services.GetInstance<ICmPossibilityFactory>().Create(Guid.NewGuid(), list);
                kind.Name.set_String(analysis, TsStringUtils.MakeString("Published grammar", analysis));
                var source = services.GetInstance<ICmPossibilityFactory>().Create(Guid.NewGuid(), kind);
                source.Name.set_String(analysis, TsStringUtils.MakeString("Hand-made", analysis));
            });
        });
        var item = Staged(GuideSourceCommands.List(new GuideSourceListRequest(path))).Items.Single();
        Assert.Equal(("grammar", "Hand-made", null), (item.Kind, item.Title, item.By));
        Assert.NotNull(item.Problem);
        Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-2", "Hand-made"), TestActors.Person));
        Applied(path);
    }

    [Fact]
    public void TheListPagesWithinTheReadBudgetAndTheCursorsReachEverySource()
    {
        var path = Project();
        for (var index = 0; index < 30; index++)
            Staged(GuideSourceCommands.Add(new GuideSourceAddRequest(path, "corpus", $"Corpus {index:D2}", Citation: new string('c', 400)), TestActors.Person));
        Applied(path);

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = Staged(GuideSourceCommands.List(new GuideSourceListRequest(path, Cursor: cursor)));
            Assert.Equal(30, page.Total);
            Assert.InRange(System.Text.Json.JsonSerializer.Serialize(page).Length, 1, ReadBudget(page));
            seen.AddRange(page.Items.Select(i => i.Title));
            cursor = page.NextCursor;
            pages++;
        }
        while (cursor is not null);
        Assert.Equal(30, seen.Distinct().Count());
        Assert.True(pages > 1);
        Assert.Equal(5, Staged(GuideSourceCommands.List(new GuideSourceListRequest(path, Limit: 5))).Items.Count);
    }

    private static int ReadBudget(GuideSourceListResponse page) => 9 * 1024;

    private sealed record Route(string Kind, object After);

    // Every generic write that can reach a CmPossibility, aimed at a source, its kind item and the list.
    private static IEnumerable<Route> GenericRoutes() =>
    [
        new(TextParagraphsOperationKinds.Set, new
        {
            field = "CmPossibility.Discussion", order = new object?[] { null }, removed = Array.Empty<string>(), expected = new { },
            changed = new[] { new { index = 0, key = (string?)null, style = (string?)null, runs = new[] { new { text = "revision: forged", ws = "en" } } } },
        }),
        new(CmPossibilityNameOperationKinds.SetName, new { ws = "en", text = "renamed" }),
        new(CmPossibilityNameOperationKinds.ClearName, new { ws = "en" }),
        new(CmPossibilityAbbreviationOperationKinds.SetAbbreviation, new { ws = "en", text = "x" }),
        new(CmPossibilityAbbreviationOperationKinds.ClearAbbreviation, new { ws = "en" }),
        new(UnusedObjectDeleteOperationKinds.DeleteExceptionFeature, new { }),
        new(CmPossibilitySubPossibilitiesOperationKinds.Create, new { @class = "PartOfSpeech" }),
        new(CmPossibilityListPossibilitiesOperationKinds.Create, new { @class = "CmPossibility" }),
    ];

    [Fact]
    public void NoGenericWriteRouteCreatesChangesOrDeletesASourceItsKindOrTheList()
    {
        var path = ProjectWithGrammarApplied();
        using var cache = OpenBaselineCopy(path);
        var list = cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>().AllInstances().Single(GdrSectionSupport.IsSourcesList);
        var kind = list.PossibilitiesOS.Single();
        var source = kind.SubPossibilitiesOS.Single();
        var before = source.DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Select(p => p.Contents.Text).ToArray();

        foreach (var target in new ICmObject[] { source, kind, list })
            foreach (var route in GenericRoutes())
            {
                var operation = new OperationEnvelope(CanonicalId.Mint(), route.Kind, target: CanonicalId.FromGuid(target.Guid),
                    entityId: route.Kind.EndsWith("/create", StringComparison.Ordinal) || route.Kind.Contains("createPossibilities") || route.Kind.Contains("createSubPossibilities") ? CanonicalId.Mint() : null,
                    after: System.Text.Json.JsonSerializer.SerializeToElement(route.After));
                var thrown = Assert.ThrowsAny<Exception>(() => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                    OperationHandlerRegistry.Resolve(route.Kind, "test").ApplyAndCaptureEffect(cache, operation, [])));
                Assert.True(thrown.Message.Contains("Guide source", StringComparison.Ordinal), $"{route.Kind} on {target.ClassName}: {thrown.Message}");
            }

        // The create is the one route in, so nothing above changed the source, its kind or the list.
        Assert.Equal(before, source.DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Select(p => p.Contents.Text));
        Assert.Single(list.PossibilitiesOS);
        Assert.Single(kind.SubPossibilitiesOS);
    }

    [Fact]
    public void TheSourceCreateRefusesATitleAlreadyUnderItsKindAndAnUnknownKind()
    {
        var path = ProjectWithGrammarApplied();
        using var cache = OpenBaselineCopy(path);
        var langProject = CanonicalId.FromGuid(cache.LangProject.Guid);
        var block = new GuideSourceBlock("cli:person", "person", DateTimeOffset.UtcNow, new Dictionary<string, string> { ["citation"] = "c" });
        foreach (var (kind, title) in new[] { ("grammar", "A Grammar of Koro"), ("oracle", "New") })
        {
            var operation = new OperationEnvelope(CanonicalId.Mint(), GuideSourceOperationKinds.Create, entityId: CanonicalId.Mint(), target: langProject,
                after: System.Text.Json.JsonSerializer.SerializeToElement(new
                {
                    kind, kindEntity = CanonicalId.Mint().Value, listEntity = CanonicalId.Mint().Value, title, ws = "en", lines = block.Lines(),
                }));
            Assert.ThrowsAny<Exception>(() => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                OperationHandlerRegistry.Resolve(operation.Kind, "test").ApplyAndCaptureEffect(cache, operation, [])));
        }
        Assert.Single(cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>().AllInstances().Single(GdrSectionSupport.IsSourcesList).PossibilitiesOS.Single().SubPossibilitiesOS);
    }

    private static void SeedSourcesList(LcmCache cache, DateTime created, string title, string listName = "Guide Sources")
    {
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var analysis = cache.DefaultAnalWs;
            var factory = services.GetInstance<ICmPossibilityListFactory>();
            var list = factory.CreateUnowned(listName, analysis);
            list.DateCreated = created;
            var kind = services.GetInstance<ICmPossibilityFactory>().Create(Guid.NewGuid(), list);
            kind.Name.set_String(analysis, TsStringUtils.MakeString("Published grammar", analysis));
            var source = services.GetInstance<ICmPossibilityFactory>().Create(Guid.NewGuid(), kind);
            source.Name.set_String(analysis, TsStringUtils.MakeString(title, analysis));
        });
    }

    private static readonly DateTime Earlier = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Later = new(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void SeveralListsNamedGuideSourcesAreAllReadWarnedAboutAndNewSourcesGoToTheEarliest()
    {
        var path = ProjectWith(cache =>
        {
            SeededGdrs.Seed(cache);
            SeedSourcesList(cache, Later, "Second");
            SeedSourcesList(cache, Earlier, "First");
        });
        var listed = Staged(GuideSourceCommands.List(new GuideSourceListRequest(path)));
        Assert.Equal(["First", "Second"], listed.Items.Select(i => i.Title).Order());
        var warning = Assert.Single(listed.Warnings);
        Assert.Contains("A second Guide Sources list", warning, StringComparison.Ordinal);
        Assert.Contains("move the items", warning, StringComparison.Ordinal);

        Staged(GuideSourceCommands.Add(new GuideSourceAddRequest(path, "dictionary", "A Dictionary", Citation: "c"), TestActors.Person));
        Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-2", "Second"), TestActors.Person));
        Applied(path);

        using var reader = BaselineReadCache.Open(BaselineFile(path));
        var lists = GdrSectionSupport.SourceLists(reader.Cache);
        Assert.Equal(2, lists.Length);
        Assert.Equal(Earlier, lists[0].DateCreated.ToUniversalTime());
        Assert.Contains(lists[0].PossibilitiesOS, kind => kind.SubPossibilitiesOS.Any(item => item.Name.BestAnalysisAlternative.Text == "A Dictionary"));
        Assert.DoesNotContain(lists[1].PossibilitiesOS, kind => kind.SubPossibilitiesOS.Any(item => item.Name.BestAnalysisAlternative.Text == "A Dictionary"));
        Assert.Single(GdrSourceReader.Citations(reader.Cache));
    }

    [Fact]
    public void ALinkByASectionNumberTwoGuideListsBothHoldIsRefusedAsAmbiguous()
    {
        var path = ProjectWith(cache =>
        {
            SeededGdrs.Seed(cache);
            SeededGdrs.SeedSecondGuideWithRows(cache);
            SeedSourcesList(cache, Earlier, "Held");
        });

        var refusal = GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-2", "Held"), TestActors.Person).Refusal;
        Assert.Equal(RefusalCodes.GdrAmbiguous, refusal!.Code);
    }

    [Fact]
    public void ASourcesListNamedByTheSendReceiveRepairIsReadAndWarnedAboutButOtherNamesAreNot()
    {
        var path = ProjectWith(cache =>
        {
            SeededGdrs.Seed(cache);
            SeedSourcesList(cache, Earlier, "First");
            SeedSourcesList(cache, Later, "Second", "Guide Sources1");
            SeedSourcesList(cache, Later, "Other", "Guide Sources 2");
            SeedSourcesList(cache, Later, "Book", "Guide Sourcesbook");
        });

        var listed = Staged(GuideSourceCommands.List(new GuideSourceListRequest(path)));
        Assert.Equal(["First", "Second"], listed.Items.Select(i => i.Title).Order());
        Assert.Contains("'Guide Sources1'", Assert.Single(listed.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void TiesInCreationTimeBreakByGuidOrdinalSoEveryCloneChoosesTheSameList()
    {
        var path = Project();
        using var cache = OpenBaselineCopy(path);
        SeedSourcesList(cache, Earlier, "One");
        SeedSourcesList(cache, Earlier, "Two");
        var lists = GdrSectionSupport.SourceLists(cache);
        Assert.True(string.CompareOrdinal(lists[0].Guid.ToString("D"), lists[1].Guid.ToString("D")) < 0);
        Assert.Same(lists[0], GdrSectionSupport.FindSourcesList(cache));
    }

    [Fact]
    public void TwoCloneProjectsThatCreateTheSourcesListGiveItDifferentGuids()
    {
        var guids = new Guid[2];
        for (var i = 0; i < guids.Length; i++)
        {
            var path = Project();
            Staged(GuideSourceCommands.Add(Grammar(path), TestActors.Person));
            Applied(path);
            using var reader = BaselineReadCache.Open(BaselineFile(path));
            guids[i] = Assert.Single(GdrSectionSupport.SourceLists(reader.Cache)).Guid;
        }
        Assert.NotEqual(guids[0], guids[1]);
    }

    [Fact]
    public void AListReadAfterAnApplyWithoutANewBaselineSaysTheBaselineIsOldAndNamesTheCaptureCommand()
    {
        var path = Project();
        Staged(GuideSourceCommands.Add(Grammar(path), TestActors.Person));
        Assert.DoesNotContain(GuideSourceCommands.StaleBaselineWarning, Staged(GuideSourceCommands.List(new GuideSourceListRequest(path))).Warnings);
        Applied(path, capture: false);

        var listed = Staged(GuideSourceCommands.List(new GuideSourceListRequest(path)));
        Assert.Empty(listed.Items);
        var warning = Assert.Single(listed.Warnings, text => text.Contains("older than"));
        Assert.Contains("baseline capture", warning);

        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
        var fresh = Staged(GuideSourceCommands.List(new GuideSourceListRequest(path)));
        Assert.Single(fresh.Items);
        Assert.DoesNotContain(fresh.Warnings, text => text.Contains("older than"));
    }

    private LcmCache OpenBaselineCopy(string path)
    {
        var copy = Path.Combine(Path.GetDirectoryName(path)!, "scratch-" + Guid.NewGuid().ToString("N") + ".fwdata");
        File.Copy(BaselineFile(path), copy);
        return new FwDataProjectLoader().LoadScratchCopy(copy);
    }

    private static string BaselineFile(string path)
    {
        string? file = null;
        var read = ProjectStoreCommand.ReadExisting(path, CommandOutcome<string>.Success(""), (database, project) =>
        {
            file = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!.FwDataPath;
            return CommandOutcome<string>.Success(file);
        });
        Assert.True(read.Succeeded);
        return file!;
    }

    private static bool PendingChangesStaged(string path)
    {
        var exists = false;
        var read = ProjectStoreCommand.ReadExisting(path, CommandOutcome<string>.Success(""), (database, _) =>
        {
            exists = new ProposalRepository(database).DraftNameExists(PendingChanges.DraftName);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(read.Succeeded);
        return exists;
    }

    private static void Applied(string path, bool capture = true)
    {
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path)));
        try
        {
            var applied = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person), runnerLauncher: runner);
            Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
            Assert.True(applied.Value!.Applied, applied.Value.Summary);
        }
        finally
        {
            runner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        if (capture) Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
    }

    private static void AddGuideStyles(LcmCache cache)
    {
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var name in new[] { "Heading 3", "Bulleted List" })
            {
                if (cache.LangProject.StylesOC.Any(style => style.Name == name)) continue;
                var style = cache.ServiceLocator.GetInstance<IStStyleFactory>().Create();
                cache.LangProject.StylesOC.Add(style);
                style.Name = name;
                style.Type = StyleType.kstParagraph;
            }
        });
    }

    private string ProjectWith(Action<LcmCache> seed)
    {
        using var cache = pristine.NewScratch();
        AddGuideStyles(cache);
        seed(cache);
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
        return path;
    }

    private static string RootFor(string projectPath)
    {
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "source-root");
        Directory.CreateDirectory(root);
        return root;
    }
}
