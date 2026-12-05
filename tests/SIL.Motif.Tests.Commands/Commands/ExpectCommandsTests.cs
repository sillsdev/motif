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
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using SIL.TextEditing;
using SIL.TextEditing.LCModel;
using SIL.TextEditing.Markdown;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Expected-ambiguity evidence: sub-items under a Guide section, written as Proposal operations and read back from FieldWorks.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ExpectCommandsTests(PristineProjectFixture pristine)
{
    // Seed: GDR-1 { GDR-1a }, GDR-2 (with a link to a Guide Sources item), title-3 (no typed source).
    private string Project()
    {
        var path = ProjectWith(cache =>
        {
            SeededGdrs.Seed(cache);
            LinkSource(cache, "GDR-2");
        });
        return path;
    }

    private static ExpectStageRequest Stage(string path, string[] forms, params string[] guides) => new(path, forms, guides);

    private static IReadOnlyList<GdrEvidenceBatch> Batches(string path)
    {
        var baseline = ProjectDatabaseCatalog.DatabasePathFor(new ProjectLocator(path, Path.GetFileNameWithoutExtension(path)));
        Assert.True(File.Exists(baseline));
        var current = BaselineQuery(path);
        using var reader = BaselineReadCache.Open(current);
        return GdrEvidenceReader.Scan(reader.Cache);
    }

    private static string BaselineQuery(string path)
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

    [Fact]
    public void StagingWritesAnEvidenceSubItemUnderTheCitedSectionAndItSurvivesAStoreRebuild()
    {
        var path = Project();
        var staged = ExpectCommands.Stage(Stage(path, ["kitabu", "vitabu"], "GDR-2"));

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(2, staged.Value!.Staged);
        Assert.Single(staged.Value.Batches);
        Assert.Empty(Batches(path));
        Applied(path);

        var batch = Assert.Single(Batches(path));
        var records = GdrQuery.List(new GdrListRequest(path)).Value!.Records;
        Assert.Equal(records.Single(r => r.Abbreviation == "GDR-2").Id, CanonicalIdOf(batch.Section));
        Assert.Equal(["kitabu", "vitabu"], batch.Block!.Rows.Select(r => r.Key).Order());
        Assert.Equal(CallerIdentity.Creator, batch.Block.By);
        Assert.Equal(GuideEvidenceBlock.PersonClass, batch.Block.Class);

        var listed = ExpectCommands.List(new ExpectListRequest(path));
        Assert.Equal(2, listed.Value!.Total);

        var store = ProjectDatabaseCatalog.DatabasePathFor(new ProjectLocator(path, Path.GetFileNameWithoutExtension(path)));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(store)!, Path.GetFileName(store) + "*")) File.Delete(file);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);

        var rebuilt = ExpectCommands.List(new ExpectListRequest(path));
        Assert.Equal(["kitabu", "vitabu"], rebuilt.Value!.Items.Select(r => r.Key).Order());
        Assert.Equal("GDR-2", rebuilt.Value.Items[0].Guides.Single().Abbreviation);
    }

    [Fact]
    public void AMissingOrDeadGuideRefIsRefusedAndStagesNothing()
    {
        var path = Project();
        var none = ExpectCommands.Stage(new ExpectStageRequest(path, ["kitabu"], []));
        Assert.Equal(RefusalCodes.EvidenceGuideMissing, none.Refusal!.Code);
        var dead = ExpectCommands.Stage(Stage(path, ["kitabu"], "GDR-99"));
        Assert.Equal(RefusalCodes.EvidenceGuideUnresolved, dead.Refusal!.Code);
        Assert.NotNull(RefusalCatalog.Specs[dead.Refusal.Code].Next);
        Assert.Equal(RefusalCodes.EvidenceGuideUnresolved,
            ExpectCommands.Stage(Stage(path, ["kitabu"], "GDR-2", "GDR-99")).Refusal!.Code);
        Assert.False(PendingChangesStaged(path));
    }

    [Fact]
    public void ASectionWithNoTypedSourceIsRefused()
    {
        var path = Project();
        var refused = ExpectCommands.Stage(Stage(path, ["kitabu"], "GDR-1"));
        Assert.Equal(RefusalCodes.EvidenceSourceMissing, refused.Refusal!.Code);
        Assert.False(PendingChangesStaged(path));
    }

    [Fact]
    public void AnAgentMayClearOnlyItsOwnRowsAndAPersonMayClearAny()
    {
        var path = Project();
        Assert.True(ExpectCommands.Stage(Stage(path, ["kitabu", "vitabu"], "GDR-2")).Succeeded);
        Applied(path);

        using (CallerIdentity.Enter(CallerIdentity.McpPrefix + "agent-a"))
        {
            var refused = ExpectCommands.Clear(new ExpectClearRequest(path, ["kitabu"]));
            Assert.Equal(RefusalCodes.EvidenceNotYours, refused.Refusal!.Code);
            Assert.NotNull(RefusalCatalog.Specs[RefusalCodes.EvidenceNotYours].Next);
        }
        Assert.Equal(2, ExpectCommands.List(new ExpectListRequest(path)).Value!.Total);

        using (CallerIdentity.Enter(CallerIdentity.McpPrefix + "agent-a"))
            Assert.True(ExpectCommands.Stage(Stage(path, ["mtoto"], "GDR-2")).Succeeded);
        Applied(path);
        using (CallerIdentity.Enter(CallerIdentity.McpPrefix + "agent-a"))
        {
            var cleared = ExpectCommands.Clear(new ExpectClearRequest(path, ["mtoto"]));
            Assert.True(cleared.Succeeded, cleared.Refusal?.Message);
            Assert.Equal(1, cleared.Value!.Cleared);
        }
        Applied(path);
        Assert.Equal(["kitabu", "vitabu"], ExpectCommands.List(new ExpectListRequest(path)).Value!.Items.Select(r => r.Key).Order());

        var person = ExpectCommands.Clear(new ExpectClearRequest(path, ["kitabu"]));
        Assert.True(person.Succeeded, person.Refusal?.Message);
        Applied(path);
        Assert.Equal(["vitabu"], ExpectCommands.List(new ExpectListRequest(path)).Value!.Items.Select(r => r.Key));
    }

    [Fact]
    public void GuideListingsAndTheSyncCheckIgnoreEvidenceSubItems()
    {
        var path = Project();
        var before = GdrQuery.List(new GdrListRequest(path)).Value!.Records.Select(r => r.Id).ToArray();
        Assert.True(ExpectCommands.Stage(Stage(path, ["kitabu"], "GDR-2")).Succeeded);
        Applied(path);

        Assert.Single(Batches(path));
        Assert.Equal(before, GdrQuery.List(new GdrListRequest(path)).Value!.Records.Select(r => r.Id));
        var section = GdrQuery.Show(new GdrShowRequest(path, "GDR-2"));
        Assert.True(section.Succeeded);
        var check = GdrQuery.Check(new GdrCheckRequest(path));
        Assert.True(check.Succeeded, check.Refusal?.Message);
        var evidenceId = CanonicalIdOf(Batches(path)[0].Item);
        Assert.Equal(RefusalCodes.GdrNotFound, GdrQuery.Show(new GdrShowRequest(path, evidenceId)).Refusal?.Code);
        Assert.Equal(RefusalCodes.GdrNotFound,
            SIL.Motif.Commands.GdrMoveCommands.Move(new GdrMoveRequest(path, evidenceId, Parent: "GDR-1")).Refusal?.Code);
    }

    [Fact]
    public void ADryRunStagesNothingAndAFileStagesTheRowsThatAreValid()
    {
        var path = Project();
        var dry = ExpectCommands.Stage(new ExpectStageRequest(path, ["kitabu"], ["GDR-2"], DryRun: true));
        Assert.True(dry.Succeeded);
        Assert.Equal(1, dry.Value!.Staged);
        Assert.Null(dry.Value.DraftName);
        Assert.False(PendingChangesStaged(path));

        var file = Path.Combine(Path.GetDirectoryName(path)!, "expect.tsv");
        File.WriteAllText(file, "form\tguides\tnote\nkitabu\tGDR-2\tfrom the file\nvitabu\tGDR-1\t\nmtoto\tGDR-99\t\n");
        var staged = ExpectCommands.StageFromFile(new ExpectFromFileRequest(path, file));
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(1, staged.Value!.Staged);
        Assert.Equal(2, staged.Value.Refused);
        Assert.Equal([RefusalCodes.EvidenceSourceMissing, RefusalCodes.EvidenceGuideUnresolved], staged.Value.Refusals.Select(r => r.Code));
        Applied(path);
        var shown = ExpectCommands.Show(new ExpectShowRequest(path, "kitabu"));
        Assert.Equal("from the file", shown.Value!.Current!.Note);
        Assert.Empty(shown.Value.Superseded);
    }

    private static string CanonicalIdOf(Guid guid) => SIL.Motif.Contract.Ids.CanonicalId.FromGuid(guid).Value;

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

    // A section's typed source: its Discussion links to an item of the "Guide Sources" list.
    private static void LinkSource(LcmCache cache, string abbreviation) => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
    {
        var services = cache.ServiceLocator;
        var analysis = cache.DefaultAnalWs;
        var list = services.GetInstance<ICmPossibilityListFactory>().CreateUnowned("Guide Sources", analysis);
        var source = services.GetInstance<ICmPossibilityFactory>().Create(Guid.NewGuid(), list);
        source.Name.set_String(analysis, TsStringUtils.MakeString("A grammar", analysis));
        var section = services.GetInstance<ICmPossibilityRepository>().AllInstances()
            .Single(item => item.Abbreviation.get_String(analysis).Text == abbreviation);
        var text = services.GetInstance<IStTextFactory>().Create();
        section.DiscussionOA = text;
        var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
        text.ParagraphsOS.Add(paragraph);
        var url = FieldWorksLinks.ForTarget("p", new FieldWorksLinkTarget("GuideSourcesEdit", source.Guid))!;
        DefaultObjectMapper.Instance.TryCreateObjData(
            new MarkdownObject { Kind = MarkdownObjectKind.InternalLink, Guid = source.Guid, Url = url }, out var objData, out _);
        var props = TsStringUtils.MakePropsBldr();
        props.SetIntPropValues((int)FwTextPropType.ktptWs, (int)FwTextPropVar.ktpvDefault, analysis);
        props.SetStrPropValue((int)FwTextPropType.ktptObjData, objData);
        var contents = TsStringUtils.MakeStrBldr();
        contents.Replace(0, 0, "A grammar", props.GetTextProps());
        paragraph.Contents = contents.GetString();
    });

    private static CommandOutcome<ApplyPendingResult> TryApply(string path)
    {
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path)));
        try
        {
            return PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null),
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

    private string ProjectWith(Action<LcmCache> seed)
    {
        using var cache = pristine.NewScratch();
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
        seed(cache);
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().Save(cache);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
        return path;
    }

    private static string RootFor(string projectPath)
    {
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "expect-root");
        Directory.CreateDirectory(root);
        return root;
    }
}
