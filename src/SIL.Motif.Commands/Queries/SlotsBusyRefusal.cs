using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The one refusal for a parser that never ran because its slots stayed busy. Every reader of a parser outcome asks
/// this first, so a busy parser is never reported as a missing, old or failing one.
/// </summary>
internal static class SlotsBusyRefusal
{
    public static Refusal From(string detail, string projectPath) => new(RefusalCodes.PanGlossSlotsBusy,
        FailureReason.Refused, detail,
        new Dictionary<string, string>(StringComparer.Ordinal) { ["projectPath"] = projectPath });

    /// <summary>The refusal for <paramref name="outcome"/>, or null when the slots were not what stopped it.</summary>
    public static Refusal? For(PanGlossOutcome outcome, string projectPath) =>
        outcome is PanGlossOutcome.Unavailable { SlotsBusy: true } busy ? From(busy.Detail, projectPath) : null;
}
