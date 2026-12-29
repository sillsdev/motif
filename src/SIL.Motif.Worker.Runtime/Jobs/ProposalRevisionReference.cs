using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Worker.Jobs;

/// <summary>
/// The Proposal content a job works on, named by its digests rather than carried. The content digest is the SHA-256 of
/// the UTF-8 bytes of the whole Proposal document; what a job adds to it, such as scope or expectations, is not in it.
/// </summary>
public sealed record ProposalRevisionReference(
    [property: JsonPropertyName("proposalId")] string ProposalId,
    [property: JsonPropertyName("intentDigest")] string IntentDigest,
    [property: JsonPropertyName("contentSha256")] string ContentSha256)
{
    public static ProposalRevisionReference Of(FrozenProposalRevision revision) =>
        new(revision.ProposalId, revision.IntentDigest, revision.ContentSha256);

    /// <summary>
    /// The Proposal a stored Dry Run or Trial input names, or null when it names none. It reads no content, and it
    /// reads the inputs of older builds too, so their jobs can still be listed, matched and cancelled.
    /// </summary>
    public static string? ProposalIdOf(string inputJson)
    {
        try
        {
            using var input = JsonDocument.Parse(inputJson);
            if (input.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (input.RootElement.TryGetProperty("proposal", out var named)) return IdIn(named);
            if (!input.RootElement.TryGetProperty("proposalJson", out var text) ||
                text.ValueKind != JsonValueKind.String) return null;
            using var document = JsonDocument.Parse(text.GetString()!);
            return IdIn(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? IdIn(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty("proposalId", out var id) &&
        id.ValueKind == JsonValueKind.String ? id.GetString() : null;
}

/// <summary>The Proposal content one job was queued with, held in memory only.</summary>
public sealed record JobProposalContent(FrozenProposalRevision Proposal,
    IReadOnlyList<FrozenProposalRevision> Prerequisites)
{
    public PrerequisiteExecutionPlan BuildExecutionPlan(IReadOnlyCollection<Guid> appliedProposalIds)
    {
        var requested = Proposal.Validate();
        var frozen = Prerequisites.Select(item => item.Validate()).ToArray();
        return PrerequisiteExecutionPlan.CreateFromFrozen(requested, frozen, appliedProposalIds);
    }
}

/// <summary>A job cannot have the Proposal content it was queued with; only queueing it again helps.</summary>
public sealed class ProposalContentUnavailableException : ProposalRefusalException
{
    private ProposalContentUnavailableException(string? proposalId, string message)
        : base(RefusalCodes.JobProposalContentUnavailable, FailureReason.Refused, message + " Queue it again.",
            proposalId is null ? new Dictionary<string, string>()
                : new Dictionary<string, string> { ["proposalId"] = proposalId })
    {
    }

    internal static ProposalContentUnavailableException Missing(string proposalId) =>
        new(proposalId, $"The content of Proposal '{proposalId}' that this job was queued with is no longer stored.");

    internal static ProposalContentUnavailableException Damaged(string proposalId) =>
        new(proposalId, $"The stored content of Proposal '{proposalId}' that this job was queued with is damaged.");

    internal static ProposalContentUnavailableException AnotherBuild() =>
        new(null, "This job was queued by another Motif build.");
}
