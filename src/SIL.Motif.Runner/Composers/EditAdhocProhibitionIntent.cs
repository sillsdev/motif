using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Names one flat ad hoc prohibition and the expected and requested Disabled and/or Adjacency values.</summary>
/// <param name="Target">Canonical id of an existing allomorph or morpheme prohibition.</param>
/// <param name="ExpectedDisabled">The Disabled value the project must still hold when changing Disabled.</param>
/// <param name="Disabled">The explicit value to write for the prohibition's Disabled field.</param>
/// <param name="ExpectedAdjacency">The optional adjacency name the project must still hold when changing Adjacency.</param>
/// <param name="Adjacency">The optional adjacency name to write for the prohibition's Adjacency field.</param>
public sealed record EditAdhocProhibitionIntent(
    CanonicalId Target,
    bool? ExpectedDisabled = null,
    bool? Disabled = null,
    string? ExpectedAdjacency = null,
    string? Adjacency = null)
{
    /// <summary>Backwards-compatible constructor for toggling Disabled only.</summary>
    public EditAdhocProhibitionIntent(CanonicalId target, bool expectedDisabled, bool disabled)
        : this(target, (bool?)expectedDisabled, (bool?)disabled, null, null) { }
}

/// <summary>Parses the closed JSON intent for editing one flat ad hoc prohibition.</summary>
public static class EditAdhocProhibitionIntentParser
{
    private const string ConstructName = "EditAdhocProhibition";

    /// <summary>Reads the target and at least one of a Disabled pair or an Adjacency edit; any other property is refused.</summary>
    public static EditAdhocProhibitionIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "target", "expectedDisabled", "disabled", "expectedAdjacency", "adjacency");
        var target = SoundSystemIntentParsing.Id(authored, "target");
        var hasExpectedDisabled = authored.TryGetProperty("expectedDisabled", out _);
        var hasDisabled = authored.TryGetProperty("disabled", out _);
        if (hasExpectedDisabled != hasDisabled)
            throw new ContractParseException(
                $"'{ConstructName}': 'expectedDisabled' and 'disabled' must be given together.");
        bool? expectedDisabled = hasExpectedDisabled ? RequiredBoolean(authored, "expectedDisabled") : null;
        bool? disabled = hasDisabled ? RequiredBoolean(authored, "disabled") : null;
        string? expectedAdjacency = authored.TryGetProperty("expectedAdjacency", out _)
            ? RequiredAdjacency(authored, "expectedAdjacency") : null;
        string? adjacency = authored.TryGetProperty("adjacency", out _)
            ? RequiredAdjacency(authored, "adjacency") : null;
        if (disabled is null && adjacency is null)
            throw new ContractParseException(
                $"'{ConstructName}': provide 'expectedDisabled'/'disabled', 'adjacency', or both.");
        if (expectedAdjacency is not null && adjacency is null)
            throw new ContractParseException(
                $"'{ConstructName}': 'expectedAdjacency' requires 'adjacency'.");
        return new EditAdhocProhibitionIntent(target, expectedDisabled, disabled, expectedAdjacency, adjacency);
    }

    private static bool RequiredBoolean(JsonElement authored, string propertyName)
    {
        if (!authored.TryGetProperty(propertyName, out var value) ||
            value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ContractParseException(
                $"'{ConstructName}': '{propertyName}' is required and must be a Boolean.");
        return value.GetBoolean();
    }

    private static string RequiredAdjacency(JsonElement authored, string propertyName)
    {
        if (!authored.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { } text || !AdhocProhibitionPayload.Adjacencies.Contains(text))
            throw new ContractParseException(
                $"'{ConstructName}': '{propertyName}' must be one of {string.Join(", ", AdhocProhibitionPayload.Adjacencies)}.");
        return text;
    }
}
