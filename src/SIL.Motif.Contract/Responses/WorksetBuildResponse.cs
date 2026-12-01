using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// The working set built for one hypothesis. Parts fill in priority order: the cluster and the controls are never
/// dropped; the siblings and the sanity sample are trimmed to fit the cap, and the response says how many were left out.
/// </summary>
/// <param name="HypothesisId">The hypothesis the set was built for.</param>
/// <param name="Parts">Each part with its word count, where it came from and how many words were trimmed.</param>
/// <param name="Total">The number of words in <paramref name="Words"/>.</param>
/// <param name="Capped">Whether the set is over or at its limit because words were trimmed or the cluster and controls alone exceed it.</param>
/// <param name="Shortfall">The words the cap left out of the siblings and the sanity sample.</param>
/// <param name="Seed">The seed that picked the sanity sample.</param>
/// <param name="Notes">Facts about the build that the reader needs.</param>
/// <param name="Words">The set, one word once each, in part order.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WorksetBuildResponse(
    [property: JsonRequired] string HypothesisId,
    [property: JsonRequired] IReadOnlyList<WorksetPart> Parts,
    [property: JsonRequired] int Total,
    [property: JsonRequired] bool Capped,
    [property: JsonRequired] int Shortfall,
    [property: JsonRequired] long Seed,
    [property: JsonRequired] IReadOnlyList<string> Notes,
    [property: JsonRequired] IReadOnlyList<string> Words);

/// <summary>One part of a working set.</summary>
/// <param name="Name">cluster, negatives, siblings or sanity.</param>
/// <param name="Count">The words of this part in the set.</param>
/// <param name="Source">Where the words came from, in words.</param>
/// <param name="Trimmed">The words of this part the cap left out.</param>
public sealed record WorksetPart(
    [property: JsonRequired] string Name,
    [property: JsonRequired] int Count,
    [property: JsonRequired] string Source,
    [property: JsonRequired] int Trimmed);
