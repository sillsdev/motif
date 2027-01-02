using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Review;

/// <summary>One added or edited allomorph that no parsed word selected in the Trial.</summary>
/// <param name="AllomorphId">The allomorph's canonical identity.</param>
/// <param name="Form">The allomorph's display form text, or null when unavailable.</param>
/// <param name="EntryHeadword">The owning entry's headword, or null when unavailable.</param>
/// <param name="Environments">The string representations of environments attached to the allomorph.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NeverFiredAllomorph(
    [property: JsonRequired] string AllomorphId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Form,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EntryHeadword,
    [property: JsonRequired] IReadOnlyList<string> Environments);

/// <summary>
/// Informational summary of added or edited allomorphs that no parsed word selected on the Trial's after side.
/// Never gates Trial or Apply.
/// </summary>
/// <param name="TrackedCount">How many non-deleted allomorphs were added or edited by the Proposal.</param>
/// <param name="NeverFiredCount">How many of those allomorphs no parsed word selected.</param>
/// <param name="ParsedWords">How many words parsed completely with at least one reading on the after side.</param>
/// <param name="NeverFired">Up to <see cref="MaxListed"/> never-fired allomorphs, sorted by entry and form.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NeverFiredAllomorphsSummary(
    [property: JsonRequired] int TrackedCount,
    [property: JsonRequired] int NeverFiredCount,
    [property: JsonRequired] int ParsedWords,
    [property: JsonRequired] IReadOnlyList<NeverFiredAllomorph> NeverFired)
{
    /// <summary>Maximum number of never-fired allomorphs listed in the summary.</summary>
    public const int MaxListed = 10;

    /// <summary>Whether some words were incomplete or lacked morpheme identities.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Incomplete { get; init; }
}
