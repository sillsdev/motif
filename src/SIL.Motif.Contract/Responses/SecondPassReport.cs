namespace SIL.Motif.Contract.Responses;

/// <summary>The second pass over the words the first pass stopped at a limit.</summary>
/// <param name="PerWordTimeLimitMs">The per-word time limit of the second pass, in milliseconds, or null for none.</param>
/// <param name="PerWordParserWorkLimit">The per-word parser work limit of the second pass.</param>
/// <param name="Words">The words the second pass took; null when an earlier measurement served the result.</param>
/// <param name="Completed">The words it finished; null with <paramref name="Words"/>.</param>
/// <param name="Stopped">The words it also stopped; null with <paramref name="Words"/>.</param>
public sealed record SecondPassReport(
    long? PerWordTimeLimitMs, Assess.ParserWorkLimit PerWordParserWorkLimit, int? Words, int? Completed, int? Stopped);
