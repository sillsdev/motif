using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// A pending-changes Draft an older build emptied keeps a contractVersions group no operation uses. It is an empty
/// Draft: it reads, takes new changes and does not stop another Proposal's Apply.
/// </summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class EmptyDraftLeftoverGroupTests(PristineProjectFixture pristine, SourceApprovalTestBase.WorldTemplate template)
    : SourceApprovalTestBase(pristine, template), IClassFixture<SourceApprovalTestBase.WorldTemplate>
{
    [Fact]
    public void AnEmptyDraftWithALeftoverGroupShowsNoChanges()
    {
        var path = LegacyEmptyDraft();

        var shown = PendingChanges.Load(new PendingChangesRequest(path, MotifProductVersion.CurrentText));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Empty(shown.Value!.Changes);
        using var database = ProjectMotifDatabase.Open(path);
        var detail = ProposalCommands.BuildProposalDetail(new ProposalRepository(database), PendingChanges.DraftName);
        Assert.True(detail.Succeeded, detail.Refusal?.Code + ": " + detail.Refusal?.Message);
        Assert.Empty(detail.Value!.Operations);
    }

    [Fact]
    public void StagingIntoAnEmptyDraftWithALeftoverGroupLeavesTheMapNamingOnlyTheGroupsInUse()
    {
        var path = LegacyEmptyDraft();

        var staged = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "TWO", "Second", "English", "MAT",
            Folder: Paratext()), TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Code + ": " + staged.Refusal?.Message);
        Assert.Equal(["scripture"], Groups(path));
        _ = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(Stored(path)));
    }

    [Fact]
    public void AnEmptyDraftWithALeftoverGroupDoesNotRefuseAnotherProposalsApply()
    {
        var path = LegacyEmptyDraft();
        using var database = ProjectMotifDatabase.Open(path);

        var refusal = ApplyAdmission.Check(new ApplyAdmissionContext(database, new ProjectLocator(path, "project"),
            CanonicalId.Mint("proposal/"), () => [], TestActors.Person), ApplyAdmissionPhase.Standing);

        Assert.Null(refusal);
    }

    [Fact]
    public void GuideCheckClaimsReadsAnEmptyDraftWithALeftoverGroup()
    {
        var path = LegacyEmptyDraft();
        using var database = ProjectMotifDatabase.Open(path);

        var staged = SIL.Motif.Commands.Queries.GuideClaimCheck.StagedDiscussions(database, []);

        Assert.Empty(staged);
    }

    // Stage a Source, then leave the stored Draft the way an older build did after the change was removed.
    private string LegacyEmptyDraft()
    {
        var world = World_();
        var staged = ProposalCommands.StageSourceAdd(new SourceAddRequest(world.Path, "ONE", "First", "English", "MAT",
            Folder: Paratext()), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(world.Path);
        var repository = new ProposalRepository(database);
        var draft = ProposalCommands.DeserializeDraft(repository.GetDraft(PendingChanges.DraftName).ProposalJson!);
        draft.Operations.Clear();
        draft.ComposerProvenance.Clear();
        draft.ContractVersions["scripture"] = "1.0";
        draft.ContractVersions["lexical"] = "1.0";
        repository.SaveDraft(PendingChanges.DraftName, ProposalCommands.SerializeDraft(draft));
        return world.Path;
    }

    private static DraftDocument Stored(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        return ProposalCommands.DeserializeDraft(new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalJson!);
    }

    private static List<string> Groups(string path) =>
        Stored(path).ContractVersions.Keys.Order(StringComparer.Ordinal).ToList();
}
