using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Receipts;
using System.Collections.Generic;

namespace SIL.Motif.Projection;

/// <summary>
/// Shapes a Runner <see cref="Receipt"/> into an <see cref="ApplyProjection"/>, carrying any cited-operation rows
/// supplied for the Applied Proposal.
/// </summary>
public static class ApplyProjectionBuilder
{
    public static ApplyProjection Build(string proposalId, Receipt receipt, ReadinessProjection? readiness = null,
        IReadOnlyList<CitedOperationRow>? citations = null, IReadOnlyList<string>? operationKinds = null,
        SIL.Motif.Contract.Model.Proposal? proposal = null, System.Func<string, string?>? verbOf = null)
    {
        var effects = proposal is null ? EffectProjectionBuilder.Build(receipt.ActualEffects) :
            EffectProjectionBuilder.Build(receipt.ActualEffects, proposal, verbOf);
        return new ApplyProjection(
            proposalId,
            receipt.AlreadyApplied,
            receipt.ResultNote,
            effects,
            receipt.EffectDigest,
            new AppliedLogEntrySummary(
                receipt.AppliedLogEntry.ProposalId.ToString("D"),
                receipt.AppliedLogEntry.TimestampUtc,
                receipt.AppliedLogEntry.User,
                receipt.AppliedLogEntry.IntentDigest,
                receipt.Mode,
                receipt.Message),
            readiness,
            citations)
        {
            OperationKinds = operationKinds ?? [],
            Warnings = DryRunProjectionBuilder.ExtractWarnings(effects),
        };
    }
}
