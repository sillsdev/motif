namespace SIL.Motif.Host.Gdr;

/// <summary>
/// The owner rules for when an ambiguity pattern counts (#1466). An ambiguity pattern is an "I don't care" signal: it has no disputed state and no growth flag.
/// </summary>
public static class GuidePatternRules
{
    /// <summary>
    /// Pending owner decision (6): an agent-proposed pattern counts once Applied, as a person's does. A read of the Guide holds only
    /// what was Applied (or what the Proposal read at <c>--at</c> would leave), so a pattern counts when it reads <c>ok</c>, whatever its class;
    /// a dangling, retired or unreadable pattern counts for nothing.
    /// </summary>
    public static bool Counts(GdrPattern pattern) => pattern.State == GdrPattern.Ok;

    /// <summary>How many pattern names one cell shows before it counts the rest.</summary>
    public const int CellNames = 3;

    /// <summary>The names a cell shows: the first <see cref="CellNames"/> and, when there are more, "+N more", so one word cannot blow a row.</summary>
    public static IReadOnlyList<string> Cell(IReadOnlyList<string> names) =>
        names.Count <= CellNames ? names : [.. names.Take(CellNames), $"+{names.Count - CellNames} more"];
}
