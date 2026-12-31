using SIL.Motif.Contract.Responses;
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
    /// Both sides. A word that had readings only through its lowercase form, and now has some as written, still has
    /// there whatever that form keeps: the two are separate wordforms. When a reading is not among its own and the
    /// lowercase form cannot say, the after side is null and <c>Unmeasured</c> is set, with that form's observation
    /// if a parse of it was recorded.
    /// </summary>
    internal static (IReadOnlyList<ReadingRow>? Before, IReadOnlyList<ReadingRow>? After, bool Unmeasured,
        TrialReviewObservation? Stop) Both(IReadOnlyList<ReviewAssertion> assertions, TrialReviewObservation? ownBefore,
        IReadOnlyList<TrialReviewObservation?> lowercaseBefore, TrialReviewObservation? ownAfter,
        IReadOnlyList<TrialReviewObservation?> lowercaseAfter)
    {
        var before = Of(assertions, ownBefore, lowercaseBefore, Side.Before);
        var after = Of(assertions, ownAfter, lowercaseAfter, Side.After);
        if (ownBefore?.Judged is not { Analyses.Count: 0 } || before is not { Count: > 0 } ||
            ownAfter?.Judged is not { Analyses.Count: > 0 } || after is null ||
            before.All(old => after.Any(now => now.Signature?.Id == old.Signature?.Id)))
            return (before, after, false, null);
        var kept = new List<ReadingRow>(after);
        foreach (var form in lowercaseAfter)
        {
            if (form?.Judged is not { } lower || Stopped(form)) return (before, null, true, form);
            if (lower.Analyses.Count == 0)
            {
                if (form.Completion != Completion.Complete && !Rejected(form)) return (before, null, true, form);
                continue;
            }
            // An unsigned reading there cannot show that an old one is kept.
            if (form.Completion != Completion.Complete || Rows(assertions, form, Side.After) is not { } rows ||
                rows.Any(row => row.IdentityState != IdentityState.Exact))
                return (before, null, true, form);
            kept.AddRange(rows.Where(row => kept.All(held => held.Signature?.Id != row.Signature?.Id)));
        }
        return (before, kept, false, null);
    }

    /// <summary>
    /// The parses a word's retired readings are read from, matching <see cref="Both"/>: its own, unless before the
    /// change it had readings only through its lowercase form, which then stands for it on both sides.
    /// </summary>
    internal static (ParseWordEvidence? Before, ParseWordEvidence? After) Evidence(TrialReviewObservation? ownBefore,
        IReadOnlyList<TrialReviewObservation?> lowercaseBefore, TrialReviewObservation? ownAfter,
        IReadOnlyList<TrialReviewObservation?> lowercaseAfter)
    {
        static ParseWordEvidence? Answered(IReadOnlyList<TrialReviewObservation?> forms) => forms.FirstOrDefault(form =>
            form?.Judged is { Analyses.Count: > 0 } && form.Completion == Completion.Complete)?.Judged;

        var written = (Before: ownBefore?.Judged, After: ownAfter?.Judged);
        if (written.Before is not { Analyses.Count: 0 } before || Answered(lowercaseBefore) is not { } lowered)
            return written;
        var kept = Answered(lowercaseAfter);
        var after = written.After;
        if (after is { Analyses.Count: > 0 })
            after = after with
            {
                Analyses = after.Analyses.Concat(kept?.Analyses.Where(lower => after.Analyses.All(
                    own => own.Signature?.Id != lower.Signature?.Id)) ?? []).ToArray(),
            };
        else if (kept is not null) after = kept with { Word = before.Word };
        return (lowered with { Word = before.Word }, after);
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
