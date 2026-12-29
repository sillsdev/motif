using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Worker.Jobs;

/// <summary>The screen a Trial job recorded, with the PanGloss version of its build.</summary>
internal sealed record ScreenRecord(string JobId, TrialAffected Affected, string? PanglossVersion);

/// <summary>Which recorded screens say what a screen costs, read by the screen rule and by the clean-up that keeps the newest.</summary>
internal static class ScreenRecords
{
    internal const string Backend = "pangloss screen --query";

    internal const string Unavailable = "screen-unavailable";

    internal const string Slots = Unavailable + ":budget-slots";

    /// <summary>
    /// A skip that carries a screen's figures forward counts. A screen does not when it refused a query or failed; one that
    /// ran out of time did spend what it took.
    /// </summary>
    internal static bool TellsCost(TrialAffected affected) =>
        affected.ScreenCost is { Skips: not null } ||
        affected.Screen.Backend == Backend && affected.Fallbacks.Count == 0 && !Failed(affected.WholeCorpusReason);

    /// <summary>Whether a screen ended without an answer for a reason other than the time it was given.</summary>
    internal static bool Failed(string? reason) =>
        reason is not null && reason.StartsWith(Unavailable, StringComparison.Ordinal) &&
        !reason.EndsWith("-timed-out", StringComparison.Ordinal) && reason != Unavailable + ":budget";
}
