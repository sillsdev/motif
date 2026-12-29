namespace SIL.Motif.Contract.Parsimony;

/// <summary>
/// Which Parsimony measures may block a Proposal. Every measure is advisory unless the project opts a
/// block-capable one in.
/// </summary>
public static class BlockingPolicy
{
    /// <summary>The only measures that may block: two that measure a wrong reading.</summary>
    public static IReadOnlyList<string> BlockCapable { get; } =
        ["R-word-disapproved-produced", "R-word-negative-accepted"];
}
