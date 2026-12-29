using System.Text.Json.Serialization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Jobs;

/// <summary>The stored Proposal content a job works on, named by its digests rather than carried.</summary>
public sealed record ProposalRevisionReference(
    [property: JsonPropertyName("proposalId")] string ProposalId,
    [property: JsonPropertyName("intentDigest")] string IntentDigest,
    [property: JsonPropertyName("contentSha256")] string ContentSha256)
{
    public static ProposalRevisionReference Of(FrozenProposalRevision revision) =>
        new(revision.ProposalId, revision.IntentDigest, revision.ContentSha256);

    /// <summary>
    /// Reads the named content from the store: the committed revision with this intent digest, or else the Draft
    /// while its content still has it.
    /// </summary>
    /// <exception cref="ProposalRevisionUnavailableException">The store no longer holds that content.</exception>
    public FrozenProposalRevision Load(IProposalRepository proposals)
    {
        ArgumentNullException.ThrowIfNull(proposals);
        var id = CanonicalId.Parse(ProposalId);
        var name = ProposalId;
        try
        {
            var json = proposals.GetRevisionJson(id, IntentDigest);
            if (json is null)
            {
                var record = proposals.Get(id);
                name = record.DraftName ?? name;
                if (record.DraftName is not null) json = DraftDocument.CanonicalProposalJson(record);
            }
            if (json is not null)
            {
                var found = FrozenProposalRevision.Create(json);
                if (found.ProposalId == ProposalId && found.IntentDigest == IntentDigest) return found;
            }
        }
        catch (Exception exception) when (exception is KeyNotFoundException or ContractParseException)
        {
        }
        throw new ProposalRevisionUnavailableException(ProposalId, name);
    }
}

/// <summary>The Proposal content a job was queued for has changed or is gone.</summary>
public sealed class ProposalRevisionUnavailableException(string proposalId, string draftName)
    : ProposalRefusalException(RefusalCodes.DraftRevisionConflict, FailureReason.Refused,
        $"Proposal '{proposalId}' has changed or is gone since this Dry Run was queued. Queue it again.",
        new Dictionary<string, string> { ["draftName"] = draftName, ["proposalId"] = proposalId });
