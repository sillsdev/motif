using System.Text.Json;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Review;

/// <summary>The exact declared set membership and expectations captured before a Trial.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialGateSet(
    [property: JsonRequired] string Id,
    [property: JsonRequired] string SourceDigest,
    [property: JsonRequired] string MembershipDigest,
    [property: JsonRequired] string ExpectationDigest) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || string.IsNullOrWhiteSpace(SourceDigest) ||
            string.IsNullOrWhiteSpace(MembershipDigest) || string.IsNullOrWhiteSpace(ExpectationDigest))
            throw new JsonException("Invalid TrialGateSet.");
    }
}

/// <summary>A project's autonomous policy and exact required scope, frozen with its Trial.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialGateDeclaration(
    [property: JsonRequired] string PolicyDigest,
    [property: JsonRequired] string ScopeDigest,
    [property: JsonRequired] IReadOnlyList<TrialGateSet> WordSets) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>The declared word sets the Trial gated; a report stored before they were recorded has none, which reads as an empty list.</summary>
    public DeclaredWordSets DeclaredSets { get; init; } = DeclaredWordSets.Of([]);

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (string.IsNullOrWhiteSpace(PolicyDigest) || string.IsNullOrWhiteSpace(ScopeDigest) ||
            DeclaredSets is null || WordSets is null || WordSets.Count == 0 || WordSets.Any(item => item is null) ||
            WordSets.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != WordSets.Count)
            throw new JsonException("Invalid TrialGateDeclaration.");
    }
}
