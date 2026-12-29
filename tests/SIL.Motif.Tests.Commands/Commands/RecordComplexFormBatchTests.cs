using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Records;
using SIL.Motif.Commands.Requests;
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

/// <summary>A complex form whose component is a new entry made by another file of the same folder is staged as one Proposal, applied, and reads back as the files, whichever file sorts first.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class RecordComplexFormBatchTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Version = "0.1.0";
    private const string DraftName = "batch";
    private readonly string _root = MachineScope.UniqueScratch("motif-complex-batch-");
    private string Folder => Path.Combine(_root, "records");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static (ProjectRecordSchemaResult Schema, ProjectRecordExporter Exporter) Tools(LcmCache cache)
    {
        var schema = ProjectRecordSchema.Generate(cache, ProjectRecordSchema.LexiconEntryOverlay);
        return (schema, new ProjectRecordExporter(cache, schema));
    }

    private static RecordObject Ref(RecordDocument d) => (RecordObject)((RecordList)d.Data["entry-refs"]!).Items[0];

    private Guid Write(string project, string name, Guid template, Func<string, string>? text = null, Action<RecordDocument>? edit = null)
    {
        Directory.CreateDirectory(Folder);
        var made = Guid.NewGuid();
        using var cache = new FwDataProjectLoader().LoadCache(project);
        var (schema, exporter) = Tools(cache);
        var read = RecordFileReader.Read(exporter.Export(template).Text!, schema.Schema, exporter.CreateReadOptions());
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

    private static string Normalized(string text, ProjectRecordSchemaResult schema, ProjectRecordExporter exporter)
    {
        var read = RecordFileReader.Read(text, schema.Schema, exporter.CreateReadOptions());
        Assert.False(read.HasErrors);
        read.Document!.Base = null;
        read.Document.Data["head-word"] = null;
        read.Document.Data["homograph-number"] = null;
        return Regex.Replace(RecordFileWriter.Write(read.Document, schema.Schema), @"\[[^\]]*\]\([^{]*?\)(?=\{[^}]*guid=)", "[](/)");
    }

    private void RoundTrips(string complexName, string mainName)
    {
        var seed = RecordBatchImportTests.Seeded(pristine, Folder);
        var main = Write(seed.Project, mainName, seed.Main);
        var complex = Write(seed.Project, complexName, seed.Complex, text => text.Replace(seed.Main.ToString("D"), main.ToString("D"), StringComparison.OrdinalIgnoreCase),
            document => Ref(document)["show-complex-forms-in"] = Ref(document)["primary-lexemes"]);

        var request = new RecordImportRequest(seed.Project, null, DraftName, null, false, Folder, true, null, null);
        var staged = RecordImportCommand.Run(request, TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        DraftRationale.Author(seed.Project, DraftName, "Create entries", "The record files describe new entries.");
        var finalized = DraftRationale.Finalize(new(seed.Project, Version, DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dryRun = DryRunJobRunner.Run(seed.Project, Version, finalized.Value!.ProposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        var applied = ProposalCommands.Apply(new(seed.Project, Version, finalized.Value.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var (schema, exporter) = Tools(reopened);
        foreach (var (name, root) in new[] { (complexName, complex), (mainName, main) })
            Assert.Equal(Normalized(File.ReadAllText(Path.Combine(Folder, name)), schema, exporter), Normalized(exporter.Export(root).Text!, schema, exporter));
    }

    [Fact]
    public void AComplexFormFileSortingBeforeItsNewComponentFileAppliesAndReadsBackAsTheFiles() => RoundTrips("a-complex.fw.md", "b-main.fw.md");

    [Fact]
    public void AComplexFormFileSortingAfterItsNewComponentFileAppliesAndReadsBackAsTheFiles() => RoundTrips("b-complex.fw.md", "a-main.fw.md");

    /// <summary>What a person did in FieldWorks to the list the Apply made, before the folder is imported again.</summary>
    public enum ShownList { LeftAlone, Changed, Emptied }

    // An export leaves an empty list out, so an emptied one cannot be told from the file that says nothing.
    [Theory]
    [InlineData(true, ShownList.LeftAlone, 1, 0)]
    [InlineData(false, ShownList.LeftAlone, 1, 0)]
    [InlineData(true, ShownList.Changed, 0, 1)]
    [InlineData(false, ShownList.Changed, 0, 1)]
    [InlineData(true, ShownList.Emptied, 1, 0)]
    public void ImportingAnAppliedFolderAgainReadsOnlyTheDefaultShowInListAsUnchanged(bool derivation, ShownList list, int unchanged, int refused)
    {
        var seed = RecordBatchImportTests.Seeded(pristine, Folder);
        // Two components with one primary, so that the two defaults are different lists.
        Edit(seed.Project, services =>
        {
            var entries = services.GetInstance<ILexEntryRepository>();
            var link = entries.GetObject(seed.Complex).EntryRefsOS[0];
            var other = entries.GetObject(seed.Variant);
            link.ComponentLexemesRS.Add(other);
            if (link.PrimaryLexemesRS.Count == 0) link.PrimaryLexemesRS.Add(entries.GetObject(seed.Main));
            if (!derivation) return;
            link.ComplexEntryTypesRS.Clear();
            link.ComplexEntryTypesRS.Add(services.GetInstance<ILexEntryTypeRepository>()
                .GetObject(LexEntryTypeTags.kguidLexTypDerivation));
        });
        var made = Write(seed.Project, "complex.fw.md", seed.Complex, edit: document => Ref(document)["show-complex-forms-in"] = null);

        var request = new RecordImportRequest(seed.Project, null, DraftName, null, false, Folder, true, null, null);
        var staged = RecordImportCommand.Run(request, TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        DraftRationale.Author(seed.Project, DraftName, "Create entries", "The record files describe new entries.");
        var finalized = DraftRationale.Finalize(new(seed.Project, Version, DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dryRun = DryRunJobRunner.Run(seed.Project, Version, finalized.Value!.ProposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        var applied = ProposalCommands.Apply(new(seed.Project, Version, finalized.Value.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        if (list != ShownList.LeftAlone)
            Edit(seed.Project, services =>
            {
                var link = services.GetInstance<ILexEntryRepository>().GetObject(made).EntryRefsOS[0];
                var shown = link.ShowComplexFormsInRS;
                if (list == ShownList.Emptied) shown.Clear();
                // A Derivation gains the component it does not show; any other type loses one of the two it does.
                else if (derivation) shown.Add(link.ComponentLexemesRS.Single(item => !shown.Contains(item)));
                else shown.RemoveAt(1);
            });

        var again = RecordImportCommand.Run(request with { DraftName = null }, TestActors.Person);

        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.Equal((unchanged, refused), (again.Value!.Dir!.Unchanged, again.Value.Dir.Refused));
    }

    private static void Edit(string project, Action<ILcmServiceLocator> edit)
    {
        using var cache = new FwDataProjectLoader().LoadCache(project);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => edit(cache.ServiceLocator));
        new FwDataProjectLoader().SavePrivate(cache);
    }
}
