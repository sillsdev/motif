using System.IO.Compression;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.DomainServices.BackupRestore;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// <c>project export</c> writes a <c>.fwbackup</c> through LibLCM's own backup writer, so the zip layout and
/// <c>BackupSettings.xml</c> parse as FieldWorks's Restore reads them and the same restore code path round-trips it. A real
/// FieldWorks Restore cannot run here; <see cref="FieldWorksBackup.Restore"/> runs LibLCM's <c>ProjectRestoreService</c>,
/// the code FieldWorks's Restore calls.
/// </summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ProjectExportBackupTests(PristineProjectFixture pristine)
{
    private static string NewOutFolder() =>
        Directory.CreateDirectory(MachineScope.Scratch("SIL.Motif.Tests", Guid.NewGuid().ToString("N"))).FullName;

    private string NewProject()
    {
        using var cache = pristine.NewScratch();
        new FwDataProjectLoader().SavePrivate(cache);
        return cache.ProjectId.Path;
    }

    private static string[] Entries(string backup)
    {
        using var zip = ZipFile.OpenRead(backup);
        return zip.Entries.Select(entry => entry.FullName.Replace('\\', '/')).ToArray();
    }

    [Fact]
    public void TheBackupHasFieldWorksLayoutAndSettingsAndRestoresToTheSameProject()
    {
        var project = NewProject();
        var name = Path.GetFileNameWithoutExtension(project);
        var backup = Path.Combine(NewOutFolder(), name + ".fwbackup");

        var result = ProjectExportCommand.ExportBackup(new ProjectExportRequest(project, backup, "for the author"), TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal(backup, result.Value!.BackupPath);
        Assert.True(result.Value.Bytes > 0);
        var entries = Entries(backup);
        Assert.Contains(entries, entry => entry.EndsWith(name + ".fwdata", StringComparison.Ordinal));
        Assert.Contains(entries, entry => entry.EndsWith(LcmFileHelper.ksBackupSettingsFilename, StringComparison.Ordinal));
        Assert.Contains(entries, entry => entry.Contains("WritingSystemStore/", StringComparison.Ordinal));
        var settings = new BackupFileSettings(backup, true);
        settings.Validate();
        Assert.Equal(name, settings.ProjectName);
        Assert.Equal("for the author", settings.Comment);
        Assert.False(settings.IncludeSupportingFiles);

        var restored = FieldWorksBackup.Restore(backup);
        Assert.True(File.Exists(restored));
        using var cache = new FwDataProjectLoader().LoadCache(restored);
        Assert.True(cache.ServiceLocator.GetInstance<ILexEntryRepository>().Count > 0);
    }

    [Fact]
    public void AFolderGetsFieldWorksNameForTheBackup()
    {
        var project = NewProject();
        var folder = NewOutFolder();

        var result = ProjectExportCommand.ExportBackup(new ProjectExportRequest(project, folder, "ready"), TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var file = Path.GetFileName(result.Value!.BackupPath);
        Assert.Matches(new Regex("^" + Regex.Escape(Path.GetFileNameWithoutExtension(project)) + @" \d{4}-\d{2}-\d{2} \d{4} ready\.fwbackup$"), file);
        Assert.Equal(folder, Path.GetDirectoryName(result.Value.BackupPath));
    }

    [Fact]
    public void AnExtraIsInTheBackupOnlyWhenAsked()
    {
        var project = NewProject();
        var supporting = Path.Combine(Path.GetDirectoryName(project)!, LcmFileHelper.ksSupportingFilesDir);
        Directory.CreateDirectory(supporting);
        File.WriteAllText(Path.Combine(supporting, "notes.txt"), "kept");
        var folder = NewOutFolder();

        var without = ProjectExportCommand.ExportBackup(new ProjectExportRequest(project, Path.Combine(folder, "a.fwbackup")), TestActors.Person);
        var with = ProjectExportCommand.ExportBackup(new ProjectExportRequest(project, Path.Combine(folder, "b.fwbackup"),
            IncludeSupportingFiles: true), TestActors.Person);

        Assert.True(without.Succeeded && with.Succeeded, without.Refusal?.Message + with.Refusal?.Message);
        Assert.DoesNotContain(Entries(without.Value!.BackupPath), entry => entry.EndsWith("notes.txt", StringComparison.Ordinal));
        Assert.Contains(Entries(with.Value!.BackupPath), entry => entry.EndsWith("notes.txt", StringComparison.Ordinal));
        Assert.Equal(["supporting-files"], with.Value.Included);
        Assert.True(new BackupFileSettings(with.Value.BackupPath, true).IncludeSupportingFiles);
    }

    [Fact]
    public void AnExistingFileIsKeptWithoutForceAndReplacedWithIt()
    {
        var project = NewProject();
        var backup = Path.Combine(NewOutFolder(), "x.fwbackup");
        File.WriteAllText(backup, "old");

        var refused = ProjectExportCommand.ExportBackup(new ProjectExportRequest(project, backup), TestActors.Person);
        Assert.False(refused.Succeeded);
        Assert.Equal("old", File.ReadAllText(backup));

        var forced = ProjectExportCommand.ExportBackup(new ProjectExportRequest(project, backup, Force: true), TestActors.Person);
        Assert.True(forced.Succeeded, forced.Refusal?.Message);
        Assert.NotEqual("old", File.ReadAllText(backup));
    }

    [Fact]
    public void ANameThatIsNotAFwbackupIsRefusedAndNothingIsWritten()
    {
        var project = NewProject();
        var path = Path.Combine(NewOutFolder(), "x.zip");

        var result = ProjectExportCommand.ExportBackup(new ProjectExportRequest(project, path), TestActors.Person);

        Assert.Equal(RefusalCodes.ProjectInvalid, result.Refusal?.Code);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void AnAgentMayNotWriteOutsideTheAllowedRoots()
    {
        var project = NewProject();
        var folder = NewOutFolder();
        var path = Path.Combine(folder, "x.fwbackup");

        var result = ProjectExportCommand.ExportBackup(new ProjectExportRequest(project, path), TestActors.McpAs("lane/agent/session"));

        Assert.False(result.Succeeded);
        Assert.StartsWith("read.out", result.Refusal!.Code);
        Assert.False(File.Exists(path));

        var folderResult = ProjectExportCommand.ExportBackup(new ProjectExportRequest(project, folder), TestActors.McpAs("lane/agent/session"));

        Assert.False(folderResult.Succeeded);
        Assert.StartsWith("read.out", folderResult.Refusal!.Code);
        Assert.StartsWith("--out ", folderResult.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheProjectFwdataIsByteIdenticalAfterTheExport()
    {
        var project = NewProject();
        var before = File.ReadAllBytes(project);

        var result = ProjectExportCommand.ExportBackup(new ProjectExportRequest(project, Path.Combine(NewOutFolder(), "x.fwbackup")), TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal(before, File.ReadAllBytes(project));
    }

    [Fact]
    public void AProjectAnotherProcessHasOpenRefusesInUseAndWritesNothing()
    {
        var project = NewProject();
        var backup = Path.Combine(NewOutFolder(), "x.fwbackup");

        CommandOutcome<SIL.Motif.Contract.Responses.ProjectExportedResponse> result;
        using (new FileStream(project + ".lock", FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            result = ProjectExportCommand.ExportBackup(new ProjectExportRequest(project, backup), TestActors.Person);

        Assert.Equal(RefusalCodes.ProjectInUse, result.Refusal?.Code);
        Assert.False(File.Exists(backup));
    }

    [Fact]
    public void ExportBackupLendsAndCleansUpAStampedScratchFolder()
    {
        var project = NewProject();
        var tempRoot = NewOutFolder();
        var backup = Path.Combine(NewOutFolder(), "stamped.fwbackup");
        using var scope = MachineScope.UseTempRoot(tempRoot);

        var result = ProjectExportCommand.ExportBackup(new ProjectExportRequest(project, backup), TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var scratchRoot = Assert.Single(Directory.GetDirectories(tempRoot, "SIL.Motif.Scratch*"));
        Assert.Empty(Directory.GetFileSystemEntries(scratchRoot));
    }
}
