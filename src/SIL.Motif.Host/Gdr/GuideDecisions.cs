namespace SIL.Motif.Host.Gdr;

/// <summary>
/// Counts the judgement calls a Grammar Guide section records under its <c>Decisions</c> heading (the entries <c>guide decide</c> writes). A decision
/// is text in the Guide, so the Baseline's Guide is where a recorded one lives and no second store is kept.
/// </summary>
public static class GuideDecisions
{
    /// <summary>
    /// How many non-blank paragraphs sit under a heading titled <c>Decisions</c> (any level, case and trailing colon ignored) before the next heading
    /// of the same or a higher level, summed over every such heading of the section. The paragraphs are read in order as (style, text).
    /// </summary>
    public static int Count(IEnumerable<(string? Style, string Text)> paragraphs)
    {
        ArgumentNullException.ThrowIfNull(paragraphs);
        var count = 0;
        var under = 0;
        foreach (var (style, text) in paragraphs)
        {
            var level = HeadingLevel(style);
            if (level > 0)
            {
                if (under > 0 && level > under) continue;
                under = text.Trim().TrimEnd(':').Trim().Equals("Decisions", StringComparison.OrdinalIgnoreCase) ? level : 0;
            }
            else if (under > 0 && text.Trim().Length > 0) count++;
        }
        return count;
    }

    private static int HeadingLevel(string? style) =>
        style is not null && style.StartsWith("Heading ", StringComparison.OrdinalIgnoreCase) && int.TryParse(style.AsSpan(8), out var level) ? level : 0;
}
