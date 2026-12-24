using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>What <c>backlog show</c> and <c>backlog list</c> say about the Proposals that resolve an item.</summary>
public sealed class BacklogItemProposalsTests : IDisposable
{
    private const string V = "1.0";
    private readonly string _root = MachineScope.Scratch("motif-backlog-proposals", Guid.NewGuid().ToString("N"));

    public BacklogItemProposalsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string Project => _fixture.Project.FullFwDataPath;

    private TrialsTests.ProjectFixture? _store;
    private TrialsTests.ProjectFixture _fixture => _store ??= new TrialsTests.ProjectFixture(_root);

    private void Add(string title)
    {
        var outcome = BacklogCommands.Add(new AddBacklogItemRequest(Project, V, title), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
    }

    private void Resolve(string item, string proposal)
    {
        var outcome = BacklogCommands.Link(new LinkBacklogItemRequest(Project, V, item, ResolvedBy: proposal), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
    }

    private BacklogItemView Show(string item)
    {
        var outcome = BacklogCommands.Show(new ShowBacklogItemRequest(Project, V, item));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!.Item;
    }

    private static BacklogProposalItem Only(BacklogItemView item) => Assert.Single(item.Proposals!);

    private string Draft(string name)
    {
        var id = CanonicalId.Mint();
        new ProposalRepository(_fixture.Database).CreateDraft(name, id,
            $$"""{"proposalId":"{{id.Value}}","contractVersions":{},"requires":[],"operations":[]}""",
            TestActors.Person.Identity);
        return id.Value;
    }

    [Fact]
    public void AnItemWithNoProposalsShowsAnEmptyList()
    {
        Add("Plural -ti");

        var item = Show("BI-1");

        Assert.NotNull(item.Proposals);
        Assert.Empty(item.Proposals!);
        Assert.Equal("open", item.Status);
    }

    [Fact]
    public void ADraftShowsItsNameStateAndNoTrial()
    {
        Add("Plural -ti");
        Resolve("BI-1", Draft("plural-draft"));

        var item = Show("BI-1");
        var proposal = Only(item);

        Assert.Equal(("plural-draft", "draft", "draft"), (proposal.Name, proposal.State, proposal.Status));
        Assert.Equal(TrialStandingKind.NotTried, proposal.Trial!.Kind);
        Assert.Null(proposal.TrialJobId);
        Assert.Null(proposal.AppliedBy);
        Assert.Equal("draft", item.Stage);
    }

    [Fact]
    public void AProposalShowsItsLatestTrial()
    {
        Add("Plural -ti");
        var saved = _fixture.SaveProposal();
        _fixture.CreateJob(saved.Json, "2026-09-24T11:00:00Z", "the-trial", []);
        Resolve("BI-1", saved.Id.Value);

        var item = Show("BI-1");
        var proposal = Only(item);

        Assert.Equal(("proposal", "proposed"), (proposal.State, proposal.Status));
        Assert.Equal("the-trial", proposal.TrialJobId);
        Assert.NotNull(proposal.TrialCompletedUtc);
        Assert.NotEqual(TrialStandingKind.NotTried, proposal.Trial!.Kind);
        Assert.Equal("proposed", item.Stage);
    }

    [Fact]
    public void AnAppliedProposalShowsWhoAppliedItAndWhenAndTheItemReadsDoneWithoutAWrite()
    {
        Add("Plural -ti");
        var saved = _fixture.SaveProposal();
        Resolve("BI-1", saved.Id.Value);
        var before = Show("BI-1").UpdatedUtc;
        new ProposalRepository(_fixture.Database).SetStatus(saved.Id, "applied", null);
        using (var connection = _fixture.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc)
                VALUES ('r1', $id, $digest, '{"AppliedLogEntry":{"User":"Grace","TimestampUtc":"2026-12-07T09:30:00Z","Mode":"agent"}}', '2026-12-07T09:30:00Z');
                """;
            command.Parameters.AddWithValue("$id", saved.Id.Value);
            command.Parameters.AddWithValue("$digest", saved.Digest);
            command.ExecuteNonQuery();
        }

        var item = Show("BI-1");
        var proposal = Only(item);

        Assert.Equal(("applied", "applied"), (proposal.State, proposal.Status));
        Assert.Equal(("Grace", "2026-12-07T09:30:00Z", "agent"), (proposal.AppliedBy, proposal.AppliedUtc, proposal.AppliedMode));
        Assert.Equal(("closed", "done"), (item.Status, item.Outcome));
        Assert.Equal(before, item.UpdatedUtc);
    }

    [Fact]
    public void AnAppliedProposalWhoseTrialApplyReleasedIsNotCalledUntried()
    {
        Add("Plural -ti");
        var saved = _fixture.SaveProposal();
        Resolve("BI-1", saved.Id.Value);
        new ProposalRepository(_fixture.Database).SetStatus(saved.Id, "applied", null);
        using (var connection = _fixture.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc)
                VALUES ('r1', $id, $digest, '{"firstTrialUtc":"2026-12-07T09:00:00Z","AppliedLogEntry":{"User":"","TimestampUtc":"20261207T093000Z","Mode":"autonomous"}}', '2026-12-07T09:30:00Z');
                """;
            command.Parameters.AddWithValue("$id", saved.Id.Value);
            command.Parameters.AddWithValue("$digest", saved.Digest);
            command.ExecuteNonQuery();
        }

        var proposal = Only(Show("BI-1"));

        Assert.Null(proposal.Trial);
        Assert.Equal("autonomous", proposal.AppliedMode);
    }

    [Fact]
    public void AReceiptTrialWinsOverALaterTrialAndSurvivesReportRemoval()
    {
        Add("Plural -ti");
        var saved = _fixture.SaveProposal();
        _fixture.CreateJob(saved.Json, "2026-12-24T11:00:00Z", "later-trial", []);
        Resolve("BI-1", saved.Id.Value);
        new ProposalRepository(_fixture.Database).SetStatus(saved.Id, "applied", null);
        using (var connection = _fixture.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc)
                VALUES ('r1', $id, $digest, '{"firstTrialUtc":"2026-12-24T09:00:00Z","trial":{"JobId":"apply-trial","Standing":"Current","Reason":null,"Gate":"green","CompletedUtc":"2026-12-24T09:30:00+00:00"},"AppliedLogEntry":{"User":"","TimestampUtc":"20261224T094500Z","Mode":"autonomous"}}', '2026-12-24T09:45:00Z');
                DELETE FROM ReviewReports;
                """;
            command.Parameters.AddWithValue("$id", saved.Id.Value);
            command.Parameters.AddWithValue("$digest", saved.Digest);
            command.ExecuteNonQuery();
        }

        var proposal = Only(Show("BI-1"));

        Assert.True(proposal.TrialFromReceipt);
        Assert.Equal("apply-trial", proposal.TrialJobId);
        Assert.Equal(TrialStandingKind.Current, proposal.Trial!.Kind);
        Assert.Null(proposal.Trial.Reason);
        Assert.Equal("green", proposal.TrialGate);
        Assert.Equal(new DateTimeOffset(2026, 12, 24, 9, 30, 0, TimeSpan.Zero), proposal.TrialCompletedUtc);
    }

    [Fact]
    public void AnAppliedProposalWithoutATrialShowsNotTriedAndNoReceiptTrial()
    {
        Add("Guide note");
        var saved = _fixture.SaveProposal();
        Resolve("BI-1", saved.Id.Value);
        new ProposalRepository(_fixture.Database).SetStatus(saved.Id, "applied", null);
        using (var connection = _fixture.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc)
                VALUES ('r1', $id, $digest, '{"AppliedLogEntry":{"User":"","TimestampUtc":"20261224T094500Z","Mode":"autonomous"}}', '2026-12-24T09:45:00Z');
                """;
            command.Parameters.AddWithValue("$id", saved.Id.Value);
            command.Parameters.AddWithValue("$digest", saved.Digest);
            command.ExecuteNonQuery();
        }

        var proposal = Only(Show("BI-1"));

        Assert.False(proposal.TrialFromReceipt);
        Assert.Equal(TrialStandingKind.NotTried, proposal.Trial!.Kind);
        Assert.Null(proposal.TrialJobId);
        Assert.Null(proposal.TrialGate);
        Assert.Null(proposal.TrialCompletedUtc);
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData("withdrawn")]
    [InlineData("superseded")]
    public void ADiscardedProposalStaysListedAsDiscardedAndTheItemReadsOpen(string status)
    {
        Add("Plural -ti");
        var saved = _fixture.SaveProposal();
        Resolve("BI-1", saved.Id.Value);
        new ProposalRepository(_fixture.Database).SetStatus(saved.Id, status, null);

        var item = Show("BI-1");
        var proposal = Only(item);

        Assert.Equal(("discarded", status), (proposal.State, proposal.Status));
        Assert.Null(proposal.AppliedBy);
        Assert.Equal("open", item.Status);
    }

