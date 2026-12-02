using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Review;

/// <summary>One word declared with <c>--expect-gain</c> and whether the Trial gained it.</summary>
/// <param name="Word">The declared word.</param>
/// <param name="Status">One of <see cref="GainTargets"/>: <c>gained</c>, <c>not gained</c> or <c>already parsed</c>.</param>
public sealed record GainTarget(
    [property: JsonRequired] string Word,
    [property: JsonRequired] string Status);

/// <summary>The statuses of a gain target, judged by the same rule as the <c>gained</c> class of the Trial's Reading delta.</summary>
public static class GainTargets
{
    /// <summary>No Reading before the change and one after it.</summary>
    public const string Gained = "gained";

    /// <summary>No Reading before the change and none after it, or a side that did not finish.</summary>
    public const string NotGained = "not gained";

    /// <summary>A Reading before the change, so there was nothing to gain.</summary>
    public const string AlreadyParsed = "already parsed";

    /// <summary>The status of a target given whether it parsed on each side.</summary>
    public static string StatusOf(bool parsedBefore, bool parsedAfter) =>
        parsedBefore ? AlreadyParsed : parsedAfter ? Gained : NotGained;
}
