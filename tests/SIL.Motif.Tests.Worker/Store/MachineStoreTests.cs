using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Store;

/// <summary>Covers the machine store: one database per logged-in user, holding Known projects.</summary>
public sealed class MachineStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-machine-" + Guid.NewGuid().ToString("N"));

    public MachineStoreTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void EveryMachineStoreConnectionHasTheBoundedBusyTimeout()
    {
        using var database = MachineDatabase.Open(_root);
        using var writer = database.OpenConnection();
        using var reader = database.OpenConnection();
        Assert.Equal(SqliteConnections.BusyTimeoutMilliseconds, BusyTimeout(writer));
        Assert.Equal(SqliteConnections.BusyTimeoutMilliseconds, BusyTimeout(reader));
        Assert.InRange(SqliteConnections.BusyTimeoutMilliseconds, 1, 60000);
    }

    [Fact]
    public void ALockHeldPastTheTimeoutIsBusyAndNeverCorruption()
    {
        using var database = MachineDatabase.Open(_root);
        var registry = new KnownProjectRegistry(database);
        using var holder = new SqliteConnection($"Data Source={database.FullPath};Pooling=False");
        holder.Open();
        Execute(holder, "BEGIN IMMEDIATE;");
        const string variable = "MOTIF_TEST_SQLITE_SHORT_TIMEOUT_FOR";
        IDisposable? scope = null;
        Exception? failure = null;
        try
        {
            scope = SIL.Motif.Contract.Settings.AmbientEnvironment.Push(new Dictionary<string, string?> { [variable] = database.FullPath });
            try { registry.Record("w", Path.Combine(_root, "p.fwdata"), DateTimeOffset.UtcNow); }
            catch (Exception exception) { failure = exception; }
        }
        finally { scope?.Dispose(); }
        Execute(holder, "ROLLBACK;");

        Assert.NotNull(failure);
        Assert.True(SqliteConnections.IsBusyInChain(failure), failure.ToString());
        Assert.False(failure is InvalidDataException);
    }

    [Fact]
    public void AShortLockReleasedWithinTheTimeoutSucceeds()
    {
        using var database = MachineDatabase.Open(_root);
        var registry = new KnownProjectRegistry(database);
        using var holder = new SqliteConnection($"Data Source={database.FullPath};Pooling=False");
        holder.Open();
        Execute(holder, "BEGIN IMMEDIATE;");
        var release = new Thread(() =>
        {
            Thread.Sleep(700);
            Execute(holder, "ROLLBACK;");
        });
        release.Start();

        registry.Record("w", Path.Combine(_root, "p.fwdata"), DateTimeOffset.UtcNow);

        release.Join();
        Assert.Single(registry.List());
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long BusyTimeout(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout;";
        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public void RecordingTheSameProjectTwiceUpdatesLastSeenRatherThanDuplicating()
    {
        using var database = MachineDatabase.Open(_root);
        var registry = new KnownProjectRegistry(database);
        var path = Path.Combine(_root, "project.fwdata");
        var firstSeen = new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero);
        var secondSeen = new DateTimeOffset(2026, 8, 2, 0, 0, 0, TimeSpan.Zero);

        registry.Record("workspace-1", path, firstSeen);
        registry.Record("workspace-1", path, secondSeen);

        var only = Assert.Single(registry.List());
        Assert.Equal("workspace-1", only.WorkspaceKey);
        Assert.Equal(path, only.FullFwDataPath);
        Assert.Equal(secondSeen, only.LastSeenUtc);
    }

    [Fact]
    public void ListReturnsWhatWasRecorded()
    {
        using var database = MachineDatabase.Open(_root);
        var registry = new KnownProjectRegistry(database);
        var seen = new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero);
        registry.Record("workspace-a", Path.Combine(_root, "a.fwdata"), seen);
        registry.Record("workspace-b", Path.Combine(_root, "b.fwdata"), seen);

        var listed = registry.List();
        Assert.Equal(2, listed.Count);
        Assert.Contains(listed, record => record.WorkspaceKey == "workspace-a");
        Assert.Contains(listed, record => record.WorkspaceKey == "workspace-b");
    }

    [Fact]
    public void ForgetRemovesAProjectAndAMissingFwdataIsStillRecordable()
    {
        using var database = MachineDatabase.Open(_root);
        var registry = new KnownProjectRegistry(database);
        var seen = new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero);

        // The sweep forgets a project whose file is gone; the registry itself never checks the file exists.
        var goneMissing = Path.Combine(_root, "gone.fwdata");
        registry.Record("workspace-gone", goneMissing, seen);
        Assert.Single(registry.List());

        registry.Forget("workspace-gone");
        Assert.Empty(registry.List());
    }

    [Fact]
    public void OpeningAProjectDatabaseAsAMachineDatabaseIsRefused()
    {
        var path = Path.Combine(_root, "motif.db");
        var locator = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        using (MotifDatabase.OpenOwned(path, locator, MotifSchema.CurrentSchema, new Version(1, 0))) { }

        var refusal = Assert.Throws<InvalidDataException>(() => MachineDatabase.Open(_root));
        // Two databases now refuse in the same words unless each says which one it is.
        Assert.Contains("Motif machine database", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OpeningAMachineDatabaseAsAProjectDatabaseIsRefused()
    {
        using (MachineDatabase.Open(_root)) { }

        var path = Path.Combine(_root, "motif.db");
        var locator = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        var refusal = Assert.Throws<InvalidDataException>(() =>
            MotifDatabase.OpenOwned(path, locator, MotifSchema.CurrentSchema, new Version(1, 0)));
        Assert.Contains("Motif database", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("machine", refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }
}
