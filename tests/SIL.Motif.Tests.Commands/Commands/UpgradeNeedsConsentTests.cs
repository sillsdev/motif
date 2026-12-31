using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>An upgrade that would delete saved results runs only when the person asks for that.</summary>
public sealed class UpgradeNeedsConsentTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-upgrade-consent-");

    public UpgradeNeedsConsentTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void OpenRefusesChangesNothingAndNamesWhatGoesAndTheCommand()
    {
        var (project, store) = OlderStoreWithSavedResults();
        var before = Hash(store);

        var refusal = ProposalCommands.Open(new OpenRequest(project, "1.0")).Refusal!;

        Assert.Equal("store.upgrade-deletes-results", refusal.Code);
        Assert.Equal(("1", "0", "0", "0"), (refusal.Facts["jobs"], refusal.Facts["assessments"],
            refusal.Facts["wordResults"], refusal.Facts["reviewReports"]));
        Assert.Contains($"motif open \"{project}\" --delete-saved-results", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Proposals", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Grammar Guide", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("motif baseline capture", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(before, Hash(store));
        Assert.Empty(Directory.GetDirectories(_root));
    }

    [Fact]
    public void AWritingCommandNeverUpgradesAStore()
    {
        var (project, store) = OlderStoreWithSavedResults();
        var before = Hash(store);
        var ran = false;

        var outcome = ProjectStoreCommand.Run(project, "1.0", (_, _) =>
        {
            ran = true;
            return CommandOutcome<string>.Success("wrote");
        });

        Assert.False(ran);
        Assert.Equal("store.other-version", outcome.Refusal!.Code);
        Assert.Equal(before, Hash(store));
    }

    [Fact]
    public void StatusRepairDoesNotDeleteSavedResultsAndNamesTheCommandThatDoes()
    {
        var (project, store) = OlderStoreWithSavedResults();
        var before = Hash(store);

        var status = StatusCommand.Repair(project).Value!;

        Assert.Equal($"motif open \"{project}\" --delete-saved-results", status.NextCommand);
        Assert.Equal(before, Hash(store));
    }

    private (string Project, string Store) OlderStoreWithSavedResults()
    {
        var project = Path.Combine(_root, "older.fwdata");
        File.WriteAllText(project, "private test project");
        var locator = new ProjectLocator(project, "older");
        var store = ProjectDatabaseCatalog.DatabasePathFor(locator);
        OlderStoreFixture.Create(store, locator);
        File.WriteAllBytes(store + ".use.lock", []);
        return (project, store);
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
