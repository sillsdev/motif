using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>An MCP caller may discard, reject, defer or supersede only what it created; the CLI is a person's and may touch any.</summary>
public sealed class ProposalCreatorTests : IDisposable
{
    private const string Version = "1.0";
    private const string Mine = "mcp:lane/agent/session-a";
    private const string Theirs = "mcp:lane/agent/session-b";
    private readonly string _root = MachineScope.UniqueScratch("motif-creator-");

    public ProposalCreatorTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Project, string.Empty);
    }

    private string Project => Path.Combine(_root, "project.fwdata");

    private void NewDraft(string name, Actor actor) => Assert.True(ProposalCommands.New(new NewDraftRequest(Project, Version, name, null), actor).Succeeded);

    private string FinalizedProposal(string name, Actor actor)
    {
        NewDraft(name, actor);
        // The project has no Guide, so the gloss is staged as a person, who need not cite a section.
        using (TestActors.Enter("person:test"))
            Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(Project, Version, name, CanonicalId.Mint().Value, "en", "hello"), TestActors.Person).Succeeded);
        DraftRationale.Author(Project, name, "a label", "a comment");
        var finalized = ProposalCommands.Finalize(new FinalizeRequest(Project, Version, name));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        return finalized.Value!.ProposalId;
    }

    private CommandOutcome<DraftDiscardedResponse> Discard(string name) =>
        ProposalCommands.DiscardNamedDraft(new DiscardDraftRequest(Project, Version, name));

    private IProposalRepository Repository => new ProposalRepository(ProjectMotifDatabase.Open(Project));

    [Fact]
    public void AnMcpCallerDiscardsItsOwnDraft()
    {
        using (TestActors.Enter(Mine)) NewDraft("mine", Actor.Agent(Mine));

        using (TestActors.Enter(Mine))
            Assert.True(Discard("mine").Succeeded);
        Assert.False(Repository.DraftNameExists("mine"));
    }

    [Fact]
    public void AnMcpCallerCannotDiscardAnotherCallersDraftAndTheRefusalNamesTheCreator()
    {
        using (TestActors.Enter(Theirs)) NewDraft("theirs", Actor.Agent(Theirs));

        CommandOutcome<DraftDiscardedResponse> refused;
        using (TestActors.Enter(Mine)) refused = Discard("theirs");

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.ProposalNotYours, refused.Refusal!.Code);
        Assert.Contains(Theirs, refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(Theirs, refused.Refusal.Facts["creator"]);
        Assert.True(Repository.DraftNameExists("theirs"));
    }

    [Fact]
    public void TheCliDiscardsADraftAnMcpCallerCreated()
    {
        using (TestActors.Enter(Theirs)) NewDraft("theirs", Actor.Agent(Theirs));

        Assert.True(Discard("theirs").Succeeded);
    }

    [Fact]
    public void ADraftMadeBeforeCreatorsWereRecordedReadsUnknownAndIsSomeoneElsesToAnMcpCaller()
    {
        using (TestActors.Enter(Mine)) NewDraft("old", Actor.Agent(Mine));
        using (var db = ProjectMotifDatabase.Open(Project).OpenConnection())
        {
            using var clear = db.CreateCommand();
            clear.CommandText = "UPDATE Proposals SET CreatedBy = NULL;";
            clear.ExecuteNonQuery();
        }
        var id = Repository.GetDraft("old").ProposalId;
        Assert.Null(Repository.CreatorOf(id));

        CommandOutcome<DraftDiscardedResponse> refused;
        using (TestActors.Enter(Mine)) refused = Discard("old");

        Assert.Equal(RefusalCodes.ProposalNotYours, refused.Refusal!.Code);
        Assert.Equal("unknown", refused.Refusal.Facts["creator"]);
    }

    [Fact]
    public void DiscardEmptyDraftsOverMcpKeepsTheOthersAndDiscardsItsOwn()
    {
        using (TestActors.Enter(Mine)) NewDraft("mine", Actor.Agent(Mine));
        using (TestActors.Enter(Theirs)) NewDraft("theirs", Actor.Agent(Theirs));

        CommandOutcome<EmptyDraftsDiscardedResponse> swept;
        using (TestActors.Enter(Mine))
            swept = ProposalCommands.DiscardEmptyDrafts(new DiscardEmptyDraftsRequest(Project, Version));

        Assert.Equal(["mine"], swept.Value!.Discarded);
        Assert.Equal(RefusalCodes.ProposalNotYours, Assert.Single(swept.Value.Kept).Code);
        Assert.True(Repository.DraftNameExists("theirs"));
    }

    [Fact]
    public void AnMcpCallerDefersItsOwnProposalButNotAnothers()
    {
        string own, other;
        using (TestActors.Enter(Mine)) own = FinalizedProposal("own", Actor.Agent(Mine));
        using (TestActors.Enter(Theirs)) other = FinalizedProposal("other", Actor.Agent(Theirs));

        using (TestActors.Enter(Mine))
        {
            Assert.True(ProposalCommands.Defer(new DeferRequest(Project, Version, own)).Succeeded);
            var refused = ProposalCommands.Defer(new DeferRequest(Project, Version, other));
            Assert.Equal(RefusalCodes.ProposalNotYours, refused.Refusal!.Code);
            Assert.Equal(Theirs, refused.Refusal.Facts["creator"]);
        }
        Assert.True(ProposalCommands.Defer(new DeferRequest(Project, Version, other)).Succeeded);
    }

    [Fact]
    public void AnMcpCallerCannotSupersedeUndeferRejectOrWithdrawAnotherCallersRow()
    {
        string a, b, c, d;
        using (TestActors.Enter(Theirs))
        {
            a = FinalizedProposal("a", Actor.Agent(Theirs));
            b = FinalizedProposal("b", Actor.Agent(Theirs));
            c = FinalizedProposal("c", Actor.Agent(Theirs));
            d = FinalizedProposal("d", Actor.Agent(Theirs));
            Assert.True(ProposalCommands.Defer(new DeferRequest(Project, Version, b)).Succeeded);
        }
        string mine;
        using (TestActors.Enter(Mine)) mine = FinalizedProposal("mine", Actor.Agent(Mine));

        using (TestActors.Enter(Mine))
        {
            Assert.Equal(RefusalCodes.ProposalNotYours,
                ProposalCommands.Supersede(new SupersedeRequest(Project, Version, a, mine)).Refusal!.Code);
            Assert.Equal(RefusalCodes.ProposalNotYours, ProposalCommands.Undefer(new UndeferRequest(Project, Version, b)).Refusal!.Code);
            var rejected = ProposalLifecycleCommand.Decline(new DeclineProposalRequest(Project, c, null));
            Assert.Equal(RefusalCodes.ProposalNotYours, rejected.Refusal!.Code);
            Assert.Equal(Theirs, rejected.Refusal.Facts["creator"]);
            Assert.Equal(RefusalCodes.ProposalNotYours,
                ProposalLifecycleCommand.Withdraw(new WithdrawProposalRequest(Project, d)).Refusal!.Code);
            Assert.Equal(RefusalCodes.ProposalNotYours,
                ProposalCommands.Withdraw(new RejectRequest(Project, Version, d)).Refusal!.Code);
        }
        Assert.True(ProposalCommands.Supersede(new SupersedeRequest(Project, Version, a, mine)).Succeeded);
        Assert.True(ProposalLifecycleCommand.Withdraw(new WithdrawProposalRequest(Project, d)).Succeeded);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
