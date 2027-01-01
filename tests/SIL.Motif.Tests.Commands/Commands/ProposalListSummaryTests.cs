using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// <c>ProposalCommands.List</c> (used by <c>motif_activity</c>) reads summary columns without loading Proposal JSON
/// content and lets <see cref="OutOfMemoryException"/> propagate instead of reporting store damage (#2797).
/// </summary>
public sealed class ProposalListSummaryTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("motif-proposal-list-summary", Guid.NewGuid().ToString("N"));
    private readonly string _projectPath;

    public ProposalListSummaryTests()
    {
        Directory.CreateDirectory(_root);
        _projectPath = Path.Combine(_root, "summary.fwdata");
        File.WriteAllText(_projectPath, "placeholder");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void ListReadsSummariesWithoutLoadingProposalOrDraftContent()
    {
        var proposedId = CanonicalId.Mint("proposal/");
        var draftId = CanonicalId.Mint("proposal/");
        using (var database = ProjectMotifDatabase.Open(_projectPath))
        {
            var repo = new ProposalRepository(database);
            repo.SaveRevision(new ProposalRevisionRecord(proposedId, "sha256:" + new string('a', 64),
                "{not-valid-proposal-json", "proposed", "Summary label", null, null), TestActors.Person.Identity);
            Assert.True(repo.TryCreateDraft("big-draft", draftId, "{not-valid-draft-json", TestActors.Person.Identity));
        }

        using var count = RepositoryReadCounters.BeginScope();
        var outcome = ProposalCommands.List(new ListProposalsRequest(_projectPath, "0.1.0"));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(0, count.Snapshot().ProposalDocuments);
        var byId = outcome.Value!.Proposals.ToDictionary(item => item.ProposalId);
        Assert.Equal(("proposed", "Summary label"), (byId[proposedId.Value].Status, byId[proposedId.Value].Label));
        Assert.Equal(("draft", (string?)null), (byId[draftId.Value].Status, byId[draftId.Value].Label));
    }

    [Fact]
    public void OutOfMemoryExceptionPropagatesInsteadOfBecomingStoreInconsistentRefusal()
    {
        Assert.Throws<OutOfMemoryException>(() =>
            ProposalCommands.BuildProposalList(_ => throw new OutOfMemoryException("budget exhausted"), false, null));
    }
}
