using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Labels and links on Drafts and Proposals themselves (#1334 slice 1b): the store's label and link tables keyed by the Proposal's id.</summary>
public sealed class ProposalLabelsLinksTests : IDisposable
{
    private const string V = "1.0";
    private readonly string _root = MachineScope.Scratch("motif-proposal-meta", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string NewProject()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "p.fwdata");
        File.WriteAllText(path, "placeholder");
        return path;
    }

    private static string Draft(string project, string name, string status = "draft", Actor? actor = null)
    {
        var id = CanonicalId.Mint();
        using var database = ProjectMotifDatabase.Open(project);
        var repository = new ProposalRepository(database);
        repository.CreateDraft(name, id, $$"""{"proposalId":"{{id.Value}}","contractVersions":{},"requires":[],"operations":[]}""",
            (actor ?? TestActors.Person).Identity);
        if (status != "draft") repository.SetStatus(id, status, null);
        return id.Value;
    }

<<<<<<< HEAD
    private static void Define(string project, params string[] labels)
    {
        foreach (var label in labels)
            Assert.True(BacklogCommands.DefineLabel(new DefineBacklogLabelRequest(project, V, label, label)).Succeeded);
    }

    private static void AddItem(string project, string title) =>
        Assert.True(BacklogCommands.Add(new AddBacklogItemRequest(project, V, title), TestActors.Person).Succeeded);

=======
>>>>>>> ef20ba2439 (Issues are Notebook records in the FieldWorks project, written by the motif issue verbs, and the backlog verbs are gone.)
    private static string? Code<T>(CommandOutcome<T> outcome) where T : class
    {
        Assert.False(outcome.Succeeded);
        return outcome.Refusal?.Code;
    }

    private static ProposalMetaView Meta(CommandOutcome<ProposalMetaResponse> outcome)
    {
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!.Proposal;
    }

    private static CommandOutcome<ProposalMetaResponse> Label(string project, string proposal, params string[] labels) =>
<<<<<<< HEAD
        Label(project, proposal, TestActors.Person, labels);

    private static CommandOutcome<ProposalMetaResponse> Label(string project, string proposal, Actor actor, params string[] labels) =>
        BacklogCommands.AddProposalLabels(new AddProposalLabelRequest(project, V, proposal, labels), actor);

    private static CommandOutcome<ProposalMetaResponse> Link(string project, string proposal, string? resolves = null, string? blockedBy = null,
        string? foundDuring = null, string? followUpOf = null, string? guide = null, string? needsDecision = null, string? ask = null,
        Actor? actor = null) =>
        BacklogCommands.LinkProposal(new LinkProposalRequest(project, V, proposal, resolves, blockedBy, foundDuring, followUpOf, guide, needsDecision, ask),
            actor ?? TestActors.Person);
=======
        ProposalMetaCommands.AddProposalLabels(new AddProposalLabelRequest(project, V, proposal, labels));

    private static CommandOutcome<ProposalMetaResponse> Link(string project, string proposal, string? resolves = null, string? blockedBy = null,
        string? foundDuring = null, string? followUpOf = null, string? guide = null, string? needsDecision = null, string? ask = null) =>
        ProposalMetaCommands.LinkProposal(new LinkProposalRequest(project, V, proposal, resolves, blockedBy, foundDuring, followUpOf, guide, needsDecision, ask));
>>>>>>> ef20ba2439 (Issues are Notebook records in the FieldWorks project, written by the motif issue verbs, and the backlog verbs are gone.)

    [Fact]
    public void LabelsGoOnAndOffAProposalByDraftNameOrId()
    {
        var project = NewProject();
        var id = Draft(project, "plural");

        Assert.Equal(["area:noun", "lane:swh"], Meta(Label(project, "plural", "area:noun,lane:swh")).Labels);
<<<<<<< HEAD
        Assert.Equal(["lane:swh"], Meta(BacklogCommands.RemoveProposalLabels(new RemoveProposalLabelRequest(project, V, id, ["area:noun"]), TestActors.Person)).Labels);
=======
        Assert.Equal(["lane:swh"], Meta(ProposalMetaCommands.RemoveProposalLabels(new RemoveProposalLabelRequest(project, V, id, ["area:noun"]))).Labels);
>>>>>>> ef20ba2439 (Issues are Notebook records in the FieldWorks project, written by the motif issue verbs, and the backlog verbs are gone.)
        Assert.Equal(id, Meta(Label(project, id, "lane:swh")).ProposalId);
    }

    [Fact]
    public void AnUndefinedLabelAndAnUnknownProposalAreRefused()
    {
        var project = NewProject();
        Draft(project, "plural");

        Assert.Equal("issue.invalid", Code(Label(project, "plural", "no pe")));
        Assert.Equal("proposal.not-found", Code(Label(project, "missing", "nope")));
<<<<<<< HEAD
        Assert.Equal("backlog.invalid", Code(BacklogCommands.AddProposalLabels(new AddProposalLabelRequest(project, V, "plural", []), TestActors.Person)));
=======
        Assert.Equal("issue.invalid", Code(ProposalMetaCommands.AddProposalLabels(new AddProposalLabelRequest(project, V, "plural", []))));
>>>>>>> ef20ba2439 (Issues are Notebook records in the FieldWorks project, written by the motif issue verbs, and the backlog verbs are gone.)
    }

    [Fact]
    public void LinksOfEveryKindAreStoredAndShown()
    {
        var project = NewProject();
        var proposal = Draft(project, "plural");
        var other = Draft(project, "other");

        Assert.True(Link(project, "plural", foundDuring: other).Succeeded);
        Assert.True(Link(project, "plural", guide: "gdr-4").Succeeded);
        var view = Meta(Link(project, "plural", needsDecision: "owner", ask: "Keep it?"));

        Assert.Equal(["found-during", "guide", "needs-decision"], view.Links.Select(l => l.Kind));
        Assert.Contains(view.Links, l => l.Kind == "guide" && l.Ref == "GDR-4");

        Assert.Equal(proposal, view.ProposalId);
    }

    [Fact]
<<<<<<< HEAD
    public void ABlockedByLinkClearsWhenItsItemClosesAndNeverRefusesAnything()
    {
        var project = NewProject();
        Draft(project, "plural");
        AddItem(project, "blocker");
        Assert.True(Meta(Link(project, "plural", blockedBy: "BI-1")).Blocked);

        Assert.True(BacklogCommands.Close(new CloseBacklogItemRequest(project, V, "BI-1", Done: true), TestActors.Person).Succeeded);

        var shown = Meta(Link(project, "plural", foundDuring: "pangloss#891"));
        Assert.False(shown.Blocked);
        Assert.True(shown.Links.Single(l => l.Kind == "blocked-by").Cleared);
        Assert.True(shown.Links.Single(l => l.Kind == "found-during").External);
    }

    [Fact]
=======
>>>>>>> ef20ba2439 (Issues are Notebook records in the FieldWorks project, written by the motif issue verbs, and the backlog verbs are gone.)
    public void UnlinkRemovesALinkAndRecordsADecision()
    {
        var project = NewProject();
        Draft(project, "plural");
        Link(project, "plural", needsDecision: "owner", ask: "Keep it?");

<<<<<<< HEAD
        var gone = Meta(BacklogCommands.UnlinkProposal(new UnlinkProposalRequest(project, V, "plural", Resolves: "bi-1"), TestActors.Person));
        Assert.DoesNotContain(gone.Links, l => l.Kind == "resolves");
        var decided = Meta(BacklogCommands.UnlinkProposal(new UnlinkProposalRequest(project, V, "plural", NeedsDecision: "owner", Answer: "yes"), TestActors.Person));
        var decision = decided.Links.Single();
        Assert.True(decision.Cleared);
        Assert.Equal("yes", decision.Answer);
        Assert.Equal("backlog.not-found", Code(BacklogCommands.UnlinkProposal(new UnlinkProposalRequest(project, V, "plural", Guide: "GDR-9"), TestActors.Person)));
=======
        var decided = Meta(ProposalMetaCommands.UnlinkProposal(new UnlinkProposalRequest(project, V, "plural", NeedsDecision: "owner", Answer: "yes")));
        var decision = decided.Links.Single();
        Assert.True(decision.Cleared);
        Assert.Equal("yes", decision.Answer);
        Assert.Equal("issue.not-found", Code(ProposalMetaCommands.UnlinkProposal(new UnlinkProposalRequest(project, V, "plural", Guide: "GDR-9"))));
>>>>>>> ef20ba2439 (Issues are Notebook records in the FieldWorks project, written by the motif issue verbs, and the backlog verbs are gone.)
    }

    [Fact]
    public void LinkRefusalsNameTheirCause()
    {
        var project = NewProject();
        Draft(project, "plural");
<<<<<<< HEAD
        AddItem(project, "an item");
        Assert.True(BacklogCommands.Close(new CloseBacklogItemRequest(project, V, "BI-1", Done: true), TestActors.Person).Succeeded);
=======
>>>>>>> ef20ba2439 (Issues are Notebook records in the FieldWorks project, written by the motif issue verbs, and the backlog verbs are gone.)

        Assert.Equal("issue.invalid", Code(Link(project, "plural")));
        Assert.Equal("issue.invalid", Code(Link(project, "plural", guide: "g1")));
        Assert.Equal("issue.invalid", Code(Link(project, "plural", needsDecision: "owner")));
        Assert.Equal("issue.not-found", Code(Link(project, "plural", foundDuring: "nowhere")));
        Assert.Equal("proposal.not-found", Code(Link(project, "missing", guide: "GDR-1")));
    }

    [Fact]
    public void AnAgentChangesOnlyProposalsItCreated()
    {
        var project = NewProject();
        var person = Draft(project, "person");
<<<<<<< HEAD
        Define(project, "area:noun");
        AddItem(project, "a person's item");
        var agent = TestActors.McpAs("tam/agent/s1");
        Assert.Equal("proposal.not-yours", Code(Label(project, person, agent, "area:noun")));
        Assert.Equal("proposal.not-yours", Code(Link(project, person, guide: "GDR-1", actor: agent)));
        var mine = Draft(project, "mine", actor: agent);
        Assert.True(Label(project, mine, agent, "area:noun").Succeeded);
        Assert.Equal("proposal.not-yours", Code(BacklogCommands.RemoveProposalLabels(new RemoveProposalLabelRequest(project, V, person, ["area:noun"]), agent)));
        Assert.Equal("proposal.not-yours", Code(BacklogCommands.UnlinkProposal(new UnlinkProposalRequest(project, V, person, Guide: "GDR-1"), agent)));
        // The item is the person's, so the agent may not decide when it reads Done.
        Assert.Equal("backlog.not-yours", Code(Link(project, mine, resolves: "BI-1", actor: agent)));
=======
        using (CallerIdentity.Enter(CallerIdentity.McpPrefix + "tam/agent/s1"))
        {
            Assert.Equal("proposal.not-yours", Code(Label(project, person, "area:noun")));
            Assert.Equal("proposal.not-yours", Code(Link(project, person, guide: "GDR-1")));
            var mine = Draft(project, "mine");
            Assert.True(Label(project, mine, "area:noun").Succeeded);
            Assert.Equal("proposal.not-yours", Code(ProposalMetaCommands.RemoveProposalLabels(new RemoveProposalLabelRequest(project, V, person, ["area:noun"]))));
            Assert.Equal("proposal.not-yours", Code(ProposalMetaCommands.UnlinkProposal(new UnlinkProposalRequest(project, V, person, Guide: "GDR-1"))));
        }
>>>>>>> ef20ba2439 (Issues are Notebook records in the FieldWorks project, written by the motif issue verbs, and the backlog verbs are gone.)
    }

    [Fact]
    public void ProposalsListByLabelAndShowTheirLabelsAndLinks()
    {
        var project = NewProject();
        Draft(project, "plural");
        Draft(project, "tense");
        Label(project, "plural", "area:noun");
        Link(project, "plural", guide: "GDR-2");

        var all = ProposalStandingsCommand.Read(new ProposalStandingsRequest(project)).Value!.Proposals;
        Assert.Equal(2, all.Count);
        var labelled = ProposalStandingsCommand.Read(new ProposalStandingsRequest(project, Label: "area:noun")).Value!.Proposals;
        var card = Assert.Single(labelled);
        Assert.Equal(["area:noun"], card.Labels);
        Assert.Equal("GDR-2", Assert.Single(card.Links!).Ref);
        Assert.Empty(ProposalStandingsCommand.Read(new ProposalStandingsRequest(project, Label: "area:verb")).Value!.Proposals);
        Assert.Null(all.Single(c => c.Labels is null).Links);

        var detail = ProposalCommands.Show(new ShowProposalRequest(project, V, "plural"), TestActors.Person).Value!;
        Assert.Equal(["area:noun"], detail.Labels);
        Assert.Equal("guide", Assert.Single(detail.Links!).Kind);
        Assert.Null(ProposalCommands.Show(new ShowProposalRequest(project, V, "tense"), TestActors.Person).Value!.Labels);
    }

    [Fact]
<<<<<<< HEAD
    public void LabelCountsSeparateItemsFromProposals()
    {
        var project = NewProject();
        Draft(project, "plural");
        Define(project, "area:noun");
        AddItem(project, "an item");
        BacklogCommands.AddLabels(new AddBacklogLabelRequest(project, V, "BI-1", ["area:noun"]), TestActors.Person);
        Label(project, "plural", "area:noun");

        var count = BacklogCommands.ListLabels(new ListBacklogLabelsRequest(project, V)).Value!.Labels.Single();
        Assert.Equal((1, 1), (count.Items, count.Proposals));
    }

    [Fact]
=======
>>>>>>> ef20ba2439 (Issues are Notebook records in the FieldWorks project, written by the motif issue verbs, and the backlog verbs are gone.)
    public void DiscardingADraftTakesItsLabelsAndLinksWithIt()
    {
        var project = NewProject();
        var id = Draft(project, "plural");
        Label(project, "plural", "area:noun");
        Link(project, "plural", guide: "GDR-2");

        using (var database = ProjectMotifDatabase.Open(project))
            _ = new ProposalRepository(database).DiscardDraft("plural");

        var repository = new BacklogRepository(ProjectMotifDatabase.Open(project));
        Assert.Empty(repository.LabelsOf(id));
        Assert.Empty(repository.LinksOf(id));
    }

    [Fact]
    public void WithdrawingAProposalTakesItsLabelsAndLinksToo()
    {
        var project = NewProject();
        var id = Draft(project, "plural", "withdrawn");
<<<<<<< HEAD
        Define(project, "area:noun");
        AddItem(project, "an item");
        BacklogCommands.AddLabels(new AddBacklogLabelRequest(project, V, "BI-1", ["area:noun"]), TestActors.Person);
=======
>>>>>>> ef20ba2439 (Issues are Notebook records in the FieldWorks project, written by the motif issue verbs, and the backlog verbs are gone.)
        Assert.True(Link(project, id, guide: "GDR-2").Succeeded);
        Assert.True(Label(project, id, "area:noun").Succeeded);
        using (var database = ProjectMotifDatabase.Open(project))
        {
            var backlog = new BacklogRepository(database);
            Assert.NotEmpty(backlog.LabelsOf(id));
        }

        using (var database = ProjectMotifDatabase.Open(project))
        {
            // A finalized, withdrawn Proposal has no open Draft; clear the name the test Draft was created with.
            using (var connection = database.OpenConnection())
            {
                using var clear = connection.CreateCommand();
                clear.CommandText = "UPDATE Proposals SET DraftName = NULL WHERE ProposalId = $id;";
                clear.Parameters.AddWithValue("$id", id);
                clear.ExecuteNonQuery();
            }
            new ProposalRepository(database).DeleteArchived(CanonicalId.Parse(id));
        }

        using var after = ProjectMotifDatabase.Open(project);
        var repository = new BacklogRepository(after);
        Assert.Empty(repository.LabelsOf(id));
        Assert.Empty(repository.LinksOf(id));
    }

<<<<<<< HEAD
    [Fact]
    public void ALowerCaseItemIdStillFoldsToBiWhenLabelled()
    {
        var project = NewProject();
        Define(project, "area:noun");
        AddItem(project, "an item");

        Assert.True(BacklogCommands.AddLabels(new AddBacklogLabelRequest(project, V, "bi-1", ["area:noun"]), TestActors.Person).Succeeded);

        using var database = ProjectMotifDatabase.Open(project);
        Assert.Equal(["area:noun"], new BacklogRepository(database).LabelsOf("BI-1"));
    }
=======
>>>>>>> ef20ba2439 (Issues are Notebook records in the FieldWorks project, written by the motif issue verbs, and the backlog verbs are gone.)
}
