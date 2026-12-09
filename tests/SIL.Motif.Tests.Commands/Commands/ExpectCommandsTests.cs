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
        var records = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records;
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
    public void ClearingAWordEditsTheBatchItemInPlaceAndKeepsItsGuidAndName()
    {
        var path = Project();
        Assert.True(ExpectCommands.Stage(Stage(path, ["kitabu", "vitabu"], "GDR-2")).Succeeded);
        Applied(path);
        var before = Assert.Single(Batches(path));
        var nameBefore = EvidenceName(path, before.Item);
        Assert.DoesNotContain("word(s)", nameBefore);

        var cleared = ExpectCommands.Clear(new ExpectClearRequest(path, ["kitabu"]));
        Assert.True(cleared.Succeeded, cleared.Refusal?.Message);
        Assert.Equal(1, cleared.Value!.Cleared);
        Applied(path);

        var after = Assert.Single(Batches(path));
        Assert.Equal(before.Item, after.Item);
        Assert.Equal(["vitabu"], after.Block!.Rows.Select(r => r.Key));
        Assert.Equal(before.Block!.At, after.Block.At);
        Assert.Equal(before.Block.By, after.Block.By);
        Assert.Equal(nameBefore, EvidenceName(path, after.Item));
    }

    [Fact]
    public void ClearingTheLastWordLeavesAnEmptyItemThatReadsAsNoExpectation()
    {
        var path = Project();
        Assert.True(ExpectCommands.Stage(Stage(path, ["kitabu"], "GDR-2")).Succeeded);
        Applied(path);
        var item = Assert.Single(Batches(path)).Item;

        Assert.True(ExpectCommands.Clear(new ExpectClearRequest(path, ["kitabu"])).Succeeded);
        Applied(path);

        var left = Assert.Single(Batches(path));
        Assert.Equal(item, left.Item);
        Assert.NotNull(left.Block);
        Assert.Empty(left.Block!.Rows);
        var listed = ExpectCommands.List(new ExpectListRequest(path));
        Assert.Equal(0, listed.Value!.Total);
        Assert.Empty(listed.Value.Unreadable);
        Assert.Null(ExpectCommands.Show(new ExpectShowRequest(path, "kitabu")).Value!.Current);
        Assert.Equal("not-found", ExpectCommands.Clear(new ExpectClearRequest(path, ["kitabu"])).Value!.Results.Single().Result);
    }

    [Fact]
    public void ShowNamesTheWinningBatchOfASupersededRowAndClearRemovesTheWordFromBothBatches()
    {
        var path = Project();
        Assert.True(ExpectCommands.Stage(Stage(path, ["kitabu", "vitabu"], "GDR-2")).Succeeded);
        Applied(path);
        Assert.True(ExpectCommands.Stage(new ExpectStageRequest(path, ["kitabu"], ["GDR-2"], Note: "newer")).Succeeded);
        Applied(path);
        Assert.Equal(2, Batches(path).Count);

        var shown = ExpectCommands.Show(new ExpectShowRequest(path, "kitabu")).Value!;
        Assert.Equal("newer", shown.Current!.Note);
        Assert.Null(shown.Current.SupersededBy);
        var older = Assert.Single(shown.Superseded);
        Assert.Equal(shown.Current.Item, older.SupersededBy);

        var cleared = ExpectCommands.Clear(new ExpectClearRequest(path, ["kitabu"]));
        Assert.True(cleared.Succeeded, cleared.Refusal?.Message);
        Assert.Equal(2, cleared.Value!.OperationCount);
        Applied(path);
        Assert.DoesNotContain(Batches(path).SelectMany(b => b.Block!.Rows), r => r.Key == "kitabu");
        Assert.Equal(["vitabu"], ExpectCommands.List(new ExpectListRequest(path)).Value!.Items.Select(r => r.Key));
    }

    [Fact]
    public void TwoClearsOfDifferentWordsOfOneBatchAccumulateInOneDraft()
    {
        var path = Project();
        Assert.True(ExpectCommands.Stage(Stage(path, ["kitabu", "vitabu", "mtoto"], "GDR-2")).Succeeded);
        Applied(path);
        var item = Assert.Single(Batches(path)).Item;

        var first = ExpectCommands.Clear(new ExpectClearRequest(path, ["kitabu"]));
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var second = ExpectCommands.Clear(new ExpectClearRequest(path, ["vitabu"]));
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Applied(path);

        var left = Assert.Single(Batches(path));
        Assert.Equal(item, left.Item);
        Assert.Equal(["mtoto"], left.Block!.Rows.Select(r => r.Key));
    }

    private static string EvidenceName(string path, Guid item)
    {
        using var reader = BaselineReadCache.Open(BaselineQuery(path));
        var found = (ICmPossibility)reader.Cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(item);
        return found.Name.BestAnalysisAlternative.Text;
    }

    [Fact]
    public void GuideListingsAndTheSyncCheckIgnoreEvidenceSubItems()
    {
        var path = Project();
        var before = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records.Select(r => r.Id).ToArray();
        Assert.True(ExpectCommands.Stage(Stage(path, ["kitabu"], "GDR-2")).Succeeded);
        Applied(path);

        Assert.Single(Batches(path));
        Assert.Equal(before, GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records.Select(r => r.Id));
        var section = GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-2"));
        Assert.True(section.Succeeded);
        var check = GdrQuery.Check(new GdrCheckRequest(path));
        Assert.True(check.Succeeded, check.Refusal?.Message);
        var evidenceId = CanonicalIdOf(Batches(path)[0].Item);
        Assert.Equal(RefusalCodes.GdrNotFound, GdrQuery.ShowWhole(new GdrShowRequest(path, evidenceId)).Refusal?.Code);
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

    [Fact]
    public void AnAgentAtTheCliIsHeldToTheNameItCallsItselfButTheNameIsAttributionNotProof()
    {
        var path = Project();
        using (CallerIdentity.Enter(CallerIdentity.CliPrefix + "lane-a"))
        using (CallerIdentity.EnterAutonomousCli())
        {
            Assert.True(ExpectCommands.Stage(Stage(path, ["kitabu"], "GDR-2")).Succeeded);
        }
        Assert.True(ExpectCommands.Stage(Stage(path, ["vitabu"], "GDR-2")).Succeeded);
        Applied(path);
        Assert.Equal(["agent", "person"], Batches(path).Select(b => b.Block!.Class).Order());

        using (CallerIdentity.Enter(CallerIdentity.CliPrefix + "lane-b"))
        using (CallerIdentity.EnterAutonomousCli())
        {
            Assert.Equal(RefusalCodes.EvidenceNotYours, ExpectCommands.Clear(new ExpectClearRequest(path, ["kitabu"])).Refusal!.Code);
        }
        using (CallerIdentity.Enter(CallerIdentity.CliPrefix + "lane-a"))
        using (CallerIdentity.EnterAutonomousCli())
        {
            Assert.Equal(RefusalCodes.EvidenceNotYours, ExpectCommands.Clear(new ExpectClearRequest(path, ["vitabu"])).Refusal!.Code);
            // The rule matches a recorded name; a caller that names itself lane-a is lane-a. It is not authentication.
            Assert.True(ExpectCommands.Clear(new ExpectClearRequest(path, ["kitabu"])).Succeeded);
        }
    }

    private sealed record Route(string Kind, object After);

    // Every generic write that can reach a CmPossibility, aimed at an evidence item.
    private static IEnumerable<Route> GenericRoutes(string section) =>
    [
        new(SIL.Motif.Runner.Operations.TextParagraphsOperationKinds.Set, new
        {
            field = "CmPossibility.Discussion", order = new object?[] { null }, removed = Array.Empty<string>(), expected = new { },
            changed = new[] { new { index = 0, key = (string?)null, style = (string?)null, runs = new[] { new { text = "class: person", ws = "en" } } } },
        }),
        new(SIL.Motif.Runner.Operations.CmPossibilityNameOperationKinds.SetName, new { ws = "en", text = "renamed" }),
        new(SIL.Motif.Runner.Operations.CmPossibilityNameOperationKinds.ClearName, new { ws = "en" }),
        new(SIL.Motif.Runner.Operations.CmPossibilityAbbreviationOperationKinds.SetAbbreviation, new { ws = "en", text = "x" }),
        new(SIL.Motif.Runner.Operations.CmPossibilityAbbreviationOperationKinds.ClearAbbreviation, new { ws = "en" }),
        new(SIL.Motif.Runner.Operations.UnusedObjectDeleteOperationKinds.DeleteExceptionFeature, new { }),
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoGenericWriteRouteChangesAnEvidenceItemForAPersonOrAnAgent(bool agent)
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        var guide = cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().AllInstances()
            .Single(item => item.Abbreviation.get_String(cache.DefaultAnalWs).Text == "GDR-2").Guid;
        var item = SeededEvidence.Add(cache, "GDR-2", new GuideEvidenceBlock(GuideEvidenceBlock.Expected, "cli:person", GuideEvidenceBlock.PersonClass,
            DateTimeOffset.UtcNow, [guide], null, [new GuideEvidenceRow("kitabu", null, [])]));
        var target = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(item.Guid);
        var before = item.DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Select(p => p.Contents.Text).ToArray();
        using var identity = agent ? CallerIdentity.Enter(CallerIdentity.McpPrefix + "agent-a") : CallerIdentity.Enter(CallerIdentity.CliPrefix + "person");

        foreach (var route in GenericRoutes("GDR-2"))
        {
            var operation = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), route.Kind, target: target,
                after: System.Text.Json.JsonSerializer.SerializeToElement(route.After));
            var thrown = Assert.ThrowsAny<Exception>(() => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                SIL.Motif.Runner.Operations.OperationHandlerRegistry.Resolve(route.Kind, "test").ApplyAndCaptureEffect(cache, operation, [])));
            Assert.True(thrown.Message.Contains("Guide evidence", StringComparison.Ordinal), route.Kind + ": " + thrown.Message);
        }

        // The Guide's own section kinds cannot name it, and the create cannot take it as a parent.
        var evidenceId = target.Value;
        foreach (var route in new Route[]
        {
            new(SIL.Motif.Runner.Operations.GdrSectionOperationKinds.Move, new { from = evidenceId, parent = "GDR-1" }),
            new(SIL.Motif.Runner.Operations.GuideEvidenceOperationKinds.Create, new { parent = evidenceId, name = "Evidence: expected", ws = "en", paragraphs = new { } }),
        })
        {
            var operation = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), route.Kind,
                entityId: route.Kind.EndsWith("/create", StringComparison.Ordinal) ? SIL.Motif.Contract.Ids.CanonicalId.Mint() : null,
                target: SIL.Motif.Contract.Ids.CanonicalId.FromGuid(cache.LangProject.Guid),
                after: System.Text.Json.JsonSerializer.SerializeToElement(route.After));
            Assert.ThrowsAny<Exception>(() => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                SIL.Motif.Runner.Operations.OperationHandlerRegistry.Resolve(route.Kind, "test").ApplyAndCaptureEffect(cache, operation, [])));
        }

        // A block cannot be forged onto an ordinary section either.
        var forged = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), SIL.Motif.Runner.Operations.TextParagraphsOperationKinds.Set,
            target: SIL.Motif.Contract.Ids.CanonicalId.FromGuid(guide),
            after: System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                field = "CmPossibility.Discussion", order = new object?[] { null }, removed = Array.Empty<string>(), expected = new { },
                changed = new[] { new { index = 0, key = (string?)null, style = (string?)null, runs = new[] { new { text = GuideEvidenceBlock.OpeningFence, ws = "en" } } } },
            }));
        var refused = Assert.ThrowsAny<Exception>(() => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            SIL.Motif.Runner.Operations.OperationHandlerRegistry.Resolve(forged.Kind, "test").ApplyAndCaptureEffect(cache, forged, [])));
        Assert.Contains("wordform expect", refused.Message, StringComparison.Ordinal);

        Assert.Equal(before, item.DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Select(p => p.Contents.Text));
        Assert.Equal(SIL.Motif.Contract.Ids.CanonicalId.FromGuid(item.Guid).Value, evidenceId);
    }

    private static void EngineApply(LcmCache cache, string kind, Guid target, object after) =>
        SIL.Motif.Runner.Operations.OperationEffectCapture.Apply(
            SIL.Motif.Runner.Operations.OperationHandlerRegistry.Resolve(kind, "test"), cache,
            new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), kind,
                target: SIL.Motif.Contract.Ids.CanonicalId.FromGuid(target), after: System.Text.Json.JsonSerializer.SerializeToElement(after)), []);

    private static void RunThroughTheEngine(LcmCache cache, string kind, Guid target, object after) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => EngineApply(cache, kind, target, after));

    private static ICmPossibility SectionNamed(LcmCache cache, string name, string[] paragraphs)
    {
        ICmPossibility? item = null;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var analysis = cache.DefaultAnalWs;
            var owner = services.GetInstance<ICmPossibilityRepository>().AllInstances()
                .Single(candidate => candidate.Abbreviation.get_String(analysis).Text == "GDR-2");
            item = services.GetInstance<ICmPossibilityFactory>().Create(Guid.NewGuid(), owner);
            item.Name.set_String(analysis, TsStringUtils.MakeString(name, analysis));
            var text = services.GetInstance<IStTextFactory>().Create();
            item.DiscussionOA = text;
            foreach (var line in paragraphs)
            {
                var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
                text.ParagraphsOS.Add(paragraph);
                paragraph.Contents = TsStringUtils.MakeString(line, analysis);
            }
        });
        return item!;
    }

    private static string KeyOf(IStTxtPara paragraph) => SIL.Motif.Runner.Operations.OperationSlotRegistry.MemberKey(SIL.Motif.Contract.Ids.CanonicalId.FromGuid(paragraph.Guid));

    private static object Held(IStTxtPara paragraph) => new
    {
        text = paragraph.Contents.Text, style = paragraph.StyleName ?? "",
        runs = SIL.Motif.Runner.Operations.TextParagraphsHandler.Digest(paragraph),
    };

    [Fact]
    public void ASectionCannotBecomeEvidenceByANameThenADroppedFirstParagraphInOneProposal()
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        var item = SectionNamed(cache, GuideEvidenceBlock.NamePrefix + "x", ["prose"]);
        var prose = item.DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Single();
        const string field = "CmPossibility.Discussion";

        // Step one is allowed: the fence is the second paragraph, so the section is still a section.
        RunThroughTheEngine(cache, SIL.Motif.Runner.Operations.TextParagraphsOperationKinds.Set, item.Guid, new
        {
            field, order = new object?[] { KeyOf(prose), null }, removed = Array.Empty<string>(),
            expected = new Dictionary<string, object> { [KeyOf(prose)] = Held(prose) },
            changed = new[] { new { index = 1, key = (string?)null, style = (string?)null, runs = new[] { new { text = GuideEvidenceBlock.OpeningFence, ws = "en" } } } },
        });
        Assert.False(SIL.Motif.Runner.Operations.GdrSectionSupport.IsEvidenceItem(item));

        // Step two drops paragraph one, so the fence is first with no changed entry.
        var refused = Assert.ThrowsAny<Exception>(() => RunThroughTheEngine(cache, SIL.Motif.Runner.Operations.TextParagraphsOperationKinds.Set, item.Guid, new
        {
            field, order = new[] { KeyOf(item.DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Last()) }, removed = new[] { KeyOf(prose) },
            expected = new Dictionary<string, object> { [KeyOf(prose)] = Held(prose) },
            changed = Array.Empty<object>(),
        }));
        Assert.Contains("wordform expect", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARenameToEvidenceOfASectionWhoseFirstParagraphIsAFenceIsRefused()
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        var item = SectionNamed(cache, "Plain section", [GuideEvidenceBlock.OpeningFence]);
        Assert.False(SIL.Motif.Runner.Operations.GdrSectionSupport.IsEvidenceItem(item));

        var refused = Assert.ThrowsAny<Exception>(() => RunThroughTheEngine(cache,
            SIL.Motif.Runner.Operations.CmPossibilityNameOperationKinds.SetName, item.Guid,
            new { ws = "en", text = GuideEvidenceBlock.NamePrefix + "renamed" }));
        Assert.Contains("wordform expect", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARenameAndAParagraphContentsWriteCannotForgeEvidenceInEitherOrder(bool renameFirst)
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        var item = SectionNamed(cache, "Plain section", ["prose"]);
        var prose = item.DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Single();
        var rename = new { ws = "en", text = GuideEvidenceBlock.NamePrefix + "x" };
        var fence = new { ws = "en", text = GuideEvidenceBlock.OpeningFence };
        void Rename() => RunThroughTheEngine(cache, SIL.Motif.Runner.Operations.CmPossibilityNameOperationKinds.SetName, item.Guid, rename);
        void Fence() => RunThroughTheEngine(cache, SIL.Motif.Runner.Operations.StTxtParaContentsOperationKinds.Set, prose.Guid, fence);

        (renameFirst ? (Action)Rename : Fence)();
        var refused = Assert.ThrowsAny<Exception>(renameFirst ? Fence : Rename);
        Assert.Contains("wordform expect", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AWriteTheGuardRefusesIsRolledBackAndNothingPersists()
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        var item = SectionNamed(cache, "Plain section", ["prose"]);
        var prose = item.DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Single();

        Assert.ThrowsAny<Exception>(() =>
        {
            using var undo = new UndoableUnitOfWorkHelper(cache.ActionHandlerAccessor, "test", "test");
            EngineApply(cache, SIL.Motif.Runner.Operations.CmPossibilityNameOperationKinds.SetName, item.Guid,
                new { ws = "en", text = GuideEvidenceBlock.NamePrefix + "x" });
            EngineApply(cache, SIL.Motif.Runner.Operations.StTxtParaContentsOperationKinds.Set, prose.Guid,
                new { ws = "en", text = GuideEvidenceBlock.OpeningFence });
            undo.RollBack = false;
        });

        Assert.Equal("Plain section", item.Name.get_String(cache.DefaultAnalWs).Text);
        Assert.Equal("prose", prose.Contents.Text);
        Assert.False(SIL.Motif.Runner.Operations.GdrSectionSupport.IsEvidenceItem(item));
    }

    [Fact]
    public void OrdinarySectionEditsStillWork()
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        var item = SectionNamed(cache, "Plain section", ["prose"]);
        var prose = item.DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Single();

        RunThroughTheEngine(cache, SIL.Motif.Runner.Operations.CmPossibilityNameOperationKinds.SetName, item.Guid, new { ws = "en", text = "Renamed section" });
        RunThroughTheEngine(cache, SIL.Motif.Runner.Operations.TextParagraphsOperationKinds.Set, item.Guid, new
        {
            field = "CmPossibility.Discussion", order = new[] { KeyOf(prose) }, removed = Array.Empty<string>(),
            expected = new Dictionary<string, object> { [KeyOf(prose)] = Held(prose) },
            changed = new[] { new { index = 0, key = KeyOf(prose), style = (string?)null, runs = new[] { new { text = "new prose", ws = "en" } } } },
        });
        Assert.Equal("new prose", prose.Contents.Text);
        Assert.Equal("Renamed section", item.Name.get_String(cache.DefaultAnalWs).Text);
    }

    [Fact]
    public void AnAgentApplyOfEvidenceIsRefusedByTheAutonomousGateAndAPersonsApplySucceeds()
    {
        var path = Project();
        Assert.True(ExpectCommands.Stage(Stage(path, ["kitabu"], "GDR-2")).Succeeded);
        var autonomous = new ApplyAttribution(ApplyModes.Autonomous, "Review confirmed");

        // The gate does not exempt evidence creation; an agent needs a green gate here and has none.
        using (CallerIdentity.Enter(CallerIdentity.McpPrefix + "agent-a"))
        {
            var mcp = TryApply(path, autonomous);
            Assert.Equal(RefusalCodes.ApplyGateUndeclared, mcp.Refusal!.Code);
        }
        using (CallerIdentity.Enter(CallerIdentity.CliPrefix + "lane-a"))
        using (CallerIdentity.EnterAutonomousCli())
        {
            var cli = TryApply(path, autonomous);
            Assert.Equal(RefusalCodes.ApplyGateUndeclared, cli.Refusal!.Code);
        }
        Assert.Empty(Batches(path));

        Applied(path);
        Assert.Single(Batches(path));
    }

    [Fact]
    public void APersonsApplySucceedsWhenSeveralDryRunsOfTheProposalFinishInTheSameSecond()
    {
        var path = Project();
        Assert.True(ExpectCommands.Stage(Stage(path, ["kitabu"], "GDR-2")).Succeeded);
        var autonomous = new ApplyAttribution(ApplyModes.Autonomous, "Review confirmed");
        var frozen = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
        SIL.Motif.Runner.DryRun.ProposalDryRunner.ClockForTests.Value = () => frozen;
        try
        {
            // Each refused agent Apply leaves a Dry Run of the same Proposal; all three anchors are equal.
            using (CallerIdentity.Enter(CallerIdentity.McpPrefix + "agent-a"))
                Assert.Equal(RefusalCodes.ApplyGateUndeclared, TryApply(path, autonomous).Refusal!.Code);
            using (CallerIdentity.Enter(CallerIdentity.CliPrefix + "lane-a"))
            using (CallerIdentity.EnterAutonomousCli())
                Assert.Equal(RefusalCodes.ApplyGateUndeclared, TryApply(path, autonomous).Refusal!.Code);

            Applied(path);
        }
        finally
        {
            SIL.Motif.Runner.DryRun.ProposalDryRunner.ClockForTests.Value = null;
        }
        Assert.Single(Batches(path));
    }

    [Fact]
    public void ASectionWhoseProseOpensWithTheFenceStaysAGuideSection()
    {
        var path = ProjectWith(cache =>
        {
            SeededGdrs.Seed(cache);
            LinkSource(cache, "GDR-2");
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var section = cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().AllInstances()
                    .Single(item => item.Abbreviation.get_String(cache.DefaultAnalWs).Text == "GDR-1");
                var paragraph = section.DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().First();
                paragraph.Contents = TsStringUtils.MakeString(GuideEvidenceBlock.OpeningFence, cache.DefaultAnalWs);
            });
        });
        var records = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records;
        Assert.Contains(records, record => record.Abbreviation == "GDR-1");
        Assert.Empty(Batches(path));
    }

    [Fact]
    public void ABadCursorOnListOrShowRefusesWithPagingInvalid()
    {
        var path = Project();
        Assert.Equal(RefusalCodes.PagingInvalid, ExpectCommands.List(new ExpectListRequest(path, Cursor: "zz!")).Refusal!.Code);
        Assert.Equal(RefusalCodes.PagingInvalid, ExpectCommands.Show(new ExpectShowRequest(path, "kitabu", Cursor: "7")).Refusal!.Code);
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

    private static CommandOutcome<ApplyPendingResult> TryApply(string path, ApplyAttribution? attribution = null)
    {
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path)));
        try
        {
            return PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, attribution),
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

    // A project with an entry "mtoto" (gloss "child") the Trial's Readings can name, and the Guide of Project().
    private (string Path, string Entry, string Sense) ProjectWithEntry()
    {
        string entryId = "", senseId = "";
        var path = ProjectWith(cache =>
        {
            SeededGdrs.Seed(cache);
            LinkSource(cache, "GDR-2");
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                var form = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = form;
                form.Form.set_String(cache.DefaultVernWs, "mtoto");
                var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.Gloss.set_String(cache.DefaultAnalWs, "child");
                entryId = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(entry.Guid).Value;
                senseId = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(sense.Guid).Value;
            });
        });
        return (path, entryId, senseId);
    }

    private static SIL.Motif.Contract.HandAnalysis.ReadingSignature Reading(string entry, string? sense, int variant = 1) =>
        new([new SIL.Motif.Contract.HandAnalysis.ReadingMorpheme(entry, sense, [],
            sense is null ? SIL.Motif.Contract.HandAnalysis.ReadingSenseStatus.Unresolved : SIL.Motif.Contract.HandAnalysis.ReadingSenseStatus.Resolved,
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(new Guid($"00000a{variant:x2}-0000-0000-0102-030405060708")).Value,
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(new Guid($"00000b{variant:x2}-0000-0000-0102-030405060708")).Value, null, true, null, [])]);

    private static string TrialOf(string path, params (string Word, SIL.Motif.Contract.HandAnalysis.ReadingSignature[] After)[] words)
    {
        var proposal = "";
        var result = ProjectStoreCommand.Run<string>(path, MotifProductVersion.CurrentText, (database, located) =>
        {
            proposal = ProposalCompareExports.AddTrial(database, located,
                words.Select(item => new ProposalCompareExports.FormSpec(item.Word, [], []) { BeforeSignatures = [], AfterSignatures = item.After }).ToArray());
            ProposalCompareExports.RelabelCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return proposal;
    }

    [Fact]
    public void FromTrialRecordsTheTrialsReadingsAndTheDryRunListsThemAsHeadwordAndGloss()
    {
        var (path, entry, sense) = ProjectWithEntry();
        var resolved = Reading(entry, sense);
        var bare = Reading(entry, sense, 2);
        var proposal = TrialOf(path, ("kitabu", [resolved, bare]), ("vitabu", [resolved]));

        var dry = ExpectCommands.Stage(new ExpectStageRequest(path, ["kitabu"], ["GDR-2"], DryRun: true, FromTrial: proposal));
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        var row = Assert.Single(dry.Value!.Results);
        Assert.Equal("staged", row.Result);
        Assert.Equal(2, row.Readings!.Count);
        Assert.All(row.Readings, reading => Assert.Equal("mtoto (child)", reading.Text));
        Assert.Equal(new[] { resolved.Id, bare.Id }.Order(StringComparer.Ordinal), row.Readings.Select(r => r.Id));
        Assert.False(PendingChangesStaged(path));

        Assert.True(ExpectCommands.Stage(new ExpectStageRequest(path, ["kitabu", "vitabu"], ["GDR-2"], FromTrial: proposal)).Succeeded);
        Applied(path);
        var batch = Assert.Single(Batches(path));
        Assert.Equal(new[] { resolved.Id, bare.Id }.Order(StringComparer.Ordinal), batch.Block!.Rows.Single(r => r.Key == "kitabu").Readings.Order(StringComparer.Ordinal));
        Assert.Equal([resolved.Id], batch.Block.Rows.Single(r => r.Key == "vitabu").Readings);
        Assert.Equal(2, ExpectCommands.List(new ExpectListRequest(path)).Value!.Items.Single(v => v.Key == "kitabu").Readings.Count);
    }

    [Fact]
    public void FromTrialRefusesAWordTheTrialDidNotMeasureOrThatParsedNothing()
    {
        var (path, entry, sense) = ProjectWithEntry();
        var proposal = TrialOf(path, ("kitabu", [Reading(entry, sense)]), ("empty", []), ("partial", [Reading(entry, null)]));

        var absent = ExpectCommands.Stage(new ExpectStageRequest(path, ["mtoto"], ["GDR-2"], FromTrial: proposal));
        Assert.Equal(RefusalCodes.EvidenceTrialReadingMissing, absent.Refusal!.Code);
        var none = ExpectCommands.Stage(new ExpectStageRequest(path, ["empty"], ["GDR-2"], FromTrial: proposal));
        Assert.Equal(RefusalCodes.EvidenceTrialReadingMissing, none.Refusal!.Code);
        var incomplete = ExpectCommands.Stage(new ExpectStageRequest(path, ["partial"], ["GDR-2"], FromTrial: proposal));
        Assert.Equal(RefusalCodes.EvidenceTrialReadingMissing, incomplete.Refusal!.Code);
        Assert.False(PendingChangesStaged(path));
    }

    [Fact]
    public void FromTrialRefusesAProposalWithNoCompletedTrial()
    {
        var path = Project();
        var unknown = ExpectCommands.Stage(new ExpectStageRequest(path, ["kitabu"], ["GDR-2"], FromTrial: SIL.Motif.Contract.Ids.CanonicalId.Mint("proposal/").Value));
        Assert.Equal(RefusalCodes.EvidenceTrialUnavailable, unknown.Refusal!.Code);
        Assert.NotNull(RefusalCatalog.Specs[unknown.Refusal.Code].Next);
        var malformed = ExpectCommands.Stage(new ExpectStageRequest(path, ["kitabu"], ["GDR-2"], FromTrial: "not an id"));
        Assert.Equal(RefusalCodes.EvidenceTrialUnavailable, malformed.Refusal!.Code);
        Assert.False(PendingChangesStaged(path));
    }

    [Fact]
    public void FromTrialRefusesATrialWhoseBaselineMovedAfterItRan()
    {
        var (path, entry, sense) = ProjectWithEntry();
        var proposal = TrialOf(path, ("kitabu", [Reading(entry, sense)]));
        Assert.True(ExpectCommands.Stage(new ExpectStageRequest(path, ["kitabu"], ["GDR-2"], DryRun: true, FromTrial: proposal)).Succeeded);

        var moved = ProjectStoreCommand.Run<string>(path, MotifProductVersion.CurrentText, (database, located) =>
        {
            ProposalCompareExports.RelabelCurrentBaseline(database, located, 'b');
            return CommandOutcome<string>.Success("");
        });
        Assert.True(moved.Succeeded, moved.Refusal?.Message);

        var stale = ExpectCommands.Stage(new ExpectStageRequest(path, ["kitabu"], ["GDR-2"], FromTrial: proposal));
        Assert.Equal(RefusalCodes.EvidenceTrialStale, stale.Refusal!.Code);
        Assert.Contains("re-run the Proposal's Trial", stale.Refusal.Message, StringComparison.Ordinal);
        Assert.NotNull(RefusalCatalog.Specs[stale.Refusal.Code].Next);
        Assert.False(PendingChangesStaged(path));
    }

    [Fact]
    public void AnAnswerOfManyRowsKeepsTheFirstRowsWithTheirReadingsAndWritesEveryRowToOut()
    {
        var (path, entry, sense) = ProjectWithEntry();
        var words = Enumerable.Range(0, 80).Select(i => $"word{i:D3}").ToArray();
        var proposal = TrialOf(path, [.. words.Select(word => (word, new[] { Reading(entry, sense), Reading(entry, sense, 2) }))]);
        var file = Path.Combine(Path.GetDirectoryName(path)!, "many.tsv");
        File.WriteAllLines(file, words.Select(word => word + "\tGDR-2\t"));
        var outFile = Path.Combine(Path.GetDirectoryName(path)!, "many-out.jsonl");

        var dry = ExpectCommands.StageFromFile(new ExpectFromFileRequest(path, file, DryRun: true, FromTrial: proposal, Out: outFile));

        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        var answer = dry.Value!;
        Assert.Equal(80, answer.Staged);
        Assert.InRange(answer.Results.Count, 1, 79);
        Assert.Equal(80, answer.Results.Count + answer.ResultsOmitted);
        Assert.All(answer.Results, row => Assert.Equal(2, row.Readings!.Count));
        Assert.True(SIL.Motif.Contract.Responses.ProjectionJson.Serialize(answer).Length < 8 * 1024);
        var lines = File.ReadAllLines(outFile);
        Assert.Equal(80, lines.Length);
        Assert.Equal(80, answer.Out!.Rows);
        Assert.Contains("mtoto (child)", lines[79], StringComparison.Ordinal);
        Assert.Equal(RefusalCodes.EvidenceOutUnwritable,
            ExpectCommands.StageFromFile(new ExpectFromFileRequest(path, file, DryRun: true, FromTrial: proposal, Out: outFile)).Refusal!.Code);
        Assert.True(ExpectCommands.StageFromFile(new ExpectFromFileRequest(path, file, DryRun: true, FromTrial: proposal, Out: outFile, Force: true)).Succeeded);
        Assert.False(PendingChangesStaged(path));
    }

    [Fact]
    public void FromTrialInAFileStagesMeasuredRowsAndReportsTheOthers()
    {
        var (path, entry, sense) = ProjectWithEntry();
        var proposal = TrialOf(path, ("kitabu", [Reading(entry, sense)]));
        var file = Path.Combine(Path.GetDirectoryName(path)!, "expect-trial.tsv");
        File.WriteAllText(file, "kitabu\tGDR-2\t\nvitabu\tGDR-2\t\n");

        var staged = ExpectCommands.StageFromFile(new ExpectFromFileRequest(path, file, FromTrial: proposal));
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(1, staged.Value!.Staged);
        Assert.Equal([RefusalCodes.EvidenceTrialReadingMissing], staged.Value.Refusals.Select(r => r.Code));
        Assert.Equal("mtoto (child)", staged.Value.Results.Single(r => r.Result == "staged").Readings!.Single().Text);
    }

    [Fact]
    public void FromTrialRestagesAWordWhoseReadingsChangedAndLeavesOneWhoseReadingsDidNot()
    {
        var (path, entry, sense) = ProjectWithEntry();
        var one = TrialOf(path, ("kitabu", [Reading(entry, sense)]));
        Assert.True(ExpectCommands.Stage(new ExpectStageRequest(path, ["kitabu"], ["GDR-2"], FromTrial: one)).Succeeded);
        Applied(path);

        var again = TrialOf(path, ("kitabu", [Reading(entry, sense)]));
        var same = ExpectCommands.Stage(new ExpectStageRequest(path, ["kitabu"], ["GDR-2"], DryRun: true, FromTrial: again));
        Assert.True(same.Succeeded, same.Refusal?.Code + ": " + same.Refusal?.Message);
        Assert.Equal(1, same.Value!.Unchanged);
        var two = TrialOf(path, ("kitabu", [Reading(entry, sense), Reading(entry, sense, 2)]));
        var changed = ExpectCommands.Stage(new ExpectStageRequest(path, ["kitabu"], ["GDR-2"], DryRun: true, FromTrial: two));
        Assert.True(changed.Succeeded, changed.Refusal?.Code + ": " + changed.Refusal?.Message);
        Assert.Equal(1, changed.Value!.Staged);
        Assert.Equal(2, changed.Value.Results.Single().Readings!.Count);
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
