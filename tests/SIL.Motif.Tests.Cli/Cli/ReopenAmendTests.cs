using System;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// The store keys revisions by <c>intentDigest</c> (write-once, never revisited) and the Proposal by
/// its frozen <c>proposalId</c> (a movable <c>currentIntentDigest</c> pointer), exactly git's
/// object/ref split — so <c>reopen</c> + re-<c>finalize</c> (an amend) can move that pointer to a new
/// revision without ever mutating the previous one (ADR 0012, decision 2).
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ReopenAmendTests
{
    private const string ProductVersion = "1.0";

    private readonly SeededProject _seed;
    private readonly string _fwDataPath;

    public ReopenAmendTests(PristineProjectFixture pristine)
    {
        _seed = pristine.Seed;
        using var scratch = pristine.NewScratch();
        _fwDataPath = scratch.ProjectId.Path;
    }

    [Fact]
    public void Commit_Reopen_Amend_KeepsId_MovesDigest_RetainsBothObjectVersions()
    {
        var senseGuid = _seed.FirstSenseId;
        var wsTag = NewLangProjFixture.AnalysisTag;
        var originalGloss = SeededProject.FirstGloss;
        var canonicalId = CanonicalId.FromGuid(senseGuid);

        // --- commit v1 ---
        Assert.True(ProposalCommands.New(
            new NewDraftRequest(_fwDataPath, ProductVersion, "v1", "first label"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddSetGloss(
            new AddSetGlossRequest(_fwDataPath, ProductVersion, "v1", canonicalId.Value, wsTag,
                originalGloss + " v1"), TestActors.Person).Succeeded);
        DraftRationale.Author(
            _fwDataPath, "v1", "Clarify the first sense gloss", "Replace the ambiguous gloss with the intended analysis.");
        var firstFinalize = DraftRationale.Finalize(new FinalizeRequest(_fwDataPath, ProductVersion, "v1"));
        Assert.True(firstFinalize.Succeeded);

        var proposalId = firstFinalize.Value!.ProposalId;
        var firstDigest = firstFinalize.Value.IntentDigest;

        Assert.Equal("proposed", GetRecord(proposalId).Status);
        Assert.Equal(1, CountRevisions(proposalId));

        // --- reopen: loads v1's content into a NEW draft carrying the SAME frozen proposalId ---
        var reopenResult = ProposalCommands.Reopen(new ReopenRequest(_fwDataPath, ProductVersion, "v2", proposalId), TestActors.Person);
        Assert.True(reopenResult.Succeeded);
        Assert.Equal(proposalId, reopenResult.Value!.ProposalId);
        Assert.Equal("v2", reopenResult.Value.DraftName);
        Assert.True(DraftExists("v2"));
        var reopenedDraft = ReadDraft("v2");
        Assert.Equal("Clarify the first sense gloss", reopenedDraft.Label);
        Assert.Equal("Replace the ambiguous gloss with the intended analysis.",
            ProposalCommands.Show(new ShowProposalRequest(_fwDataPath, ProductVersion, "v2"), TestActors.Person).Value!.Rationale!.Markdown);

        // Amend the gloss value so the intent digest necessarily moves.
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(
            _fwDataPath, ProductVersion, "v2", canonicalId.Value, wsTag,
            originalGloss + " v2 (amended)"), TestActors.Person).Succeeded);

        // --- finalize the reopened draft: an amend, not a fresh commit ---
        var amendFinalize = DraftRationale.Finalize(new FinalizeRequest(_fwDataPath, ProductVersion, "v2"));
        Assert.True(amendFinalize.Succeeded);
        Assert.True(amendFinalize.Value!.IsAmend);
        Assert.False(DraftExists("v2")); // draft consumed, same as a normal finalize

        var amendedProposalId = amendFinalize.Value.ProposalId;
        var secondDigest = amendFinalize.Value.IntentDigest;

        // (1) The id is unchanged.
        Assert.Equal(proposalId, amendedProposalId);

        // (2) The digest changed with the replacement gloss.
        Assert.NotEqual(firstDigest, secondDigest);

        // (3) BOTH revision versions exist — the amend never touched the original write-once revision.
        Assert.Equal(2, CountRevisions(proposalId));
        Assert.Contains(originalGloss + " v1", GetRevisionJson(proposalId, firstDigest));
        Assert.Contains(originalGloss + " v2 (amended)", GetRevisionJson(proposalId, secondDigest));

        // (4) Status reset to proposed: approval/anchors are effect-digest-scoped, so content changes invalidate them.
        var afterAmend = GetRecord(proposalId);
        Assert.Equal("proposed", afterAmend.Status);
        Assert.Equal(secondDigest, afterAmend.IntentDigest);
        Assert.Equal("Clarify the first sense gloss", afterAmend.Label);
        Assert.Equal("Replace the ambiguous gloss with the intended analysis.", afterAmend.Rationale);

        // Only one Proposals row exists for this id: it's the movable pointer, updated in place, never re-created.
        Assert.Equal(1, CountProposalRows(proposalId));
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData("withdrawn")]
    public void Show_ReopenedClosedDraftIdentifiesItsEditedRevisionWithoutChangingHistory(string status)
    {
        const string initialDraftName = "closed-source";
        const string reopenedDraftName = "closed-edit";
        var target = CanonicalId.FromGuid(_seed.FirstSenseId).Value;
        Assert.True(ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion,
            initialDraftName, "Closed source"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion,
            initialDraftName, target, "en", "original gloss"), TestActors.Person).Succeeded);
        Assert.True(DraftRationale.Write(_fwDataPath, ProductVersion,
            initialDraftName, "Keep the original proposal as review history.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_fwDataPath, ProductVersion, initialDraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposalId = finalized.Value!.ProposalId;
        var committedDigest = finalized.Value.IntentDigest;
        var closed = status == "rejected"
            ? ProposalCommands.Reject(new RejectRequest(_fwDataPath, ProductVersion, proposalId), TestActors.Person)
            : ProposalCommands.Withdraw(new RejectRequest(_fwDataPath, ProductVersion, proposalId), TestActors.Person);
        Assert.True(closed.Succeeded, closed.Refusal?.Message);

        var closedDetail = ProposalCommands.Show(new ShowProposalRequest(_fwDataPath, ProductVersion, proposalId), TestActors.Person);
        Assert.True(closedDetail.Succeeded, closedDetail.Refusal?.Message);
        Assert.Equal(status, closedDetail.Value!.Status);
        Assert.Equal(committedDigest, closedDetail.Value.CurrentIntentDigest);
        Assert.Null(closedDetail.Value.DraftName);
        Assert.Null(closedDetail.Value.DraftRevision);

        var reopened = ProposalCommands.Reopen(new ReopenRequest(_fwDataPath, ProductVersion,
            reopenedDraftName, proposalId), TestActors.Person);
        Assert.True(reopened.Succeeded, reopened.Refusal?.Message);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion,
            reopenedDraftName, target, "en", "edited gloss"), TestActors.Person).Succeeded);
        var draftJson = ReadDraftJson(reopenedDraftName);
        var draftRevision = DraftRevision.Compute(draftJson);

        var byName = ProposalCommands.Show(new ShowProposalRequest(
            _fwDataPath, ProductVersion, reopenedDraftName), TestActors.Person);
        var byId = ProposalCommands.Show(new ShowProposalRequest(_fwDataPath, ProductVersion, proposalId), TestActors.Person);

        Assert.True(byName.Succeeded, byName.Refusal?.Message);
        Assert.True(byId.Succeeded, byId.Refusal?.Message);
        Assert.Equal(status, byName.Value!.Status);
        Assert.Equal(committedDigest, byName.Value.CurrentIntentDigest);
        Assert.Equal(reopenedDraftName, byName.Value.DraftName);
        Assert.Equal(draftRevision, byName.Value.DraftRevision);
        Assert.Contains("edited gloss", Assert.Single(byName.Value.Operations).AfterJson!);
        Assert.Equal(ProjectionJson.Serialize(byName.Value), ProjectionJson.Serialize(byId.Value));
        Assert.Equal(draftJson, ReadDraftJson(reopenedDraftName));
    }

    [Fact]
    public void ReopenAppliedProposalRefusesBeforeCreatingDraft()
    {
        var target = CanonicalId.FromGuid(_seed.FirstSenseId).Value;
        Assert.True(ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion,
            "applied-source", "source"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion,
            "applied-source", target, "en", "applied gloss"), TestActors.Person).Succeeded);
        DraftRationale.Author(_fwDataPath, "applied-source", "Clarify gloss",
            "Apply a new gloss to this sense.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_fwDataPath, ProductVersion,
            "applied-source"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        SetStatusRaw(finalized.Value!.ProposalId, "applied");

        var reopened = ProposalCommands.Reopen(new ReopenRequest(_fwDataPath, ProductVersion,
            "amended-applied", finalized.Value.ProposalId), TestActors.Person);

        Assert.Equal("proposal.already-applied", reopened.Refusal?.Code);
        Assert.False(DraftExists("amended-applied"));
    }

    [Fact]
    public void LaterSetGlossForSameSenseAndWritingSystemReplacesPriorValue()
    {
        var target = CanonicalId.FromGuid(_seed.FirstSenseId).Value;
        Assert.True(ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion,
            "replace-gloss", "gloss"), TestActors.Person).Succeeded);
        var first = ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion,
            "replace-gloss", target, "en", "first"), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var second = ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion,
            "replace-gloss", target, "en", "second"), TestActors.Person);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.True(second.Value!.ReplacedPriorValue);
        Assert.Equal(1, second.Value.OperationCount);
        DraftRationale.Author(_fwDataPath, "replace-gloss", "Clarify gloss",
            "Keep the last authored gloss for this sense and writing system.");

        var finalized = DraftRationale.Finalize(new FinalizeRequest(_fwDataPath, ProductVersion,
            "replace-gloss"));

        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.Equal(1, finalized.Value!.OperationCount);
        var revision = GetRevisionJson(finalized.Value.ProposalId, finalized.Value.IntentDigest);
        Assert.Contains("second", revision, StringComparison.Ordinal);
        Assert.DoesNotContain("first", revision, StringComparison.Ordinal);
    }

    [Fact]
    public void Show_OlderManifestWithoutRationale_RemainsReadable()
    {
        var target = CanonicalId.FromGuid(_seed.FirstSenseId).Value;
        Assert.True(ProposalCommands.New(
            new NewDraftRequest(_fwDataPath, ProductVersion, "legacy", null), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddSetGloss(
            new AddSetGlossRequest(_fwDataPath, ProductVersion, "legacy", target, "en", "a legacy gloss"), TestActors.Person).Succeeded);
        DraftRationale.Author(
            _fwDataPath, "legacy", "Clarify a legacy gloss", "Create a manifest that can model an older stored record.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_fwDataPath, ProductVersion, "legacy"));
        Assert.True(finalized.Succeeded);
        var proposalId = finalized.Value!.ProposalId;
        ClearLabelAndRationale(proposalId);

        Assert.True(ProposalCommands.Show(
            new ShowProposalRequest(_fwDataPath, ProductVersion, proposalId), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.Show(
            new ShowProposalRequest(_fwDataPath, ProductVersion, proposalId), TestActors.Person).Succeeded);
    }

    [Fact]
    public void Reopen_UnknownProposalId_Fails()
    {
        var bogusId = CanonicalId.Mint().Value;
        var result = ProposalCommands.Reopen(new ReopenRequest(_fwDataPath, ProductVersion, "some-draft", bogusId), TestActors.Person);
        Assert.False(result.Succeeded);
        Assert.Equal("proposal.not-found", result.Refusal!.Code);
        Assert.Equal(FailureReason.NotFound, result.Refusal.Reason);
    }

    private ProposalRecord GetRecord(string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        return new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
    }

    private bool DraftExists(string draftName)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        return new ProposalRepository(database).DraftNameExists(draftName);
    }

    private DraftDocument ReadDraft(string draftName)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var json = new ProposalRepository(database).GetDraft(draftName).ProposalJson!;
        return JsonSerializer.Deserialize<DraftDocument>(
            json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    private string ReadDraftJson(string draftName)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        return new ProposalRepository(database).GetDraft(draftName).ProposalJson!;
    }

    /// <summary>Sets a Proposal's status directly, bypassing the transition rules.</summary>
    private void SetStatusRaw(string proposalId, string status)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        new ProposalRepository(database).SetStatus(CanonicalId.Parse(proposalId), status, supersededBy: null);
    }

    private void ClearLabelAndRationale(string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Proposals SET Label = NULL, Rationale = NULL WHERE ProposalId = $id;";
        command.Parameters.AddWithValue("$id", proposalId);
        command.ExecuteNonQuery();
    }

    private string GetRevisionJson(string proposalId, string intentDigest)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT ProposalJson FROM ProposalRevisions WHERE ProposalId = $id AND IntentDigest = $digest;";
        command.Parameters.AddWithValue("$id", proposalId);
        command.Parameters.AddWithValue("$digest", intentDigest);
        var bytes = (byte[])command.ExecuteScalar()!;
        Assert.True(SIL.Motif.Host.Store.ProposalRevisionStorage.IsCompressed(bytes));
        return System.Text.Encoding.UTF8.GetString(SIL.Motif.Host.Store.ProposalRevisionStorage.Decode(bytes));
    }

    private int CountRevisions(string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM ProposalRevisions WHERE ProposalId = $id;";
        command.Parameters.AddWithValue("$id", proposalId);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private int CountProposalRows(string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Proposals WHERE ProposalId = $id;";
        command.Parameters.AddWithValue("$id", proposalId);
        return Convert.ToInt32(command.ExecuteScalar());
    }

}
