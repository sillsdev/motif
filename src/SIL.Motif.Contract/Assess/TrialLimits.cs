namespace SIL.Motif.Contract.Assess;

/// <summary>The per-word time and parser work limits used by an Assessment Trial.</summary>
/// <param name="PerWordLimit">The time limit for each word, or <see langword="null"/> for no time limit.</param>
/// <param name="PerWordParserWorkLimit">The parser work limit for each word.</param>
public sealed record TrialLimits(TimeSpan? PerWordLimit, ParserWorkLimit PerWordParserWorkLimit)
{
    /// <summary>
    /// The limits a word left unfinished at these limits is measured again under, once, on the side of a Trial where it stopped;
    /// null when no second pass runs.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TrialLimits? SecondPass { get; init; }
}
