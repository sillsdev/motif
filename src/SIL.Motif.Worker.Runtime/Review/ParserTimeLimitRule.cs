using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>
/// Whether words measured under one per-word time limit stand in for the same words under another. Equal limits
/// always serve. A smaller stored limit serves unless a stored word timed out, because a word that did not time out
/// finishes again inside a larger limit; the work and memory caps do not depend on the time limit, so they never block.
/// A larger stored limit serves word by word: a finished word whose own time is within the present limit.
/// Reuse and the before/after work comparisons share this one rule.
/// </summary>
public static class ParserTimeLimitRule
{
    /// <summary>True when the limits are equal, or the stored one is smaller and none of the stored words timed out.</summary>
    public static bool StoredServes(int? storedMilliseconds, int? currentMilliseconds, IEnumerable<AssessedWord> storedWords)
    {
        if (storedMilliseconds == currentMilliseconds) return true;
        if (storedMilliseconds is not { } stored || currentMilliseconds is not { } current || stored > current) return false;
        return !storedWords.Any(word =>
            ParseEnding.Of(word.Outcome, word.Morphology).StoppedBy is ParseEnding.Time or ParseEnding.Both);
    }

    /// <summary>True when the present limit is shorter than the stored one, so each stored word must be checked.</summary>
    public static bool Shortens(int? storedMilliseconds, int? currentMilliseconds) =>
        currentMilliseconds is { } current && (storedMilliseconds is not { } stored || stored > current);

    /// <summary>
    /// Whether a shorter present limit leaves one finished word's answer as it is. A word with no recorded time does not.
    /// </summary>
    public static bool WordFits(int? storedMilliseconds, int? currentMilliseconds, int? elapsedMilliseconds) =>
        !Shortens(storedMilliseconds, currentMilliseconds) || elapsedMilliseconds <= currentMilliseconds;
}
