using System.Text.Json;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>
/// Recognizes a Proposal that only sets the active parser to HC. A Trial parses with HermitCrab whatever the setting
/// says, so the Trial and the Correctness Assessment would have nothing to measure.
/// </summary>
internal static class ActiveParserOnlyProposal
{
    public const string ExemptionReason =
        "No Trial is needed, because this Proposal only sets the active parser to HC and a Trial parses with " +
        "HermitCrab whatever that setting says.";

    /// <summary>True when every operation sets the active parser to HC, and there is at least one.</summary>
    public static bool Matches(IReadOnlyList<OperationEnvelope> operations) =>
        operations.Count > 0 && operations.All(SetsHermitCrab);

    private static bool SetsHermitCrab(OperationEnvelope operation) =>
        operation.Kind == MoMorphDataActiveParserOperationKinds.Set &&
        operation.After is { ValueKind: JsonValueKind.Object } after &&
        after.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() == ActiveParserParameters.HermitCrab;
}
