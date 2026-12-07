using SIL.Motif.Contract.Assess;

namespace SIL.Motif.Contract.Query.Corpus;

/// <summary>The per-word limits a parse-based read ran under and where they came from.</summary>
/// <param name="Work">The parser work limit for each word.</param>
/// <param name="TimeoutMs">The time limit for each word in milliseconds, or null for none.</param>
/// <param name="Source">Where the limits came from, such as a Trial's frozen limits or the project's current ones.</param>
public sealed record ParseLimitsUsed(ParserWorkLimit Work, int? TimeoutMs, string Source)
{
    /// <summary>The limits the words that stopped at the first ones are parsed again under, as a Trial's second pass does; null when there is no second pass.</summary>
    public ParsePassLimits? SecondPass { get; init; }
}

/// <summary>The work and time limits of one pass over the words that stopped in the pass before.</summary>
/// <param name="Work">The parser work limit for each word.</param>
/// <param name="TimeoutMs">The time limit for each word in milliseconds, or null for none.</param>
public sealed record ParsePassLimits(ParserWorkLimit Work, int? TimeoutMs);
