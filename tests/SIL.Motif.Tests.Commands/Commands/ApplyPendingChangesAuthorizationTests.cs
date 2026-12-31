using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class ApplyPendingChangesAuthorizationTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("apply-pending-authorization-");

    [Fact]
    public void EmptyDraftAndApplyingTheDraftDoNotTriggerTheRefusal()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var target = fixture.SaveProposal().Id;
        var draft = new DraftDocument { ProposalId = CanonicalId.Mint("proposal/").Value };
        Save(fixture, draft);
        Assert.Null(Pending(fixture, target, TestActors.Person));
        draft.Operations.Add(Operation("one", "approval"));
        Save(fixture, draft);
        Assert.Null(Pending(fixture, CanonicalId.Parse(draft.ProposalId), TestActors.Person));
    }

    [Fact]
    public void WordApprovalsAreCountedByChangeAndNamed()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var target = fixture.SaveProposal().Id;
        var draft = new DraftDocument { ProposalId = CanonicalId.Mint("proposal/").Value };
        draft.Operations.Add(Operation("one", "approval"));
        draft.Operations.Add(Operation("two", "approval"));
        draft.ComposerProvenance.Add(JsonSerializer.SerializeToElement(new { changeId = "approval", word = "cat" }));
        Save(fixture, draft);
        var refusal = Pending(fixture, target, TestActors.Person)!;
        Assert.Equal(RefusalCodes.ApplyPendingChanges, refusal.Code);
        Assert.Equal("You have 1 change not applied yet (word 'cat'). Apply it with 'apply --all-pending', or remove it with " +
            $"'remove-pending-change --project <fwdata> --change-ids approval --expected-revision {Revision(fixture)}'.",
            refusal.Message);
    }

    [Fact]
    public void AnAgentIsToldTheVerbsAnAgentHas()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var target = fixture.SaveProposal().Id;
        var draft = new DraftDocument { ProposalId = CanonicalId.Mint("proposal/").Value };
        draft.Operations.Add(Operation("one", "approval"));
        draft.ComposerProvenance.Add(JsonSerializer.SerializeToElement(new { changeId = "approval", word = "cat" }));
        Save(fixture, draft);
        var refusal = Pending(fixture, target, TestActors.Agent)!;
        Assert.Equal("You have 1 change not applied yet (word 'cat'). 'remove-pending-change --project <fwdata> " +
            $"--all-agent-staged --expected-revision {Revision(fixture)}' removes only changes an agent staged. " +
            "A person must remove or apply any change a person staged.", refusal.Message);
    }

    [Fact]
    public void EveryUnlabelledOperationCountsAndLongListsAreTruncated()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var target = fixture.SaveProposal().Id;
        var draft = new DraftDocument { ProposalId = CanonicalId.Mint("proposal/").Value };
        foreach (var id in new[] { "one", "two", "three", "four" })
            draft.Operations.Add(new DraftOperation { OperationId = id, Target = id });
        draft.ComposerProvenance.Add(JsonSerializer.SerializeToElement(new
        {
            input = new { pendingName = "GDR 'Plural'" }, operationIds = new[] { "one" },
        }));
        Save(fixture, draft);
        var refusal = Pending(fixture, target, TestActors.Person)!;
        Assert.Equal("You have 4 changes not applied yet (GDR 'Plural', change 'two', change 'three' and 1 more). " +
            "Apply them with 'apply --all-pending', or remove them with " +
            "'remove-operations --project <fwdata> --draft pending-changes one two three four'.", refusal.Message);
    }

    [Fact]
    public void AnAgentIsNotToldThatAChangeOfUnrecordedAuthorIsItsOwn()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var target = fixture.SaveProposal().Id;
        var draft = new DraftDocument { ProposalId = CanonicalId.Mint("proposal/").Value };
        draft.Operations.Add(new DraftOperation { OperationId = "one", Target = "entry" });
        Save(fixture, draft);
        var refusal = Pending(fixture, target, TestActors.Agent)!;
        Assert.Equal("You have 1 change not applied yet (change 'entry'). 'remove-operations --project <fwdata> --draft " +
            "pending-changes one' removes pending changes that have no change id; Motif records no author for them, so " +
            "remove only what you staged. A person must remove or apply any change a person staged.", refusal.Message);
    }

    [Fact]
    public void APendingDeleteWithNoChangeIdIsNotOfferedARemovalThatRefusesIt()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var target = fixture.SaveProposal().Id;
        var draft = new DraftDocument { ProposalId = CanonicalId.Mint("proposal/").Value };
        draft.Operations.Add(new DraftOperation { OperationId = "one", Target = "entry", Kind = "lexical/lexEntry/delete" });
        Save(fixture, draft);
        var refusal = Pending(fixture, target, TestActors.Person)!;
        Assert.Equal("You have 1 change not applied yet (lexical/lexEntry/delete 'entry'). Apply it with " +
            "'apply --all-pending'. No command removes a pending delete; 'apply --all-pending' applies it.", refusal.Message);
    }

    private static string Revision(TrialsTests.ProjectFixture fixture) =>
        DraftRevision.Compute(new ProposalRepository(fixture.Database).FindPendingChangesDraft()!.ProposalJson);

    private static Refusal? Pending(TrialsTests.ProjectFixture fixture, CanonicalId proposalId, Actor actor) =>
        ApplyAdmission.Check(new ApplyAdmissionContext(fixture.Database, fixture.Project, proposalId, () => [],
            actor), ApplyAdmissionPhase.Standing);

    private static DraftOperation Operation(string id, string changeId) => new()
    {
        OperationId = id,
        Extensions = JsonSerializer.SerializeToElement(new { changeId }),
    };

    private static void Save(TrialsTests.ProjectFixture fixture, DraftDocument draft)
    {
        var repository = new ProposalRepository(fixture.Database);
        var json = JsonSerializer.Serialize(draft);
        if (repository.FindPendingChangesDraft() is null)
            repository.CreateDraft(PendingChanges.DraftName, CanonicalId.Parse(draft.ProposalId), json, TestActors.Person.Identity, ProposalRoles.PendingChanges);
        else repository.SaveDraft(PendingChanges.DraftName, json);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
