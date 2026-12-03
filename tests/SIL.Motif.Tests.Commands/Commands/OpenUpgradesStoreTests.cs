using System;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary><c>open</c> brings an older Motif store to the current schema and says what it did.</summary>
public sealed class OpenUpgradesStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-open-upgrade-" + Guid.NewGuid().ToString("N"));

    public OpenUpgradesStoreTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void OpeningAnOlderStoreUpgradesItWithABackupAndAReportAndALaterReadSucceeds()
    {
        var (project, storePath) = ProjectWithStoreAt("older", MotifSchema.CurrentSchema - 1);
        Assert.Equal("store.other-version", Read(project).Refusal!.Code);

        var opened = ProjectStoreCommand.OpenAndUpgradeStore(project, "1.0");

        Assert.True(opened.Succeeded, opened.Refusal?.Message);
        var state = opened.Value!;
        Assert.Equal(StoreOpenState.Upgraded, state.State);
        Assert.Equal(MotifSchema.CurrentSchema - 1, state.FromSchema);
        Assert.Equal(MotifSchema.CurrentSchema, state.ToSchema);
        Assert.True(Directory.Exists(state.BackupDirectory), "the pre-upgrade backup");
        Assert.True(File.Exists(storePath + ".upgrade.json"));
        Assert.Equal(storePath + ".upgrade.json", state.ReportPath);
        Assert.Equal(MotifSchema.CurrentSchema, UserVersion(storePath));
        Assert.True(Read(project).Succeeded);
    }

    [Fact]
    public void AProjectLoadFailureAfterTheUpgradeStillReportsTheUpgradeAndItsBackup()
    {
        var (project, _) = ProjectWithStoreAt("loadfails", MotifSchema.CurrentSchema - 1);

        var opened = SIL.Motif.Commands.ProposalCommands.Open(new SIL.Motif.Commands.Requests.OpenRequest(project, "1.0"));

        Assert.False(opened.Succeeded);
        var facts = opened.Refusal!.Facts;
        Assert.Equal("true", facts[RefusalFactNames.StoreUpgraded]);
        Assert.Equal((MotifSchema.CurrentSchema - 1).ToString(), facts["fromSchema"]);
        Assert.True(Directory.Exists(facts[RefusalFactNames.StoreBackupDirectory]));
        Assert.True(File.Exists(facts[RefusalFactNames.StoreUpgradeReport]));
        Assert.Contains("already upgraded", opened.Refusal.Message);
    }

    [Fact]
    public void OpeningACurrentStoreChangesNothingAndSaysItIsCurrent()
    {
        var (project, storePath) = ProjectWithStoreAt("current", MotifSchema.CurrentSchema);
        var before = File.ReadAllBytes(storePath);

        var opened = ProjectStoreCommand.OpenAndUpgradeStore(project, "1.0");

        Assert.Equal(StoreOpenState.Current, opened.Value!.State);
        Assert.Equal(before, File.ReadAllBytes(storePath));
        Assert.False(File.Exists(storePath + ".upgrade.json"));
    }

    [Fact]
    public void OpeningAProjectWithNoStoreCreatesNone()
    {
        var project = Path.Combine(_root, "none.fwdata");
        File.WriteAllText(project, "private test project");

        var opened = ProjectStoreCommand.OpenAndUpgradeStore(project, "1.0");

        Assert.Equal(StoreOpenState.Absent, opened.Value!.State);
        Assert.Empty(Directory.GetFiles(_root, "*.motif.db"));
    }

    [Fact]
    public void OpeningANewerStoreRefusesAndLeavesItAlone()
    {
        var (project, storePath) = ProjectWithStoreAt("newer", MotifSchema.CurrentSchema + 1);
        var before = File.ReadAllBytes(storePath);

        var opened = ProjectStoreCommand.OpenAndUpgradeStore(project, "1.0");

        Assert.Equal("store.other-version", opened.Refusal!.Code);
        Assert.True(opened.Refusal.Facts.ContainsKey(RefusalFactNames.StoreNewer));
        Assert.Equal(before, File.ReadAllBytes(storePath));
    }

    private (string Project, string Store) ProjectWithStoreAt(string name, int schema)
    {
        var project = Path.Combine(_root, name + ".fwdata");
        File.WriteAllText(project, "private test project");
        Assert.True(ProjectStoreCommand.Run(project, "1.0", (_, _) => CommandOutcome<string>.Success("created")).Succeeded);
        var store = ProjectDatabaseCatalog.DatabasePathFor(new ProjectLocator(project, name));
        using var connection = new SqliteConnection($"Data Source={store};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA user_version = {schema};";
        command.ExecuteNonQuery();
        return (project, store);
    }

    private static CommandOutcome<string> Read(string project) =>
        ProjectStoreCommand.ReadExisting(project, CommandOutcome<string>.Success("absent"), (_, _) => CommandOutcome<string>.Success("read"));

    private static int UserVersion(string store)
    {
        using var connection = new SqliteConnection($"Data Source={store};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
