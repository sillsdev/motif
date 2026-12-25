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
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Moving a Guide section with its subtree under another parent, keeping its number and id.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class GdrMoveCommandsTests(
    PristineProjectFixture pristine,
    GdrMoveCommandsTests.SharedGdrMoveFixture shared)
    : IClassFixture<GdrMoveCommandsTests.SharedGdrMoveFixture>
{
    public sealed class SharedGdrMoveFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-gdr-move-shared-");
        private readonly string _projectWorkDir;
        private readonly string _projectSnapshotDir;
        private string? _fwDataName;
        private bool _projectReady;

        public SharedGdrMoveFixture()
        {
            Directory.CreateDirectory(_root);
            _projectWorkDir = Path.Combine(_root, "project-work");
            _projectSnapshotDir = Path.Combine(_root, "project-snapshot");
        }

        // Seed: GDR-1 { GDR-1a }, GDR-2, title-3; then GDR-3 "A" and GDR-4 "B" are added and applied.
        internal string RestoreProject(PristineProjectFixture pristine)
        {
            if (!_projectReady)
            {
                try
                {
                    QuiesceAndDelete(_projectWorkDir);
                    string copiedPath;
                    using (var cache = pristine.NewScratch())
                    {
                        HeadingStyles(cache);
                        SeededGdrs.Seed(cache);
                        copiedPath = cache.ProjectId.Path;
                        new FwDataProjectLoader().SavePrivate(cache);
                    }
                    _fwDataName = Path.GetFileName(copiedPath);
                    CopyDirectory(Path.GetDirectoryName(copiedPath)!, _projectWorkDir);
                    var path = Path.Combine(_projectWorkDir, _fwDataName);
                    Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
                    Assert.True(GdrAddCommands.Add(new GdrAddRequest(path, "A"), TestActors.Person).Succeeded);
                    Assert.True(GdrAddCommands.Add(new GdrAddRequest(path, "B"), TestActors.Person).Succeeded);
                    Applied(path);
                    SnapshotDirectoryAtomic(_projectWorkDir, _projectSnapshotDir);
                    _projectReady = true;
                }
                catch
                {
                    QuiesceAndTryDelete(_projectWorkDir);
                    TryDeleteDirectory(_projectSnapshotDir);
                    throw;
                }
            }
            return RestoreDirectory(_projectSnapshotDir, _projectWorkDir, _fwDataName!);
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new SIL.Motif.Contract.Projects.ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string targetDir)
        {
            QuiesceAllDatabases(sourceDir);
            foreach (var storePath in EnumerateDatabases(sourceDir, includePlainMotifDb: false))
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

        private static string RestoreDirectory(string snapshotDir, string workDir, string fwDataName)
        {
            var workFwDataPath = Path.Combine(workDir, fwDataName);
            var dbPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { StorePathFor(workFwDataPath) };
            if (Directory.Exists(workDir))
            {
                foreach (var db in EnumerateDatabases(workDir, includePlainMotifDb: true))
                    dbPaths.Add(db);
                QuiesceAllDatabases(workDir);
                Directory.Delete(workDir, recursive: true);
            }
            foreach (var db in dbPaths)
                TryDeleteOrphanSidecars(db);
            CopyDirectory(snapshotDir, workDir);
            return workFwDataPath;
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        private static IEnumerable<string> EnumerateDatabases(string directory, bool includePlainMotifDb)
        {
            if (!Directory.Exists(directory)) yield break;
            foreach (var db in Directory.EnumerateFiles(directory, "*.motif.db", SearchOption.AllDirectories))
                yield return db;
            if (!includePlainMotifDb) yield break;
            foreach (var db in Directory.EnumerateFiles(directory, "motif.db", SearchOption.AllDirectories))
                yield return db;
        }

        private static void QuiesceAllDatabases(string directory)
        {
            try
            {
                foreach (var fwData in Directory.EnumerateFiles(directory, "*.fwdata", SearchOption.AllDirectories))
                    TryQuiesce(StorePathFor(fwData));
                foreach (var db in EnumerateDatabases(directory, includePlainMotifDb: true))
                    TryQuiesce(db);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void TryQuiesce(string storePath)
        {
            try { StoreFiles.Quiesce(storePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void TryDeleteOrphanSidecars(string storePath)
        {
            try { StoreFiles.DeleteOrphanSidecars(storePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void QuiesceAndDelete(string directory)
        {
            if (!Directory.Exists(directory)) return;
            var dbPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var fwData in Directory.EnumerateFiles(directory, "*.fwdata", SearchOption.AllDirectories))
                dbPaths.Add(StorePathFor(fwData));
            foreach (var db in EnumerateDatabases(directory, includePlainMotifDb: true))
                dbPaths.Add(db);
            QuiesceAllDatabases(directory);
            Directory.Delete(directory, recursive: true);
            foreach (var db in dbPaths)
                TryDeleteOrphanSidecars(db);
        }

        private static void QuiesceAndTryDelete(string directory)
        {
            if (!Directory.Exists(directory)) return;
            QuiesceAllDatabases(directory);
            TryDeleteDirectory(directory);
        }

        private static void TryDeleteDirectory(string path)
        {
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
            QuiesceAndTryDelete(_projectWorkDir);
            QuiesceAndTryDelete(_root);
        }
    }

    private string Project() => shared.RestoreProject(pristine);

    private static string[] Titles(string path) => GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records.Select(record => record.Title).ToArray();

    [Fact]
    public void MovingASectionWithItsSubtreeUnderANewParentKeepsNumbersAndIdsAndAppliesInPlace()
    {
        var path = Project();
        var before = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records;
        var moved = GdrMoveCommands.Move(new GdrMoveRequest(path, "GDR-1", Parent: "GDR-4"), TestActors.Person);

        Assert.True(moved.Succeeded, moved.Refusal?.Message);
        Assert.Equal("GDR-1", moved.Value!.Abbreviation);
        Assert.Equal(before.Single(r => r.Abbreviation == "GDR-4").Id, moved.Value.ParentId);
        Assert.Null(moved.Value.PreviousParentId);
        Assert.Equal(before.Select(r => r.ParentId), GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records.Select(r => r.ParentId));

        Applied(path);

        var after = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records;
        Assert.Equal(["title-2", "title-3", "A", "B", "title-1", "title-1a"], after.Select(r => r.Title));
        Assert.Equal(before.Single(r => r.Abbreviation == "GDR-1").Id, after.Single(r => r.Abbreviation == "GDR-1").Id);
        Assert.Equal(after.Single(r => r.Abbreviation == "GDR-4").Id, after.Single(r => r.Abbreviation == "GDR-1").ParentId);
        Assert.Equal(after.Single(r => r.Abbreviation == "GDR-1").Id, after.Single(r => r.Abbreviation == "GDR-1a").ParentId);
    }

    [Fact]
    public void AfterAndBeforePlaceTheSectionAmongItsNewSiblingsAndAMoveToTheTopLevelIsAllowed()
    {
        var path = Project();
        Assert.True(GdrMoveCommands.Move(new GdrMoveRequest(path, "GDR-4", After: "GDR-1"), TestActors.Person).Succeeded);
        Assert.True(GdrMoveCommands.Move(new GdrMoveRequest(path, "GDR-1a", Parent: "GDR-2", Draft: null), TestActors.Person).Succeeded);
        Applied(path);
        Assert.Equal(["title-1", "B", "title-2", "title-1a", "title-3", "A"], Titles(path));
    }

    [Fact]
    public void BeforePutsTheSectionFirstAmongSiblingsAndMovingToTopLevelWithNoParentWorks()
    {
        var path = Project();
        Assert.True(GdrMoveCommands.Move(new GdrMoveRequest(path, "GDR-3", Before: "GDR-1"), TestActors.Person).Succeeded);
        Assert.True(GdrMoveCommands.Move(new GdrMoveRequest(path, "GDR-1a"), TestActors.Person).Succeeded);
        Applied(path);
        Assert.Equal(["A", "title-1", "title-2", "title-3", "B", "title-1a"], Titles(path));
        Assert.Null(GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records.Single(r => r.Abbreviation == "GDR-1a").ParentId);
    }

    [Fact]
    public void RefusedMovesStageNothingAndAStagedMoveShowsInTheDraftAndRefusesASecondOne()
    {
        var path = Project();
        void Refused(string code, GdrMoveRequest request)
        {
            var refusal = GdrMoveCommands.Move(request, TestActors.Person).Refusal;
            Assert.True(refusal?.Code == code, $"{request}: expected {code}, got {refusal?.Code ?? "success"}");
            Assert.NotNull(RefusalCatalog.Specs[code].Next);
        }

        Refused(RefusalCodes.GdrNotFound, new GdrMoveRequest(path, "GDR-99", Parent: "GDR-1"));
        Refused(RefusalCodes.GdrNotFound, new GdrMoveRequest(path, "GDR-1", Parent: "GDR-99"));
        Refused(RefusalCodes.GdrNotFound, new GdrMoveRequest(path, "GDR-3", After: "GDR-99"));
        Refused(RefusalCodes.GdrMoveCycle, new GdrMoveRequest(path, "GDR-1", Parent: "GDR-1"));
        Refused(RefusalCodes.GdrMoveCycle, new GdrMoveRequest(path, "GDR-1", Parent: "GDR-1a"));
        Refused(RefusalCodes.GdrMovePosition, new GdrMoveRequest(path, "GDR-3", After: "GDR-1", Before: "GDR-2"));
        Refused(RefusalCodes.GdrMovePosition, new GdrMoveRequest(path, "GDR-3", Parent: "GDR-2", After: "GDR-1"));
        Refused(RefusalCodes.GdrMovePosition, new GdrMoveRequest(path, "GDR-3", After: "GDR-3"));
        Assert.Equal(["title-1", "title-1a", "title-2", "title-3", "A", "B"], Titles(path));
        var pending = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1", AsOf: SIL.Motif.Commands.PendingChanges.DraftName));
        Assert.True(pending.Succeeded is false || pending.Value!.Record.ParentId is null);

        var parent = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records.Single(r => r.Abbreviation == "GDR-4").Id;
        Assert.True(GdrMoveCommands.Move(new GdrMoveRequest(path, "GDR-1", Parent: "GDR-4"), TestActors.Person).Succeeded);
        Assert.Equal(parent, GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1", AsOf: SIL.Motif.Commands.PendingChanges.DraftName)).Value!.Record.ParentId);
        Assert.Null(GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Value!.Record.ParentId);
        Refused(RefusalCodes.GdrMoveStale, new GdrMoveRequest(path, "GDR-1", Parent: "GDR-3"));
        Assert.Equal(RefusalCodes.DraftNotFound, GdrMoveCommands.Move(new GdrMoveRequest(path, "GDR-2", Parent: "GDR-3", Draft: "nope"), TestActors.Person).Refusal!.Code);
    }

    [Fact]
    public void EditThenMoveOfTheSameSectionBothApplyAndTheBodyIsKept()
    {
        var path = Project();
        Assert.True(GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", "### How it works\n\nedited"), TestActors.Person).Succeeded);
        Assert.True(GdrMoveCommands.Move(new GdrMoveRequest(path, "GDR-2", Parent: "GDR-3"), TestActors.Person).Succeeded);
        Applied(path);
        var records = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records;
        Assert.Equal(records.Single(r => r.Abbreviation == "GDR-3").Id, records.Single(r => r.Abbreviation == "GDR-2").ParentId);
        Assert.Contains("edited", new GdrMarkdownView(GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-2")).Value!, "p").Text);
    }

    [Fact]
    public void MovingAnAncestorAfterAMoveAppliesAndMovingItUnderItsNewDescendantIsACycle()
    {
        var path = Project();
        Assert.True(GdrMoveCommands.Move(new GdrMoveRequest(path, "GDR-1a", Parent: "GDR-2"), TestActors.Person).Succeeded);
        Assert.Equal(RefusalCodes.GdrMoveCycle, GdrMoveCommands.Move(new GdrMoveRequest(path, "GDR-2", Parent: "GDR-1a"), TestActors.Person).Refusal!.Code);
        Assert.True(GdrMoveCommands.Move(new GdrMoveRequest(path, "GDR-2", Parent: "GDR-4"), TestActors.Person).Succeeded);
        Applied(path);
        var records = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records;
        Assert.Equal(records.Single(r => r.Abbreviation == "GDR-2").Id, records.Single(r => r.Abbreviation == "GDR-1a").ParentId);
        Assert.Equal(records.Single(r => r.Abbreviation == "GDR-4").Id, records.Single(r => r.Abbreviation == "GDR-2").ParentId);
    }

    [Fact]
    public void AMoveWhoseRecordedParentIsNoLongerTheSectionsParentIsRefusedAtApplyAsStale()
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        var child = cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().AllInstances().Single(p => p.Abbreviation.AnalysisDefaultWritingSystem.Text == "GDR-1a");
        var operation = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), SIL.Motif.Runner.Operations.GdrSectionOperationKinds.Move,
            target: SIL.Motif.Contract.Ids.CanonicalId.FromGuid(child.Guid),
            after: System.Text.Json.JsonSerializer.SerializeToElement(new { from = SIL.Motif.Contract.Ids.CanonicalId.Mint().Value }));
        var thrown = Assert.ThrowsAny<SIL.Motif.Runner.Execution.ProposalRefusalException>(() =>
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                SIL.Motif.Runner.Operations.OperationHandlerRegistry.Resolve(operation.Kind, "test")
                    .ApplyAndCaptureEffect(cache, operation, new List<SIL.Motif.Contract.Ids.CanonicalId>())));
        Assert.Equal(RefusalCodes.GdrMoveStale, thrown.Code);
    }

    private static CommandOutcome<ApplyPendingResult> TryApply(string path)
    {
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path)));
        try
        {
            return PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
                dryRunTimeout: TimeSpan.FromMinutes(2), runnerLauncher: runner);
        }
        finally
        {
            runner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void Applied(string path)
    {
        var applied = TryApply(path);
        Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
        Assert.True(applied.Value!.Applied, applied.Value.Summary);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
    }

    private static void HeadingStyles(LcmCache cache) => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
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

    private static string RootFor(string projectPath)
    {
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "gdr-move-root");
        Directory.CreateDirectory(root);
        return root;
    }
}
