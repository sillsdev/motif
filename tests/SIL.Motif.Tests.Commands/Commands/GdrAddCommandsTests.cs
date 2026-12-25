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
using SIL.Motif.Contract.Ids;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Grammar Guide authoring of new sections: staged in a Draft, applied, and read back.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class GdrAddCommandsTests(
    PristineProjectFixture pristine,
    GdrAddCommandsTests.SharedGdrAddFixture shared)
    : IClassFixture<GdrAddCommandsTests.SharedGdrAddFixture>
{
    public sealed class SharedGdrAddFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-gdr-add-shared-");
        private readonly string _withoutListTemplateDir;
        private readonly string _withoutListAWorkDir;
        private readonly string _withoutListASnapshotDir;
        private readonly string _withoutListBWorkDir;
        private readonly string _withoutListBSnapshotDir;
        private readonly string _withGdrsTemplateDir;
        private readonly string _withGdrsWorkDir;
        private readonly string _withGdrsSnapshotDir;
        private readonly string _afterAddSnapshotDir;
        private readonly string _afterDeleteSnapshotDir;
        private readonly string _twoGuidesWorkDir;
        private readonly string _twoGuidesSnapshotDir;

        private bool _hasWithoutListTemplate;
        private bool _hasWithoutListA;
        private bool _hasWithoutListB;
        private bool _hasWithGdrsTemplate;
        private string? _vernacularTag;
        private bool _hasWithGdrs;
        private bool _hasAfterAdd;
        private bool _hasAfterDelete;
        private bool _hasTwoGuides;

        public SharedGdrAddFixture()
        {
            Directory.CreateDirectory(_root);
            _withoutListTemplateDir = Path.Combine(_root, "without-list-template");
            _withoutListAWorkDir = Path.Combine(_root, "without-list-a-work");
            _withoutListASnapshotDir = Path.Combine(_root, "without-list-a-snapshot");
            _withoutListBWorkDir = Path.Combine(_root, "without-list-b-work");
            _withoutListBSnapshotDir = Path.Combine(_root, "without-list-b-snapshot");
            _withGdrsTemplateDir = Path.Combine(_root, "with-gdrs-template");
            _withGdrsWorkDir = Path.Combine(_root, "with-gdrs-work");
            _withGdrsSnapshotDir = Path.Combine(_root, "with-gdrs-snapshot");
            _afterAddSnapshotDir = Path.Combine(_root, "with-gdrs-after-add-snapshot");
            _afterDeleteSnapshotDir = Path.Combine(_root, "with-gdrs-after-delete-snapshot");
            _twoGuidesWorkDir = Path.Combine(_root, "two-guides-work");
            _twoGuidesSnapshotDir = Path.Combine(_root, "two-guides-snapshot");
        }

        internal string RestoreWithoutList(PristineProjectFixture pristine) =>
            RestoreWithoutListAt(pristine, _withoutListAWorkDir, _withoutListASnapshotDir, ref _hasWithoutListA);

        internal string RestoreWithoutListB(PristineProjectFixture pristine) =>
            RestoreWithoutListAt(pristine, _withoutListBWorkDir, _withoutListBSnapshotDir, ref _hasWithoutListB);

        internal string RestoreWithGdrs(PristineProjectFixture pristine, out string vernacularTag)
        {
            EnsureWithGdrsTemplate(pristine);
            if (!_hasWithGdrs)
            {
                var path = SeedFromTemplate(_withGdrsTemplateDir, _withGdrsWorkDir);
                Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
                SnapshotDirectoryAtomic(_withGdrsWorkDir, path, _withGdrsSnapshotDir);
                _hasWithGdrs = true;
            }
            vernacularTag = _vernacularTag!;
            return RestoreDirectory(_withGdrsSnapshotDir, _withGdrsWorkDir);
        }

        internal string RestoreWithGdrsAfterAddApplied(PristineProjectFixture pristine)
        {
            if (!_hasAfterAdd)
            {
                var path = RestoreWithGdrs(pristine, out _);
                var first = GdrAddCommands.Add(new GdrAddRequest(path, "added"), TestActors.Person);
                Assert.True(first.Succeeded, first.Refusal?.Message);
                Assert.Equal("GDR-3", first.Value!.Abbreviation);
                Applied(path);
                SnapshotDirectoryAtomic(_withGdrsWorkDir, path, _afterAddSnapshotDir);
                _hasAfterAdd = true;
            }
            return RestoreDirectory(_afterAddSnapshotDir, _withGdrsWorkDir);
        }

        internal string RestoreWithGdrsAfterDelete(PristineProjectFixture pristine)
        {
            if (!_hasAfterDelete)
            {
                var path = RestoreWithGdrsAfterAddApplied(pristine);
                DeleteGdr3(path, clearDescription: false);
                Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
                SnapshotDirectoryAtomic(_withGdrsWorkDir, path, _afterDeleteSnapshotDir);
                _hasAfterDelete = true;
            }
            return RestoreDirectory(_afterDeleteSnapshotDir, _withGdrsWorkDir);
        }

        internal string RestoreWithTwoGuides(PristineProjectFixture pristine)
        {
            if (!_hasTwoGuides)
            {
                EnsureWithGdrsTemplate(pristine);
                var path = SeedFromTemplate(_withGdrsTemplateDir, _twoGuidesWorkDir);
                using (var cache = new FwDataProjectLoader().LoadPrivateCache(path))
                {
                    SeededGdrs.SeedSecondGuideWithRows(cache);
                    new FwDataProjectLoader().SavePrivate(cache);
                }
                Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
                SnapshotDirectoryAtomic(_twoGuidesWorkDir, path, _twoGuidesSnapshotDir);
                _hasTwoGuides = true;
            }
            return RestoreDirectory(_twoGuidesSnapshotDir, _twoGuidesWorkDir);
        }

        internal string CopyWithGdrsSeeded(PristineProjectFixture pristine, Action<LcmCache> alsoSeed)
        {
            EnsureWithGdrsTemplate(pristine);
            var workDir = Path.Combine(_root, "custom-" + Guid.NewGuid().ToString("N"));
            var path = SeedFromTemplate(_withGdrsTemplateDir, workDir);
            using (var cache = new FwDataProjectLoader().LoadPrivateCache(path))
            {
                alsoSeed(cache);
                new FwDataProjectLoader().SavePrivate(cache);
            }
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
            return path;
        }

        private string RestoreWithoutListAt(
            PristineProjectFixture pristine, string workDir, string snapshotDir, ref bool built)
        {
            if (!built)
            {
                EnsureWithoutListTemplate(pristine);
                var path = SeedFromTemplate(_withoutListTemplateDir, workDir);
                Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
                SnapshotDirectoryAtomic(workDir, path, snapshotDir);
                built = true;
            }
            return RestoreDirectory(snapshotDir, workDir);
        }

        private void EnsureWithoutListTemplate(PristineProjectFixture pristine)
        {
            if (_hasWithoutListTemplate) return;
            string sourceDir;
            using (var cache = pristine.NewScratch())
            {
                HeadingStyles(cache);
                sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
                new FwDataProjectLoader().SavePrivate(cache);
            }
            SnapshotDirectoryAtomic(sourceDir, Path.Combine(sourceDir, FwDataName(sourceDir)), _withoutListTemplateDir);
            _hasWithoutListTemplate = true;
        }

        private void EnsureWithGdrsTemplate(PristineProjectFixture pristine)
        {
            if (_hasWithGdrsTemplate) return;
            string sourceDir;
            string vernacular;
            using (var cache = pristine.NewScratch())
            {
                HeadingStyles(cache);
                SeededGdrs.Seed(cache);
                vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
                sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
                new FwDataProjectLoader().SavePrivate(cache);
            }
            SnapshotDirectoryAtomic(sourceDir, Path.Combine(sourceDir, FwDataName(sourceDir)), _withGdrsTemplateDir);
            _vernacularTag = vernacular;
            _hasWithGdrsTemplate = true;
        }

        private static string SeedFromTemplate(string templateDir, string workDir)
        {
            var fwDataName = FwDataName(templateDir);
            var workFwDataPath = Path.Combine(workDir, fwDataName);
            var workStorePath = StorePathFor(workFwDataPath);
            StoreFiles.Quiesce(workStorePath);
            if (Directory.Exists(workDir))
            {
                StoreFiles.DeleteOrphanSidecars(workStorePath);
                Directory.Delete(workDir, recursive: true);
            }
            try
            {
                CopyDirectory(templateDir, workDir);
                StoreFiles.DeleteOrphanSidecars(workStorePath);
                return workFwDataPath;
            }
            catch
            {
                if (Directory.Exists(workDir))
                    try { Directory.Delete(workDir, recursive: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }

        private static string FwDataName(string directory) =>
            Path.GetFileName(Directory.GetFiles(directory, "*.fwdata").Single());

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new SIL.Motif.Contract.Projects.ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
            StoreFiles.Quiesce(storePath);
            if (File.Exists(storePath))
                MotifDatabase.CheckpointHeldExclusively(storePath);
            var stagingDir = targetDir + ".staging";
            if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                if (Directory.Exists(stagingDir))
                    try { Directory.Delete(stagingDir, recursive: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }

        private static string RestoreDirectory(string snapshotDir, string workDir) =>
            SeedFromTemplate(snapshotDir, workDir);

        private static void CopyDirectory(string sourceDir, string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(sourceDir, directory);
                Directory.CreateDirectory(Path.Combine(targetDir, relative));
            }
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var relative = Path.GetRelativePath(sourceDir, file);
                var destination = Path.Combine(targetDir, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        public void Dispose()
        {
            if (!Directory.Exists(_root)) return;
            foreach (var store in Directory.GetFiles(_root, "*.motif.db", SearchOption.AllDirectories))
                StoreFiles.Quiesce(store);
            try { Directory.Delete(_root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
    private const string TamilTitle = "வினைச்சொல் இணைப்பு";
    private const string TamilBody = "### How it works\n\nவினைச்சொல் வேர் + விகுதி.\n\n### Examples\n\nநடந்தான்";

    [Fact]
    public void AddOnAProjectWithNoListCreatesTheListAndGdr1AndAppliesWithATamilTitleAndBodyByteExact()
    {
        var path = ProjectWithoutList();
        Assert.Empty(GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records);

        var added = GdrAddCommands.Add(new GdrAddRequest(path, TamilTitle, Markdown: TamilBody, WritingSystem: "en"), TestActors.Person);

        Assert.True(added.Succeeded, added.Refusal?.Message);
        Assert.Equal("GDR-1", added.Value!.Abbreviation);
        Assert.True(added.Value.ListCreated);
        Assert.Equal(["discussion"], added.Value.Fields);
        Assert.Empty(GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records);

        Applied(path);

        var record = Assert.Single(GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records);
        Assert.Equal("GDR-1", record.Abbreviation);
        // LCModel stores NFD (FieldWorks convention); the text is canonically equal and byte-exact in NFD.
        Assert.Equal(TamilTitle.Normalize(System.Text.NormalizationForm.FormD), record.Title);
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1")).Value!;
        Assert.Equal(TamilBody.Normalize(System.Text.NormalizationForm.FormD), new GdrMarkdownView(shown, "p").Fields.Single(field => field.Name == "discussion").Body);
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(TamilTitle.Normalize(System.Text.NormalizationForm.FormD)), System.Text.Encoding.UTF8.GetBytes(shown.Record.Title));
        Assert.Equal(TamilTitle, shown.Record.Title.Normalize(System.Text.NormalizationForm.FormC));
    }

    [Fact]
    public void ThreeAddsIntoThePendingChangesApplyOnceAndNumberGdr1To3InOrder()
    {
        var path = ProjectWithoutList();
        foreach (var title in new[] { "one", "two", "three" })
        {
            var added = GdrAddCommands.Add(new GdrAddRequest(path, title), TestActors.Person);
            Assert.True(added.Succeeded, added.Refusal?.Message);
        }

        Applied(path);

        Assert.Equal([("GDR-1", "one"), ("GDR-2", "two"), ("GDR-3", "three")],
            GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records.Select(record => (record.Abbreviation, record.Title)));
    }

    [Fact]
    public void AddThenShowThenEditThenApplyOnASeededGuideKeepsPositionAndParent()
    {
        var path = ProjectWithGdrs();
        var part = GdrAddCommands.Add(new GdrAddRequest(path, "A new part"), TestActors.Person);
        Assert.True(part.Succeeded, part.Refusal?.Message);
        Assert.False(part.Value!.ListCreated);
        Assert.Equal("GDR-3", part.Value.Abbreviation);
        var child = GdrAddCommands.Add(new GdrAddRequest(path, "Child", Parent: "GDR-1", After: "GDR-1a", Markdown: "### How it works\n\nbody"), TestActors.Person);
        Assert.True(child.Succeeded, child.Refusal?.Message);
        var between = GdrAddCommands.Add(new GdrAddRequest(path, "Between", After: "GDR-1"), TestActors.Person);
        Assert.True(between.Succeeded, between.Refusal?.Message);
        Applied(path);

        var records = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records;
        Assert.Equal(["title-1", "title-1a", "Child", "Between", "title-2", "title-3", "A new part"], records.Select(record => record.Title));
        Assert.Equal(records.Single(record => record.Title == "title-1").Id, records.Single(record => record.Title == "Child").ParentId);
        Assert.Null(records.Single(record => record.Title == "Between").ParentId);
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, child.Value!.Abbreviation)).Value!;
        Assert.Equal("### How it works\n\nbody", new GdrMarkdownView(shown, "p").Fields.Single(field => field.Name == "discussion").Body);

        var edited = GdrEditCommands.Edit(new GdrEditRequest(path, child.Value.Abbreviation, "### How it works\n\nedited"), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        Applied(path);
        Assert.Contains("edited", new GdrMarkdownView(GdrQuery.ShowWhole(new GdrShowRequest(path, child.Value.Abbreviation)).Value!, "p").Text);
    }

    [Fact]
    public void ANumberIsNeverReusedAfterTheHighestItemIsDeleted() => Assert.Equal("GDR-4", AddDeleteThenAdd(_ => { }, clearDescription: false));

    [Fact]
    public void AClearedListDescriptionStillNeverReusesANumberWhileTheStoreHoldsTheMark() =>
        Assert.Equal("GDR-4", AddDeleteThenAdd(_ => { }, clearDescription: true));

    [Fact]
    public void TheListDescriptionMarkAloneKeepsANumberFromBeingReusedOnAFreshStore() =>
        Assert.Equal("GDR-4", AddDeleteThenAdd(path => _ = ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText, (database, _) =>
        {
            File.Delete(new GuideNumberMarkRepository(database).MarkPath);
            return CommandOutcome<string>.Success("cleared");
        }), clearDescription: false));

    [Fact]
    public void ANumberInAnOpenDraftIsNotTakenAgain()
    {
        var path = ProjectWithGdrs();
        var first = GdrAddCommands.Add(new GdrAddRequest(path, "one", Draft: null), TestActors.Person);
        var second = GdrAddCommands.Add(new GdrAddRequest(path, "two"), TestActors.Person);
        Assert.Equal(["GDR-3", "GDR-4"], [first.Value!.Abbreviation, second.Value!.Abbreviation]);
    }

    private static void DeleteGdr3(string path, bool clearDescription)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        var added = cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().AllInstances()
            .Single(item => item.Abbreviation.get_String(cache.DefaultAnalWs).Text == "GDR-3");
        var list = cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>().AllInstances()
            .Single(item => item.Name.get_String(cache.DefaultAnalWs).Text == "Grammar Guide");
        Assert.Contains("GDR-3", list.Description.get_String(cache.DefaultAnalWs).Text, StringComparison.Ordinal);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            added.Delete();
            if (clearDescription) list.Description.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("", cache.DefaultAnalWs));
        });
        new FwDataProjectLoader().SavePrivate(cache);
    }

    private string AddDeleteThenAdd(Action<string> beforeSecondAdd, bool clearDescription)
    {
        string path;
        if (clearDescription)
        {
            path = shared.RestoreWithGdrsAfterAddApplied(pristine);
            DeleteGdr3(path, clearDescription: true);
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
        }
        else
        {
            path = shared.RestoreWithGdrsAfterDelete(pristine);
        }
        Assert.DoesNotContain(GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records, record => record.Abbreviation == "GDR-3");
        beforeSecondAdd(path);

        var second = GdrAddCommands.Add(new GdrAddRequest(path, "after the delete"), TestActors.Person);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        return second.Value!.Abbreviation;
    }

    [Fact]
    public void TheNewGuideListHasThePropertiesFieldWorksGivesACustomList()
    {
        var path = ProjectWithoutList();
        Assert.True(GdrAddCommands.Add(new GdrAddRequest(path, "first"), TestActors.Person).Succeeded);
        Applied(path);

        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        var lists = cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>();
        var guide = lists.AllInstances().Single(list => list.Name.get_String(cache.DefaultAnalWs).Text == "Grammar Guide");
        ICmPossibilityList reference = null!;
        // The calls of xWorks CustomListDlg for a hierarchical, unsorted, analysis list.
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            reference = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().CreateUnowned("Reference", cache.DefaultAnalWs);
            reference.DisplayOption = (int)PossNameType.kpntName;
            reference.PreventDuplicates = false;
            reference.IsSorted = false;
            reference.WsSelector = WritingSystemServices.kwsAnals;
            reference.IsVernacular = false;
            reference.Depth = 127;
        });
        Assert.Equal(reference.ItemClsid, guide.ItemClsid);
        Assert.Equal(CmCustomItemTags.kClassId, guide.ItemClsid);
        Assert.Equal(reference.Depth, guide.Depth);
        Assert.Equal(127, guide.Depth);
        Assert.Equal(reference.IsSorted, guide.IsSorted);
        Assert.Equal(reference.DisplayOption, guide.DisplayOption);
        Assert.Equal(reference.WsSelector, guide.WsSelector);
        Assert.Equal(reference.IsVernacular, guide.IsVernacular);
        Assert.Equal(reference.PreventDuplicates, guide.PreventDuplicates);
        Assert.Equal(reference.Owner, guide.Owner);
        Assert.Null(guide.Owner);
    }

    [Fact]
    public void AnUnknownWritingSystemIsRefusedAVernacularOneIsAcceptedAndAfterAtTheTopLevelReportsNoParent()
    {
        var path = shared.RestoreWithGdrs(pristine, out var vernacular);
        Assert.NotEmpty(vernacular);
        Assert.Equal(RefusalCodes.GdrTitleInvalid, GdrAddCommands.Add(new GdrAddRequest(path, "x", WritingSystem: "zz-unknown"), TestActors.Person).Refusal!.Code);
        var vern = GdrAddCommands.Add(new GdrAddRequest(path, "x", WritingSystem: vernacular), TestActors.Person);
        Assert.True(vern.Succeeded, vern.Refusal?.Message);
        var after = GdrAddCommands.Add(new GdrAddRequest(path, "after one", After: "GDR-1"), TestActors.Person);
        Assert.True(after.Succeeded, after.Refusal?.Message);
        Assert.Null(after.Value!.ParentId);
    }

    [Fact]
    public void AMarkdownBodyThatCannotBeReadStagesNothingAndABlankTitleIsRefused()
    {
        var path = ProjectWithGdrs();
        var fenced = GdrAddCommands.Add(new GdrAddRequest(path, "x", Markdown: "```python\nprint(1)\n```"), TestActors.Person);
        Assert.False(fenced.Succeeded);
        Assert.Equal(RefusalCodes.GdrMarkdownInvalid, fenced.Refusal!.Code);
        Assert.Equal(RefusalCodes.GdrTitleInvalid, GdrAddCommands.Add(new GdrAddRequest(path, " "), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.GdrNotFound, GdrAddCommands.Add(new GdrAddRequest(path, "x", Parent: "GDR-99"), TestActors.Person).Refusal!.Code);
        var attempt = TryApply(path);
        Assert.False(attempt.Succeeded && attempt.Value!.Applied);
    }

    [Fact]
    public void AListStillNamedGrammarDesignRecordsIsRefused()
    {
        var old = ProjectWithGdrs(SeededGdrs.SeedOldListName);
        Assert.Equal(RefusalCodes.GdrListNotWritable, GdrAddCommands.Add(new GdrAddRequest(old, "x"), TestActors.Person).Refusal!.Code);
    }

    [Fact]
    public void WithTwoGuideListsANewSectionGoesToTheEarliestAndTakesTheNextNumberAcrossBoth()
    {
        var path = shared.RestoreWithTwoGuides(pristine);
        var added = GdrAddCommands.Add(new GdrAddRequest(path, "new"), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        Assert.Equal("GDR-10", added.Value!.Abbreviation);

        Applied(path);

        using var reader = BaselineReadCache.Open(BaselineFile(path));
        var lists = GdrSectionSupport.AllGuideLists(reader.Cache);
        Assert.Equal(2, lists.Length);
        Assert.Contains(lists[0].PossibilitiesOS, item => item.Guid == CanonicalId.Parse(added.Value.Id).ToGuid());
        Assert.DoesNotContain(lists[1].PossibilitiesOS, item => item.Guid == CanonicalId.Parse(added.Value.Id).ToGuid());
    }

    [Fact]
    public void AWriteByANumberTwoGuideListsBothHoldIsRefusedNamingBothSectionsAndAnIdStillWorks()
    {
        var path = shared.RestoreWithTwoGuides(pristine);
        var ids = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records.Where(record => record.Abbreviation == "GDR-2").Select(record => record.Id).ToArray();
        Assert.Equal(2, ids.Length);

        foreach (var refusal in new[]
        {
            GdrAddCommands.Add(new GdrAddRequest(path, "child", Parent: "GDR-2"), TestActors.Person).Refusal,
            GdrAddCommands.Add(new GdrAddRequest(path, "after", After: "GDR-2"), TestActors.Person).Refusal,
            GdrMoveCommands.Move(new GdrMoveRequest(path, "GDR-2", Parent: "GDR-1"), TestActors.Person).Refusal,
            GdrMoveCommands.Move(new GdrMoveRequest(path, "GDR-1a", Parent: "GDR-2"), TestActors.Person).Refusal,
        })
        {
            Assert.True(RefusalCodes.GdrAmbiguous == refusal!.Code, refusal.Code + ": " + refusal.Message);
            Assert.All(ids, id => Assert.Contains(id, refusal.Message, StringComparison.Ordinal));
        }
        Assert.True(GdrAddCommands.Add(new GdrAddRequest(path, "child", Parent: ids[0]), TestActors.Person).Succeeded);
    }

    [Fact]
    public void AnOldNamedListBesideACurrentOneDoesNotBlockWritesToTheCurrentOne()
    {
        var path = ProjectWithGdrs(SeededGdrs.SeedOldNamedList);

        var added = GdrAddCommands.Add(new GdrAddRequest(path, "x"), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
    }

    [Fact]
    public void TheSameSectionAddedInTwoFreshProjectsGetsDifferentGuids()
    {
        var ids = new[] { shared.RestoreWithoutList(pristine), shared.RestoreWithoutListB(pristine) }
            .Select(path => GdrAddCommands.Add(new GdrAddRequest(path, "Frame"), TestActors.Person).Value!.Id).ToArray();

        Assert.NotEqual(ids[0], ids[1]);
    }

    [Fact]
    public void TheGuideListOfTwoFreshProjectsGetsDifferentGuids()
    {
        var lists = new[] { shared.RestoreWithoutList(pristine), shared.RestoreWithoutListB(pristine) }.Select(path =>
        {
            GdrAddCommands.Add(new GdrAddRequest(path, "Frame"), TestActors.Person);
            Applied(path);
            using var reader = BaselineReadCache.Open(BaselineFile(path));
            return Assert.Single(GdrSectionSupport.AllGuideLists(reader.Cache)).Guid;
        }).ToArray();

        Assert.NotEqual(lists[0], lists[1]);
    }

    private static string BaselineFile(string projectPath) => ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText,
        (database, project) => CommandOutcome<string>.Success(
            new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!.FwDataPath)).Value!;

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

    private string ProjectWithoutList() => shared.RestoreWithoutList(pristine);

    private string ProjectWithGdrs() => shared.RestoreWithGdrs(pristine, out _);

    private string ProjectWithGdrs(Action<LcmCache> alsoSeed) => shared.CopyWithGdrsSeeded(pristine, alsoSeed);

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
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "gdr-add-root");
        Directory.CreateDirectory(root);
        return root;
    }
}
