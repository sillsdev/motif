namespace SIL.Motif.Host.Gdr;

/// <summary>
/// The owner rules for when an ambiguity pattern counts (#1466). Each is one method so a changed decision is one edit. Both are
/// <b>pending owner decision</b>: the recommended rule is implemented.
/// </summary>
public static class GuidePatternRules
{
    /// <summary>
    /// Pending owner decision (6): an agent-proposed pattern counts once Applied, as a person's does. A read of the Guide holds only
    /// what was Applied (or what the Proposal read at <c>--at</c> would leave), so a pattern counts when it reads <c>ok</c>, whatever its class;
    /// a dangling, retired or unreadable pattern counts for nothing.
    /// </summary>
    public static bool Counts(GdrPattern pattern) => pattern.State == GdrPattern.Ok;

    /// <summary>
    /// Pending owner decision (1): a pattern is approvable only when none of the words it covers is disputed. A word is disputed when a person
    /// disapproved one of its stored analyses (the lane's oracle is not read here); the read reports it per word, and a pattern covering any is not approvable.
    /// </summary>
    public static bool IsDisputed(string? opinion) => string.Equals(opinion, "disapproved", StringComparison.Ordinal);

    /// <summary>How many pattern names one cell shows before it counts the rest.</summary>
    public const int CellNames = 3;

    /// <summary>The names a cell shows: the first <see cref="CellNames"/> and, when there are more, "+N more", so one word cannot blow a row.</summary>
    public static IReadOnlyList<string> Cell(IReadOnlyList<string> names) =>
        names.Count <= CellNames ? names : [.. names.Take(CellNames), $"+{names.Count - CellNames} more"];

    /// <summary>Words a pattern may gain in one Trial before the growth flag rises, whatever its size.</summary>
    public const int GrowthWords = 20;

    /// <summary>The fraction of its Baseline cover a pattern may gain in one Trial before the growth flag rises.</summary>
    public const double GrowthFraction = 0.25;

    /// <summary>
    /// Pending owner decision (2): a pattern is flagged when a grammar change adds at least <see cref="GrowthWords"/> words to it or grows it by
    /// <see cref="GrowthFraction"/>. The flag is shown on the report row and does not block the gate. <paramref name="before"/> is the words it covered
    /// in the Baseline and <paramref name="added"/> the words the Trial newly puts under it.
    /// </summary>
    public static bool Grew(long before, long added) => added > 0 && (added >= GrowthWords || (before > 0 && added >= before * GrowthFraction));
}
