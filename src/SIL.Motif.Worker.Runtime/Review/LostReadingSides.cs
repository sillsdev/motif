using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>The readings a gold word's lost readings are judged on, which the Trial and <c>check</c> share.</summary>
internal static class LostReadingSides
{
    /// <summary>
    /// The readings of one side: the word's own, else those of its lowercase form when the word as written has none,
    /// whether it was rejected, left unread or met a rule that did not load. Null when the parse cannot say, as after
    /// a time, work or memory limit or a crash.
    /// </summary>
    internal static IReadOnlyList<ReadingRow>? Of(IReadOnlyList<ReviewAssertion> assertions, TrialReviewObservation? own,
        IReadOnlyList<TrialReviewObservation?> lowercase, Side side)
    {
        if (own?.Judged is not { } morphology || Stopped(own)) return null;
        if (morphology.Analyses.Count > 0)
            return own.Completion == Completion.Complete ? Rows(assertions, own, side) : null;
        var unknown = false;
        foreach (var form in lowercase)
        {
            if (form?.Judged is not { } lower || Stopped(form)) unknown = true;
            else if (lower.Analyses.Count > 0)
            {
                if (form.Completion == Completion.Complete && Rows(assertions, form, side) is { } rows) return rows;
                unknown = true;
            }
            else unknown |= form.Completion != Completion.Complete && !Rejected(form);
        }
        if (unknown) return null;
        return lowercase.Count > 0 || own.Completion == Completion.Complete || Rejected(own) ? [] : null;
    }

    /// <summary>
    /// The lowercase form whose stop the word takes over: the word as written was rejected or has no reading, no form
    /// gave readings and this one did not finish. Null otherwise.
    /// </summary>
    internal static TrialReviewObservation? StopOf(TrialReviewObservation? own,
        IReadOnlyList<TrialReviewObservation?> lowercase)
    {
        if (own?.Judged is not { Analyses.Count: 0 } || Stopped(own) ||
            own.Completion != Completion.Complete && !Rejected(own) ||
            lowercase.Any(form => form?.Judged is { Analyses.Count: > 0 } && form.Completion == Completion.Complete))
            return null;
        return lowercase.FirstOrDefault(form => form is not null && form.Completion != Completion.Complete && !Rejected(form));
    }

    // A search cut off by a limit, or never run, says nothing about which readings the word has.
    private static bool Stopped(TrialReviewObservation observation) =>
        observation.Morphology is { TimedOut: true } or { Capped: true } ||
        observation.Outcome is "timed-out" or "capped" or "memory-capped" or "stopped" ||
        observation.Outcome == "skipped" && observation.Morphology is { InvalidShape: false };

    private static bool Rejected(TrialReviewObservation observation) =>
        ReviewCaseClassifier.InventoryRejected(observation.Judged, observation.Word);

    // A reading without an exact identity leaves the side unjudged.
    private static ReadingRow[]? Rows(IReadOnlyList<ReviewAssertion> assertions, TrialReviewObservation observation, Side side) =>
        observation.Judged is { InvalidShape: false, Refusal: null, Analyses: { } analyses } &&
        analyses.All(ReviewCaseClassifier.Exact)
            ? [.. TrialReviewPublisher.Readings(assertions, observation, side)]
            : null;
}
