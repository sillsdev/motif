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
    private static readonly Actor MineActor = Actor.Agent(Mine);
    private static readonly Actor TheirsActor = Actor.Agent(Theirs);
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
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(Project, Version, name, CanonicalId.Mint().Value, "en", "hello"), TestActors.Person).Succeeded);
        DraftRationale.Author(Project, name, "a label", "a comment");
        var finalized = ProposalCommands.Finalize(new FinalizeRequest(Project, Version, name));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        return finalized.Value!.ProposalId;
    }

    private CommandOutcome<DraftDiscardedResponse> Discard(string name, Actor actor) =>
        ProposalCommands.DiscardNamedDraft(new DiscardDraftRequest(Project, Version, name), actor);

    private IProposalRepository Repository => new ProposalRepository(ProjectMotifDatabase.Open(Project));

    [Fact]
    public void AnMcpCallerDiscardsItsOwnDraft()
    {
        NewDraft("mine", MineActor);

        Assert.True(Discard("mine", MineActor).Succeeded);
        Assert.False(Repository.DraftNameExists("mine"));
    }

    [Fact]
    public void AnMcpCallerCannotDiscardAnotherCallersDraftAndTheRefusalNamesTheCreator()
    {
        NewDraft("theirs", TheirsActor);

        var refused = Discard("theirs", MineActor);

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.ProposalNotYours, refused.Refusal!.Code);
        Assert.Contains(Theirs, refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(Theirs, refused.Refusal.Facts["creator"]);
        Assert.True(Repository.DraftNameExists("theirs"));
    }

    [Fact]
    public void TheCliDiscardsADraftAnMcpCallerCreated()
    {
        NewDraft("theirs", TheirsActor);

        Assert.True(Discard("theirs", TestActors.Person).Succeeded);
    }

    [Fact]
    public void ADraftMadeBeforeCreatorsWereRecordedReadsUnknownAndIsSomeoneElsesToAnMcpCaller()
    {
        NewDraft("old", MineActor);
        using (var db = ProjectMotifDatabase.Open(Project).OpenConnection())
        {
            using var clear = db.CreateCommand();
            clear.CommandText = "UPDATE Proposals SET CreatedBy = NULL;";
            clear.ExecuteNonQuery();
        }
        var id = Repository.GetDraft("old").ProposalId;
        Assert.Null(Repository.CreatorOf(id));

        var refused = Discard("old", MineActor);

        Assert.Equal(RefusalCodes.ProposalNotYours, refused.Refusal!.Code);
        Assert.Equal("unknown", refused.Refusal.Facts["creator"]);
    }

    [Fact]
    public void DiscardEmptyDraftsOverMcpKeepsTheOthersAndDiscardsItsOwn()
    {
        NewDraft("mine", MineActor);
        NewDraft("theirs", TheirsActor);

        var swept = ProposalCommands.DiscardEmptyDrafts(new DiscardEmptyDraftsRequest(Project, Version), MineActor);

        Assert.Equal(["mine"], swept.Value!.Discarded);
        Assert.Equal(RefusalCodes.ProposalNotYours, Assert.Single(swept.Value.Kept).Code);
        Assert.True(Repository.DraftNameExists("theirs"));
    }

    [Fact]
    public void AnMcpCallerDefersItsOwnProposalButNotAnothers()
    {
        var own = FinalizedProposal("own", MineActor);
        var other = FinalizedProposal("other", TheirsActor);

        Assert.True(ProposalCommands.Defer(new DeferRequest(Project, Version, own), MineActor).Succeeded);
        var refused = ProposalCommands.Defer(new DeferRequest(Project, Version, other), MineActor);
        Assert.Equal(RefusalCodes.ProposalNotYours, refused.Refusal!.Code);
        Assert.Equal(Theirs, refused.Refusal.Facts["creator"]);
        Assert.True(ProposalCommands.Defer(new DeferRequest(Project, Version, other), TestActors.Person).Succeeded);
    }

    [Fact]
    public void AnMcpCallerCannotSupersedeUndeferRejectOrWithdrawAnotherCallersRow()
    {
        var a = FinalizedProposal("a", TheirsActor);
        var b = FinalizedProposal("b", TheirsActor);
        var c = FinalizedProposal("c", TheirsActor);
        var d = FinalizedProposal("d", TheirsActor);
        Assert.True(ProposalCommands.Defer(new DeferRequest(Project, Version, b), TheirsActor).Succeeded);
        var mine = FinalizedProposal("mine", MineActor);

        Assert.Equal(RefusalCodes.ProposalNotYours,
            ProposalCommands.Supersede(new SupersedeRequest(Project, Version, a, mine), MineActor).Refusal!.Code);
        Assert.Equal(RefusalCodes.ProposalNotYours, ProposalCommands.Undefer(new UndeferRequest(Project, Version, b), MineActor).Refusal!.Code);
        var rejected = ProposalLifecycleCommand.Decline(new DeclineProposalRequest(Project, c, null), MineActor);
        Assert.Equal(RefusalCodes.ProposalNotYours, rejected.Refusal!.Code);
        Assert.Equal(Theirs, rejected.Refusal.Facts["creator"]);
        Assert.Equal(RefusalCodes.ProposalNotYours,
            ProposalLifecycleCommand.Withdraw(new WithdrawProposalRequest(Project, d), MineActor).Refusal!.Code);
        Assert.Equal(RefusalCodes.ProposalNotYours,
            ProposalCommands.Withdraw(new RejectRequest(Project, Version, d), MineActor).Refusal!.Code);

        Assert.True(ProposalCommands.Supersede(new SupersedeRequest(Project, Version, a, mine), TestActors.Person).Succeeded);
        Assert.True(ProposalLifecycleCommand.Withdraw(new WithdrawProposalRequest(Project, d), TestActors.Person).Succeeded);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
