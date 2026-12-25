using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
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

/// <summary>A folder of new-record files that refer to each other is staged as one Proposal, applied by a person, and reads back as the files.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class RecordBatchImportTests(
    PristineProjectFixture pristine,
    RecordBatchImportTests.SharedRecordBatchImportFixture shared)
    : IClassFixture<RecordBatchImportTests.SharedRecordBatchImportFixture>, IDisposable
{
    public sealed class SharedRecordBatchImportFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-batch-import-shared-");
        private readonly string _workDir;
        private readonly string _readOnlyDir;
        private readonly string _snapshotDir;
        private string? _fwDataName;
        private Guid _main;
        private Guid _variant;
        private Guid _variantType;
        private Guid _complex;
        private LcmCache? _readOnlyCache;
        private ProjectRecordSchemaResult? _schema;
        private RecordReadOptions? _readOptions;
        private Dictionary<Guid, string>? _templates;
        private bool _ready;

        public SharedRecordBatchImportFixture()
        {
            Directory.CreateDirectory(_root);
            _workDir = Path.Combine(_root, "work");
            _readOnlyDir = Path.Combine(_root, "read-only");
            _snapshotDir = Path.Combine(_root, "snapshot");
        }

        internal ProjectRecordSchemaResult Schema => _schema!;
        internal RecordReadOptions ReadOptions => _readOptions!;
        internal string TemplateText(Guid id) => _templates![id];

        internal Seed RestoreSeed(PristineProjectFixture pristine)
        {
            if (!_ready)
            {
                var buildFolder = Path.Combine(_root, "build-folder");
                try
                {
                    var created = Seeded(pristine, buildFolder);
                    _fwDataName = Path.GetFileName(created.Project);
                    _main = created.Main;
                    _variant = created.Variant;
                    _variantType = created.VariantType;
                    _complex = created.Complex;
                    SnapshotDirectoryAtomic(Path.GetDirectoryName(created.Project)!, _snapshotDir);
                    QuiesceAndDelete(_readOnlyDir);
                    CopyDirectory(_snapshotDir, _readOnlyDir);
                    // Keep a separate read-only cache alive because ReadOptions queries KnownTags.
                    _readOnlyCache = new FwDataProjectLoader().LoadCache(Path.Combine(_readOnlyDir, _fwDataName));
                    var (schema, exporter) = Tools(_readOnlyCache);
                    _schema = schema;
                    _readOptions = exporter.CreateReadOptions();
                    _templates = new Dictionary<Guid, string>
                    {
                        [created.Main] = exporter.Export(created.Main).Text!,
                        [created.Variant] = exporter.Export(created.Variant).Text!,
                        [created.Complex] = exporter.Export(created.Complex).Text!,
                    };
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
                finally
                {
                    TryDeleteDirectory(buildFolder);
                }
            }
            var path = RestoreDirectory(_snapshotDir, _workDir, _fwDataName!);
            return new Seed(path, _main, _variant, _variantType, _complex);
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
            _readOnlyCache?.Dispose();
            _readOnlyCache = null;
            QuiesceAndTryDelete(_readOnlyDir);
            QuiesceAndTryDelete(_workDir);
            QuiesceAndTryDelete(_root);
        }
    }

    private const string Version = "0.1.0";
    private const string DraftName = "batch";
    private readonly string _root = MachineScope.UniqueScratch("motif-batch-import-");
    private string Folder => Path.Combine(_root, "records");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    internal sealed record Seed(string Project, Guid Main, Guid Variant, Guid VariantType, Guid Complex);

    private Seed Seeded() => shared.RestoreSeed(pristine);

    /// <summary>A saved project with a main entry, a variant of it, a complex form of it and the lists they need.</summary>
    internal static Seed Seeded(PristineProjectFixture pristine, string folder)
    {
        Directory.CreateDirectory(folder);
        using var cache = pristine.NewScratch();
        Guid main = default, variant = default, type = default, complex = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            main = entry.Guid;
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
            sense.Definition.set_String(cache.DefaultAnalWs, "zzdefinition");
            var lexDb = cache.LangProject.LexDbOA;
            lexDb.VariantEntryTypesOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var kind = services.GetInstance<ILexEntryTypeFactory>().Create();
            lexDb.VariantEntryTypesOA.PossibilitiesOS.Add(kind);
            kind.Name.set_String(cache.DefaultAnalWs, "zzvariant");
            kind.Abbreviation.set_String(cache.DefaultAnalWs, "zzv");
            type = kind.Guid;
            variant = entry.CreateVariantEntryAndBackRef(kind, TsStringUtils.MakeString("zzvar", cache.DefaultVernWs))
                .OwnerOfClass<ILexEntry>().Guid;
            lexDb.ComplexEntryTypesOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var compound = services.GetInstance<ILexEntryTypeFactory>().Create();
            lexDb.ComplexEntryTypesOA.PossibilitiesOS.Add(compound);
            compound.Name.set_String(cache.DefaultAnalWs, "zzcompound");
            compound.Abbreviation.set_String(cache.DefaultAnalWs, "zzc");
            var other = services.GetInstance<ILexEntryFactory>().Create();
            complex = other.Guid;
            var otherForm = services.GetInstance<IMoStemAllomorphFactory>().Create();
            other.LexemeFormOA = otherForm;
            otherForm.MorphTypeRA = form.MorphTypeRA;
            otherForm.Form.set_String(cache.DefaultVernWs, "zzcomp");
            var otherMsa = services.GetInstance<IMoStemMsaFactory>().Create();
            other.MorphoSyntaxAnalysesOC.Add(otherMsa);
            otherMsa.PartOfSpeechRA = pos;
            var otherSense = services.GetInstance<ILexSenseFactory>().Create();
            other.SensesOS.Add(otherSense);
            otherSense.MorphoSyntaxAnalysisRA = otherMsa;
            otherSense.Gloss.set_String(cache.DefaultAnalWs, "zzcompgloss");
            var link = services.GetInstance<ILexEntryRefFactory>().Create();
            other.EntryRefsOS.Add(link);
            link.RefType = LexEntryRefTags.krtComplexForm;
            link.ComplexEntryTypesRS.Add(compound);
            link.ComponentLexemesRS.Add(entry);
            link.PrimaryLexemesRS.Add(entry);
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return new(cache.ProjectId.Path, main, variant, type, complex);
    }

    private static (ProjectRecordSchemaResult Schema, ProjectRecordExporter Exporter) Tools(LcmCache cache)
    {
        var schema = ProjectRecordSchema.Generate(cache, ProjectRecordSchema.LexiconEntryOverlay);
        return (schema, new ProjectRecordExporter(cache, schema));
    }

    [Fact]
    public void AFolderEntryWithThreeSensesAndTwoAnalysesReadsBackAsItsFile()
    {
        var seed = Seeded();
        var entry = Write(seed, "a-senses.fw.md", seed.Main, edit: RecordCreateEntryTests.AddSensesAndAnalysis);

        RoundTrips(seed, ("a-senses.fw.md", entry));
    }

    private static RecordObject Ref(RecordDocument d) => (RecordObject)((RecordList)d.Data["entry-refs"]!).Items[0];

    private static RecordObject Sense(RecordDocument d) => (RecordObject)((RecordList)d.Data["senses"]!).Items[0];

    // Writes the template's export as a new-record file, edited by the callbacks; returns the root.
    private Guid Write(Seed seed, string name, Guid template, Func<string, string>? text = null, Action<RecordDocument>? edit = null, Guid? root = null)
    {
        _ = seed;
        Directory.CreateDirectory(Folder);
        var made = root ?? Guid.NewGuid();
        var schema = shared.Schema;
        var read = RecordFileReader.Read(shared.TemplateText(template), schema.Schema, shared.ReadOptions);
        Assert.False(read.HasErrors);
        var document = read.Document!;
        document.Base = null;
        document.Data["head-word"] = null;
        document.Data["homograph-number"] = null;
        edit?.Invoke(document);
        var written = RecordCreatePlanCommandTests.WriteRenamed(document, schema, made);
        File.WriteAllText(Path.Combine(Folder, name), text?.Invoke(written) ?? written);
        return made;
    }

    private static string Replace(string text, Guid from, Guid to) => text.Replace(from.ToString("D"), to.ToString("D"), StringComparison.OrdinalIgnoreCase);

    /// <summary>The GUID of the first sense that a written file gives its entry.</summary>
    private Guid SenseOf(Seed seed, string name)
    {
        _ = seed;
        var read = RecordFileReader.Read(File.ReadAllText(Path.Combine(Folder, name)), shared.Schema.Schema, shared.ReadOptions);
        return Sense(read.Document!).Guid!.Value;
    }

    private RecordImportRequest Dry(Seed seed, string? draft = null) =>
        new(seed.Project, null, draft, null, false, Folder, true, null, null);

    private Dictionary<string, RecordImportFileRow> Rows(Seed seed)
    {
        var outcome = RecordImportCommand.Run(Dry(seed), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!.Files!.ToDictionary(row => row.Path);
    }

    private void StageFinalizeApply(Seed seed)
    {
        var staged = RecordImportCommand.Run(Dry(seed, DraftName), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        DraftRationale.Author(seed.Project, DraftName, "Create entries", "The record files describe new entries.");
        var finalized = DraftRationale.Finalize(new(seed.Project, Version, DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dryRun = DryRunJobRunner.Run(seed.Project, Version, finalized.Value!.ProposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        var applied = ProposalCommands.Apply(new(seed.Project, Version, finalized.Value.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    private static string Normalized(string text, ProjectRecordSchemaResult schema, ProjectRecordExporter exporter)
    {
        var read = RecordFileReader.Read(text, schema.Schema, exporter.CreateReadOptions());
        Assert.False(read.HasErrors);
        read.Document!.Base = null;
        read.Document.Data["head-word"] = null;
        read.Document.Data["homograph-number"] = null;
        RecordCreateEntryTests.SortAnalyses(read.Document);
        // A link's label and path are computed display text; its guid is the link.
        return Regex.Replace(RecordFileWriter.Write(read.Document, schema.Schema), @"\[[^\]]*\]\([^{]*?\)(?=\{[^}]*guid=)", "[](/)");
    }

    /// <summary>Stages, applies as a person, reopens, and requires each record to export as its file.</summary>
    private void RoundTrips(Seed seed, params (string Name, Guid Root)[] files)
    {
        var rows = Rows(seed);
        Assert.All(files, file => Assert.True(rows[file.Name].Status == "created", file.Name + " " + rows[file.Name].Status + " " + rows[file.Name].Code + " " + rows[file.Name].Reason));
        StageFinalizeApply(seed);
        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var schema = shared.Schema;
        var exporter = new ProjectRecordExporter(reopened, schema);
        foreach (var (name, root) in files)
            Assert.Equal(Normalized(File.ReadAllText(Path.Combine(Folder, name)), schema, exporter), Normalized(exporter.Export(root).Text!, schema, exporter));
    }

    [Fact]
    public void AFolderSummaryCountsTheIncompleteNewEntriesAndNamesTheFirstThreeWithinTheSize()
    {
        var seed = Seeded();
        foreach (var name in new[] { "a", "b", "c", "d" })
            Write(seed, name + "-partial.fw.md", seed.Main, edit: RecordCreateEntryTests.AddARefusedExample);
        Write(seed, "e-whole.fw.md", seed.Main);

        var request = new RecordImportRequest(seed.Project, null, null, null, false, Folder, false, null, null);
        var dry = RecordImportCommand.Run(request, TestActors.Person).Value!;
        var staged = RecordImportCommand.Run(request with { DraftName = DraftName }, TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var shown = ProposalCommands.Show(new(seed.Project, "0.1.0", staged.Value!.ProposalId!), TestActors.Person).Value!;

        Assert.Equal(5, dry.Dir!.Created);
        Assert.Equal(4, dry.Incomplete!.Count);
        Assert.Equal(["a-partial.fw.md", "b-partial.fw.md", "c-partial.fw.md"], dry.Incomplete.First.Select(item => item.Path));
        Assert.Equal(["senses"], dry.Incomplete.First[0].Missing!);
        Assert.True(ProjectionJson.ToUtf8Bytes(dry).Length <= RecordImportPaging.SummaryBytes);
        Assert.Equal(4, staged.Value.Incomplete!.Count);
        Assert.Equal(4, shown.RecordImportIncomplete!.Count);
    }

    [Fact]
    public void ANewVariantOfANewMainEntryInAnotherFileAppliesAndReadsBackAsTheFiles()
    {
        var seed = Seeded();
        var main = Write(seed, "b-main.fw.md", seed.Main);
        var variant = Write(seed, "a-variant.fw.md", seed.Variant, text => Replace(text, seed.Main, main));

        RoundTrips(seed, ("a-variant.fw.md", variant), ("b-main.fw.md", main));
    }

    [Fact]
    public void AVariantOfANewSenseOfANewEntryAppliesAndReadsBackAsTheFiles()
    {
        var seed = Seeded();
        var main = Write(seed, "b-main.fw.md", seed.Main);
        var sense = SenseOf(seed, "b-main.fw.md");
        var variant = Write(seed, "a-variant.fw.md", seed.Variant, text => Replace(text, seed.Main, sense));

        RoundTrips(seed, ("a-variant.fw.md", variant), ("b-main.fw.md", main));
    }

    [Fact]
    public void AComplexFormOfANewVariantOfANewMainEntryAppliesAndReadsBackAsTheFiles()
    {
        var seed = Seeded();
        var main = Write(seed, "c-main.fw.md", seed.Main);
        var variant = Write(seed, "b-variant.fw.md", seed.Variant, text => Replace(text, seed.Main, main));
        var complex = Write(seed, "a-complex.fw.md", seed.Complex, text => Replace(text, seed.Main, variant),
            document => Ref(document)["show-complex-forms-in"] = Ref(document)["primary-lexemes"]);

        RoundTrips(seed, ("a-complex.fw.md", complex), ("b-variant.fw.md", variant), ("c-main.fw.md", main));
    }

    [Fact]
    public void TheSummaryNamesTheExistingEntriesTheNewOnesRenumberAndPointAtAndCountsTheLinksBetweenFiles()
    {
        var seed = Seeded();
        var main = Write(seed, "c-main.fw.md", seed.Main);
        Write(seed, "a-variant-of-existing.fw.md", seed.Variant);
        Write(seed, "b-variant-of-new.fw.md", seed.Variant, text => Replace(text, seed.Main, main));

        var outcome = RecordImportCommand.Run(Dry(seed), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var review = outcome.Value!.Dir!.Review!;
        var existing = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(seed.Main).Value;
        Assert.Equal(1, review.BatchEdges);
        Assert.Equal(1, review.BackReferenced);
        Assert.Equal(new RecordImportBackReferenceRow(existing, 1, 0), Assert.Single(review.FirstBackReferences));
        Assert.True(review.HomographsRenumbered >= 1);
        Assert.Contains(review.FirstHomographs, row => row.Entry == existing && row.Before != row.After);
        Assert.True(ProjectionJson.ToUtf8Bytes(RecordImportCommand.Run(Dry(seed) with { Rows = null }, TestActors.Person).Value!).Length <= RecordImportPaging.SummaryBytes);
    }

    [Fact]
    public void AFolderOfUpdatesOnlyHasNoReview()
    {
        var seed = Seeded();
        Directory.CreateDirectory(Folder);
        var schema = shared.Schema;
        var read = RecordFileReader.Read(shared.TemplateText(seed.Main), schema.Schema, shared.ReadOptions);
        Sense(read.Document!)["gloss"] = new RecordAlternatives().Add("en", new RecordScalar("zzedited"));
        File.WriteAllText(Path.Combine(Folder, "u.fw.md"), RecordFileWriter.Write(read.Document!, schema.Schema));

        var outcome = RecordImportCommand.Run(Dry(seed), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Null(outcome.Value!.Dir!.Review);
    }

    [Fact]
    public void ShowByRecordCountsTheBatchEdgesBetweenFilesOfAStagedFolder()
    {
        var seed = Seeded();
        var main = Write(seed, "b-main.fw.md", seed.Main);
        Write(seed, "z-variant.fw.md", seed.Variant, text => Replace(text, seed.Main, main));
        Write(seed, "c-lone.fw.md", seed.Complex);
        Assert.True(RecordImportCommand.Run(Dry(seed, "edges"), TestActors.Person).Succeeded);

        var rows = ProposalCommands.Show(new(seed.Project, Version, "edges", Records: new ShowRecordGrouping("batch-edges")), TestActors.Person).Value!.Records!;

        Assert.Equal(["z-variant.fw.md", "b-main.fw.md", "c-lone.fw.md"], rows.Select(row => row.Path));
        Assert.Equal((1, true), (rows[0].BatchEdges, rows[0].HasBatchEdges));
        Assert.All(rows.Skip(1), row => Assert.Equal((0, false), (row.BatchEdges, row.HasBatchEdges)));
    }

    [Fact]
    public void TheSummaryLinkCountAndTheStagedBatchEdgesAgreeOnAChainOfThreeFiles()
    {
        // The summary counts linked objects, a row counts files depended on; one object per file keeps them equal.
        var seed = Seeded();
        var main = Write(seed, "c-main.fw.md", seed.Main);
        var variant = Write(seed, "b-variant.fw.md", seed.Variant, text => Replace(text, seed.Main, main));
        Write(seed, "a-complex.fw.md", seed.Complex, text => Replace(text, seed.Main, variant),
            document => Ref(document)["show-complex-forms-in"] = Ref(document)["primary-lexemes"]);

        var dry = RecordImportCommand.Run(Dry(seed, "chain"), TestActors.Person);

        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        var rows = ProposalCommands.Show(new(seed.Project, Version, "chain", Records: new ShowRecordGrouping("batch-edges")), TestActors.Person).Value!.Records!;
        Assert.Equal(2, dry.Value!.Dir!.Review!.BatchEdges);
        Assert.Equal(dry.Value.Dir.Review.BatchEdges, rows.Sum(row => row.BatchEdges));
    }

    [Fact]
    public void ASenseThatPointsAtAnAnalysisCreatedByAnotherFileIsRefusedWholeAndTheOtherFileStillStages()
    {
        var seed = Seeded();
        Write(seed, "b-main.fw.md", seed.Main);
        var foreign = AnalysisOf(seed, "b-main.fw.md");
        Write(seed, "a-other.fw.md", seed.Complex);
        var own = AnalysisOf(seed, "a-other.fw.md");
        var other = File.ReadAllText(Path.Combine(Folder, "a-other.fw.md"));
        var lines = other.Split('\n');
        for (var index = 0; index < lines.Length; index++)
            if (lines[index].TrimStart().StartsWith("morpho-syntax-analysis:", StringComparison.Ordinal))
                lines[index] = Replace(lines[index], own, foreign);
        File.WriteAllText(Path.Combine(Folder, "a-other.fw.md"), string.Join('\n', lines));

        var rows = Rows(seed);

        Assert.Equal("refused", rows["a-other.fw.md"].Status);
        Assert.False(string.IsNullOrEmpty(rows["a-other.fw.md"].Code));
        Assert.True(rows["b-main.fw.md"].Status == "created", rows["b-main.fw.md"].Status + " " + rows["b-main.fw.md"].Code);
    }

    /// <summary>The GUID of the first grammatical-info object that a written file gives its entry.</summary>
    private Guid AnalysisOf(Seed seed, string name)
    {
        _ = seed;
        var read = RecordFileReader.Read(File.ReadAllText(Path.Combine(Folder, name)), shared.Schema.Schema, shared.ReadOptions);
        return ((RecordObject)((RecordList)read.Document!.Data["morpho-syntax-analyses"]!).Items[0]).Guid!.Value;
    }

    // liblcm throws on the second add: LexEntryRef.ValidateAddObjectInternal.
    [Fact]
    public void AVariantAndAComplexFormThatNameEachOtherAreRefusedAsOneLoop()
    {
        var seed = Seeded();
        var variantRoot = Guid.NewGuid();
        var complex = Write(seed, "b-complex.fw.md", seed.Complex, text => Replace(text, seed.Main, variantRoot));
        Write(seed, "a-variant.fw.md", seed.Variant, text => Replace(text, seed.Main, complex), root: variantRoot);

        var rows = Rows(seed);

        Assert.Equal(("refused", RefusalCodes.RecordImportBatchCycle), (rows["a-variant.fw.md"].Status, rows["a-variant.fw.md"].Code));
        Assert.Equal(("refused", RefusalCodes.RecordImportBatchCycle), (rows["b-complex.fw.md"].Status, rows["b-complex.fw.md"].Code));
    }

    [Fact]
    public void AVariantCycleIsRefusedForEveryFileInTheCycleAndNotForAnUnrelatedFile()
    {
        var seed = Seeded();
        var first = Guid.NewGuid();
        var second = Write(seed, "b-two.fw.md", seed.Variant, text => Replace(text, seed.Main, first));
        Write(seed, "a-one.fw.md", seed.Variant, text => Replace(text, seed.Main, second), root: first);
        Write(seed, "c-free.fw.md", seed.Main);

        var rows = Rows(seed);

        Assert.Equal(("refused", RefusalCodes.RecordImportBatchCycle), (rows["a-one.fw.md"].Status, rows["a-one.fw.md"].Code));
        Assert.Equal(("refused", RefusalCodes.RecordImportBatchCycle), (rows["b-two.fw.md"].Status, rows["b-two.fw.md"].Code));
        Assert.Equal("created", rows["c-free.fw.md"].Status);
        Assert.Contains("a-one.fw.md", rows["b-two.fw.md"].Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ARefusedFilesNewRecordRefusesEveryFileThatLinksToItAndStagesNoDanglingLink()
    {
        var seed = Seeded();
        var broken = Write(seed, "b-broken.fw.md", seed.Main, edit: document => Sense(document)["gloss"] = null);
        Write(seed, "a-variant.fw.md", seed.Variant, text => Replace(text, seed.Main, broken));
        Write(seed, "c-variant-of-variant.fw.md", seed.Variant, text => Replace(text, seed.Main, RootOf(seed, "a-variant.fw.md")));
        Write(seed, "d-free.fw.md", seed.Main);

        var rows = Rows(seed);

        Assert.Equal(RefusalCodes.RecordImportCreateShape, rows["b-broken.fw.md"].Code);
        Assert.Equal(("refused", RefusalCodes.RecordImportReferenceToRefused), (rows["a-variant.fw.md"].Status, rows["a-variant.fw.md"].Code));
        Assert.Contains("b-broken.fw.md", rows["a-variant.fw.md"].Reason, StringComparison.Ordinal);
        Assert.Equal("created", rows["d-free.fw.md"].Status);
        Assert.Equal(("refused", RefusalCodes.RecordImportReferenceToRefused), (rows["c-variant-of-variant.fw.md"].Status, rows["c-variant-of-variant.fw.md"].Code));
        var staged = RecordImportCommand.Run(Dry(seed, DraftName), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(1, staged.Value!.Dir!.Created);
    }

    private static RecordAlternatives LinkTo(Guid target) => new RecordAlternatives().Add("en", new RecordScalar("see [zzlink](/objects/" + target.ToString("D") + "){.nostyle guid=" + target.ToString("D") + "}"));

    [Fact]
    public void ARichTextLinkToANewEntryOfARefusedFileRefusesTheReferrerAndStagesNoDanglingLink()
    {
        var seed = Seeded();
        var broken = Write(seed, "b-broken.fw.md", seed.Main, edit: document => Sense(document)["gloss"] = null);
        Write(seed, "a-linker.fw.md", seed.Main, edit: document => Sense(document)["definition"] = LinkTo(broken));
        Write(seed, "c-free.fw.md", seed.Main);

        var rows = Rows(seed);

        Assert.Equal(RefusalCodes.RecordImportCreateShape, rows["b-broken.fw.md"].Code);
        Assert.Equal(("refused", RefusalCodes.RecordImportReferenceToRefused), (rows["a-linker.fw.md"].Status, rows["a-linker.fw.md"].Code));
        Assert.Contains("b-broken.fw.md", rows["a-linker.fw.md"].Reason, StringComparison.Ordinal);
        Assert.Equal("created", rows["c-free.fw.md"].Status);
        var staged = RecordImportCommand.Run(Dry(seed, DraftName), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(1, staged.Value!.Dir!.Created);
    }

    [Fact]
    public void EachFileOfAFolderIsReadOnceAndALinkToAnEntryOfAnotherFileSurvivesTheSingleRead()
    {
        var seed = Seeded();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        Write(seed, "a-first.fw.md", seed.Main, edit: document => Sense(document)["definition"] = LinkTo(second), root: first);
        Write(seed, "b-second.fw.md", seed.Main, edit: document => Sense(document)["definition"] = LinkTo(first), root: second);
        Write(seed, "c-free.fw.md", seed.Main);
        var reads = new int[1];
        using var counting = RecordImportCommand.FileReads.Set(reads);

        var outcome = RecordImportCommand.Run(Dry(seed), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.All(outcome.Value!.Files!, row => Assert.Equal("created", row.Status));
        // A link to an entry of another file, read before or after that file, is still a link between files.
        Assert.Equal(2, outcome.Value.Dir!.Review!.BatchEdges);
        // Only the file that links forward, to an entry a later file creates, is read again once the batch is complete.
        Assert.Equal(4, reads[0]);
        counting.Dispose();
        RoundTrips(seed, ("a-first.fw.md", first), ("b-second.fw.md", second));
    }

    [Fact]
    public void AFileWhoseGuessedOwnObjectIsAnEntryOrWhoseLinkNamesNoObjectIsReadAgainAndStillPlansAsTheFullBatchDoes()
    {
        var seed = Seeded();
        var own = Guid.NewGuid();
        Write(seed, "a-self.fw.md", seed.Main, edit: document => Sense(document)["definition"] = LinkTo(own), root: own);
        Write(seed, "b-nowhere.fw.md", seed.Main, edit: document => Sense(document)["definition"] = LinkTo(Guid.NewGuid()));
        Write(seed, "c-free.fw.md", seed.Main);
        var reads = new int[1];
        using var counting = RecordImportCommand.FileReads.Set(reads);

        var rows = Rows(seed);
        counting.Dispose();

        // a-self and b-nowhere are each read twice.
        Assert.Equal(5, reads[0]);
        Assert.All(rows.Values, row => Assert.Equal("created", row.Status));
        RoundTrips(seed, ("a-self.fw.md", own));
    }

    [Fact]
    public void TwoNewEntriesWhoseDefinitionsLinkToEachOtherApplyAndReadBackAsTheFilesWithTheEntryTool()
    {
        var seed = Seeded();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        Write(seed, "a-first.fw.md", seed.Main, edit: document => Sense(document)["definition"] = LinkTo(second), root: first);
        Write(seed, "b-second.fw.md", seed.Main, edit: document => Sense(document)["definition"] = LinkTo(first), root: second);

        RoundTrips(seed, ("a-first.fw.md", first), ("b-second.fw.md", second));

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var entry = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(first);
        var definition = entry.SensesOS[0].Definition.get_String(reopened.DefaultAnalWs);
        var data = Enumerable.Range(0, definition.RunCount).Select(run => definition.get_Properties(run).GetStrPropValue((int)FwTextPropType.ktptObjData)).Single(text => text != null);
        Assert.Contains("lexiconEdit", data, StringComparison.Ordinal);
    }

    [Fact]
    public void AFileThatDependsOnAFileOfARefusedCycleIsRefusedNamingTheCauseAndNotCreated()
    {
        var seed = Seeded();
        var first = Guid.NewGuid();
        var second = Write(seed, "b-two.fw.md", seed.Variant, text => Replace(text, seed.Main, first));
        Write(seed, "a-one.fw.md", seed.Variant, text => Replace(text, seed.Main, second), root: first);
        Write(seed, "c-on-cycle.fw.md", seed.Variant, text => Replace(text, seed.Main, first));
        Write(seed, "d-links-cycle.fw.md", seed.Main, edit: document => Sense(document)["definition"] = LinkTo(second));
        Write(seed, "e-free.fw.md", seed.Main);

        var rows = Rows(seed);

        Assert.Equal(RefusalCodes.RecordImportBatchCycle, rows["a-one.fw.md"].Code);
        foreach (var name in new[] { "c-on-cycle.fw.md", "d-links-cycle.fw.md" })
            Assert.Equal(("refused", RefusalCodes.RecordImportReferenceToRefused), (rows[name].Status, rows[name].Code));
        Assert.Contains("a-one.fw.md", rows["c-on-cycle.fw.md"].Reason, StringComparison.Ordinal);
        Assert.Contains("b-two.fw.md", rows["d-links-cycle.fw.md"].Reason, StringComparison.Ordinal);
        Assert.Equal("created", rows["e-free.fw.md"].Status);
    }

    private Guid RootOf(Seed seed, string name)
    {
        _ = seed;
        return RecordFileReader.Read(File.ReadAllText(Path.Combine(Folder, name)), shared.Schema.Schema, shared.ReadOptions).Document!.Data.Guid!.Value;
    }

    [Fact]
    public void AComplexFormWhoseComponentsAreOneNewAndOneExistingEntryAppliesAndReadsBackAsTheFile()
    {
        var seed = Seeded();
        var main = Write(seed, "b-main.fw.md", seed.Main);
        var complex = Write(seed, "a-complex.fw.md", seed.Complex, text => SecondComponent(text, seed.Main, main), document =>
        {
            var components = (RecordList)Ref(document)["component-lexemes"]!;
            components.Add(components.Items[0]);
            Ref(document)["show-complex-forms-in"] = Ref(document)["primary-lexemes"];
        });

        RoundTrips(seed, ("a-complex.fw.md", complex), ("b-main.fw.md", main));
    }

    /// <summary>Points the last item of the component-lexemes list at another object.</summary>
    private static string SecondComponent(string text, Guid existing, Guid replacement)
    {
        var lines = text.Split('\n');
        var start = Array.FindIndex(lines, line => line.TrimStart().StartsWith("component-lexemes:", StringComparison.Ordinal));
        var last = start;
        for (var index = start + 1; index < lines.Length && lines[index].TrimStart().StartsWith("- ", StringComparison.Ordinal); index++) last = index;
        lines[last] = Replace(lines[last], existing, replacement);
        return string.Join('\n', lines);
    }
}
