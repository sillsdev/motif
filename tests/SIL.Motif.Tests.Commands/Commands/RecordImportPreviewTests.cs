using System.Text;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Records;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.TextEditing.Markdown.Records;
using SIL.TextEditing.Project;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Tests that the import dry run turns away each doomed change and that staging matches the preview.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class RecordImportPreviewTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _folder = MachineScope.UniqueScratch("motif-import-preview-");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); }
        catch (IOException) { }
    }

    /// <summary>A project of <paramref name="senses"/> senses; wrongList sets an illegal status.</summary>
    private (string Project, string File, Guid Entry) Fixture(int senses = 2, bool wrongList = false, string? reference = null,
        int wrongLists = 0, bool editEvery = false)
    {
        Directory.CreateDirectory(_folder);
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        Guid entryId = default, typeItem = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            entryId = entry.Guid;
            var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = form;
            form.Form.set_String(cache.DefaultVernWs, "zzword");
            for (var index = 0; index < senses; index++)
            {
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.Gloss.set_String(cache.DefaultAnalWs, "zzgloss" + index);
            }
            var status = cache.LangProject.StatusOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            status.PossibilitiesOS.Add(services.GetInstance<ICmPossibilityFactory>().Create());
            var types = cache.LangProject.LexDbOA.SenseTypesOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var item = services.GetInstance<ICmPossibilityFactory>().Create();
            types.PossibilitiesOS.Add(item);
            typeItem = item.Guid;
        });
        new FwDataProjectLoader().SavePrivate(cache);
        var schema = ProjectRecordSchema.Generate(cache, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(cache, schema);
        var read = RecordFileReader.Read(exporter.Export(entryId).Text!, schema.Schema, exporter.CreateReadOptions());
        Assert.False(read.HasErrors);
        var items = ((RecordList)read.Document!.Data["senses"]!).Items;
        for (var index = 0; index < (editEvery ? items.Count : 1); index++)
            ((RecordAlternatives)((RecordObject)items[index])["gloss"]!).Add("en", new RecordScalar("zzedited"));
        for (var index = 0; index < wrongLists; index++)
            ((RecordObject)items[^(index + 1)]).Set("status", Link(typeItem));
        if (wrongList)
            ((RecordObject)items[^1]).Set("status", Link(typeItem));
        if (reference is not null)
            ((RecordObject)items[^1]).Set("status", Link(Guid.Parse(reference)));
        var file = Path.Combine(_folder, "entry.md");
        File.WriteAllText(file, RecordFileWriter.Write(read.Document!, schema.Schema));
        return (path, file, entryId);
    }

    private static RecordScalar Link(Guid id) =>
        new("[zzitem](/objects/" + id.ToString("D") + "){.name guid=" + id.ToString("D") + "}");

    private static int DraftCount(string project)
    {
        var listed = ProposalCommands.List(new(project, "0.1.0"));
        return listed.Succeeded ? listed.Value!.Proposals.Count : 0;
    }

    private static RecordImportRefusal DoomedRefusal(RecordImportResponse response) =>
        Assert.Single(response.Refusals, row => row.Field == "status");

    [Fact]
    public void AValueTheRunnerWouldRefuseIsRefusedInTheDryRunWithItsFieldAndCode()
    {
        var (project, file, _) = Fixture(wrongList: true);

        var outcome = RecordImportCommand.Run(new(project, file, null, null, Limit: 25), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var refusal = DoomedRefusal(outcome.Value!);
        Assert.Equal(RefusalCodes.RecordImportChangeRefused, refusal.Code);
        Assert.Equal("LexSense", refusal.Class);
        Assert.NotNull(refusal.Object);
        Assert.Equal(1, outcome.Value!.RefusalCount);
        // The gloss edit, which the Runner takes, is still previewed.
        Assert.Equal("lexical/lexSense/setGloss", Assert.Single(outcome.Value.Operations).Kind);
    }

    [Fact]
    public void TheStageHoldsExactlyWhatTheDryRunPredictedAndRecordsTheRefusedCount()
    {
        var (project, file, _) = Fixture(wrongList: true);
        var dry = RecordImportCommand.Run(new(project, file, null, null, Limit: 25), TestActors.Person).Value!;

        var staged = RecordImportCommand.Run(new(project, file, "import-partial", null, Limit: 25), TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(dry.OperationCount, staged.Value!.OperationCount);
        Assert.Equal(dry.Operations.Select(item => item.OperationId), staged.Value.Operations.Select(item => item.OperationId));
        Assert.Equal(1, staged.Value.RefusalCount);
        var shown = ProposalCommands.Show(new(project, "0.1.0", staged.Value.ProposalId!), TestActors.Person);
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal(dry.OperationCount, shown.Value!.Operations.Count);
        Assert.Equal(1, shown.Value.RecordImportRefused);
        // An edit of an existing record leaves no new record incomplete.
        Assert.Null(shown.Value.RecordImportIncomplete);
        Assert.Null(staged.Value.Incomplete);
    }

    [Fact]
    public void AFullyStagedImportReadsZeroRefusedOnTheProposal()
    {
        var (project, file, _) = Fixture();

        var staged = RecordImportCommand.Run(new(project, file, "import-clean", null, Limit: 25), TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(0, staged.Value!.RefusalCount);
        Assert.Equal(0, ProposalCommands.Show(new(project, "0.1.0", staged.Value.ProposalId!), TestActors.Person).Value!.RecordImportRefused);
    }

    [Fact]
    public void StrictRefusesTheStageWhenAnyChangeIsRefusedAndMakesNoDraft()
    {
        var (project, file, _) = Fixture(wrongList: true);

        var outcome = RecordImportCommand.Run(new(project, file, "import-strict", Strict: true), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.RecordImportStrictRefused, outcome.Refusal!.Code);
        Assert.Equal("1", outcome.Refusal.Facts["refusals"]);
        Assert.Equal(0, DraftCount(project));
        // Strict does not change what a clean file stages, and the name was never taken.
        var clean = Fixture();
        Assert.True(RecordImportCommand.Run(new(clean.Project, clean.File, "import-strict", Strict: true), TestActors.Person).Succeeded);
    }

    [Fact]
    public void AnImporterRefusalHasTheExactChangeRefusedCode()
    {
        var (project, file, _) = Fixture(reference: Guid.NewGuid().ToString("D"));

        var outcome = RecordImportCommand.Run(new(project, file, null, null, Limit: 25), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(RefusalCodes.RecordImportChangeRefused, DoomedRefusal(outcome.Value!).Code);
        Assert.Equal("record-import.change-refused", DoomedRefusal(outcome.Value!).Code);
    }

    [Fact]
    public void ThePreviewCarriesTheFieldTheOldValueAndTheNewValueOfEachChange()
    {
        var (project, file, _) = Fixture();

        var response = RecordImportCommand.Run(new(project, file, null, null, Limit: 25), TestActors.Person).Value!;

        var change = Assert.Single(response.Changes!);
        Assert.Equal("LexSense", change.Class);
        Assert.Equal("gloss", change.Field);
        Assert.Equal("en", change.WritingSystem);
        Assert.Equal("zzgloss0", change.Old);
        Assert.Equal("zzedited", change.New);
        Assert.NotNull(change.Object);
    }

    [Fact]
    public void ProjectChangedBetweenThePreviewAndTheStageIsRefusedAndLeavesNoDraft()
    {
        var (project, file, entry) = Fixture();
        using var racing = RecordImportCommand.BeforeStage.Set(() =>
        {
            using var cache = new FwDataProjectLoader().LoadScratchCopy(project);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entry).SensesOS[1].Gloss
                    .set_String(cache.DefaultAnalWs, "changedlater"));
            new FwDataProjectLoader().SavePrivate(cache);
        });

        var outcome = RecordImportCommand.Run(new(project, file, "import-raced", null, Limit: 25), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.RecordImportChangedSincePreview, outcome.Refusal!.Code);
        Assert.DoesNotContain("draftNotDiscarded", outcome.Refusal.Facts.Keys);
        Assert.Equal(0, DraftCount(project));

        // The name is free, and the file made from the old state is now refused whole.
        racing.Dispose();
        var again = RecordImportCommand.Run(new(project, file, "import-raced", null, Limit: 25), TestActors.Person);
        Assert.Equal(RefusalCodes.RecordImportPlanRefused, again.Refusal!.Code);
        Assert.True(ProposalCommands.New(new(project, "0.1.0", "import-raced", "x"), TestActors.Person).Succeeded);
    }

    [Fact]
    public void ADryRunReportsOneRefusalPerWrongListChangeAndTheStageReportsTheSame()
    {
        var (project, file, _) = Fixture(senses: 4, wrongLists: 3);

        var dry = RecordImportCommand.Run(new(project, file, null, null, Limit: 25), TestActors.Person).Value!;
        var staged = RecordImportCommand.Run(new(project, file, "import-three-wrong", null, Limit: 25), TestActors.Person).Value!;

        Assert.Equal(3, dry.RefusalCount);
        Assert.All(dry.Changes!.Where(change => change.Field == "status"), change => Assert.Equal("refused", change.Status));
        Assert.Equal(3, dry.Changes!.Count(change => change.Field == "status" && change.RefusalCode == RefusalCodes.RecordImportChangeRefused));
        Assert.Equal(3, dry.Refusals.Count(row => row.Field == "status" && row.Code == RefusalCodes.RecordImportChangeRefused));
        Assert.Equal(dry.RefusalCount, staged.RefusalCount);
        Assert.Equal(dry.Refusals.Select(row => (row.Code, row.Field, row.Object)),
            staged.Refusals.Select(row => (row.Code, row.Field, row.Object)));
    }

    [Fact]
    public void TheFirstResponseIsCountsOnlyAndAPageListsWholeChangesWithTheirFieldAndValues()
    {
        Assert.Equal(25, RecordImportPaging.PageSize);
        var (project, file, _) = Fixture(senses: 8, editEvery: true);

        var summary = RecordImportCommand.Run(new(project, file), TestActors.Person).Value!;
        Assert.Equal(8, summary.ChangeCount);
        Assert.Null(summary.Changes);
        Assert.Empty(summary.Operations);
        Assert.Empty(summary.Refusals);
        Assert.Equal([new RecordImportCount("gloss", 8)], summary.ChangesByField!.Items);
        Assert.Equal(0, summary.ChangesByField.Omitted);
        Assert.Equal(summary.OperationCount, summary.OperationsByKind!.Items.Sum(item => item.Count));
        Assert.Equal(ResultPaging.Cursor(0), summary.NextCursor);
        Assert.True(Encoding.UTF8.GetByteCount(ProjectionJson.Serialize(summary)) <= RecordImportPaging.SummaryBytes);

        var page = RecordImportCommand.Run(new(project, file, null, summary.NextCursor), TestActors.Person).Value!;
        Assert.Null(page.NextCursor);
        Assert.Null(page.ChangesByField);
        Assert.Equal(8, page.Changes!.Count);
        Assert.Equal(8, page.Changes.Select(change => change.Object).Distinct().Count());
        Assert.All(page.Changes, change =>
        {
            Assert.Equal("gloss", change.Field);
            Assert.Equal("en", change.WritingSystem);
            Assert.StartsWith("zzgloss", change.Old, StringComparison.Ordinal);
            Assert.Equal("zzedited", change.New);
        });

        var limited = RecordImportCommand.Run(new(project, file, null, null, Limit: 3), TestActors.Person).Value!;
        Assert.Equal(3, limited.Changes!.Count);
        Assert.Equal(ResultPaging.Cursor(3), limited.NextCursor);
    }

    [Fact]
    public void AVeryLongDraftNameIsClippedInTheSummaryAndASingleChangeOver32KilobytesComesBackAloneAndWhole()
    {
        var (project, file, _) = Fixture(senses: 2);
        var huge = new string('x', 40_000);
        File.WriteAllText(file, File.ReadAllText(file).Replace("zzedited", huge, StringComparison.Ordinal));

        var staged = RecordImportCommand.Run(new(project, file, new string('d', 3000)), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.True(Encoding.UTF8.GetByteCount(ProjectionJson.Serialize(staged.Value)) <= RecordImportPaging.SummaryBytes);

        var page = RecordImportCommand.Run(new(project, file, null, null, Limit: 25), TestActors.Person).Value!;
        Assert.Single(page.Changes!);
        Assert.Equal(huge.Length, page.Changes![0].New!.Length);
        Assert.True(Encoding.UTF8.GetByteCount(ProjectionJson.Serialize(page)) > RecordImportPaging.PageBytes);
    }

    [Fact]
    public void AStageThatFailsAfterItsDraftWasMadeLeavesNoDraftAndTheNameCanBeUsedAgain()
    {
        var (project, file, entry) = Fixture();
        var draftsWhileStaging = -1;
        using var racing = RecordImportCommand.BeforeStage.Set(() =>
        {
            draftsWhileStaging = DraftCount(project);
            using var cache = new FwDataProjectLoader().LoadScratchCopy(project);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entry).SensesOS[1].Gloss
                    .set_String(cache.DefaultAnalWs, "changedlater"));
            new FwDataProjectLoader().SavePrivate(cache);
        });

        var failed = RecordImportCommand.Run(new(project, file, "import-reuse", null, Limit: 25), TestActors.Person);

        Assert.Equal(1, draftsWhileStaging);
        Assert.False(failed.Succeeded);
        Assert.DoesNotContain("draftNotDiscarded", failed.Refusal!.Facts.Keys);
        Assert.Equal(0, DraftCount(project));
        racing.Dispose();
        var made = ProposalCommands.New(new(project, "0.1.0", "import-reuse", "x"), TestActors.Person);
        Assert.True(made.Succeeded, made.Refusal?.Message);
        Assert.Equal(1, DraftCount(project));
    }

    [Fact]
    public void AFailedStageWhoseDraftCannotBeDiscardedNamesTheDraftAndTheDiscardRefusal()
    {
        var (project, file, _) = Fixture();
        // The Draft is gone by the time the stage reads it, so the stage fails and the discard has nothing to remove.
        using var discarding = RecordImportCommand.BeforeStage.Set(() =>
            Assert.True(ProposalCommands.DiscardNamedDraft(new(project, "0.1.0", "import-stuck", null), TestActors.Person).Succeeded));

        var failed = RecordImportCommand.Run(new(project, file, "import-stuck", null, Limit: 25), TestActors.Person);

        Assert.False(failed.Succeeded);
        Assert.Equal("import-stuck", failed.Refusal!.Facts["draftNotDiscarded"]);
        Assert.False(string.IsNullOrEmpty(failed.Refusal.Facts["discardRefusal"]));
        Assert.Contains("discard-draft", failed.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEmptyFileIsRefusedAsNamingNoRecordKindInTheDryRunAndTheStage()
    {
        var (project, _, _) = Fixture();
        var empty = Path.Combine(_folder, "empty.md");
        File.WriteAllText(empty, "");

        foreach (var draft in new string?[] { null, "import-empty-file" })
        {
            var outcome = RecordImportCommand.Run(new(project, empty, draft), TestActors.Person);
            Assert.False(outcome.Succeeded);
            Assert.Equal(RefusalCodes.RecordImportPlanRefused, outcome.Refusal!.Code);
            Assert.Equal("unknown-record-kind", outcome.Refusal.Facts["refusalKind"]);
        }
        Assert.Equal(0, DraftCount(project));
    }

    [Fact]
    public void AFileWithAByteOrderMarkImportsLikeOneWithout()
    {
        var (project, file, _) = Fixture();
        var marked = Path.Combine(_folder, "bom.md");
        File.WriteAllText(marked, File.ReadAllText(file), new UTF8Encoding(true));
        Assert.Equal(0xEF, File.ReadAllBytes(marked)[0]);

        var plain = RecordImportCommand.Run(new(project, file, null, null, Limit: 25), TestActors.Person);
        var withMark = RecordImportCommand.Run(new(project, marked, null, null, Limit: 25), TestActors.Person);

        Assert.True(withMark.Succeeded, withMark.Refusal?.Message);
        Assert.Equal(plain.Value!.Operations.Select(item => item.OperationId), withMark.Value!.Operations.Select(item => item.OperationId));
    }

    [Fact]
    public void TheSameFileTwiceAndASecondImportAfterStagingGiveTheSameOperations()
    {
        var (project, file, _) = Fixture();

        var first = RecordImportCommand.Run(new(project, file, "import-first", null, Limit: 25), TestActors.Person);
        var second = RecordImportCommand.Run(new(project, file, "import-second", null, Limit: 25), TestActors.Person);
        var dry = RecordImportCommand.Run(new(project, file, null, null, Limit: 25), TestActors.Person);

        Assert.True(first.Succeeded, first.Refusal?.Message);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.Equal(first.Value!.Operations.Select(item => item.OperationId), second.Value!.Operations.Select(item => item.OperationId));
        Assert.Equal(first.Value.Operations.Select(item => item.OperationId), dry.Value!.Operations.Select(item => item.OperationId));
        Assert.Equal(2, DraftCount(project));
        var taken = RecordImportCommand.Run(new(project, file, "import-first", null, Limit: 25), TestActors.Person);
        Assert.Equal("draft.name-collision", taken.Refusal!.Code);
        Assert.Equal(2, DraftCount(project));
    }

    [Fact]
    public void ASummaryStaysWithinTwoKilobytesAndAPageWithin32KilobytesWithoutShorteningAValue()
    {
        var (project, file, _) = Fixture(senses: 12);
        var longValue = new string('\u00e9', 4000);
        var text = File.ReadAllText(file);
        File.WriteAllText(file, text.Replace("zzedited", longValue, StringComparison.Ordinal)
            .Replace("zzgloss", new string('\u4e2d', 4000), StringComparison.Ordinal));

        var summary = RecordImportCommand.Run(new(project, file), TestActors.Person).Value!;
        Assert.True(Encoding.UTF8.GetByteCount(ProjectionJson.Serialize(summary)) <= RecordImportPaging.SummaryBytes);

        var seen = new List<RecordImportChange>();
        string? cursor = summary.NextCursor;
        var pages = 0;
        do
        {
            var response = RecordImportCommand.Run(new(project, file, null, cursor), TestActors.Person).Value!;
            Assert.True(Encoding.UTF8.GetByteCount(ProjectionJson.Serialize(response)) <= RecordImportPaging.PageBytes, "page " + pages);
            Assert.NotEmpty(response.Changes!);
            seen.AddRange(response.Changes!);
            cursor = response.NextCursor;
            pages++;
        }
        while (cursor is not null);
        Assert.True(pages > 1);
        Assert.Equal(12, seen.Count);
        Assert.All(seen, change => Assert.True(change.New!.Length >= 4000 && !change.New.Contains('\u2026')));
    }

    [Fact]
    public void ADoomedChangeIsMarkedRefusedWithItsCodeInTheChangesAndTheOthersAreStaged()
    {
        var (project, file, _) = Fixture(wrongList: true);

        var response = RecordImportCommand.Run(new(project, file, null, null, Limit: 25), TestActors.Person).Value!;

        Assert.Equal(2, response.Changes!.Count);
        var doomed = Assert.Single(response.Changes, change => change.Field == "status");
        Assert.Equal("refused", doomed.Status);
        Assert.Equal(RefusalCodes.RecordImportChangeRefused, doomed.RefusalCode);
        var fine = Assert.Single(response.Changes, change => change.Field == "gloss");
        Assert.Equal("staged", fine.Status);
        Assert.Null(fine.RefusalCode);
    }

    [Fact]
    public void ADryRunLeavesTheProjectFolderByteForByteAsItWasEvenWhenAChangeIsRefused()
    {
        var (project, file, _) = Fixture(wrongList: true);
        string Hashes() => string.Join("|", Directory.EnumerateFiles(Path.GetDirectoryName(project)!, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).Select(item => item + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(item)))));
        var before = Hashes();

        Assert.True(RecordImportCommand.Run(new(project, file), TestActors.Person).Succeeded);

        Assert.Equal(before, Hashes());
    }

    [Fact]
    public void StrictWithoutADraftNameIsRefusedAsAnInvalidArgument()
    {
        var (project, file, _) = Fixture();

        var outcome = RecordImportCommand.Run(new(project, file, Strict: true), TestActors.Person);

        Assert.Equal(RefusalCodes.RecordImportStrictNeedsDraft, outcome.Refusal!.Code);
        Assert.Equal(FailureReason.InvalidArgument, outcome.Refusal.Reason);
    }

    [Fact]
    public void NoScratchCopyIsLeftAfterADryRunAStageARefusedFileOrAFailedRead()
    {
        var (project, file, _) = Fixture(wrongList: true);
        var root = Path.Combine(_folder, "scratch");
        using (MachineScope.UseTempRoot(root))
        {
            var located = ProjectStoreCommand.LocateProject(project).Value!;

            Assert.True(RecordImportCommand.Run(new(project, file), TestActors.Person).Succeeded);
            Assert.True(RecordImportCommand.Run(new(project, file, "import-scratch"), TestActors.Person).Succeeded);
            File.WriteAllText(Path.Combine(_folder, "unknown.md"), "");
            Assert.False(RecordImportCommand.Run(new(project, Path.Combine(_folder, "unknown.md")), TestActors.Person).Succeeded);
            Assert.Throws<InvalidOperationException>(() =>
                ProjectReadCache.ReadSaved<int>(located, (_, _) => throw new InvalidOperationException("forced")));
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(ScratchCopies.TempScratchRoot(root)));
    }

    [Fact]
    public void ANewObjectWithADoomedFieldStagesOnlyWhatTheScratchCopyAcceptedAndTheStageAgrees()
    {
        var (project, file, _) = Fixture(wrongList: true);
        var text = File.ReadAllText(file);
        var dry = RecordImportCommand.Run(new(project, file, null, null, Limit: 25), TestActors.Person).Value!;

        var staged = RecordImportCommand.Run(new(project, file, "import-dependents", null, Limit: 25), TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(dry.OperationCount, staged.Value!.OperationCount);
        Assert.Equal(dry.RefusalCount, staged.Value.RefusalCount);
        Assert.Contains("status", text, StringComparison.Ordinal);
        Assert.All(staged.Value.Changes!.Where(change => change.Status == "refused"),
            change => Assert.NotNull(change.RefusalCode));
    }

    [Fact]
    public void SingleFileSummaryWithLongIncompleteFieldsStaysWithinTwoKilobytes()
    {
        var longMissing = new string('é', 400);
        var longPath = new string('語', 200) + ".md";
        var incomplete = new RecordImportIncomplete(1,
            [new RecordImportIncompleteRecord(longPath, "-AAAAAAAAAAAAAAAAAAAAAA", 3, [longMissing, longMissing + "2", longMissing + "3"])]);

        var response = RecordImportCommand.SummaryOf(
            "draft", "lexiconEntry", "-AAAAAAAAAAAAAAAAAAAAAA", "new",
            [], [], [], new string('d', 120), "proposal/AAAAAAAAAAAAAAAAAAAAAA", "cDA", incomplete);

        var bytes = ProjectionJson.ToUtf8Bytes(response).Length;
        Assert.True(bytes <= RecordImportPaging.SummaryBytes, $"Summary was {bytes} bytes (limit {RecordImportPaging.SummaryBytes}).");
        Assert.NotNull(response.Incomplete);
        Assert.Equal(1, response.Incomplete!.Count);
    }
}
