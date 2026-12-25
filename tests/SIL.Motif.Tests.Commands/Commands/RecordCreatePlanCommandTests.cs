using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Records;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using SIL.TextEditing.Markdown.Records;
using SIL.TextEditing.Project;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A record file with no base and a GUID the project lacks is planned as a create, shown in a dry run, and never staged.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class RecordCreatePlanCommandTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _folder = MachineScope.UniqueScratch("motif-create-");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); }
        catch (IOException) { }
    }

    internal static void FreshGuids(RecordObject item, Dictionary<Guid, Guid> renamed)
    {
        if (item.Guid is { } old) item.Guid = renamed[old] = Guid.NewGuid();
        foreach (var field in item.Fields)
        {
            if (field.Value is RecordObject child) FreshGuids(child, renamed);
            else if (field.Value is RecordList list)
                foreach (var entry in list.Items.OfType<RecordObject>()) FreshGuids(entry, renamed);
        }
    }

    /// <summary>Writes <paramref name="document"/> with every object GUID renamed, and every link to one renamed with it.</summary>
    internal static string WriteRenamed(RecordDocument document, ProjectRecordSchemaResult schema, Guid? record = null, bool repeatsExisting = false)
    {
        var renamed = new Dictionary<Guid, Guid>();
        var root = document.Data.Guid!.Value;
        FreshGuids(document.Data, renamed);
        if (record is { } made) { renamed[root] = made; document.Data.Guid = made; }
        var text = RecordFileWriter.Write(document, schema.Schema);
        foreach (var pair in renamed) text = text.Replace(pair.Key.ToString("D"), pair.Value.ToString("D"), StringComparison.OrdinalIgnoreCase);
        // Most tests need a new entry, so the template's glosses change unless a test wants the repeat.
        return repeatsExisting ? text : text.Replace("zzcompgloss", "zzcompglossnew", StringComparison.Ordinal).Replace("zzgloss", "zzglossnew", StringComparison.Ordinal);
    }

    /// <summary>A saved project with one entry, and a file that would create a second entry like it.</summary>
    private (string Project, string File, Guid Guid) Fixture(Guid? guid = null, bool withBase = false, bool repeatsExisting = false)
    {
        Directory.CreateDirectory(_folder);
        using var cache = pristine.NewScratch();
        Guid entryId = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            entryId = entry.Guid;
            var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = form;
            form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            form.Form.set_String(cache.DefaultVernWs, "zzword");
            var pos = services.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
            pos.Name.set_String(cache.DefaultAnalWs, "zznoun");
            var msa = services.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            msa.PartOfSpeechRA = pos;
            var sense = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.MorphoSyntaxAnalysisRA = msa;
            sense.Gloss.set_String(cache.DefaultAnalWs, "zzgloss");
        });
        new FwDataProjectLoader().SavePrivate(cache);
        var schema = ProjectRecordSchema.Generate(cache, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(cache, schema);
        var read = RecordFileReader.Read(exporter.Export(entryId).Text!, schema.Schema, exporter.CreateReadOptions());
        Assert.False(read.HasErrors);
        var made = guid ?? Guid.NewGuid();
        if (!withBase) read.Document!.Base = null;
        read.Document!.Data["head-word"] = null;
        read.Document.Data["homograph-number"] = null;
        var file = Path.Combine(_folder, "create.md");
        File.WriteAllText(file, WriteRenamed(read.Document, schema, made, repeatsExisting));
        return (cache.ProjectId.Path, file, made);
    }

    private static int DraftCount(string project)
    {
        var listed = ProposalCommands.List(new(project, "0.1.0"));
        return listed.Succeeded ? listed.Value!.Proposals.Count : 0;
    }

    [Fact]
    public void ADryRunShowsACreateWithItsFieldsAndWritesNothing()
    {
        var (project, file, guid) = Fixture();
        var before = Directory.EnumerateFiles(Path.GetDirectoryName(project)!, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => path + ":" + new FileInfo(path).Length).ToList();

        var outcome = RecordImportCommand.Run(new(project, file, null, null, Limit: 25), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var response = outcome.Value!;
        Assert.Equal("dryRun", response.Mode);
        Assert.Equal("new", response.BaseVerdict);
        Assert.Equal("lexicon/entry", response.RecordKind);
        Assert.Equal(CanonicalId.FromGuid(guid).Value, response.RecordId);
        Assert.True(response.ChangeCount > 0);
        Assert.True(response.OperationCount > 0);
        Assert.Equal(0, response.RefusalCount);
        Assert.NotEmpty(response.Changes!);
        Assert.Equal(before, Directory.EnumerateFiles(Path.GetDirectoryName(project)!, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => path + ":" + new FileInfo(path).Length).ToList());
    }

    [Fact]
    public void StagingACreatedEntryMakesOneDraft()
    {
        var (project, file, _) = Fixture();

        var outcome = RecordImportCommand.Run(new(project, file, "create-draft"), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(1, DraftCount(project));
    }

    [Fact]
    public void StagingACreatedEntryThatRepeatsAnExistingOneIsRefusedAsADuplicate()
    {
        var (project, file, _) = Fixture(repeatsExisting: true);

        var outcome = RecordImportCommand.Run(new(project, file, "create-draft"), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Contains("already has the form 'zzword'", outcome.Refusal!.Message);
        Assert.Equal(0, DraftCount(project));
    }

    [Fact]
    public void AGuidAnotherOpenDraftAlreadyNamesIsRefusedAtStageAsPending()
    {
        var (project, file, guid) = Fixture();
        Assert.True(ProposalCommands.New(new(project, "0.1.0", "earlier", null), TestActors.Person).Succeeded);
        var saved = ProjectStoreCommand.Run(project, MotifProductVersion.CurrentText, (database, _) =>
        {
            new ProposalRepository(database).SaveDraft("earlier", "{\"creates\":\"" + CanonicalId.FromGuid(guid).Value + "\"}");
            return CommandOutcome<string>.Success("saved");
        });
        Assert.True(saved.Succeeded, saved.Refusal?.Message);

        var outcome = RecordImportCommand.Run(new(project, file, "later"), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.RecordImportGuidPending, outcome.Refusal!.Code);
        Assert.Equal("earlier", outcome.Refusal.Facts["proposal"]);
        // The dry run does not look at pending work: only a stage can collide with it.
        Assert.True(RecordImportCommand.Run(new(project, file), TestActors.Person).Succeeded);
    }

    [Fact]
    public void WhenTheStoreIsBusyTheStageIsRefusedAsBusyAndStagesOnceItIsFree()
    {
        var (project, file, _) = Fixture();
        // A real store first: an empty database file with no use lock is a different refusal, not a busy one.
        Assert.True(ProposalCommands.New(new(project, "0.1.0", "seed", null), TestActors.Person).Succeeded);
        var databasePath = ProjectDatabaseCatalog.DatabasePathFor(new ProjectLocator(Path.GetFullPath(project), Path.GetFileNameWithoutExtension(project)));
        using var shortTimeout = TestPoints.ShortBusyTimeout.Set(databasePath);
        using var holder = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + databasePath + ";Pooling=False");
        holder.Open();
        using var begin = holder.CreateCommand();
        begin.CommandText = "BEGIN EXCLUSIVE";
        begin.ExecuteNonQuery();

        var outcome = RecordImportCommand.Run(new(project, file, "later"), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal("project.busy", outcome.Refusal!.Code);
        begin.CommandText = "ROLLBACK";
        begin.ExecuteNonQuery();
        holder.Close();
        Assert.Equal(1, DraftCount(project));
        var retried = RecordImportCommand.Run(new(project, file, "later"), TestActors.Person);
        Assert.True(retried.Succeeded, retried.Refusal?.Code + " " + retried.Refusal?.Message);
        Assert.Equal(2, DraftCount(project));
    }

    /// <summary>Damages a real store the way a partial restore or a stray write would: a dropped table, or a file that is no database.</summary>
    internal static void DamageStore(string project, string kind)
    {
        var databasePath = ProjectDatabaseCatalog.DatabasePathFor(new ProjectLocator(Path.GetFullPath(project), Path.GetFileNameWithoutExtension(project)));
        if (kind == "not-a-database") { File.WriteAllBytes(databasePath, new byte[200]); return; }
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + databasePath + ";Pooling=False");
        connection.Open();
        using var drop = connection.CreateCommand();
        drop.CommandText = "DROP TABLE ProposalRevisions";
        drop.ExecuteNonQuery();
    }

    /// <summary>Makes the seeded Draft's content not JSON, and returns its proposal id.</summary>
    internal static string DamageSeedDraft(string project)
    {
        var databasePath = ProjectDatabaseCatalog.DatabasePathFor(new ProjectLocator(Path.GetFullPath(project), Path.GetFileNameWithoutExtension(project)));
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + databasePath + ";Pooling=False");
        connection.Open();
        using var damage = connection.CreateCommand();
        damage.CommandText = "UPDATE Proposals SET DraftJson = 'not json {' WHERE DraftName = 'seed'; SELECT ProposalId FROM Proposals WHERE DraftName = 'seed';";
        return (string)damage.ExecuteScalar()!;
    }

    [Fact]
    public void ADraftThatDoesNotParseRefusesTheStageNamingTheDraft()
    {
        var (project, file, _) = Fixture();
        Assert.True(ProposalCommands.New(new(project, "0.1.0", "seed", null), TestActors.Person).Succeeded);
        var proposalId = DamageSeedDraft(project);

        var outcome = RecordImportCommand.Run(new(project, file, "later"), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.RecordImportGuidPendingUnchecked, outcome.Refusal!.Code);
        Assert.Contains(proposalId, outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Repair or discard", outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(proposalId, outcome.Refusal.Facts["draftProposal"]);
    }

    [Theory]
    [InlineData("dropped-table")]
    [InlineData("not-a-database")]
    public void WhenTheStoreCannotBeReadTheStageIsRefusedAsUncheckedNotSkipped(string damage)
    {
        var (project, file, _) = Fixture();
        Assert.True(ProposalCommands.New(new(project, "0.1.0", "seed", null), TestActors.Person).Succeeded);
        DamageStore(project, damage);

        var outcome = RecordImportCommand.Run(new(project, file, "later"), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.RecordImportGuidPendingUnchecked, outcome.Refusal!.Code);
        Assert.Equal("store.inconsistent", outcome.Refusal.Facts["storeRefusal"]);
    }

    [Fact]
    public void AZeroLengthStoreWithoutItsUseLockDoesNotBlockCreateStage()
    {
        var (project, file, _) = Fixture();
        var locator = new ProjectLocator(Path.GetFullPath(project), Path.GetFileNameWithoutExtension(project));
        var storePath = ProjectDatabaseCatalog.DatabasePathFor(locator);
        File.WriteAllBytes(storePath, []);

        var outcome = RecordImportCommand.Run(new(project, file, "later"), TestActors.Person);

        Assert.NotEqual(RefusalCodes.RecordImportGuidPendingUnchecked, outcome.Refusal?.Code);
    }

    [Fact]
    public void AGuidThatIsNotVersionFourFiveOrSevenIsRefusedWholeWithItsOwnCode()
    {
        var (project, file, _) = Fixture(Guid.Parse("0a1b2c3d-4e5f-1a7b-8c9d-0e1f2a3b4c5d"));

        var outcome = RecordImportCommand.Run(new(project, file, null, null, Limit: 25), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.RecordImportGuidInvalid, outcome.Refusal!.Code);
    }

    [Fact]
    public void AFileWhoseBaseCameFromALostRecordIsRecordGoneNotACreate()
    {
        var (project, file, _) = Fixture(withBase: true);
        // The file keeps its base, so it is an edit of a record the project does not have.

        var outcome = RecordImportCommand.Run(new(project, file, null, null, Limit: 25), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.RecordImportRecordGone, outcome.Refusal!.Code);
    }

    [Fact]
    public void AListItemCreateIsRefusedWholeAsNotCreatable()
    {
        Directory.CreateDirectory(_folder);
        using var cache = pristine.NewScratch();
        var schema = ProjectRecordSchema.Generate(cache, ProjectRecordSchema.ListItemOverlay);
        var document = new RecordDocument("lists/item") { Data = new RecordObject { Guid = Guid.NewGuid(), Class = "CmPossibility" } };
        document.Data["name"] = new RecordAlternatives().Add("en", new RecordScalar("zznew"));
        var file = Path.Combine(_folder, "item.md");
        File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));

        var outcome = RecordImportCommand.Run(new(cache.ProjectId.Path, file), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.RecordImportCreateKindNotCreatable, outcome.Refusal!.Code);
        Assert.Equal("CreateKindNotCreatable", outcome.Refusal.Facts["refusalKind"]);
    }
}
