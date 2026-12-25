using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class RequestCommandsTests(PristineProjectFixture pristine)
{
    private string NewProject()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        return path;
    }

    [Fact]
    public void ALongWarningIsCutToFitAndAReopenedProposalCannotDoubleUpOnItsRequest()
    {
        var path = NewProject();
        var long1 = RequestCommands.Create(new CreateRequestRequest(path, "1.0", "warning", new string('a', 900) + "1",
            new string('m', 600), "Look."));
        var long2 = RequestCommands.Create(new CreateRequestRequest(path, "1.0", "warning", new string('a', 900) + "2",
            "short", null));

        Assert.True(long1.Succeeded, long1.Refusal?.Message);
        Assert.Equal(RequestCommands.MaxLabelLength, long1.Value!.Request.TargetLabel.Length);
        Assert.EndsWith("\u2026", long1.Value.Request.TargetLabel);
        Assert.InRange(long1.Value.Request.TargetId.Length, 1, RequestCommands.MaxTargetIdLength);
        Assert.NotEqual(long1.Value.Request.TargetId, long2.Value!.Request.TargetId);
        Assert.Equal("The linguist wrote: \u201cit\\\u201ds\u201d", RequestCommands.QuoteNote("it\u201ds"));

        var requestId = long1.Value.Request.RequestId;
        var first = ProposalCommands.New(new NewDraftRequest(path, "1.0", "first", "First", requestId), TestActors.Person);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", "first",
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, "en", "First"), TestActors.Person).Succeeded);
        DraftRationale.Author(path, "first", "First", "Why this is right.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, "1.0", "first"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var proposals = new ProposalRepository(database);
            var id = SIL.Motif.Contract.Ids.CanonicalId.Parse(first.Value!.ProposalId);
            proposals.Transition(id, ["proposed"], "withdrawn");
        }
        var second = ProposalCommands.New(new NewDraftRequest(path, "1.0", "second", "Second", requestId), TestActors.Person);
        Assert.True(second.Succeeded, second.Refusal?.Message);

        using (var database = ProjectMotifDatabase.Open(path))
            Assert.Throws<RequestProposalOpenException>(() => new ProposalRepository(database).ReopenAsDraft(
                SIL.Motif.Contract.Ids.CanonicalId.Parse(first.Value.ProposalId), "again", "{}"));
        var reopened = ProposalCommands.Reopen(new ReopenRequest(path, "1.0", "again", first.Value.ProposalId), TestActors.Person);

        Assert.Equal(RefusalCodes.RequestProposalOpen, reopened.Refusal?.Code);
    }

    [Fact]
    public void ADeclinedProposalOffersAskAgainOnceAndAnOpenOneCannotStartASecondProposal()
    {
        var path = NewProject();
        var created = RequestCommands.Create(new CreateRequestRequest(path, "1.0", "warning", "w1", "A warning", "Look."));
        var requestId = created.Value!.Request.RequestId;

        var started = ProposalCommands.New(new NewDraftRequest(path, "1.0", "first", "First", requestId), TestActors.Person);
        Assert.True(started.Succeeded, started.Refusal?.Message);
        var second = ProposalCommands.New(new NewDraftRequest(path, "1.0", "second", "Second", requestId), TestActors.Person);
        Assert.Equal(RefusalCodes.RequestProposalOpen, second.Refusal?.Code);
        var unknown = ProposalCommands.New(new NewDraftRequest(path, "1.0", "third", "Third", "request/missing"), TestActors.Person);
        Assert.Equal(RefusalCodes.RequestNotFound, unknown.Refusal?.Code);

        // A Draft is not a decided Proposal, so it has nothing to ask again.
        var early = RequestCommands.AskAgain(new AskAgainRequest(path, "1.0", started.Value!.ProposalId));
        Assert.Equal(RefusalCodes.RequestNoRequest, early.Refusal?.Code);

        using (var database = ProjectMotifDatabase.Open(path))
        {
            var proposals = new ProposalRepository(database);
            var id = SIL.Motif.Contract.Ids.CanonicalId.Parse(started.Value.ProposalId);
            proposals.Finalize("first", "sha256:one", "{\"proposalId\":\"" + id.Value + "\"}", "First");
            proposals.Transition(id, ["proposed"], "rejected");
        }

        var again = RequestCommands.AskAgain(new AskAgainRequest(path, "1.0", started.Value.ProposalId));
        var twice = RequestCommands.AskAgain(new AskAgainRequest(path, "1.0", started.Value.ProposalId));

        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.Equal(again.Value!.Request.RequestId, twice.Value!.Request.RequestId);
        Assert.Equal(requestId, again.Value.Request.AskedAgainOf);
        Assert.Equal("Look.", again.Value.Request.Note);
        var open = RequestCommands.List(new ListRequestsRequest(path, "1.0", "open"));
        Assert.Equal([again.Value.Request.RequestId], open.Value!.Requests.Select(item => item.RequestId));
        Assert.Equal(1, open.Value.OpenCount);
    }
}
