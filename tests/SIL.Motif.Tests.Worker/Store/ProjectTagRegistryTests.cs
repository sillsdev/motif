using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Store;
using Xunit;
using SIL.Motif.Host;

namespace SIL.Motif.Tests.Store;

public sealed class ProjectTagRegistryTests : IDisposable
{
    private const int TaggedMachineSchema = 3;
    private const int OriginalMachineSchema = 1;
    private readonly string _root = MachineScope.UniqueScratch("motif-project-tags-");

    public ProjectTagRegistryTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void RecordingChoosesTheLanguageThenFolderAndKeepsAnExistingTag()
    {
        using var machine = MachineDatabase.Open(_root);
        var registry = new KnownProjectRegistry(machine);
        var seen = new DateTimeOffset(2026, 10, 24, 0, 0, 0, TimeSpan.Zero);
        var first = Project("cebuano", "ceb");
        var second = Project("wolff", "ceb");

        registry.Record("first", first, seen);
        registry.Record("second", second, seen);

        Assert.Equal("ceb", ReadTag(machine, "first"));
        Assert.Equal("wolff", ReadTag(machine, "second"));

        WriteTag(machine, "second", "custom");
        File.WriteAllText(second, ProjectXml("eng"));
        registry.Record("second", second, seen.AddDays(1));

        Assert.Equal("custom", ReadTag(machine, "second"));
    }

    [Fact]
    public void AMixedCaseFolderFallbackIsNormalisedAndNumberedWhenItClashes()
    {
        using var machine = MachineDatabase.Open(_root);
        var registry = new KnownProjectRegistry(machine);
        var seen = new DateTimeOffset(2026, 10, 24, 0, 0, 0, TimeSpan.Zero);

        registry.Record("holder", Project("holder", "tur"), seen);
        registry.Record("one", Project("a/MotifSyntheticTurkic", "tur"), seen);
        registry.Record("two", Project("b/MotifSyntheticTurkic", "tur"), seen);
        registry.Record("three", Project("c/Wolff Dictionary", "tur"), seen);

        Assert.Equal("tur", ReadTag(machine, "holder"));
        Assert.Equal("motifsynth", ReadTag(machine, "one"));
        Assert.Equal("motifsynt2", ReadTag(machine, "two"));
        Assert.Equal("wolff-dict", ReadTag(machine, "three"));
    }

    [Fact]
    public void RecordingRefusesInvalidFolderFallbacksWithoutPersistingRows()
    {
        using var machine = MachineDatabase.Open(_root);
        var registry = new KnownProjectRegistry(machine);
        var seen = new DateTimeOffset(2026, 10, 24, 0, 0, 0, TimeSpan.Zero);
        var languageOwner = Project("language-owner", "wol");
        registry.Record("language-owner", languageOwner, seen);

        var invalidFolder = Project("###", "wol");
        var invalid = Assert.Throws<ProjectTagException>(() => registry.Record("invalid-folder", invalidFolder, seen));
        Assert.Equal(ProjectTagProblem.Invalid, invalid.Problem);
        Assert.Null(registry.Find("invalid-folder"));
    }

    [Fact]
    public void RecordingNumbersTheLanguageCodeWhenBothLanguageAndValidFolderNameAreTaken()
    {
        using var machine = MachineDatabase.Open(_root);
        var registry = new KnownProjectRegistry(machine);
        var seen = new DateTimeOffset(2026, 10, 24, 0, 0, 0, TimeSpan.Zero);

        var scratch = Project("scratch/swh", "swh");
        var live = Project("live/swh", "swh");
        registry.Record("scratch", scratch, seen);
        registry.Record("live", live, seen);
        Assert.Equal("swh", ReadTag(machine, "scratch"));
        Assert.Equal("swh-2", ReadTag(machine, "live"));

        var languageOwner = Project("language-owner", "wol");
        var folderOwner = Project("folder-owner", "eng");
        var takenFolder = Project("nested/wolff", "wol");
        registry.Record("language-owner", languageOwner, seen);
        registry.RecordWithTag("folder-owner", folderOwner, seen, "wolff");
        registry.Record("taken-folder", takenFolder, seen);
        Assert.Equal("wol-2", ReadTag(machine, "taken-folder"));
    }

