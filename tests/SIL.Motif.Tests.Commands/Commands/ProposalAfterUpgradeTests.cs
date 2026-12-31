using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using Xunit;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Commands;

/// <summary>A Proposal whose Trial an upgrade dropped still shows, and says it has no Trial.</summary>
public sealed class ProposalAfterUpgradeTests : IDisposable
{
    // These tests are about what an upgrade does, so each asks for one the way `open` does.
    private readonly IDisposable _upgrade = StoreUpgradeRequest.Allow(deleteSavedResults: true);
    private readonly string _root = MachineScope.Scratch("motif-proposal-after-upgrade", Guid.NewGuid().ToString("N"));

    public ProposalAfterUpgradeTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _upgrade.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void AProposalWhoseTrialIsGoneShowsAndHasNoTrialYet()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["trial-root"]);
        Assert.NotEmpty(Trials.ListFor(fixture.Database, fixture.Project, proposal.Id.Value));
        var store = fixture.Database.FullPath;
        fixture.Database.Dispose();
        StoreFiles.Quiesce(store);
        using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store, Pooling = false }.ToString()))
        {
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText = $"PRAGMA user_version = {MotifSchema.CurrentSchema - 1};";
            command.ExecuteNonQuery();
        }

        var opened = ProjectStoreCommand.OpenAndUpgradeStore(fixture.Project.FullFwDataPath, "1.0", deleteSavedResults: true);
        Assert.Equal(StoreOpenState.Upgraded, opened.Value!.State);

        var shown = ProposalCommands.Show(new ShowProposalRequest(fixture.Project.FullFwDataPath, "1.0", proposal.Id.Value), TestActors.Person);
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal(proposal.Id.Value, shown.Value!.ProposalId);
        Assert.Equal("proposed", shown.Value.Status);
        using var reopened = MotifDatabase.OpenOwned(store, fixture.Project, MotifSchema.CurrentSchema, new Version(1, 0));
        Assert.Empty(Trials.ListFor(reopened, fixture.Project, proposal.Id.Value));
    }
}
