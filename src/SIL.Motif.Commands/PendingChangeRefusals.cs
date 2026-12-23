using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands;

internal static class PendingChangeRefusals
{
    public static Refusal Uncertain(IEnumerable<string> changeIds, string? proposalId = null)
    {
        var changes = string.Join(", ", changeIds);
        var message = proposalId is null
            ? $"Change {changes} is uncertain. Remove it with remove-pending-change and stage it again with compose-edit-analysis-decision (compose-set-occurrence-approval for a Source approval)."
            : $"Cannot apply Proposal {proposalId}: change {changes} is uncertain. Remove it with remove-pending-change and stage it again with compose-edit-analysis-decision (compose-set-occurrence-approval for a Source approval).";
        IReadOnlyDictionary<string, string>? facts = proposalId is null
            ? null
            : new Dictionary<string, string> { ["proposalId"] = proposalId };
        return new Refusal("apply.change-uncertain", FailureReason.Refused, message, facts);
    }
}
