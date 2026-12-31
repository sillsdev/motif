using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Records;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using SIL.TextEditing.Markdown.Records;
using SIL.TextEditing.Project;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A folder of record files is planned, staged as one Proposal and read back, with each file's own row.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class RecordImportDirTests(
    PristineProjectFixture pristine,
    RecordImportDirTests.SharedRecordImportDirFixture shared)
    : IClassFixture<RecordImportDirTests.SharedRecordImportDirFixture>, IDisposable
{
    private const string Version = "0.1.0";
    private readonly string _root = MachineScope.UniqueScratch("motif-import-dir-");
    private string Folder => Path.Combine(_root, "records");

    public sealed class SharedRecordImportDirFixture : IDisposable
    {
        private const int MaxSeedEntries = 6;
        private readonly string _root = MachineScope.UniqueScratch("motif-import-dir-shared-");
        private readonly string _workDir;
        private readonly string _readOnlyDir;
        private readonly string _snapshotDir;
        private string? _fwDataName;
        private Guid[]? _entries;
        private LcmCache? _readOnlyCache;
        private ProjectRecordSchemaResult? _schema;
        private RecordReadOptions? _readOptions;
        private Dictionary<Guid, string>? _templates;
        private bool _ready;

        public SharedRecordImportDirFixture()
        {
            Directory.CreateDirectory(_root);
            _workDir = Path.Combine(_root, "work");
            _readOnlyDir = Path.Combine(_root, "read-only");
            _snapshotDir = Path.Combine(_root, "snapshot");
        }

        internal ProjectRecordSchemaResult Schema => _schema!;
        internal RecordReadOptions ReadOptions => _readOptions!;
        internal string TemplateText(Guid id) => _templates![id];

        internal Seed RestoreSeed(PristineProjectFixture pristine, int entries)
        {
            if (!_ready)
            {
                try
                {
                    var created = BuildSeeded(pristine, MaxSeedEntries);
                    _fwDataName = Path.GetFileName(created.Project);
                    _entries = created.Entries;
                    SnapshotDirectoryAtomic(Path.GetDirectoryName(created.Project)!, _snapshotDir);
                    QuiesceAndDelete(_readOnlyDir);
                    CopyDirectory(_snapshotDir, _readOnlyDir);
                    // Keep a separate read-only cache alive because ReadOptions queries KnownTags.
                    _readOnlyCache = new FwDataProjectLoader().LoadCache(Path.Combine(_readOnlyDir, _fwDataName));
                    var (schema, exporter) = Tools(_readOnlyCache);
                    _schema = schema;
                    _readOptions = exporter.CreateReadOptions();
                    _templates = _entries.ToDictionary(id => id, id => exporter.Export(id).Text!);
                    _ready = true;
                }
                catch
                {
                    _readOnlyCache?.Dispose();
                    _readOnlyCache = null;
                    QuiesceAndTryDelete(_readOnlyDir);
                    QuiesceAndTryDelete(_workDir);
                    TryDeleteDirectory(_snapshotDir);
                    throw;
                }
            }
            var path = RestoreDirectory(_snapshotDir, _workDir, _fwDataName!);
            return new(path, _entries!.Take(entries).ToArray());
        }

        private static Seed BuildSeeded(PristineProjectFixture pristine, int entries)
        {
            using var cache = pristine.NewScratch();
            var ids = new List<Guid>();
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var pos = services.GetInstance<IPartOfSpeechFactory>().Create();
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
                pos.Name.set_String(cache.DefaultAnalWs, "zznoun");
                for (var index = 0; index < entries; index++)
                {
                    var entry = services.GetInstance<ILexEntryFactory>().Create();
                    ids.Add(entry.Guid);
                    var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
                    entry.LexemeFormOA = form;
                    form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
                    form.Form.set_String(cache.DefaultVernWs, "zzword" + index);
                    var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                    entry.MorphoSyntaxAnalysesOC.Add(msa);
                    msa.PartOfSpeechRA = pos;
                    var sense = services.GetInstance<ILexSenseFactory>().Create();
                    entry.SensesOS.Add(sense);
                    sense.MorphoSyntaxAnalysisRA = msa;
                    sense.Gloss.set_String(cache.DefaultAnalWs, "zzgloss" + index);
                }
            });
            new FwDataProjectLoader().Save(cache);
            return new(cache.ProjectId.Path, ids.ToArray());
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

        internal static void QuiesceAllDatabases(string directory)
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
            QuiesceAllDatabases(directory);
            Directory.Delete(directory, recursive: true);
        }

        private static void QuiesceAndTryDelete(string directory)
        {
            if (!Directory.Exists(directory)) return;
            QuiesceAllDatabases(directory);
            TryDeleteDirectory(directory);
        }

        private static void TryDeleteDirectory(string directory)
        {
            try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            _readOnlyCache?.Dispose();
            _readOnlyCache = null;
            QuiesceAndTryDelete(_readOnlyDir);
            QuiesceAndTryDelete(_workDir);
            TryDeleteDirectory(_snapshotDir);
            TryDeleteDirectory(_root);
        }
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        SharedRecordImportDirFixture.QuiesceAllDatabases(_root);
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal sealed record Seed(string Project, Guid[] Entries);

    private Seed Seeded(int entries)
    {
        Directory.CreateDirectory(Folder);
        return shared.RestoreSeed(pristine, entries);
    }

    private static (ProjectRecordSchemaResult Schema, ProjectRecordExporter Exporter) Tools(LcmCache cache)
    {
        var schema = ProjectRecordSchema.Generate(cache, ProjectRecordSchema.LexiconEntryOverlay);
        return (schema, new ProjectRecordExporter(cache, schema));
    }

    /// <summary>An entry's export as a file, edited, or as a create when asNew.</summary>
    private string WriteFile(Seed seed, Guid entry, string name, Action<RecordDocument>? edit = null, bool asNew = false) =>
        WriteFromText(shared.TemplateText(entry), shared.Schema, shared.ReadOptions, name, edit, asNew);

    private string WriteFromText(string exportedText, ProjectRecordSchemaResult schema, RecordReadOptions readOptions,
        string name, Action<RecordDocument>? edit = null, bool asNew = false)
    {
        var read = RecordFileReader.Read(exportedText, schema.Schema, readOptions);
        Assert.False(read.HasErrors);
        var document = read.Document!;
        if (asNew)
        {
            document.Base = null;
            document.Data["head-word"] = null;
            document.Data["homograph-number"] = null;
        }
        edit?.Invoke(document);
        var path = Path.Combine(Folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, asNew ? RecordCreatePlanCommandTests.WriteRenamed(document, schema) : RecordFileWriter.Write(document, schema.Schema));
        return path;
    }

    private static void Regloss(RecordDocument document)
    {
        var sense = (RecordObject)((RecordList)document.Data["senses"]!).Items[0];
        ((RecordAlternatives)sense["gloss"]!).Add("en", new RecordScalar("zzedited"));
    }

    private RecordImportRequest Dry(Seed seed, string? draft = null, bool strict = false, string? cursor = null, bool? rows = null,
        bool? refusedOnly = null, string? report = null) =>
        new(seed.Project, null, draft, cursor, strict, DirPathOf(seed), rows, refusedOnly, report);

    private string DirPathOf(Seed seed) => Folder;

    private static Dictionary<string, RecordImportFileRow> AllRows(Seed seed, RecordImportRequest request)
    {
        var outcome = RecordImportCommand.Run(request with { Rows = true, Cursor = null }, TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!.Files!.ToDictionary(row => row.Path);
    }

    /// <summary>Creates, updates, stale, unchanged, unreadable and non-record files, plus ignored ones.</summary>
    private Seed MixedFolder()
    {
        var seed = Seeded(6);
        for (var index = 0; index < 3; index++) WriteFile(seed, seed.Entries[0], $"create{index}.fw.md", asNew: true);
        WriteFile(seed, seed.Entries[1], "sub/update1.fw.md", Regloss);
        WriteFile(seed, seed.Entries[2], "update2.fw.md", Regloss);
        WriteFile(seed, seed.Entries[3], "stale.fw.md", document => { Regloss(document); document.Base = "0000"; });
        WriteFile(seed, seed.Entries[4], "same.fw.md");
        WriteFile(seed, seed.Entries[5], "unreadable.fw.md");
        File.WriteAllText(Path.Combine(Folder, "notarecord.fw.md"), "just text\n");
        File.WriteAllText(Path.Combine(Folder, "readme.txt"), "ignored");
        File.WriteAllText(Path.Combine(Folder, ".hidden.fw.md"), "hidden");
        return seed;
    }

    /// <summary>Makes <c>unreadable.fw.md</c> fail to read until the returned scope is disposed.</summary>
    private IDisposable UnreadableFileLocked() => LockFile(Path.Combine(Folder, "unreadable.fw.md"));

    /// <summary>Holds the file open with no sharing, so another read of it fails on both systems.</summary>
    private static FileStream LockFile(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.None);

    [Fact]
    public void ADraftThatDoesNotParseRefusesAFolderStageNamingTheDraft()
    {
        var seed = Seeded(1);
        WriteFile(seed, seed.Entries[0], "create0.fw.md", asNew: true);
        Assert.True(ProposalCommands.New(new(seed.Project, "0.1.0", "seed", null), TestActors.Person).Succeeded);
        var proposalId = RecordCreatePlanCommandTests.DamageSeedDraft(seed.Project);

        var outcome = RecordImportCommand.Run(Dry(seed, "later"), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.RecordImportGuidPendingUnchecked, outcome.Refusal!.Code);
        Assert.Contains(proposalId, outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(proposalId, outcome.Refusal.Facts["draftProposal"]);
    }

    [Theory]
    [InlineData("dropped-table")]
    [InlineData("not-a-database")]
    public void WhenTheStoreCannotBeReadAFolderStageIsRefusedAsUncheckedNotSkipped(string damage)
    {
        var seed = Seeded(1);
        WriteFile(seed, seed.Entries[0], "create0.fw.md", asNew: true);
        Assert.True(ProposalCommands.New(new(seed.Project, "0.1.0", "seed", null), TestActors.Person).Succeeded);
        RecordCreatePlanCommandTests.DamageStore(seed.Project, damage);

        var outcome = RecordImportCommand.Run(Dry(seed, "later"), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.RecordImportGuidPendingUnchecked, outcome.Refusal!.Code);
        Assert.Equal("store.inconsistent", outcome.Refusal.Facts["storeRefusal"]);
    }

    [Fact]
    public void AFolderOfMixedFilesGivesOneRowEachAndStagesNothingInADryRun()
    {
        var seed = MixedFolder();
        using var locked = UnreadableFileLocked();

        var outcome = RecordImportCommand.Run(Dry(seed), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var dir = outcome.Value!.Dir!;
        Assert.Equal("dryRun", outcome.Value.Mode);
        Assert.Equal((9, 3, 2, 1, 3, 1), (dir.Files, dir.Created, dir.Updated, dir.Unchanged, dir.Refused, dir.Ignored));
        Assert.Null(outcome.Value.Files);
        Assert.True(ProjectionJson.ToUtf8Bytes(outcome.Value).Length <= RecordImportPaging.SummaryBytes);
        var rows = AllRows(seed, Dry(seed));
        Assert.Equal(["create0.fw.md", "create1.fw.md", "create2.fw.md", "notarecord.fw.md", "same.fw.md", "stale.fw.md", "sub/update1.fw.md",
            "unreadable.fw.md", "update2.fw.md"], rows.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(("created", "new"), (rows["create0.fw.md"].Status, rows["create0.fw.md"].BaseVerdict));
        Assert.Equal(("updated", "fresh"), (rows["sub/update1.fw.md"].Status, rows["sub/update1.fw.md"].BaseVerdict));
        Assert.Equal("unchanged", rows["same.fw.md"].Status);
        Assert.Equal(("refused", "stale", RefusalCodes.RecordImportPlanRefused), (rows["stale.fw.md"].Status, rows["stale.fw.md"].BaseVerdict, rows["stale.fw.md"].Code));
        Assert.Equal(RefusalCodes.RecordImportFileUnreadable, rows["unreadable.fw.md"].Code);
        Assert.Equal(RefusalCodes.RecordImportPlanRefused, rows["notarecord.fw.md"].Code);
        Assert.True(rows["create1.fw.md"].Operations > 0 && rows["update2.fw.md"].Operations > 0);
        Assert.Equal(0, ProposalCommands.List(new(seed.Project, Version)).Value?.Proposals.Count ?? 0);
    }

    [Fact]
    public void ARefusedFileDoesNotBlockTheRestAndTheStagedDraftHoldsTheOthers()
    {
        var seed = MixedFolder();
        using var locked = UnreadableFileLocked();
        var dry = RecordImportCommand.Run(Dry(seed), TestActors.Person).Value!;

        var staged = RecordImportCommand.Run(Dry(seed, "dir-1"), TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal("draft", staged.Value!.Mode);
        Assert.Equal(dry.OperationCount, staged.Value.OperationCount);
        Assert.Equal(dry.Dir!.Manifest, staged.Value.Dir!.Manifest);
        var shown = ProposalCommands.Show(new(seed.Project, Version, "dir-1"), TestActors.Person);
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Single(ProposalCommands.List(new(seed.Project, Version)).Value!.Proposals);
        Assert.Equal(staged.Value.OperationCount, shown.Value!.Operations.Count);
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("unreadable")]
    [InlineData("notarecord")]
    [InlineData("change")]
    public void StrictRefusesTheWholeFolderForEachKindOfRefusal(string kind)
    {
        var seed = Seeded(3);
        WriteFile(seed, seed.Entries[0], "good.fw.md", Regloss);
        FileStream? locked = null;
        switch (kind)
        {
            case "stale": WriteFile(seed, seed.Entries[1], "bad.fw.md", document => { Regloss(document); document.Base = "0000"; }); break;
            case "unreadable":
                WriteFile(seed, seed.Entries[1], "bad.fw.md");
                locked = LockFile(Path.Combine(Folder, "bad.fw.md"));
                break;
            case "notarecord": File.WriteAllText(Path.Combine(Folder, "bad.fw.md"), "nothing\n"); break;
            default:
                WriteFile(seed, seed.Entries[1], "bad.fw.md", document =>
                {
                    var sense = (RecordObject)((RecordList)document.Data["senses"]!).Items[0];
                    sense["gloss"] = new RecordAlternatives().Add("zz-nope", new RecordScalar("x"));
                    Regloss(document);
                });
                break;
        }
        using var holding = locked;
        var lenient = RecordImportCommand.Run(Dry(seed, "lenient"), TestActors.Person);
        Assert.True(lenient.Succeeded, lenient.Refusal?.Message);
        Assert.True(lenient.Value!.RefusalCount > 0, kind);

        var strict = RecordImportCommand.Run(Dry(seed, "strict", strict: true), TestActors.Person);

        Assert.False(strict.Succeeded, kind);
        Assert.Equal(RefusalCodes.RecordImportStrictRefused, strict.Refusal!.Code);
        Assert.Single(ProposalCommands.List(new(seed.Project, Version)).Value!.Proposals);
    }

    private static Action<RecordDocument> Gloss(string text) => document =>
    {
        var sense = (RecordObject)((RecordList)document.Data["senses"]!).Items[0];
        ((RecordAlternatives)sense["gloss"]!).Add("en", new RecordScalar(text));
    };

    [Fact]
    public void AFileWhoseOperationFailsUnexpectedlyIsRefusedAndTheRestOfTheFolderStages()
    {
        var seed = Seeded(3);
        WriteFile(seed, seed.Entries[0], "a.fw.md", Gloss("zzfirst"));
        WriteFile(seed, seed.Entries[1], "b.fw.md", Gloss("zzboom"));
        WriteFile(seed, seed.Entries[2], "c.fw.md", Gloss("zzthird"));
        using var probing = RecordImportCommand.ScratchProbe.Set(operation =>
        {
            if (operation.After?.GetRawText().Contains("zzboom", StringComparison.Ordinal) == true) throw new NotSupportedException("boom");
        });

        var rows = AllRows(seed, Dry(seed));

        Assert.Equal(("refused", RefusalCodes.RecordImportPlanRefused), (rows["b.fw.md"].Status, rows["b.fw.md"].Code));
        Assert.Equal("updated", rows["a.fw.md"].Status);
        Assert.Equal("updated", rows["c.fw.md"].Status);
        var staged = RecordImportCommand.Run(Dry(seed, "isolated"), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal((2, 1), (staged.Value!.Dir!.Updated, staged.Value.Dir.Refused));
    }

    [Theory]
    [InlineData("source")]
    [InlineData("revision")]
    [InlineData("licence")]
    public void AnOptionOverTwoHundredCharactersOrWithControlCharactersIsRefused(string option)
    {
        var seed = Seeded(1);
        WriteFile(seed, seed.Entries[0], "a.fw.md", Regloss);
        foreach (var value in new[] { new string('x', RecordImportPaging.MaxOptionLength + 1), "a\u001b[31mb" })
        {
            var request = Dry(seed) with
            {
                Source = option == "source" ? value : null,
                Revision = option == "revision" ? value : null,
                Licence = option == "licence" ? value : null,
            };
            Assert.Equal(RefusalCodes.RecordImportOptionInvalid, RecordImportCommand.Run(request, TestActors.Person).Refusal!.Code);
        }
    }

    [Fact]
    public void StrictDoesNotCountUnchangedFilesAsRefusals()
    {
        var seed = Seeded(2);
        WriteFile(seed, seed.Entries[0], "good.fw.md", Regloss);
        WriteFile(seed, seed.Entries[1], "same.fw.md");

        var strict = RecordImportCommand.Run(Dry(seed, "strict-ok", strict: true), TestActors.Person);

        Assert.True(strict.Succeeded, strict.Refusal?.Message);
        Assert.Equal(1, strict.Value!.Dir!.Unchanged);
    }

    private static void ApplyDraft(Seed seed, string draft)
    {
        DraftRationale.Author(seed.Project, draft, "Import records", "The records were edited and imported.");
        var finalized = DraftRationale.Finalize(new(seed.Project, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dryRun = DryRunJobRunner.Run(seed.Project, Version, finalized.Value!.ProposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        var applied = ProposalCommands.Apply(new(seed.Project, Version, finalized.Value.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    /// <summary>Changes a value the record file cannot show, which still changes the record's base.</summary>
    private static void EditWhatTheFileCannotShow(Seed seed, Guid entry)
    {
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(seed.Project)!;
        using var cache = loader.LoadCacheForWrite(seed.Project, cacheLease);
        var target = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entry);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => target.DateModified = target.DateModified.AddDays(1));
        loader.Save(cache);
    }

    [Fact]
    public void ImportingTheFolderAgainAfterApplyingItReadsCreatesAndTheUpdateAsUnchanged()
    {
        var seed = Seeded(3);
        for (var index = 0; index < 2; index++) WriteFile(seed, seed.Entries[0], $"create{index}.fw.md", asNew: true);
        WriteFile(seed, seed.Entries[1], "update.fw.md", Regloss);
        var staged = RecordImportCommand.Run(Dry(seed, "apply-me"), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal((2, 1), (staged.Value!.Dir!.Created, staged.Value.Dir.Updated));
        ApplyDraft(seed, "apply-me");

        var again = RecordImportCommand.Run(Dry(seed), TestActors.Person);

        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.Equal((3, 0, 0, 3, 0), (again.Value!.Dir!.Files, again.Value.Dir.Created, again.Value.Dir.Updated, again.Value.Dir.Unchanged, again.Value.Dir.Refused));
        var row = AllRows(seed, Dry(seed))["update.fw.md"];
        Assert.Equal(("unchanged", "unchanged", "already applied", null), (row.Status, row.BaseVerdict, row.Reason, row.Code));
        Assert.True(RecordImportCommand.Run(Dry(seed, "strict-again", strict: true), TestActors.Person).Refusal is { Code: RefusalCodes.RecordImportNothingToStage });
    }

    [Fact]
    public void AnAppliedUpdateFileStaysStaleWhenTheRecordChangedInAValueTheFileCannotShow()
    {
        var seed = Seeded(2);
        WriteFile(seed, seed.Entries[0], "update.fw.md", Regloss);
        Assert.True(RecordImportCommand.Run(Dry(seed, "apply-me"), TestActors.Person).Succeeded);
        ApplyDraft(seed, "apply-me");
        EditWhatTheFileCannotShow(seed, seed.Entries[0]);

        var again = AllRows(seed, Dry(seed))["update.fw.md"];

        Assert.Equal(("refused", "stale", RefusalCodes.RecordImportPlanRefused), (again.Status, again.BaseVerdict, again.Code));
    }

    [Fact]
    public void AnotherFileTextForTheSameRecordStaysStaleAfterTheFirstWasApplied()
    {
        var seed = Seeded(2);
        var other = WriteFile(seed, seed.Entries[0], "other.fw.md", document =>
        {
            var sense = (RecordObject)((RecordList)document.Data["senses"]!).Items[0];
            ((RecordAlternatives)sense["gloss"]!).Add("en", new RecordScalar("zzdifferent"));
        });
        var elsewhere = Path.Combine(_root, "elsewhere", "other.fw.md");
        Directory.CreateDirectory(Path.GetDirectoryName(elsewhere)!);
        File.Move(other, elsewhere);
        WriteFile(seed, seed.Entries[0], "update.fw.md", Regloss);
        Assert.True(RecordImportCommand.Run(Dry(seed, "apply-me"), TestActors.Person).Succeeded);
        ApplyDraft(seed, "apply-me");

        var rows = RecordImportCommand.Run(new(seed.Project, null, null, null, false, Path.GetDirectoryName(elsewhere), true), TestActors.Person);

        Assert.True(rows.Succeeded, rows.Refusal?.Message);
        var row = Assert.Single(rows.Value!.Files!);
        Assert.Equal(("refused", "stale"), (row.Status, row.BaseVerdict));
    }

    private static RecordScalar LinkToNothing()
    {
        var id = Guid.NewGuid().ToString("D");
        return new("[zzitem](/objects/" + id + "){.name guid=" + id + "}");
    }

    // One change applies and one is refused.
    private string WriteHalfRefused(Seed seed, string name)
    {
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(seed.Project)!;
        using var cache = loader.LoadCacheForWrite(seed.Project, cacheLease);
        var target = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.Entries[0]);
        var msa = target.MorphoSyntaxAnalysesOC.First();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            target.SensesOS.Add(sense);
            sense.MorphoSyntaxAnalysisRA = msa;
            sense.Gloss.set_String(cache.DefaultAnalWs, "zzsecond");
        });
        loader.Save(cache);
        var (schema, exporter) = Tools(cache);
        return WriteFromText(exporter.Export(seed.Entries[0]).Text!, schema, exporter.CreateReadOptions(), name, document =>
        {
            Regloss(document);
            var senses = ((RecordList)document.Data["senses"]!).Items;
            ((RecordObject)senses[^1]).Set("status", LinkToNothing());
        });
    }

    private static void AssertNoRowReadsAlreadyApplied(IEnumerable<RecordImportFileRow> rows) =>
        Assert.DoesNotContain(rows, row => row.Reason == "already applied");

    [Fact]
    public void AFolderWithARefusedChangeStillReadsStaleAfterItsApplyAndStrictRefusesIt()
    {
        var seed = Seeded(2);
        WriteHalfRefused(seed, "update.fw.md");
        var staged = RecordImportCommand.Run(Dry(seed, "apply-me"), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        ApplyDraft(seed, "apply-me");

        var rows = AllRows(seed, Dry(seed));

        AssertNoRowReadsAlreadyApplied(rows.Values);
        Assert.Equal(("refused", "stale"), (rows["update.fw.md"].Status, rows["update.fw.md"].BaseVerdict));
        Assert.Equal(RefusalCodes.RecordImportStrictRefused, RecordImportCommand.Run(Dry(seed, "strict-again", strict: true), TestActors.Person).Refusal!.Code);
    }

    [Fact]
    public void ASingleFileWithARefusedChangeStillReadsStaleAfterItsApply()
    {
        var seed = Seeded(2);
        var file = WriteHalfRefused(seed, "one.fw.md");
        Assert.True(RecordImportCommand.Run(new(seed.Project, file, "single"), TestActors.Person).Succeeded);
        ApplyDraft(seed, "single");

        var again = RecordImportCommand.Run(new(seed.Project, file, null), TestActors.Person);

        Assert.Equal(RefusalCodes.RecordImportPlanRefused, again.Refusal!.Code);
    }

    [Fact]
    public void ARemovedOperationLeavesTheAppliedFolderStale()
    {
        var seed = Seeded(3);
        WriteFile(seed, seed.Entries[0], "a.fw.md", Regloss);
        WriteFile(seed, seed.Entries[1], "b.fw.md", Regloss);
        Assert.True(RecordImportCommand.Run(Dry(seed, "apply-me"), TestActors.Person).Succeeded);
        var operations = ProposalCommands.Show(new(seed.Project, Version, "apply-me"), TestActors.Person).Value!.Operations;
        Assert.True(operations.Count >= 2);
        var removed = ProposalCommands.RemoveOperations(new RemoveOperationsRequest(seed.Project, Version, "apply-me",
            [operations[0].OperationId], Force: true), TestActors.Person);
        Assert.True(removed.Succeeded, removed.Refusal?.Message);
        ApplyDraft(seed, "apply-me");

        var rows = AllRows(seed, Dry(seed));

        AssertNoRowReadsAlreadyApplied(rows.Values);
        Assert.Equal(0, RecordImportCommand.Run(Dry(seed), TestActors.Person).Value!.Dir!.Unchanged);
    }

    [Theory]
    [InlineData("en", "zzamended")]
    [InlineData("fr", "zzextra")]
    public void AnAmendedOrExtendedDraftLeavesTheAppliedFileStale(string ws, string text)
    {
        var seed = Seeded(2);
        var file = WriteFile(seed, seed.Entries[0], "one.fw.md", Regloss);
        Assert.True(RecordImportCommand.Run(new(seed.Project, file, "single"), TestActors.Person).Succeeded);
        var gloss = ProposalCommands.Show(new(seed.Project, Version, "single"), TestActors.Person).Value!.Operations
            .First(operation => operation.Kind == SIL.Motif.Runner.Operations.LexicalSenseOperationKinds.SetGloss);
        var added = ProposalCommands.AddSetGloss(new AddSetGlossRequest(seed.Project, Version, "single", gloss.Target!, ws, text), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        ApplyDraft(seed, "single");

        var again = RecordImportCommand.Run(new(seed.Project, file, null), TestActors.Person);

        Assert.Equal(RefusalCodes.RecordImportPlanRefused, again.Refusal!.Code);
    }

    [Fact]
    public void ASingleFileDraftReimportedWithDirAfterItsApplyReadsAlreadyApplied()
    {
        var seed = Seeded(2);
        var file = WriteFile(seed, seed.Entries[0], "update.fw.md", Regloss);
        Assert.True(RecordImportCommand.Run(new(seed.Project, file, "single"), TestActors.Person).Succeeded);
        ApplyDraft(seed, "single");

        var row = AllRows(seed, Dry(seed))["update.fw.md"];

        Assert.Equal(("unchanged", "already applied"), (row.Status, row.Reason));
    }

    [Fact]
    public void ASingleFileImportedAgainAfterItsApplyReadsUnchangedAndAlreadyApplied()
    {
        var seed = Seeded(2);
        var file = WriteFile(seed, seed.Entries[0], "one.fw.md", Regloss);
        var staged = RecordImportCommand.Run(new(seed.Project, file, "single"), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        ApplyDraft(seed, "single");

        var again = RecordImportCommand.Run(new(seed.Project, file, null), TestActors.Person);

        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.Equal(("unchanged", true, 0), (again.Value!.BaseVerdict, again.Value.AlreadyApplied, again.Value.OperationCount));
        Assert.Equal(RefusalCodes.RecordImportNothingToStage,
            RecordImportCommand.Run(new(seed.Project, file, "single-again"), TestActors.Person).Refusal!.Code);

        EditWhatTheFileCannotShow(seed, seed.Entries[0]);
        var stale = RecordImportCommand.Run(new(seed.Project, file, null), TestActors.Person);
        Assert.Equal(RefusalCodes.RecordImportPlanRefused, stale.Refusal!.Code);
    }

    [Fact]
    public void AVeryLongDraftNameIsClippedSoTheFolderSummaryStaysWithinTwoKilobytes()
    {
        var seed = Seeded(1);
        WriteFile(seed, seed.Entries[0], "create0.fw.md", asNew: true);

        var outcome = RecordImportCommand.Run(Dry(seed, new string('d', 3000)), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.True(ProjectionJson.ToUtf8Bytes(outcome.Value!).Length <= RecordImportPaging.SummaryBytes);
    }

    [Fact]
    public void TheSameFolderUnderASecondDraftNameRefusesEveryCreateAsGuidPending()
    {
        var seed = Seeded(1);
        for (var index = 0; index < 2; index++) WriteFile(seed, seed.Entries[0], $"create{index}.fw.md", asNew: true);
        Assert.True(RecordImportCommand.Run(Dry(seed, "first"), TestActors.Person).Succeeded);

        var second = RecordImportCommand.Run(Dry(seed, "second"), TestActors.Person);

        Assert.False(second.Succeeded);
        Assert.Equal(RefusalCodes.RecordImportGuidPending, second.Refusal!.Code);
        Assert.Single(ProposalCommands.List(new(seed.Project, Version)).Value!.Proposals);
        WriteFile(seed, seed.Entries[0], "create2.fw.md", asNew: true);
        var mixed = RecordImportCommand.Run(Dry(seed, "third"), TestActors.Person);
        Assert.True(mixed.Succeeded, mixed.Refusal?.Message);
        Assert.Equal((1, 2), (mixed.Value!.Dir!.Created, mixed.Value.Dir.Refused));
    }

    [Fact]
    public void TwoFilesAboutOneRecordAreBothRefusedAsRecordTwice()
    {
        var seed = Seeded(2);
        WriteFile(seed, seed.Entries[0], "a.fw.md", Regloss);
        WriteFile(seed, seed.Entries[0], "b.fw.md", Regloss);
        WriteFile(seed, seed.Entries[1], "c.fw.md", Regloss);

        var rows = AllRows(seed, Dry(seed));

        Assert.Equal(RefusalCodes.RecordImportRecordTwice, rows["a.fw.md"].Code);
        Assert.Equal(RefusalCodes.RecordImportRecordTwice, rows["b.fw.md"].Code);
        Assert.Equal("updated", rows["c.fw.md"].Status);
    }

    [Fact]
    public void ANewObjectGuidUsedInTwoFilesRefusesBothAsDuplicateInBatch()
    {
        var seed = Seeded(1);
        var first = WriteFile(seed, seed.Entries[0], "a.fw.md", asNew: true);
        var text = File.ReadAllText(first);
        var root = new Regex("guid: \"?([0-9a-f-]{36})").Match(text).Groups[1].Value;
        File.WriteAllText(Path.Combine(Folder, "b.fw.md"), text.Replace(root, Guid.NewGuid().ToString("D"), StringComparison.OrdinalIgnoreCase));
        WriteFile(seed, seed.Entries[0], "c.fw.md", asNew: true);

        var rows = AllRows(seed, Dry(seed));

        Assert.Equal(RefusalCodes.RecordImportGuidDuplicateInBatch, rows["a.fw.md"].Code);
        Assert.Equal(RefusalCodes.RecordImportGuidDuplicateInBatch, rows["b.fw.md"].Code);
        Assert.Equal("created", rows["c.fw.md"].Status);
    }

    [Fact]
    public void RowPagesAreBoundedAndARefusedOnlyPageListsJustTheRefusedRows()
    {
        var seed = MixedFolder();
        using var locked = UnreadableFileLocked();

        var beyond = RecordImportCommand.Run(Dry(seed, cursor: ResultPaging.Cursor(200), rows: true), TestActors.Person);
        var refused = RecordImportCommand.Run(Dry(seed, rows: true, refusedOnly: true), TestActors.Person);
        var summary = RecordImportCommand.Run(Dry(seed), TestActors.Person);

        Assert.Empty(beyond.Value!.Files!);
        Assert.Null(beyond.Value.NextCursor);
        Assert.Equal(3, refused.Value!.Files!.Count);
        Assert.All(refused.Value.Files, row => Assert.Equal("refused", row.Status));
        Assert.Null(summary.Value!.NextCursor);
    }

    [Fact]
    public void TheSummaryListsNoRowsAndStaysWithinTwoKilobytesWhateverManyLongNamedFilesAreRefused()
    {
        var seed = Seeded(1);
        for (var index = 0; index < 12; index++)
            File.WriteAllText(Path.Combine(Folder, new string('n', 80) + index + ".fw.md"), "text of no record\n");

        var outcome = RecordImportCommand.Run(Dry(seed), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(12, outcome.Value!.Dir!.Refused);
        Assert.True(ProjectionJson.ToUtf8Bytes(outcome.Value).Length <= RecordImportPaging.SummaryBytes);
    }

    [Fact]
    public void ARowPageHoldsTwentyFiveRowsByDefaultAndFewerWhenItWouldPassTheByteCeiling()
    {
        var seed = Seeded(1);
        for (var index = 0; index < 150; index++)
            File.WriteAllText(Path.Combine(Folder, new string('n', 200) + index.ToString("D3") + ".fw.md"), "text of no record\n");

        var byDefault = RecordImportCommand.Run(Dry(seed, rows: true), TestActors.Person).Value!;
        Assert.Equal(25, byDefault.Files!.Count);
        Assert.Equal(ResultPaging.Cursor(25), byDefault.NextCursor);

        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = RecordImportCommand.Run(Dry(seed, cursor: cursor, rows: true) with { Limit = 200 }, TestActors.Person).Value!;
            Assert.True(ProjectionJson.ToUtf8Bytes(page).Length <= RecordImportPaging.PageBytes);
            Assert.NotEmpty(page.Files!);
            Assert.All(page.Files!, row => Assert.Equal(203 + ".fw.md".Length, row.Path.Length));
            seen.AddRange(page.Files!.Select(row => row.Path));
            cursor = page.NextCursor;
        }
        while (cursor is not null);
        Assert.Equal(150, seen.Distinct().Count());
    }

    [Fact]
    public void TheReportRowsAreReturnedForTheHostAndAnExistingReportFileIsNotReplaced()
    {
        var seed = MixedFolder();
        using var locked = UnreadableFileLocked();
        var report = Path.Combine(_root, "report.jsonl");

        var outcome = RecordImportCommand.Run(Dry(seed, report: report), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.False(File.Exists(report));
        Assert.Equal(9, outcome.Value!.ReportRows!.Count);
        File.WriteAllText(report, "kept");
        Assert.Equal(RefusalCodes.RecordExportOutputUnwritable, RecordImportCommand.Run(Dry(seed, report: report), TestActors.Person).Refusal!.Code);
    }

    [Fact]
    public void TheProposalKeepsTheOptionsAndTheTextOfEveryStagedFile()
    {
        var seed = Seeded(1);
        WriteFile(seed, seed.Entries[0], "a.fw.md", Regloss);

        var staged = RecordImportCommand.Run(Dry(seed, "kept") with { Source = "synthetic", Revision = "r1", Licence = "CC0" }, TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(("synthetic", "r1", "CC0"), (staged.Value!.Dir!.Source, staged.Value.Dir.Revision, staged.Value.Dir.Licence));
        var json = ProposalCommands.Show(new(seed.Project, Version, "kept"), TestActors.Person).Value!;
        var text = System.Text.Json.JsonSerializer.Serialize(json);
        Assert.Contains("zzedited", text, StringComparison.Ordinal);
        Assert.Contains("synthetic", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowGroupsAStagedFolderByRecordWithSortAndRefusedFilter()
    {
        var seed = MixedFolder();
        using var locked = UnreadableFileLocked();
        Assert.True(RecordImportCommand.Run(Dry(seed, "grouped"), TestActors.Person).Succeeded);

        var plain = ProposalCommands.Show(new(seed.Project, Version, "grouped"), TestActors.Person).Value!;
        var grouped = ProposalCommands.Show(new(seed.Project, Version, "grouped", Records: new ShowRecordGrouping()), TestActors.Person).Value!;

        Assert.Empty(grouped.Operations);
        Assert.Null(grouped.ExtensionsJson);
        Assert.Equal(plain.Operations.Count, grouped.OperationTotal);
        Assert.Equal(9, grouped.Records!.Count);
        Assert.Equal((3, 2, 1, 3), (grouped.Records.Count(row => row.Change == "create"), grouped.Records.Count(row => row.Change == "update"),
            grouped.Records.Count(row => row.Change == "unchanged"), grouped.Records.Count(row => row.Change == "refused")));
        Assert.Equal(plain.Operations.Count, grouped.Records.Sum(row => row.Operations ?? 0));
        Assert.All(grouped.Records.Where(row => row.Change is "create" or "update"), row => Assert.True(row.Operations > 0));
        Assert.All(grouped.Records, row => Assert.False(row.HasBatchEdges));
        Assert.Equal(grouped.Records.Count(row => row.Change == "refused"),
            ProposalCommands.Show(new(seed.Project, Version, "grouped", Records: new ShowRecordGrouping("path", true)), TestActors.Person).Value!.Records!.Count);
        var byKind = ProposalCommands.Show(new(seed.Project, Version, "grouped", Records: new ShowRecordGrouping("kind")), TestActors.Person).Value!.Records!;
        Assert.Equal(byKind.OrderBy(row => row.Kind, StringComparer.Ordinal).Select(row => row.Kind), byKind.Select(row => row.Kind));
        var page = grouped.Window(0, 4);
        Assert.Equal((4, 9, SIL.Motif.Contract.Responses.ResultPaging.Cursor(4)), (page.Records!.Count, page.RecordTotal, page.NextCursor));
    }

    [Fact]
    public void ShowByRecordRefusesAProposalThatIsNotARecordImportAndAnUnknownOrder()
    {
        var seed = MixedFolder();
        using var locked = UnreadableFileLocked();
        Assert.True(RecordImportCommand.Run(Dry(seed, "grouped"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.New(new(seed.Project, Version, "plain", "Not an import"), TestActors.Person).Succeeded);

        var plain = ProposalCommands.Show(new(seed.Project, Version, "plain", Records: new ShowRecordGrouping()), TestActors.Person);
        var order = ProposalCommands.Show(new(seed.Project, Version, "grouped", Records: new ShowRecordGrouping("headword")), TestActors.Person);

        Assert.Equal(RefusalCodes.ProposalNoRecordImport, plain.Refusal!.Code);
        Assert.Equal(RefusalCodes.ProposalRecordSortUnknown, order.Refusal!.Code);
        var ungrouped = ProposalCommands.Show(new(seed.Project, Version, "plain"), TestActors.Person).Value!;
        Assert.Null(ungrouped.Records);
        JsonAssert.LacksKey(ProjectionJson.Serialize(ungrouped), "records");
    }

    [Fact]
    public void AFileAndAFolderTogetherOrNeitherAreRefusedAndEmptyAndMissingFoldersHaveTheirOwnCodes()
    {
        var seed = Seeded(1);
        Assert.Equal(RefusalCodes.RecordImportFileOrDir,
            RecordImportCommand.Run(new(seed.Project, "a.md", DirPath: Folder), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.RecordImportFileOrDir, RecordImportCommand.Run(new(seed.Project, null), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.RecordImportDirEmpty, RecordImportCommand.Run(Dry(seed), TestActors.Person).Refusal!.Code);
        File.WriteAllText(Path.Combine(Folder, "x.txt"), "x");
        Assert.Equal(RefusalCodes.RecordImportDirEmpty, RecordImportCommand.Run(Dry(seed), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.RecordImportDirUnreadable,
            RecordImportCommand.Run(new(seed.Project, null, DirPath: Path.Combine(_root, "missing")), TestActors.Person).Refusal!.Code);
    }

    [Fact]
    public void AFolderOverTheFileCapIsRefusedBeforeAnythingIsRead()
    {
        Directory.CreateDirectory(Folder);
        for (var index = 0; index <= RecordImportPaging.MaxFiles; index++) File.WriteAllText(Path.Combine(Folder, index + ".fw.md"), "");

        var outcome = RecordImportCommand.Run(new("missing.fwdata", null, DirPath: Folder), TestActors.Person);

        Assert.Equal(RefusalCodes.RecordImportBatchTooLarge, outcome.Refusal!.Code);
        Assert.Equal((RecordImportPaging.MaxFiles + 1).ToString(), outcome.Refusal.Facts["files"]);
    }

    [Fact]
    public void AFolderAtTheFileCapIsPlannedAndOneFileOverIsRefusedWithTheCapNamed()
    {
        var seed = Seeded(3);
        for (var index = 0; index < 3; index++) WriteFile(seed, seed.Entries[index], $"u{index}.fw.md", Regloss);

        CommandOutcome<RecordImportResponse> atLimit, over;
        using (RecordImportCommand.CapsOverride.Set(new(3, 1000)))
            atLimit = RecordImportCommand.Run(Dry(seed), TestActors.Person);
        using (RecordImportCommand.CapsOverride.Set(new(2, 1000)))
            over = RecordImportCommand.Run(Dry(seed), TestActors.Person);

        Assert.True(atLimit.Succeeded, atLimit.Refusal?.Message);
        Assert.Equal(3, atLimit.Value!.Dir!.Files);
        Assert.Equal(RefusalCodes.RecordImportBatchTooLarge, over.Refusal!.Code);
        Assert.Equal(("3", "2", "files"), (over.Refusal.Facts["files"], over.Refusal.Facts["maxFiles"], over.Refusal.Facts["cap"]));
    }

    [Fact]
    public void AFolderAtTheOperationCapIsPlannedAndStagedAndOneOperationOverIsRefusedWithoutADraft()
    {
        var seed = Seeded(3);
        for (var index = 0; index < 3; index++) WriteFile(seed, seed.Entries[index], $"u{index}.fw.md", Regloss);
        var operations = RecordImportCommand.Run(Dry(seed), TestActors.Person).Value!.OperationCount;
        Assert.True(operations > 1);

        CommandOutcome<RecordImportResponse> over, overStaged, atLimit;
        using (RecordImportCommand.CapsOverride.Set(new(1000, operations - 1)))
        {
            over = RecordImportCommand.Run(Dry(seed), TestActors.Person);
            overStaged = RecordImportCommand.Run(Dry(seed, "capped"), TestActors.Person);
        }
        using (RecordImportCommand.CapsOverride.Set(new(1000, operations)))
            atLimit = RecordImportCommand.Run(Dry(seed, "capped"), TestActors.Person);

        Assert.Equal(RefusalCodes.RecordImportBatchTooLarge, over.Refusal!.Code);
        Assert.Equal((operations.ToString(), (operations - 1).ToString(), "operations"),
            (over.Refusal.Facts["operations"], over.Refusal.Facts["maxOperations"], over.Refusal.Facts["cap"]));
        Assert.Equal(RefusalCodes.RecordImportBatchTooLarge, overStaged.Refusal!.Code);
        Assert.True(atLimit.Succeeded, atLimit.Refusal?.Message);
        Assert.Equal(operations, atLimit.Value!.OperationCount);
    }

    [Fact]
    public void LinksInsideTheFolderAreNotFollowedAndAreCountedAsIgnored()
    {
        var seed = Seeded(1);
        var real = WriteFile(seed, seed.Entries[0], "real.fw.md", Regloss);
        var outside = Path.Combine(_root, "outside.fw.md");
        File.Copy(real, outside);
        try { File.CreateSymbolicLink(Path.Combine(Folder, "link.fw.md"), outside); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { return; }

        var outcome = RecordImportCommand.Run(Dry(seed), TestActors.Person);

        Assert.Equal((1, 1), (outcome.Value!.Dir!.Files, outcome.Value.Dir.Ignored));
    }

    private static void ChangeGloss(string project, Guid entry, string gloss)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(project);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entry).SensesOS[0].Gloss
                .set_String(cache.DefaultAnalWs, gloss));
        new FwDataProjectLoader().SavePrivate(cache);
    }

    [Fact]
    public void AStageOfAnUnchangedProjectComparesTheDigestWithoutPlanningTheFolderAgain()
    {
        var seed = Seeded(3);
        WriteFile(seed, seed.Entries[0], "create0.fw.md", asNew: true);
        WriteFile(seed, seed.Entries[1], "update1.fw.md", Regloss);
        var replans = new int[1];
        using var counting = RecordImportCommand.DigestReplans.Set(replans);

        var staged = RecordImportCommand.Run(Dry(seed, "dir-same"), TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(0, replans[0]);
        Assert.True(staged.Value!.OperationCount > 0);
    }

    [Fact]
    public void AProjectFileChangedBetweenThePreviewAndTheStageIsRefusedAndLeavesNoDraft()
    {
        var seed = Seeded(3);
        WriteFile(seed, seed.Entries[1], "update1.fw.md", Regloss);
        using var racing = RecordImportCommand.BeforeStage.Set(() => ChangeGloss(seed.Project, seed.Entries[1], "changedlater"));

        var outcome = RecordImportCommand.Run(Dry(seed, "dir-raced"), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.RecordImportChangedSincePreview, outcome.Refusal!.Code);
        Assert.Equal(0, ProposalCommands.List(new(seed.Project, Version)).Value?.Proposals.Count ?? 0);
    }

    [Fact]
    public void AProjectChangeThePlanDoesNotReadStillStagesAfterAFullComparison()
    {
        var seed = Seeded(3);
        WriteFile(seed, seed.Entries[1], "update1.fw.md", Regloss);
        using var racing = RecordImportCommand.BeforeStage.Set(() => ChangeGloss(seed.Project, seed.Entries[2], "elsewhere"));
        var replans = new int[1];
        using var counting = RecordImportCommand.DigestReplans.Set(replans);

        var outcome = RecordImportCommand.Run(Dry(seed, "dir-elsewhere"), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(1, replans[0]);
    }
}
