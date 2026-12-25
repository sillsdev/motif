using System;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Projection.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// The status transitions that survive the removal of approval: <c>defer</c>, <c>reject</c> and
/// <c>supersede</c> as explicit moves, each refusing from a status it is not legal from. Nothing here
/// authorises an apply — a Proposal is applied because it is ready, not because someone signed it.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class ProposalStatusTransitionTests
{
    private const string ProductVersion = "1.0";

    private readonly string _fwDataPath;
    private readonly string _senseTarget;

    public ProposalStatusTransitionTests(PristineProjectFixture pristine)
    {
        using var scratch = pristine.NewScratch();
        _fwDataPath = scratch.ProjectId.Path;
        _senseTarget = CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value;
    }

    private string CommitFreshProposal(string draftName = "d")
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion, draftName, null), TestActors.Person).Succeeded);
        var target = _senseTarget;
        Assert.True(ProposalCommands.AddSetGloss(
            new AddSetGlossRequest(_fwDataPath, ProductVersion, draftName, target, "en", "a gloss"), TestActors.Person).Succeeded);
        DraftRationale.Author(
            _fwDataPath, draftName, "Clarify a lexical analysis", "Record the intended gloss so reviewers can assess the change.");
        var finalize = DraftRationale.Finalize(new FinalizeRequest(_fwDataPath, ProductVersion, draftName));
        Assert.True(finalize.Succeeded);
        return finalize.Value!.ProposalId;
    }

    private ProposalRecord GetRecord(string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        return new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
    }

    private void SetStatusRaw(string proposalId, string status)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        new ProposalRepository(database).SetStatus(CanonicalId.Parse(proposalId), status, supersededBy: null);
    }

    [Fact]
    public void Defer_MovesAProposedProposalToDeferred()
    {
        var id = CommitFreshProposal();

        var result = ProposalCommands.Defer(new DeferRequest(_fwDataPath, ProductVersion, id), TestActors.Person);
        Assert.True(result.Succeeded);
        Assert.Equal(ManifestStatus.Deferred, result.Value!.Status);

        Assert.Equal(ManifestStatus.Deferred, GetRecord(id).Status);
    }

    [Fact]
    public void Reject_IsAllowedFromProposedAndFromDeferred()
    {
        var proposed = CommitFreshProposal("straight");
        Assert.True(ProposalCommands.Reject(new RejectRequest(_fwDataPath, ProductVersion, proposed), TestActors.Person).Succeeded);
        Assert.Equal(ManifestStatus.Rejected, GetRecord(proposed).Status);

        var deferred = CommitFreshProposal("later");
        Assert.True(ProposalCommands.Defer(new DeferRequest(_fwDataPath, ProductVersion, deferred), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.Reject(new RejectRequest(_fwDataPath, ProductVersion, deferred), TestActors.Person).Succeeded);
        Assert.Equal(ManifestStatus.Rejected, GetRecord(deferred).Status);
    }

    [Fact]
    public void Reject_ANotFoundProposal_Refuses()
    {
        var result = ProposalCommands.Reject(
            new RejectRequest(_fwDataPath, ProductVersion, CanonicalId.Mint().Value), TestActors.Person);

        Assert.False(result.Succeeded);
        Assert.Equal("proposal.not-found", result.Refusal!.Code);
        Assert.Equal(FailureReason.NotFound, result.Refusal.Reason);
    }

    [Fact]
    public void Reject_AnAlreadyAppliedProposal_Refuses_NamingTheDisallowedTransition()
    {
        var id = CommitFreshProposal();
        SetStatusRaw(id, ManifestStatus.Applied);

        var result = ProposalCommands.Reject(new RejectRequest(_fwDataPath, ProductVersion, id), TestActors.Person);

        Assert.False(result.Succeeded);
        Assert.Equal("proposal.invalid-status", result.Refusal!.Code);
        Assert.Contains("applied", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("rejected", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(ManifestStatus.Applied, GetRecord(id).Status); // left untouched
    }

    [Fact]
    public void Supersede_NamesTheReplacement()
    {
        var id = CommitFreshProposal("old");
        var replacementId = CommitFreshProposal("new");

        var result = ProposalCommands.Supersede(new SupersedeRequest(
            _fwDataPath, ProductVersion, id, replacementId), TestActors.Person);

        Assert.True(result.Succeeded);
        Assert.Equal(ManifestStatus.Superseded, result.Value!.Status);
        Assert.Equal(replacementId, result.Value.RelatedProposalId);
        var record = GetRecord(id);
        Assert.Equal(ManifestStatus.Superseded, record.Status);
        Assert.Equal(replacementId, record.SupersededBy);
    }

    [Fact]
    public void Supersede_ByItself_Refuses_AndLeavesTheStatusAlone()
    {
        var id = CommitFreshProposal();

        var result = ProposalCommands.Supersede(new SupersedeRequest(_fwDataPath, ProductVersion, id, id), TestActors.Person);

        Assert.False(result.Succeeded);
        Assert.Equal("proposal.supersede-self", result.Refusal!.Code);
        Assert.Equal(FailureReason.InvalidArgument, result.Refusal.Reason);
        Assert.Equal(ManifestStatus.Proposed, GetRecord(id).Status);
    }

    [Fact]
    public void Supersede_ByAProposalThatDoesNotExist_Refuses_NamingIt()
    {
        var id = CommitFreshProposal();
        var missing = CanonicalId.Mint().Value;

        var result = ProposalCommands.Supersede(new SupersedeRequest(_fwDataPath, ProductVersion, id, missing), TestActors.Person);

        Assert.False(result.Succeeded);
        Assert.Equal("proposal.not-found", result.Refusal!.Code);
        Assert.Equal(FailureReason.NotFound, result.Refusal.Reason);
        Assert.Contains(missing, result.Refusal.Message, StringComparison.Ordinal);
        var record = GetRecord(id);
        Assert.Equal(ManifestStatus.Proposed, record.Status);
        Assert.Null(record.SupersededBy);
    }

    [Fact]
    public void Supersede_IsAllowedFromRejected_SoAReplacementCanPointAtHoweverItEnded()
    {
        var id = CommitFreshProposal("old");
        Assert.True(ProposalCommands.Reject(new RejectRequest(_fwDataPath, ProductVersion, id), TestActors.Person).Succeeded);
        var replacementId = CommitFreshProposal("new");

        Assert.True(ProposalCommands.Supersede(new SupersedeRequest(
            _fwDataPath, ProductVersion, id, replacementId), TestActors.Person).Succeeded);

        Assert.Equal(ManifestStatus.Superseded, GetRecord(id).Status);
    }

}
