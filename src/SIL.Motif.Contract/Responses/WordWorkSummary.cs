namespace SIL.Motif.Contract.Responses;

/// <summary>
/// Parser work over some words: how many of them carried a count, the counts added up, and their per-word
/// median and nearest-rank 95th percentile. Parser work do not depend on the speed of the computer.
/// </summary>
/// <param name="MeasuredWordCount">How many of the words recorded a work count.</param>
/// <param name="TotalParserWork">The recorded counts added up.</param>
/// <param name="MedianParserWork">The per-word median, or null when no word recorded a count.</param>
/// <param name="Percentile95ParserWork">The per-word nearest-rank 95th percentile, or null when no word recorded a count.</param>
public sealed record WordWorkSummary(int MeasuredWordCount, long TotalParserWork, double? MedianParserWork,
    double? Percentile95ParserWork)
{
    /// <summary>No word recorded a work count.</summary>
    public static WordWorkSummary None { get; } = new(0, 0, null, null);
}