    [Fact]
    public void ADiscardedDraftIsGoneFromTheItem()
    {
        Add("Plural -ti");
        Resolve("BI-1", Draft("gone"));
        new ProposalRepository(_fixture.Database).DiscardDraft("gone");

        Assert.Empty(Show("BI-1").Proposals!);
    }

    [Fact]
    public void SeveralProposalsOnOneItemEachShowTheirOwnState()
    {
        Add("Plural -ti");
        var draft = Draft("first");
        var proposed = _fixture.SaveProposal();
        var applied = _fixture.SaveProposal();
        foreach (var id in new[] { draft, proposed.Id.Value, applied.Id.Value }) Resolve("BI-1", id);
        new ProposalRepository(_fixture.Database).SetStatus(applied.Id, "applied", null);

        var states = Show("BI-1").Proposals!.ToDictionary(p => p.Id, p => p.State);

        Assert.Equal(3, states.Count);
        Assert.Equal("draft", states[draft]);
        Assert.Equal("proposal", states[proposed.Id.Value]);
        Assert.Equal("applied", states[applied.Id.Value]);
    }

    [Fact]
    public void AListCarriesEachItemsProposalsAndPagesWithTotalsAndACursor()
    {
        for (var i = 1; i <= 5; i++) Add("item " + i);
        Resolve("BI-2", Draft("two"));
        Resolve("BI-4", _fixture.SaveProposal().Id.Value);

        var first = BacklogCommands.List(new ListBacklogRequest(Project, V, Limit: 2));
        Assert.True(first.Succeeded, first.Refusal?.Message);
        Assert.Equal(["BI-1", "BI-2"], first.Value!.Items.Select(i => i.Id));
        Assert.Equal(5, first.Value.Total);
        Assert.NotNull(first.Value.NextCursor);
        Assert.Empty(first.Value.Items[0].Proposals!);
        Assert.Equal("draft", Only(first.Value.Items[1]).State);

        var second = BacklogCommands.List(new ListBacklogRequest(Project, V, Cursor: first.Value.NextCursor, Limit: 2));
        Assert.Equal(["BI-3", "BI-4"], second.Value!.Items.Select(i => i.Id));
        Assert.Equal("proposal", Only(second.Value.Items[1]).State);

        var rest = BacklogCommands.List(new ListBacklogRequest(Project, V, Cursor: second.Value.NextCursor));
        Assert.Equal(["BI-5"], rest.Value!.Items.Select(i => i.Id));
        Assert.Null(rest.Value.NextCursor);
    }

    [Fact]
    public void AListWithNoLimitStopsWithinTheReadBudgetAndCarriesACursor()
    {
        var title = new string('x', 400);
        for (var i = 0; i < 60; i++) Add($"{title} {i}");

        var page = BacklogCommands.List(new ListBacklogRequest(Project, V));

        Assert.True(page.Succeeded, page.Refusal?.Message);
        Assert.Equal(60, page.Value!.Total);
        Assert.InRange(page.Value.Items.Count, 1, 59);
        Assert.NotNull(page.Value.NextCursor);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(ProjectionJson.Serialize(page.Value)) <=
            SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes);
    }

    [Fact]
    public void AnItemChangedByAWriteVerbLeavesTheProposalsUnread()
    {
        var outcome = BacklogCommands.Add(new AddBacklogItemRequest(Project, V, "Plural -ti"), TestActors.Person);

        Assert.Null(outcome.Value!.Item.Proposals);
    }
}