    [Fact]
    public void RecordWithTagRefusalNamesTheCollidingProjectAndActionableCures()
    {
        using var machine = MachineDatabase.Open(_root);
        var registry = new KnownProjectRegistry(machine);
        var seen = new DateTimeOffset(2026, 10, 24, 0, 0, 0, TimeSpan.Zero);
        var scratch = Project("scratch/swh", "swh");
        var live = Project("live/swh", "swh");
        registry.RecordWithTag("scratch", scratch, seen, "swh");

        var taken = Assert.Throws<ProjectTagException>(() => registry.RecordWithTag("live", live, seen, "swh"));
        Assert.Equal(ProjectTagProblem.Taken, taken.Problem);
        Assert.Equal(scratch, taken.CollidingProjectPath);
        Assert.Contains("'swh'", taken.Message, StringComparison.Ordinal);
        Assert.Contains(scratch, taken.Message, StringComparison.Ordinal);
        Assert.Contains($"motif project tag --set <new-tag> --project \"{live}\"", taken.Message, StringComparison.Ordinal);
        Assert.Contains($"motif project tag --set <new-tag> --project \"{scratch}\"", taken.Message, StringComparison.Ordinal);
        Assert.Contains("MOTIF_WORKER_ROOT", taken.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMovedProjectKeepsItsLanguageTagBecauseTheStaleRowReleasesIt()
    {
        using var machine = MachineDatabase.Open(_root);
        var registry = new KnownProjectRegistry(machine);
        var seen = new DateTimeOffset(2026, 10, 24, 0, 0, 0, TimeSpan.Zero);
        var oldPath = Project("old-place", "ceb");
        registry.Record("old", oldPath, seen);
        Assert.Equal("ceb", ReadTag(machine, "old"));

        File.Delete(oldPath);
        var newPath = Project("new-place", "ceb");
        registry.Record("new", newPath, seen);

        Assert.Equal("ceb", ReadTag(machine, "new"));
        Assert.Null(registry.Find("old")!.ProjectTag);
    }

    [Fact]
    public async Task CompetingConnectionsGiveOneProjectTheTagAndLeaveTheLoserUnchanged()
    {
        using var firstMachine = MachineDatabase.Open(_root);
        using var secondMachine = MachineDatabase.Open(_root);
        var firstRegistry = new KnownProjectRegistry(firstMachine);
        var secondRegistry = new KnownProjectRegistry(secondMachine);
        var seen = new DateTimeOffset(2026, 10, 24, 0, 0, 0, TimeSpan.Zero);
        var firstPath = Project("first", "eng");
        var secondPath = Project("second", "fra");
        firstRegistry.RecordWithTag("first", firstPath, seen, "first");
        firstRegistry.RecordWithTag("second", secondPath, seen, "second");

        using var barrier = new Barrier(2);
        var attempts = await Task.WhenAll(
            Task.Run(() => ClaimAfterBarrier(barrier, firstRegistry, "first", firstPath, seen.AddDays(1))),
            Task.Run(() => ClaimAfterBarrier(barrier, secondRegistry, "second", secondPath, seen.AddDays(2))));

        var winner = Assert.Single(attempts, attempt => attempt.Refusal is null);
        var loser = Assert.Single(attempts, attempt => attempt.Refusal is not null);
        Assert.Equal(ProjectTagProblem.Taken, loser.Refusal!.Problem);

        var first = firstRegistry.Find("first")!;
        var second = firstRegistry.Find("second")!;
        Assert.Equal(1, firstRegistry.List().Count(project => project.ProjectTag == "shared"));
        Assert.Equal("shared", firstRegistry.Find(winner.WorkspaceKey)!.ProjectTag);

        var loserBeforeTag = loser.WorkspaceKey == "first" ? "first" : "second";
        var loserBeforePath = loser.WorkspaceKey == "first" ? firstPath : secondPath;
        Assert.Equal(loserBeforeTag, loser.WorkspaceKey == "first" ? first.ProjectTag : second.ProjectTag);
        Assert.Equal(Path.GetFullPath(loserBeforePath), loser.WorkspaceKey == "first"
            ? first.FullFwDataPath : second.FullFwDataPath);
        Assert.Equal(seen, loser.WorkspaceKey == "first" ? first.LastSeenUtc : second.LastSeenUtc);
    }

    [Fact]
    public void ARegistryWithThePreviousMachineSchemaIsBackedUpThenRebuiltEmpty()
    {
        var path = Path.Combine(_root, "motif.db");
        CreatePreviousRegistry(path);
        var before = File.ReadAllBytes(path);

        using (MachineDatabase.Open(_root)) { }

        Assert.Equal(TaggedMachineSchema, MachineSchema.CurrentSchema);
        Assert.Equal(TaggedMachineSchema, ReadUserVersion(path));
        var backup = Assert.Single(Directory.GetDirectories(MachineDatabase.BackupsRoot(_root)));
        Assert.Equal(OriginalMachineSchema, ReadUserVersion(Path.Combine(backup, "store.sqlite")));
        Assert.NotEqual(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void RelocateMovesTheTagToTheNewPathAndDeletesTheOldRow()
    {
        using var machine = MachineDatabase.Open(_root);
        var registry = new KnownProjectRegistry(machine);
        var seen = new DateTimeOffset(2026, 10, 24, 0, 0, 0, TimeSpan.Zero);
        var oldPath = Project("old", "ceb");
        var newPath = Project("moved", "ceb");
        registry.RecordWithTag("old", oldPath, seen, "custom");

        var relocated = registry.Relocate("old", "moved", newPath, seen.AddHours(2), transferTag: true);

        Assert.Equal("custom", relocated.TransferredTag);
        Assert.Equal("custom", relocated.Record.ProjectTag);
        Assert.Equal(Path.GetFullPath(newPath), relocated.Record.FullFwDataPath);
        Assert.Null(registry.Find("old"));
        Assert.Equal("custom", registry.Find("moved")!.ProjectTag);
    }

    [Fact]
    public void RelocateMovesTheTagIntoAnExistingTaglessRowWithoutTouchingUnrelatedRows()
    {
        using var machine = MachineDatabase.Open(_root);
        var registry = new KnownProjectRegistry(machine);
        var seen = new DateTimeOffset(2026, 10, 24, 0, 0, 0, TimeSpan.Zero);
        var oldPath = Project("old", "ceb");
        var newPath = Project("moved", "ceb");
        var otherPath = Project("other", "fra");
        registry.RecordWithTag("old", oldPath, seen, "custom");
        registry.RecordWithTag("other", otherPath, seen, "fra");
        using (var connection = machine.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO KnownProjects (WorkspaceKey, FullFwDataPath, LastSeenUtc, ProjectTag) " +
                "VALUES ('moved', $path, $seen, NULL);";
            command.Parameters.AddWithValue("$path", Path.GetFullPath(newPath));
            command.Parameters.AddWithValue("$seen", seen.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }

        var relocated = registry.Relocate("old", "moved", newPath, seen.AddHours(2), transferTag: true);

        Assert.Equal("custom", relocated.TransferredTag);
        Assert.Null(registry.Find("old"));
        Assert.Equal("custom", registry.Find("moved")!.ProjectTag);
        Assert.Equal("fra", registry.Find("other")!.ProjectTag);
    }

    [Fact]
    public void RelocateDoesNotOverwriteADistinctExistingTagOnTheNewPath()
    {
        using var machine = MachineDatabase.Open(_root);
        var registry = new KnownProjectRegistry(machine);
        var seen = new DateTimeOffset(2026, 10, 24, 0, 0, 0, TimeSpan.Zero);
        var oldPath = Project("old", "ceb");
        var newPath = Project("moved", "ceb");
        registry.RecordWithTag("old", oldPath, seen, "old-tag");
        registry.RecordWithTag("moved", newPath, seen, "new-tag");

        var relocated = registry.Relocate("old", "moved", newPath, seen.AddHours(2), transferTag: true);

        Assert.Null(relocated.TransferredTag);
        Assert.Equal("new-tag", relocated.Record.ProjectTag);
        Assert.Equal("old-tag", registry.Find("old")!.ProjectTag);
        Assert.Equal("new-tag", registry.Find("moved")!.ProjectTag);
    }

    [Fact]
    public void RelocateLeavesTheOldTagAloneWhenTransferTagIsFalse()
    {
        using var machine = MachineDatabase.Open(_root);
        var registry = new KnownProjectRegistry(machine);
        var seen = new DateTimeOffset(2026, 10, 24, 0, 0, 0, TimeSpan.Zero);
        var oldPath = Project("old", "ceb");
        var newPath = Project("moved", "ceb");
        registry.RecordWithTag("old", oldPath, seen, "ceb");

        var relocated = registry.Relocate("old", "moved", newPath, seen.AddHours(2), transferTag: false);

        Assert.Null(relocated.TransferredTag);
        Assert.Equal("moved", relocated.Record.ProjectTag);
        Assert.Equal("ceb", registry.Find("old")!.ProjectTag);
    }

    private string Project(string folder, string vernacular)
    {
        var directory = Path.Combine(_root, folder);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "project.fwdata");
        File.WriteAllText(path, ProjectXml(vernacular));
        return path;
    }

    private static string ProjectXml(string vernacular) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <languageproject version="7000072">
          <rt class="LangProject" guid="{Guid.NewGuid():D}" ownerguid="">
            <CurVernWss><Uni>{vernacular}</Uni></CurVernWss>
          </rt>
        </languageproject>
        """;

    private static ClaimOutcome ClaimAfterBarrier(
        Barrier barrier, KnownProjectRegistry registry, string workspaceKey, string path, DateTimeOffset seen)
    {
        if (!barrier.SignalAndWait(TimeSpan.FromSeconds(15)))
            throw new TimeoutException("Both project-tag claims did not reach the shared start barrier.");
        try
        {
            registry.RecordWithTag(workspaceKey, path, seen, "shared");
            return new ClaimOutcome(workspaceKey, null);
        }
        catch (ProjectTagException exception)
        {
            return new ClaimOutcome(workspaceKey, exception);
        }
    }

    private sealed record ClaimOutcome(string WorkspaceKey, ProjectTagException? Refusal);

    private static string ReadTag(MachineDatabase machine, string workspaceKey)
    {
        using var connection = machine.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProjectTag FROM KnownProjects WHERE WorkspaceKey = $key;";
        command.Parameters.AddWithValue("$key", workspaceKey);
        return command.ExecuteScalar() as string ?? throw new InvalidDataException("The project tag was not stored.");
    }

    private static void WriteTag(MachineDatabase machine, string workspaceKey, string tag)
    {
        using var connection = machine.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE KnownProjects SET ProjectTag = $tag WHERE WorkspaceKey = $key;";
        command.Parameters.AddWithValue("$tag", tag);
        command.Parameters.AddWithValue("$key", workspaceKey);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private static void CreatePreviousRegistry(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            PRAGMA application_id = {MachineSchema.ApplicationId};
            CREATE TABLE KnownProjects (
                WorkspaceKey TEXT PRIMARY KEY,
                FullFwDataPath TEXT NOT NULL,
                LastSeenUtc TEXT NOT NULL
            );
            CREATE TABLE Usage (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                TimestampUtc TEXT NOT NULL,
                Command TEXT NOT NULL,
                ArgumentShapeJson TEXT NOT NULL
            );
            PRAGMA user_version = {OriginalMachineSchema};
            """;
        command.ExecuteNonQuery();
    }

    private static int ReadUserVersion(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
