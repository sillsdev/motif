namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>
/// Whether words measured under one per-word time limit stand in for the same words under another. Words that all
/// completed inside a smaller or equal stored limit complete again inside the current one, and a completed word's
/// parser work does not depend on the time limit, so reuse and the before/after work comparisons share this rule.
/// </summary>
public static class ParserTimeLimitRule
{
    /// <summary>True when the stored limit is at most the current one (or both are absent) and every stored word completed.</summary>
    public static bool StoredServes(int? storedMilliseconds, int? currentMilliseconds, bool everyWordCompleted) =>
        everyWordCompleted && (storedMilliseconds is null
            ? currentMilliseconds is null
            : currentMilliseconds is { } now && storedMilliseconds <= now);
}
