using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

/// <summary><c>store relocate</c> through the CLI: confirmation by <c>--confirm</c>, JSON result, and its usage line.</summary>
public sealed class StoreRelocateArgvTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-store-relocate-");
    private readonly string _workerRoot =
        MachineScope.UniqueScratch("motif-store-relocate-worker-");

    public StoreRelocateArgvTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "a"));
        Directory.CreateDirectory(Path.Combine(_root, "b"));
        Directory.CreateDirectory(_workerRoot);
        var text = new System.Xml.Linq.XDocument(new System.Xml.Linq.XElement("languageproject",
            new System.Xml.Linq.XElement("rt", new System.Xml.Linq.XAttribute("class", "LangProject"),
                new System.Xml.Linq.XAttribute("guid", Guid.Parse("0d1f9e4a-5b3c-4a8e-9f10-2c3d4e5f6a7b"))))).ToString();
        File.WriteAllText(Original, text);
        File.WriteAllText(Copy, text);
        Assert.True(ProjectStoreCommand.Run(Original, MotifProductVersion.CurrentText,
            (_, _) => CommandOutcome<string>.Success("created")).Succeeded);
        File.Copy(Path.Combine(_root, "a", "p.motif.db"), Path.Combine(_root, "b", "p.motif.db"));
    }

    private string Original => Path.Combine(_root, "a", "p.fwdata");

    private string Copy => Path.Combine(_root, "b", "p.fwdata");

    [Fact]
    public void TheConfirmedCommandRelocatesTheStoreAndReportsJson()
    {
        var result = Run($"store relocate --project \"{Copy}\" --confirm \"{StoreRelocateCommand.ConfirmationPhrase}\" --json");

        Assert.True(result.ExitCode == 0, result.Error);
        using var document = JsonDocument.Parse(result.Output);
        Assert.True(document.RootElement.GetProperty("changed").GetBoolean());
        Assert.Equal(Path.GetFullPath(Copy), document.RootElement.GetProperty("newProjectPath").GetString());
        Assert.Equal(Path.GetFullPath(Original), document.RootElement.GetProperty("oldProjectPath").GetString());
        Assert.True(document.RootElement.GetProperty("oldProjectStillExists").GetBoolean());
    }

    [Fact]
    public void WithoutConfirmationTheCommandRefusesAndNamesThePhrase()
    {
        var result = Run($"store relocate --project \"{Copy}\"");

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), result.ExitCode);
        Assert.Contains(StoreRelocateCommand.ConfirmationPhrase, result.Error + result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingProjectFlagPrintsItsUsage()
    {
        var result = Run("store relocate");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("store relocate --project <fwdata>", result.Error, StringComparison.Ordinal);
        Assert.Contains(CommandCatalog.All, command => command.Name == "store relocate");
    }

    [Fact]
    public void RelocatingViaCliFromArchivedCopyMovesTagWithoutWarning()
    {
        var archived = Path.Combine(_root, "archived", "kor", "Koro.fwdata");
        var moved = Path.Combine(_root, "moved", "kor", "Koro.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(archived)!);
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        var xml = ProjectXml("0d1f9e4a-5b3c-4a8e-9f10-2c3d4e5f6a7b", "kor");
        File.WriteAllText(archived, xml);
        File.WriteAllText(moved, xml);
        Assert.True(ProjectStoreCommand.Run(archived, MotifProductVersion.CurrentText,
            (_, _) => CommandOutcome<string>.Success("created")).Succeeded);
        File.Copy(Path.ChangeExtension(archived, ".motif.db"), Path.ChangeExtension(moved, ".motif.db"));
        using (var machine = SIL.Motif.Host.Store.MachineDatabase.Open(_workerRoot))
            new SIL.Motif.Host.Store.KnownProjectRegistry(machine).Record(
                SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(new SIL.Motif.Contract.Projects.ProjectLocator(archived, "Koro")),
                archived, DateTimeOffset.UtcNow);

        var result = Run($"store relocate --project \"{moved}\" --confirm \"{StoreRelocateCommand.ConfirmationPhrase}\" --json");

        Assert.True(result.ExitCode == 0, result.Error);
        Assert.DoesNotContain("could not be recorded for background work", result.Error, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(result.Output);
        Assert.True(document.RootElement.GetProperty("changed").GetBoolean());
        Assert.Equal("kor", document.RootElement.GetProperty("transferredProjectTag").GetString());
        Assert.False(document.RootElement.TryGetProperty("notices", out _));
        var tagRead = Run($"project tag --project \"{moved}\" --json");
        Assert.True(tagRead.ExitCode == 0, tagRead.Error);
        using var tagDoc = JsonDocument.Parse(tagRead.Output);
        Assert.Equal("kor", tagDoc.RootElement.GetProperty("tag").GetString());
    }

    [RequiresSymbolicLinkFact]
    public void RelocatingViaCliFromSymlinkMovesTagWithoutWarning()
    {
        var realDir = Path.Combine(_root, "real", "kor");
        var linkDir = Path.Combine(_root, "link", "kor");
        Directory.CreateDirectory(realDir);
        Directory.CreateDirectory(Path.GetDirectoryName(linkDir)!);
        var realFwData = Path.Combine(realDir, "Koro.fwdata");
        var linkFwData = Path.Combine(linkDir, "Koro.fwdata");
        File.WriteAllText(realFwData, ProjectXml("0d1f9e4a-5b3c-4a8e-9f10-2c3d4e5f6a7b", "kor"));
        Directory.CreateSymbolicLink(linkDir, realDir);
        Assert.True(ProjectStoreCommand.Run(linkFwData, MotifProductVersion.CurrentText,
            (_, _) => CommandOutcome<string>.Success("created")).Succeeded);
        using (var machine = SIL.Motif.Host.Store.MachineDatabase.Open(_workerRoot))
            new SIL.Motif.Host.Store.KnownProjectRegistry(machine).Record(
                SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(new SIL.Motif.Contract.Projects.ProjectLocator(linkFwData, "Koro")),
                linkFwData, DateTimeOffset.UtcNow);

        var result = Run($"store relocate --project \"{realFwData}\" --confirm \"{StoreRelocateCommand.ConfirmationPhrase}\"");

        Assert.True(result.ExitCode == 0, result.Error);
        Assert.DoesNotContain("could not be recorded for background work", result.Error, StringComparison.Ordinal);
        Assert.Contains("Moved project tag 'kor'", result.Output, StringComparison.Ordinal);
        using var verifyMachine = SIL.Motif.Host.Store.MachineDatabase.Open(_workerRoot);
        var known = Assert.Single(new SIL.Motif.Host.Store.KnownProjectRegistry(verifyMachine).List());
        Assert.Equal(Path.GetFullPath(realFwData), known.FullFwDataPath);
        Assert.Equal("kor", known.ProjectTag);
    }

    [Fact]
    public void RelocatingViaCliKeepsOldTagAndAssignsNumberedTagWhenDifferentProjectGuidHoldsTheTag()
    {
        var originalDir = Path.Combine(_root, "orig", "kor");
        var movedDir = Path.Combine(_root, "moved2", "kor");
        Directory.CreateDirectory(originalDir);
        Directory.CreateDirectory(movedDir);
        var originalFwData = Path.Combine(originalDir, "Koro.fwdata");
        var movedFwData = Path.Combine(movedDir, "Koro.fwdata");
        const string oldGuid = "0d1f9e4a-5b3c-4a8e-9f10-2c3d4e5f6a7b";
        const string otherGuid = "9a8b7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d";
        File.WriteAllText(originalFwData, ProjectXml(oldGuid, "kor"));
        Assert.True(ProjectStoreCommand.Run(originalFwData, MotifProductVersion.CurrentText,
            (_, _) => CommandOutcome<string>.Success("created")).Succeeded);
        var storeCopy = Path.ChangeExtension(movedFwData, ".motif.db");
        File.Copy(Path.ChangeExtension(originalFwData, ".motif.db"), storeCopy);
        using (var store = new SqliteConnection($"Data Source={storeCopy};Pooling=False"))
        {
            store.Open();
            using var cmd = store.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Baselines (ProjectKey, ProjectIdentity, SemanticSnapshotDigest, ProjectionVersion, CapturedUtc,
                    BundleDigest, RootDirectory, FwDataPath, PublishedUtc, SourceLastWriteUtc)
                SELECT 'key', $guid, 'digest', '1', 'then', 'bundle', 'root', FullFwDataPath, 'then', 'then' FROM MotifMetadata;
                """;
            cmd.Parameters.AddWithValue("$guid", oldGuid);
            cmd.ExecuteNonQuery();
        }
        File.WriteAllText(originalFwData, ProjectXml(otherGuid, "kor"));
        File.WriteAllText(movedFwData, ProjectXml(oldGuid, "kor"));
        using (var machine = SIL.Motif.Host.Store.MachineDatabase.Open(_workerRoot))
            new SIL.Motif.Host.Store.KnownProjectRegistry(machine).Record(
                SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(new SIL.Motif.Contract.Projects.ProjectLocator(originalFwData, "Koro")),
                originalFwData, DateTimeOffset.UtcNow);

        var result = Run($"store relocate --project \"{movedFwData}\" --confirm \"{StoreRelocateCommand.ConfirmationPhrase}\"");

        Assert.True(result.ExitCode == 0, result.Error);
        Assert.DoesNotContain("could not be recorded for background work", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Moved project tag", result.Output, StringComparison.Ordinal);
        Assert.Equal("kor", SIL.Motif.Worker.Store.KnownProjectRecorder.ReadTag(
            _workerRoot, new SIL.Motif.Contract.Projects.ProjectLocator(originalFwData, "Koro")));
        Assert.Equal("kor-2", SIL.Motif.Worker.Store.KnownProjectRecorder.ReadTag(
            _workerRoot, new SIL.Motif.Contract.Projects.ProjectLocator(movedFwData, "Koro")));
    }

    private static string ProjectXml(string guid, string vernacular) =>
        new System.Xml.Linq.XDocument(new System.Xml.Linq.XElement("languageproject",
            new System.Xml.Linq.XElement("rt",
                new System.Xml.Linq.XAttribute("class", "LangProject"),
                new System.Xml.Linq.XAttribute("guid", Guid.Parse(guid)),
                new System.Xml.Linq.XElement("CurVernWss", new System.Xml.Linq.XElement("Uni", vernacular))))).ToString();

    private CliProcessResult Run(string arguments)
    {
        var start = CliProcess.NewStart();
        start.Arguments = arguments;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.Environment[MotifSettings.WorkerRoot] = _workerRoot;
        start.Environment[MotifSettings.DeveloperCommands] = null;
        return CliInProcess.RunStart(start);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        try { Directory.Delete(_workerRoot, recursive: true); } catch (IOException) { }
    }
}
