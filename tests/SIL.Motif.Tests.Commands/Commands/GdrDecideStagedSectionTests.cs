using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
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
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Grammar Guide decisions and edits of a section added earlier in the same Draft (#772).</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class GdrDecideStagedSectionTests(
    PristineProjectFixture pristine,
    GdrDecideStagedSectionTests.SharedGdrFixture shared)
    : IClassFixture<GdrDecideStagedSectionTests.SharedGdrFixture>
{
    public sealed class SharedGdrFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-gdr-decide-shared-");
        private readonly List<string> _workDirs = [];
        private (string WorkDir, string SnapshotDir, string FwDataPath)? _headings;

        internal string RestoreHeadings(PristineProjectFixture pristine)
        {
            if (_headings is null)
            {
                var workDir = Path.Combine(_root, "headings-work");
                var snapshotDir = Path.Combine(_root, "headings-snapshot");
                _workDirs.Add(workDir);
                try
                {
                    var path = BuildProjectInWorkDir(pristine, workDir, HeadingStyles);
                    SnapshotDirectoryAtomic(workDir, path, snapshotDir);
                    _headings = (workDir, snapshotDir, path);
                }
                catch
                {
                    QuiesceAndTryDeleteWorkDir(workDir);
                    TryDeleteDirectory(snapshotDir);
                    throw;
                }
            }
            var template = _headings.Value;
            return RestoreDirectory(template.SnapshotDir, template.WorkDir);
        }

        internal string BuildHeadingsSeeded(PristineProjectFixture pristine)
        {
            var workDir = Path.Combine(_root, "headings-seeded-work");
            _workDirs.Add(workDir);
            try
            {
                return BuildProjectInWorkDir(pristine, workDir, HeadingStyles, SeededGdrs.Seed);
            }
            catch
            {
                QuiesceAndTryDeleteWorkDir(workDir);
                throw;
            }
        }

        private static string BuildProjectInWorkDir(PristineProjectFixture pristine, string workDir, params Action<LcmCache>[] seeds)
        {
            QuiesceAndTryDeleteWorkDir(workDir);
            string copiedPath;
            using (var cache = pristine.NewScratch())
            {
                foreach (var seed in seeds) seed(cache);
                copiedPath = cache.ProjectId.Path;
                new FwDataProjectLoader().SavePrivate(cache);
            }
            var copiedDir = Path.GetDirectoryName(copiedPath)!;
            CopyDirectory(copiedDir, workDir);
            var path = Path.Combine(workDir, Path.GetFileName(copiedPath));
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
            return path;
        }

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
            TryDeleteDirectory(stagingDir);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                TryDeleteDirectory(targetDir);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static string RestoreDirectory(string snapshotDir, string workDir)
        {
            var fwDataName = Path.GetFileName(Directory.GetFiles(snapshotDir, "*.fwdata").Single());
            var workFwDataPath = Path.Combine(workDir, fwDataName);
            var workStorePath = StorePathFor(workFwDataPath);
            TryQuiesce(workStorePath);
            if (Directory.Exists(workDir))
            {
                QuiesceAllDatabases(workDir);
                Directory.Delete(workDir, recursive: true);
            }
            TryDeleteOrphanSidecars(workStorePath);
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

        private static void QuiesceAllDatabases(string directory)
        {
            try
            {
                foreach (var fwData in Directory.EnumerateFiles(directory, "*.fwdata", SearchOption.AllDirectories))
                    TryQuiesce(StorePathFor(fwData));
                foreach (var db in Directory.EnumerateFiles(directory, "*.motif.db", SearchOption.AllDirectories))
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

        private static void QuiesceAndTryDeleteWorkDir(string workDir)
        {
            if (!Directory.Exists(workDir)) return;
            QuiesceAllDatabases(workDir);
            TryDeleteDirectory(workDir);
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
            foreach (var workDir in _workDirs)
                QuiesceAndTryDeleteWorkDir(workDir);
            QuiesceAndTryDeleteWorkDir(_root);
        }
    }

    private const string Body = "### How it works\n\nFirst paragraph.";

    [Fact]
    public void DecideAndEditResolveASectionAddedEarlierInTheSameNamedDraft()
    {
        var path = ProjectWith(HeadingStyles);
        NewDraft(path, "guide-r1");
        var added = GdrAddCommands.Add(new GdrAddRequest(path, "Stems", Markdown: Body, Draft: "guide-r1"), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);

        var decided = GdrEditCommands.Decide(new GdrDecideRequest(path, added.Value!.Abbreviation, "a", "b", "it fits", "guide-r1"), TestActors.Person);
        Assert.True(decided.Succeeded, decided.Refusal?.Message);
        Assert.Equal("guide-r1", decided.Value!.DraftName);
        Assert.Equal(added.Value.Abbreviation, decided.Value.Abbreviation);
        Assert.Equal(added.Value.Id, decided.Value.Id);

        // The canonical id names the same section, and an edit of the previewed text keeps the decision.
        var preview = AsOf(path, added.Value.Id, "guide-r1");
        Assert.Contains("I am choosing a", preview, StringComparison.Ordinal);
        var edited = GdrEditCommands.Edit(new GdrEditRequest(path, added.Value.Id,
            preview.Replace("First paragraph.", "Edited paragraph.", StringComparison.Ordinal), "guide-r1"), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        var final = AsOf(path, added.Value.Abbreviation, "guide-r1");
        Assert.Contains("Edited paragraph.", final, StringComparison.Ordinal);
        Assert.Contains("I am choosing a", final, StringComparison.Ordinal);
        Assert.DoesNotContain("First paragraph.", final, StringComparison.Ordinal);
        Assert.Empty(GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records);
    }

    [Fact]
    public void OneProposalWithAddDecideAndEditGivesTheSameGuideAsAddApplyCaptureDecideApply()
    {
        var oneShot = ProjectWith(HeadingStyles);
        var one = GdrAddCommands.Add(new GdrAddRequest(oneShot, "Stems", Markdown: Body), TestActors.Person);
        Assert.True(one.Succeeded, one.Refusal?.Message);
        Assert.True(GdrEditCommands.Decide(new GdrDecideRequest(oneShot, "GDR-1", "a", "b", "it fits"), TestActors.Person).Succeeded);
        var edit = GdrEditCommands.Edit(new GdrEditRequest(oneShot, "GDR-1",
            AsOf(oneShot, "GDR-1", PendingChanges.DraftName) + "\n\nLast paragraph."), TestActors.Person);
        Assert.True(edit.Succeeded, edit.Refusal?.Message);
        Applied(oneShot);
        var oneShotDiscussion = DiscussionOf(oneShot, "GDR-1");
        var oneShotRecord = GdrQuery.ShowWhole(new GdrShowRequest(oneShot, "GDR-1")).Value!.Record with { Id = "" };
        var oneShotMarkdown = Markdown(oneShot, "GDR-1");

        var twoStep = ProjectWith(HeadingStyles);
        Assert.True(GdrAddCommands.Add(new GdrAddRequest(twoStep, "Stems", Markdown: Body), TestActors.Person).Succeeded);
        Applied(twoStep);
        Assert.True(GdrEditCommands.Decide(new GdrDecideRequest(twoStep, "GDR-1", "a", "b", "it fits"), TestActors.Person).Succeeded);
        Applied(twoStep);
        var second = GdrEditCommands.Edit(new GdrEditRequest(twoStep, "GDR-1", DiscussionOf(twoStep, "GDR-1") + "\n\nLast paragraph."), TestActors.Person);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Applied(twoStep);

        // The record's guid differs between the two projects; its fields do not.
        Assert.Equal(DiscussionOf(twoStep, "GDR-1"), oneShotDiscussion);
        Assert.Equal(GdrQuery.ShowWhole(new GdrShowRequest(twoStep, "GDR-1")).Value!.Record with { Id = "" }, oneShotRecord);
        Assert.Contains("I am choosing a", oneShotMarkdown, StringComparison.Ordinal);
        Assert.Contains("Last paragraph.", oneShotMarkdown, StringComparison.Ordinal);
    }

    [Fact]
    public void ABatchDecidesStagedAndBaselineSectionsAndNamesThemTheSameOnADryRunAndForReal()
    {
        var path = ProjectWith(HeadingStyles, SeededGdrs.Seed);
        var added = GdrAddCommands.Add(new GdrAddRequest(path, "Fresh", Markdown: Body), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var rows = new GdrDecisionRow[]
        {
            new(1, "GDR-1", "a", "b", "baseline reason"),
            new(2, added.Value!.Abbreviation, "c", "d", "staged reason"),
            new(3, added.Value.Abbreviation, "e", "f", "second staged reason"),
        };

        var dry = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, rows, DryRun: true), TestActors.Person);
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.False(dry.Value!.Staged);
        Assert.Equal(["GDR-1", added.Value.Abbreviation, added.Value.Abbreviation], dry.Value.Rows.Select(row => row.Abbreviation));
        Assert.DoesNotContain("staged reason", AsOf(path, added.Value.Abbreviation, PendingChanges.DraftName), StringComparison.Ordinal);

        var real = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, rows), TestActors.Person);
        Assert.True(real.Succeeded, real.Refusal?.Message);
        Assert.True(real.Value!.Staged);
        Assert.Equal(dry.Value.Rows.Select(row => (row.Row, row.Abbreviation)), real.Value.Rows.Select(row => (row.Row, row.Abbreviation)));
        var staged = AsOf(path, added.Value.Abbreviation, PendingChanges.DraftName);
        Assert.Contains("I am choosing c", staged, StringComparison.Ordinal);
        Assert.Contains("I am choosing e", staged, StringComparison.Ordinal);
        Assert.Contains("baseline reason", AsOf(path, "GDR-1", PendingChanges.DraftName), StringComparison.Ordinal);
        Applied(path);
        Assert.Contains("second staged reason", Markdown(path, added.Value.Abbreviation), StringComparison.Ordinal);
    }

    [Fact]
    public void ASectionAddedInAnotherDraftIsStillRefusedAndStagesNothing()
    {
        var path = ProjectWith(HeadingStyles);
        NewDraft(path, "guide-r1");
        NewDraft(path, "guide-r2");
        var added = GdrAddCommands.Add(new GdrAddRequest(path, "Stems", Markdown: Body, Draft: "guide-r1"), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);

        foreach (var draft in new string?[] { "guide-r2", null })
        {
            var decide = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-1", "a", "b", "c", draft), TestActors.Person);
            Assert.Equal(RefusalCodes.GdrNotFound, decide.Refusal!.Code);
            Assert.Contains("guide add", decide.Refusal.Message, StringComparison.Ordinal);
            var edit = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", "text", draft), TestActors.Person);
            Assert.Equal(RefusalCodes.GdrNotFound, edit.Refusal!.Code);
            var batch = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, [new(1, "GDR-1", "a", "b", "c")], draft), TestActors.Person);
            Assert.Equal(RefusalCodes.GdrNotFound, batch.Refusal!.Code);
            Assert.Equal("1", batch.Refusal.Facts["row"]);
        }
        Assert.DoesNotContain("I am choosing", AsOf(path, "GDR-1", "guide-r1"), StringComparison.Ordinal);
    }

    [Fact]
    public void ADecisionBeforeItsSectionIsAddedIsRefusedNamingTheLineAndWorksOnceTheSectionIsAdded()
    {
        var path = ProjectWith(HeadingStyles);
        var rows = new GdrDecisionRow[] { new(1, "GDR-1", "a", "b", "c") };

        var early = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, rows), TestActors.Person);
        Assert.Equal(RefusalCodes.GdrNotFound, early.Refusal!.Code);
        Assert.StartsWith("Line 1:", early.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was staged", early.Refusal.Message, StringComparison.Ordinal);

        Assert.True(GdrAddCommands.Add(new GdrAddRequest(path, "Stems", Markdown: Body), TestActors.Person).Succeeded);
        var late = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, rows), TestActors.Person);
        Assert.True(late.Succeeded, late.Refusal?.Message);
    }

    [Fact]
    public void ARemovedAddLeavesTheDecisionWithNoSectionAndItsOwnDecisionsWereRemovedWithIt()
    {
        var path = ProjectWith(HeadingStyles);
        var added = GdrAddCommands.Add(new GdrAddRequest(path, "Stems", Markdown: Body), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        Assert.True(GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-1", "a", "b", "c"), TestActors.Person).Succeeded);
        var create = GdrQuery.ShowWithOperations(new GdrShowRequest(path, "GDR-1", AsOf: PendingChanges.DraftName))
            .Value!.Operations.Single(operation => operation.Kind == SIL.Motif.Runner.Operations.GdrSectionOperationKinds.Create);

        // The decision depends on the add, so removing the add alone is refused and nothing changes.
        var refused = ProposalCommands.RemoveOperations(new RemoveOperationsRequest(path, MotifProductVersion.CurrentText,
            PendingChanges.DraftName, [create.OperationId.Value], Force: false), TestActors.Person);
        Assert.False(refused.Succeeded);
        Assert.Contains("I am choosing a", AsOf(path, "GDR-1", PendingChanges.DraftName), StringComparison.Ordinal);

        // Forced, it removes the dependent edits with it, so no decision is left for a missing or other section.
        var removed = ProposalCommands.RemoveOperations(new RemoveOperationsRequest(path, MotifProductVersion.CurrentText,
            PendingChanges.DraftName, [create.OperationId.Value], Force: true), TestActors.Person);
        Assert.True(removed.Succeeded, removed.Refusal?.Message);
        Assert.NotEmpty(removed.Value!.ForcedDependents);

        var decide = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-1", "a", "b", "c"), TestActors.Person);
        Assert.Equal(RefusalCodes.GdrNotFound, decide.Refusal!.Code);
        Assert.Equal(RefusalCodes.GdrNotFound, GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", "text"), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.GdrNotFound, GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1", AsOf: PendingChanges.DraftName)).Refusal!.Code);
    }

    [Fact]
    public void AnAgentCannotRemoveAPersonsPendingGuideEdit()
    {
        var path = ProjectWith(HeadingStyles);
        Assert.True(GdrAddCommands.Add(new GdrAddRequest(path, "Stems", Markdown: Body), TestActors.Person).Succeeded);
        var ids = PendingOperationIds(path, "GDR-1");

        var refused = Remove(path, ids, force: false, TestActors.Agent);

        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal!.Code);
        Assert.Contains("Ask the person", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(ids, PendingOperationIds(path, "GDR-1"));
        Assert.True(Remove(path, ids, force: false, TestActors.Person).Succeeded);
    }

    [Fact]
    public void AnAgentRemovesItsOwnAddButNotOnceAPersonsDecisionWaitsOnIt()
    {
        var path = ProjectWith(HeadingStyles);
        Assert.True(GdrAddCommands.Add(new GdrAddRequest(path, "Stems", Markdown: Body), TestActors.Agent).Succeeded);
        var create = PendingOperationIds(path, "GDR-1");
        Assert.True(Remove(path, create, force: false, TestActors.Agent).Succeeded);

        var added = GdrAddCommands.Add(new GdrAddRequest(path, "Stems", Markdown: Body), TestActors.Agent);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var number = added.Value!.Abbreviation;
        Assert.True(GdrEditCommands.Decide(new GdrDecideRequest(path, number, "a", "b", "c"), TestActors.Person).Succeeded);
        create = GdrQuery.ShowWithOperations(new GdrShowRequest(path, number, AsOf: PendingChanges.DraftName))
            .Value!.Operations.Where(operation => operation.Kind == SIL.Motif.Runner.Operations.GdrSectionOperationKinds.Create)
            .Select(operation => operation.OperationId.Value).ToArray();

        var alone = Remove(path, create, force: false, TestActors.Agent);
        Assert.Equal("operation.invalid-dependency", alone.Refusal!.Code);
        Assert.DoesNotContain("--force", alone.Refusal.Message, StringComparison.Ordinal);
        var forced = Remove(path, create, force: true, TestActors.Agent);
        Assert.Equal(RefusalCodes.AgentHumanOnly, forced.Refusal!.Code);
    }

    [Fact]
    public void AnAgentCannotRewriteAPersonsPendingEdit()
    {
        var path = ProjectWith(HeadingStyles);
        Assert.True(GdrAddCommands.Add(new GdrAddRequest(path, "Stems", Markdown: Body), TestActors.Person).Succeeded);
        var person = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1",
            AsOf(path, "GDR-1", PendingChanges.DraftName) + "\n\nA person's paragraph."), TestActors.Person);
        Assert.True(person.Succeeded, person.Refusal?.Message);
        var ids = PendingOperationIds(path, "GDR-1");

        var rewrite = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1",
            AsOf(path, "GDR-1", PendingChanges.DraftName) + "\n\nAn agent's."), TestActors.Agent);

        Assert.Equal(RefusalCodes.AgentHumanOnly, rewrite.Refusal?.Code);
        Assert.Equal(ids, PendingOperationIds(path, "GDR-1"));
    }

    private static string[] PendingOperationIds(string path, string section) =>
        GdrQuery.ShowWithOperations(new GdrShowRequest(path, section, AsOf: PendingChanges.DraftName))
            .Value!.Operations.Select(operation => operation.OperationId.Value).ToArray();

    private static CommandOutcome<OperationsRemovedResponse> Remove(string path, string[] ids, bool force, Actor actor) =>
        ProposalCommands.RemoveOperations(new RemoveOperationsRequest(path, MotifProductVersion.CurrentText,
            PendingChanges.DraftName, ids, force), actor);

    [Fact]
    public void TwoAddsWithTheSameTitleGetOwnNumbersAndEachTakesItsOwnDecisions()
    {
        var path = ProjectWith(HeadingStyles);
        var first = GdrAddCommands.Add(new GdrAddRequest(path, "Same title", Markdown: Body), TestActors.Person);
        var second = GdrAddCommands.Add(new GdrAddRequest(path, "Same title", Markdown: Body), TestActors.Person);
        Assert.True(first.Succeeded && second.Succeeded, first.Refusal?.Message + second.Refusal?.Message);
        Assert.NotEqual(first.Value!.Abbreviation, second.Value!.Abbreviation);

        Assert.True(GdrEditCommands.Decide(new GdrDecideRequest(path, second.Value.Abbreviation, "x", "y", "second only"), TestActors.Person).Succeeded);

        Assert.DoesNotContain("second only", AsOf(path, first.Value.Abbreviation, PendingChanges.DraftName), StringComparison.Ordinal);
        Assert.Contains("second only", AsOf(path, second.Value.Abbreviation, PendingChanges.DraftName), StringComparison.Ordinal);
        Assert.Contains("second only", AsOf(path, second.Value.Id, PendingChanges.DraftName), StringComparison.Ordinal);
    }

    private static void NewDraft(string path, string name) =>
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, MotifProductVersion.CurrentText, name, null), TestActors.Person).Succeeded);

    private static string Markdown(string path, string id)
    {
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, id));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        return new GdrMarkdownView(shown.Value!, Path.GetFileNameWithoutExtension(path)).Text;
    }

    private static string DiscussionOf(string path, string id) =>
        new GdrMarkdownView(GdrQuery.ShowWhole(new GdrShowRequest(path, id)).Value!, Path.GetFileNameWithoutExtension(path))
            .Fields.Single(field => field.Name == "discussion").Body;

    private static string AsOf(string path, string id, string draft)
    {
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, id, AsOf: draft));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        return new GdrMarkdownView(shown.Value!, Path.GetFileNameWithoutExtension(path)).Fields.Single(field => field.Name == "discussion").Body;
    }

    private static void Applied(string path)
    {
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path)));
        try
        {
            var applied = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
                runnerLauncher: runner);
            Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
            Assert.True(applied.Value!.Applied, applied.Value.Summary);
        }
        finally
        {
            runner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
    }

    private string ProjectWith(params Action<LcmCache>[] seeds)
    {
        if (seeds.Length == 1 && seeds[0] == HeadingStyles)
            return shared.RestoreHeadings(pristine);
        if (seeds.Length == 2 && seeds[0] == HeadingStyles && seeds[1] == SeededGdrs.Seed)
            return shared.BuildHeadingsSeeded(pristine);
        throw new InvalidOperationException($"Unexpected seed list ({seeds.Length}).");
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
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "gdr-decide-staged-root");
        Directory.CreateDirectory(root);
        return root;
    }
}
