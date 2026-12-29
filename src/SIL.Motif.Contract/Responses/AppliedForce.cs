using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>That a person applied with <c>--force</c>, and each reason it went past; empty when nothing stood in the way.</summary>
/// <param name="Reasons">The reasons overridden, the first ten.</param>
public sealed record AppliedForce([property: JsonPropertyName("reasons")] IReadOnlyList<OverriddenReason> Reasons);

/// <summary>One reason an Apply would have been refused.</summary>
/// <param name="Code">The refusal code it would have carried.</param>
/// <param name="Reason">What it said.</param>
public sealed record OverriddenReason(
    [property: JsonPropertyName("code")] string Code, [property: JsonPropertyName("reason")] string Reason);
