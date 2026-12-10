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
}
