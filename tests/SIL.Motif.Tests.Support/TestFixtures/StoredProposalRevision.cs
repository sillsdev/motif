using System.Linq;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>
/// Stores a Proposal document as a committed revision, so that a job input can name it. A revision or Draft the store
/// already holds is left as it is.
/// </summary>
public static class StoredProposalRevision
{
    public static ProposalRevisionReference Save(MotifDatabase database, string proposalJson)
    {
        var frozen = FrozenProposalRevision.Create(proposalJson);
        var proposals = new ProposalRepository(database);
        var id = CanonicalId.Parse(frozen.ProposalId);
        if (proposals.GetRevisionContent(id, frozen.IntentDigest) is null &&
            !proposals.ListDrafts().Any(draft => draft.ProposalId == id))
            proposals.SaveRevision(new ProposalRevisionRecord(id, frozen.IntentDigest, proposalJson, "proposed",
                null, null, null), TestActors.Person.Identity);
        return ProposalContentStore.Write(database, frozen);
    }

    /// <summary>Stores only the content a job input names, leaving the Proposal tables as they are.</summary>
    public static ProposalRevisionReference Content(MotifDatabase database, string proposalJson) =>
        ProposalContentStore.Write(database, FrozenProposalRevision.Create(proposalJson));
}
