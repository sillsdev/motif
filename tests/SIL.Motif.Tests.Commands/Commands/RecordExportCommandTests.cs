using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Records;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.TextEditing.Project;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class RecordExportCommandTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _folder = MachineScope.UniqueScratch("motif-export-");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); }
        catch (IOException) { }
    }

    private int _seeded;

    private (string Project, Guid Entry) Fixture(int entries = 1)
    {
        Directory.CreateDirectory(_folder);
        using var cache = pristine.NewScratch();
        Guid first = default;
        _seeded = cache.ServiceLocator.GetInstance<ILexEntryRepository>().Count;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            for (var index = 0; index < entries; index++)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                if (index == 0) first = entry.Guid;
                var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = form;
                form.Form.set_String(cache.DefaultVernWs, "zzword" + index);
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.Gloss.set_String(cache.DefaultAnalWs, "zzgloss" + index);
                sense.Definition.set_String(cache.DefaultAnalWs, "zzdefinition" + index);
            }
        });
        new FwDataProjectLoader().Save(cache);
        return (cache.ProjectId.Path, first);
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void ExportingOneRecordThenImportingItPlansNoChange()
    {
        var (project, entry) = Fixture();
        var before = Hash(project);
        var file = Path.Combine(_folder, "entry.md");

        var exported = RecordExportCommand.Run(new(project, file, entry.ToString("D")), TestActors.Person);

        Assert.True(exported.Succeeded, exported.Refusal?.Message);
        Assert.Equal("lexicon/entry", exported.Value!.RecordKind);
        Assert.Equal(1, exported.Value.WrittenCount);
        Assert.Equal(0, exported.Value.NotWrittenCount);
        Assert.True(exported.Value.UnexportedCount > 0);
        Assert.Equal(exported.Value.UnexportedCount, exported.Value.Unexported.Sum(item => item.Count));
        Assert.Equal(before, Hash(project));

        var imported = RecordImportCommand.Run(new(project, file), TestActors.Person);
        Assert.True(imported.Succeeded, imported.Refusal?.Message);
        Assert.Equal("fresh", imported.Value!.BaseVerdict);
        Assert.Equal(0, imported.Value.ChangeCount);
        Assert.Equal(0, imported.Value.OperationCount);
        Assert.Equal(0, imported.Value.RefusalCount);
        Assert.Equal(before, Hash(project));
    }

    [Fact]
    public void ExportingEveryRecordWritesOneFilePerRecordNamedByItsGuidAndEachImportsAsNoChange()
    {
        var (project, _) = Fixture(3);
        var folder = Path.Combine(_folder, "all");

        var exported = RecordExportCommand.Run(new(project, folder, All: true), TestActors.Person);

        Assert.True(exported.Succeeded, exported.Refusal?.Message);
        Assert.Equal(_seeded + 3, exported.Value!.RecordCount);
        Assert.Equal(_seeded + 3, exported.Value.WrittenCount);
        var files = Directory.GetFiles(folder);
        Assert.Equal(_seeded + 3, files.Length);
        Assert.All(files, file => Assert.Matches(@"^[0-9a-f]{8}-([0-9a-f]{4}-){3}[0-9a-f]{12}\.md$", Path.GetFileName(file)));
        foreach (var file in files)
        {
            var imported = RecordImportCommand.Run(new(project, file), TestActors.Person);
            Assert.True(imported.Succeeded, imported.Refusal?.Message);
            Assert.Equal(0, imported.Value!.ChangeCount);
        }
    }

    [Fact]
    public void ExportingAgainAfterReopeningTheProjectWritesTheSameBytes()
    {
        var (project, entry) = Fixture();
        string FirstExport()
        {
            using var cache = new FwDataProjectLoader().LoadCache(project);
            var schema = ProjectRecordSchema.Generate(cache, ProjectRecordSchema.LexiconEntryOverlay);
            return new ProjectRecordExporter(cache, schema).Export(entry).Text!;
        }
        var one = FirstExport();
        var two = FirstExport();
        Assert.Equal(one, two);

        var a = Path.Combine(_folder, "a.md");
        var b = Path.Combine(_folder, "b.md");
        Assert.True(RecordExportCommand.Run(new(project, a, entry.ToString("D")), TestActors.Person).Succeeded);
        Assert.True(RecordExportCommand.Run(new(project, b, entry.ToString("D")), TestActors.Person).Succeeded);
        Assert.Equal(File.ReadAllBytes(a), File.ReadAllBytes(b));
        Assert.Equal(Encoding.UTF8.GetBytes(one), File.ReadAllBytes(a));
    }

    [Fact]
    public void AnEditedFileOfAProjectThatChangedSinceTheExportIsRefusedAsStale()
    {
        var (project, entry) = Fixture();
        var file = Path.Combine(_folder, "entry.md");
        Assert.True(RecordExportCommand.Run(new(project, file, entry.ToString("D")), TestActors.Person).Succeeded);
        using (var cacheLease = ProjectApplyLease.TryAcquire(project)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(project, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entry).SensesOS[0].Gloss.set_String(cache.DefaultAnalWs, "zzchanged"));
            new FwDataProjectLoader().Save(cache);
        }

        var imported = RecordImportCommand.Run(new(project, file), TestActors.Person);

        Assert.Equal(RefusalCodes.RecordImportPlanRefused, imported.Refusal!.Code);
        Assert.Equal("stale", imported.Refusal.Facts["baseVerdict"]);
    }

    [Fact]
    public void ABadRequestOrAnExistingFileIsRefusedAndWritesNothing()
    {
        var (project, entry) = Fixture();
        var file = Path.Combine(_folder, "entry.md");
        var id = entry.ToString("D");

        Assert.Equal(RefusalCodes.RecordExportInvalidRequest, RecordExportCommand.Run(new(project, file), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.RecordExportInvalidRequest, RecordExportCommand.Run(new(project, file, id, null, true), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.RecordExportInvalidRequest, RecordExportCommand.Run(new(project, file, "not-a-guid"), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.RecordExportNotFound, RecordExportCommand.Run(new(project, file, Guid.NewGuid().ToString("D")), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.RecordExportNotFound, RecordExportCommand.Run(new(project, file, id, "nonsense/kind"), TestActors.Person).Refusal!.Code);
        Assert.False(File.Exists(file));

        Assert.True(RecordExportCommand.Run(new(project, file, id), TestActors.Person).Succeeded);
        var before = Hash(file);
        var again = RecordExportCommand.Run(new(project, file, id), TestActors.Person);
        Assert.Equal(RefusalCodes.RecordExportOutputUnwritable, again.Refusal!.Code);
        Assert.Equal(before, Hash(file));
        foreach (var code in new[] { RefusalCodes.RecordExportInvalidRequest, RefusalCodes.RecordExportNotFound, RefusalCodes.RecordExportOutputUnwritable })
            Assert.Contains(code, RefusalCatalog.Specs.Keys);
    }

    [Fact]
    public void AnExistingFileAmongManyRefusesTheWholeFolderBeforeAnythingIsWritten()
    {
        var (project, entry) = Fixture(2);
        var folder = Path.Combine(_folder, "all");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, entry.ToString("D") + ".md"), "keep");

        var outcome = RecordExportCommand.Run(new(project, folder, All: true), TestActors.Person);

        Assert.Equal(RefusalCodes.RecordExportOutputUnwritable, outcome.Refusal!.Code);
        Assert.Single(Directory.GetFiles(folder));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(folder, entry.ToString("D") + ".md")));
    }

    [Fact]
    public void ForceOverSeveralTargetsReplacesNoneAndNamesEveryBlockingFileWhenSomeCannotBeReplaced()
    {
        var (project, entry) = Fixture(3);
        var root = MachineScope.Scratch("motif-out", "export-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.True(RecordExportCommand.Run(new(project, root, All: true), TestActors.Mcp).Succeeded);
            var files = Directory.GetFiles(root, "*.md").Order().ToList();
            Assert.True(files.Count >= 3);
            File.AppendAllText(files[0], "edited");
            File.AppendAllText(files[1], "edited");
            var before = files.ToDictionary(file => file, Hash);

            var outcome = RecordExportCommand.Run(new(project, root, All: true, Force: true), TestActors.Mcp);

            Assert.Equal(RefusalCodes.ReadOutNotMotifFile, outcome.Refusal!.Code);
            Assert.Equal("2", outcome.Refusal.Facts["blockedCount"]);
            foreach (var name in files.Take(2).Select(Path.GetFileName)) Assert.Contains(name!, outcome.Refusal.Facts["blocked"]);
            foreach (var file in files) Assert.Equal(before[file], Hash(file));
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void ManyBlockingTargetsAreCountedInFullButOnlyTenAreNamedAndCausesAreSeparated()
    {
        var (project, _) = Fixture(12);
        var root = MachineScope.Scratch("motif-out", "export-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.True(RecordExportCommand.Run(new(project, root, All: true), TestActors.Mcp).Succeeded);
            var files = Directory.GetFiles(root, "*.md");
            Assert.True(files.Length >= 12);
            File.Delete(files[0]);
            Directory.CreateDirectory(files[0]);

            var outcome = RecordExportCommand.Run(new(project, root, All: true), TestActors.Mcp);

            Assert.Equal(files.Length.ToString(), outcome.Refusal!.Facts["blockedCount"]);
            Assert.Equal(10, outcome.Refusal.Facts["blocked"].Split(';').Length);
            Assert.Contains("(" + (files.Length - 1) + " exist without force)", outcome.Refusal.Message);
            Assert.Equal(files.Length - 1, Directory.GetFiles(root, "*.md").Length);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void AMoveThatFailsAfterAnotherFileWasReplacedPutsEveryOriginalAndTheLedgerBack()
    {
        var (project, _) = Fixture(3);
        var root = MachineScope.Scratch("motif-out", "export-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.True(RecordExportCommand.Run(new(project, root, All: true), TestActors.Mcp).Succeeded);
            var files = Directory.GetFiles(root, "*.md").Order().ToList();
            var ledger = Path.Combine(root, ".motif-out-receipts.json");
            var before = files.ToDictionary(file => file, Hash);
            var ledgerBefore = File.ReadAllText(ledger);
            var calls = 0;
            var refusal = new Refusal(RefusalCodes.ReadOutLedgerUnwritable, FailureReason.Refused, "forced failure");

            var (failed, _) = RecordExportCommand.WriteAll(files.Select(file => (file, "new text of " + Path.GetFileName(file))).ToList(), true, project, TestActors.Mcp,
                (full, temp, force, owner, actor) => ++calls == 2 ? refusal : OutFileGuard.Commit(full, temp, force, owner, actor));

            Assert.Same(refusal, failed);
            foreach (var file in files) Assert.Equal(before[file], Hash(file));
            Assert.Equal(ledgerBefore, File.ReadAllText(ledger));
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
            Assert.Empty(Directory.GetFiles(root, "*.bak"));

            Assert.Null(RecordExportCommand.WriteAll(files.Select(file => (file, "new text of " + Path.GetFileName(file))).ToList(), true, project, TestActors.Mcp).Refusal);
            foreach (var file in files) Assert.StartsWith("new text of", File.ReadAllText(file));
            Assert.Empty(Directory.GetFiles(root, "*.bak"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static readonly Refusal Forced = new(RefusalCodes.ReadOutLedgerUnwritable, FailureReason.Refused, "forced failure");

    private (string Project, string Root, List<string> Files, Dictionary<string, string> Before) ExportedAgentFolder()
    {
        var (project, _) = Fixture(3);
        var root = MachineScope.Scratch("motif-out", "export-" + Guid.NewGuid().ToString("N"));
        Assert.True(RecordExportCommand.Run(new(project, root, All: true), TestActors.Mcp).Succeeded);
        var files = Directory.GetFiles(root, "*.md").Order().ToList();
        return (project, root, files, files.ToDictionary(file => file, Hash));
    }

    [Fact]
    public void AMoveThatThrowsAfterAnotherFileWasReplacedPutsEveryOriginalBackAndRethrows()
    {
        var (project, root, files, before) = ExportedAgentFolder();
        try
        {
            var calls = 0;
            Assert.Throws<IOException>(() => RecordExportCommand.WriteAll(files.Select(file => (file, "new")).ToList(), true, project, TestActors.Mcp,
                (full, temp, force, owner, actor) => ++calls == 2 ? throw new IOException("disk") : OutFileGuard.Commit(full, temp, force, owner, actor)));
            foreach (var file in files) Assert.Equal(before[file], Hash(file));
            Assert.Empty(Directory.GetFiles(root, "*.bak"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void ARestoreThatFailsNamesWhatIsLeftWhereAndStillRestoresTheRest()
    {
        var (project, root, files, before) = ExportedAgentFolder();
        try
        {
            var calls = 0;
            var (refusal, _) = RecordExportCommand.WriteAll(files.Select(file => (file, "new")).ToList(), true, project, TestActors.Mcp, (full, temp, force, owner, actor) =>
            {
                if (++calls < 2) return OutFileGuard.Commit(full, temp, force, owner, actor);
                File.Delete(files[0]);
                Directory.CreateDirectory(files[0]);
                File.WriteAllText(Path.Combine(files[0], "x"), "x");
                return Forced;
            });

            Assert.Equal(RefusalCodes.RecordExportOutputUnwritable, refusal!.Code);
            Assert.Contains(".bak", refusal.Message);
            Assert.Equal("2", refusal.Facts["strandedCount"]);
            Assert.Equal(before[files[1]], Hash(files[1]));
            Assert.Single(Directory.GetFiles(root, "*.bak"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void AFailedFirstExportWithNoLedgerLeavesNoLedgerAndNoFiles()
    {
        var (project, _) = Fixture(2);
        var root = MachineScope.Scratch("motif-out", "export-" + Guid.NewGuid().ToString("N"));
        try
        {
            var files = new[] { Path.Combine(root, "a.md"), Path.Combine(root, "b.md") };
            var calls = 0;
            var (refusal, _) = RecordExportCommand.WriteAll(files.Select(file => (file, "new")).ToList(), false, project, TestActors.Mcp,
                (full, temp, force, owner, actor) => ++calls == 2 ? Forced : OutFileGuard.Commit(full, temp, force, owner, actor));

            Assert.Same(Forced, refusal);
            Assert.Empty(Directory.GetFiles(root));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void ALeftoverSetAsideOriginalRefusesTheNextExportAndNothingIsDeleted()
    {
        var (project, root, files, before) = ExportedAgentFolder();
        try
        {
            var leftover = files[1] + "." + Guid.NewGuid().ToString("N") + ".bak";
            File.Move(files[1], leftover);

            var again = RecordExportCommand.Run(new(project, root, All: true, Force: true), TestActors.Mcp);

            Assert.Equal(RefusalCodes.RecordExportLeftoverBackup, again.Refusal!.Code);
            Assert.Equal("1", again.Refusal.Facts["leftoverCount"]);
            Assert.Contains(Path.GetFileName(leftover), again.Refusal.Facts["leftover"]);
            Assert.True(File.Exists(leftover));
            Assert.False(File.Exists(files[1]));
            Assert.Equal(before[files[0]], Hash(files[0]));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void AnAgentWritingOutsideTheAllowedRootsIsRefusedBeforeAnyFolderOrTempFileExists()
    {
        var (project, entry) = Fixture();
        var outside = Path.Combine(_folder, "elsewhere");

        var one = RecordExportCommand.Run(new(project, Path.Combine(outside, "one", "entry.md"), entry.ToString("D")), TestActors.Mcp);
        var all = RecordExportCommand.Run(new(project, Path.Combine(outside, "all"), All: true), TestActors.Mcp);
        var beside = RecordExportCommand.Run(new(project, Path.Combine(Path.GetDirectoryName(project)!, "entry.md"), entry.ToString("D")), TestActors.Mcp);

        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, one.Refusal!.Code);
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, all.Refusal!.Code);
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, beside.Refusal!.Code);
        Assert.False(Directory.Exists(outside));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(project)!, "entry.md")));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(project)!, "*.tmp"));
    }

    [Fact]
    public void AnAgentExportsInsideTheMotifOutFolderThroughTheLedgerAndForceReplacesOnlyItsOwnFile()
    {
        var (project, entry) = Fixture(2);
        var root = MachineScope.Scratch("motif-out", "export-" + Guid.NewGuid().ToString("N"));
        try
        {
            var id = entry.ToString("D");
            var single = Path.Combine(root, "entry.md");

            Assert.True(RecordExportCommand.Run(new(project, single, id), TestActors.Mcp).Succeeded);
            Assert.True(File.Exists(Path.Combine(root, ".motif-out-receipts.json")));
            Assert.Equal(RefusalCodes.RecordExportOutputUnwritable, RecordExportCommand.Run(new(project, single, id), TestActors.Mcp).Refusal!.Code);
            Assert.True(RecordExportCommand.Run(new(project, single, id, Force: true), TestActors.Mcp).Succeeded);

            File.AppendAllText(single, "edited");
            Assert.Equal(RefusalCodes.ReadOutNotMotifFile, RecordExportCommand.Run(new(project, single, id, Force: true), TestActors.Mcp).Refusal!.Code);

            var many = Path.Combine(root, "all");
            Assert.True(RecordExportCommand.Run(new(project, many, All: true), TestActors.Mcp).Succeeded);
            Assert.True(Directory.GetFiles(many, "*.md").Length >= 2);
            Assert.Empty(Directory.GetFiles(many, "*.tmp"));
            Assert.Null(RecordImportCommand.RefuseOutsideAgentRoots(project, single, Directory.GetCurrentDirectory()));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static readonly Regex Guids = new(@"[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}", RegexOptions.Compiled);

    private static string Normalize(string text)
    {
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var replaced = Guids.Replace(text, match =>
        {
            if (!seen.TryGetValue(match.Value, out var name)) seen[match.Value] = name = "GUID-" + (seen.Count + 1);
            return name;
        });
        return Regex.Replace(replaced, "sha256:[0-9a-f]{64}", "sha256:DIGEST").ReplaceLineEndings("\n");
    }

    private static string Resource(string name)
    {
        using var stream = typeof(RecordExportCommandTests).Assembly.GetManifestResourceStream("RecordExport." + name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    private static string Report(RecordExportResponse response) =>
        string.Concat(response.Unexported.Select(item => $"{item.Count}\t{item.Class}.{item.Field}\t{item.Reason}\n"));

    [Fact]
    public void TheExportedFileAndTheReportedListMatchTheirGoldens()
    {
        var (project, entry) = Fixture();
        var file = Path.Combine(_folder, "entry.md");

        var exported = RecordExportCommand.Run(new(project, file, entry.ToString("D")), TestActors.Person);

        Assert.True(exported.Succeeded, exported.Refusal?.Message);
        var actualFile = Normalize(File.ReadAllText(file));
        var actualReport = Report(exported.Value!);
        var candidates = Directory.CreateTempSubdirectory("motif-record-export-golden-").FullName;
        File.WriteAllText(Path.Combine(candidates, "entry.md"), actualFile);
        File.WriteAllText(Path.Combine(candidates, "unexported.tsv"), actualReport);
        Assert.True(Resource("entry.md") == actualFile, "The export differs from its golden; the candidate is at " + candidates);
        Assert.True(Resource("unexported.tsv") == actualReport, "The reported list differs from its golden; the candidate is at " + candidates);
    }
}
