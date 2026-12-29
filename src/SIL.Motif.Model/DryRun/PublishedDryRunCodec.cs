using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Model.Effects;

namespace SIL.Motif.Model.DryRun;

/// <summary>
/// The single codec for published Dry Run envelopes, their <see cref="ExpectedEffect"/> arrays,
/// and <see cref="BoundDryRunAnchor"/> rows. Owns encoding, decoding, digest binding checks, and
/// preview extraction so callers never touch wire keys or casing options.
/// </summary>
public static class PublishedDryRunCodec
{
    /// <summary>The JSON path of <see cref="BoundDryRunAnchor.IntentDigest"/> inside <c>Proposals.AnchorJson</c>.</summary>
    public const string AnchorIntentDigestJsonPath = "$.IntentDigest";

    // Envelope and ExpectedEffect keys are camelCase; BoundDryRunAnchor stays PascalCase under MotifJson.
    private static readonly JsonSerializerOptions WireOptions = MotifJson.CreateOptions();

    /// <summary>Encodes one published Dry Run envelope JSON string.</summary>
    public static string WritePublished(DryRun dryRun)
    {
        ArgumentNullException.ThrowIfNull(dryRun);
        ArgumentNullException.ThrowIfNull(dryRun.Anchor);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("intentDigest", dryRun.IntentDigest);
            writer.WriteString("baselineNote", dryRun.BaselineNote);
            writer.WritePropertyName("expectedEffects");
            ExpectedEffectSetJsonWriter.WritePublishedTo(writer, dryRun.ExpectedEffects);
            writer.WriteString("effectDigest", dryRun.EffectDigest);
            writer.WritePropertyName("anchor");
            JsonSerializer.Serialize(writer, dryRun.Anchor, WireOptions);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Encodes one <see cref="BoundDryRunAnchor"/> for <c>Proposals.AnchorJson</c>.</summary>
    public static string WriteAnchor(BoundDryRunAnchor anchor)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        return JsonSerializer.Serialize(anchor, WireOptions);
    }

    /// <summary>Decodes one <see cref="BoundDryRunAnchor"/> from <c>Proposals.AnchorJson</c>.</summary>
    public static BoundDryRunAnchor ReadAnchor(string anchorJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(anchorJson);
        var anchor = JsonSerializer.Deserialize<BoundDryRunAnchor>(anchorJson, WireOptions)
            ?? throw new JsonException("Bound Dry Run anchor is null.");
        ValidateAnchor(anchor);
        return anchor;
    }

    /// <summary>
    /// Decodes a published Dry Run JSON envelope without materializing <see cref="ExpectedEffect"/>
    /// rows, validating all required envelope and anchor fields.
    /// </summary>
    public static PublishedDryRunEnvelope ReadEnvelope(string dryRunJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dryRunJson);
        var published = JsonSerializer.Deserialize<PublishedDryRunEnvelope>(dryRunJson, WireOptions)
            ?? throw new JsonException("Published Dry Run is null.");
        if (published.IntentDigest is null || published.BaselineNote is null ||
            published.EffectDigest is null || published.Anchor is null ||
            published.ExpectedEffects.ValueKind != JsonValueKind.Array)
            throw new JsonException("Published Dry Run is missing a required field.");
        ValidateAnchor(published.Anchor);
        // JsonSerializer ties JsonElement to its pooled document until cloned.
        return published with { ExpectedEffects = published.ExpectedEffects.Clone() };
    }

    /// <summary>Decodes a published Dry Run JSON envelope back into the full <see cref="DryRun"/> model.</summary>
    public static DryRun ReadPublished(string dryRunJson)
    {
        var published = ReadEnvelope(dryRunJson);
        return new DryRun(
            published.IntentDigest,
            published.BaselineNote,
            ReadExpectedEffects(published.ExpectedEffects),
            published.EffectDigest,
            published.Anchor);
    }

    /// <summary>
    /// Returns whether <paramref name="envelope"/> belongs to <paramref name="intentDigest"/> and its
    /// envelope and anchor agree on both intent and effect digests.
    /// </summary>
    public static bool MatchesProposal(PublishedDryRunEnvelope envelope, string intentDigest)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(envelope.Anchor);
        return StringComparer.Ordinal.Equals(envelope.IntentDigest, intentDigest) &&
            StringComparer.Ordinal.Equals(envelope.Anchor.IntentDigest, intentDigest) &&
            StringComparer.Ordinal.Equals(envelope.EffectDigest, envelope.Anchor.EffectDigest);
    }

    /// <summary>
    /// Verifies that <paramref name="reconstructed"/> reproduces the stored published Dry Run's
    /// intent digest, effect digest, and binding anchor fields (ignoring <see cref="BoundDryRunAnchor.DryRunAtUtc"/>).
    /// Returns the stored <see cref="BoundDryRunAnchor"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// The published JSON cannot be read or disagrees with <paramref name="reconstructed"/>.
    /// </exception>
    public static BoundDryRunAnchor VerifyReconstructed(string publishedDryRunJson, DryRun reconstructed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publishedDryRunJson);
        ArgumentNullException.ThrowIfNull(reconstructed);
        ArgumentNullException.ThrowIfNull(reconstructed.Anchor);

        PublishedDryRunEnvelope published;
        try
        {
            published = ReadEnvelope(publishedDryRunJson);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new InvalidDataException("The published Dry Run could not be read: " + exception.Message, exception);
        }

        if (!StringComparer.Ordinal.Equals(published.IntentDigest, reconstructed.IntentDigest) ||
            !StringComparer.Ordinal.Equals(published.EffectDigest, reconstructed.EffectDigest))
            throw new InvalidDataException("The candidate copy did not reproduce the published Dry Run effects.");

        var anchor = published.Anchor;
        var expected = reconstructed.Anchor;
        if (!StringComparer.Ordinal.Equals(anchor.IntentDigest, expected.IntentDigest) ||
            !StringComparer.Ordinal.Equals(anchor.FootprintDigest, expected.FootprintDigest) ||
            !StringComparer.Ordinal.Equals(anchor.EffectDigest, expected.EffectDigest) ||
            !StringComparer.Ordinal.Equals(anchor.RunnerVersion, expected.RunnerVersion) ||
            !StringComparer.Ordinal.Equals(anchor.LibLcmVersion, expected.LibLcmVersion) ||
            !StringComparer.Ordinal.Equals(anchor.ProjectionVersion, expected.ProjectionVersion))
            throw new InvalidDataException("The candidate copy did not reproduce the published Dry Run anchor.");

        return anchor;
    }

    /// <summary>
    /// Extracts the distinct ordinal-sorted words named by <c>preview.wordsInNoText</c> across
    /// <paramref name="envelope"/>'s expected effects, ignoring malformed preview entries.
    /// </summary>
    public static IReadOnlyList<string> ExtractWordsInNoText(PublishedDryRunEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.ExpectedEffects.ValueKind != JsonValueKind.Array)
            return [];

        var words = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var effect in envelope.ExpectedEffects.EnumerateArray())
        {
            if (effect.ValueKind != JsonValueKind.Object ||
                !effect.TryGetProperty("preview", out var preview) || preview.ValueKind != JsonValueKind.Object ||
                !preview.TryGetProperty("wordsInNoText", out var named) || named.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var word in named.EnumerateArray())
                if (word.ValueKind == JsonValueKind.String && word.GetString() is { } text)
                    words.Add(text);
        }
        return [.. words];
    }

    /// <summary>Reads a canonical <see cref="ExpectedEffect"/> array written by <see cref="ExpectedEffectSetJsonWriter"/>.</summary>
    public static IReadOnlyList<ExpectedEffect> ReadExpectedEffects(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array)
            throw new JsonException("Published Dry Run expectedEffects must be an array.");

        var effects = new List<ExpectedEffect>();
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new JsonException("Published Dry Run expected effect must be an object.");
            if (!element.TryGetProperty("canonicalId", out var canonicalIdProp) ||
                canonicalIdProp.ValueKind != JsonValueKind.String ||
                canonicalIdProp.GetString() is not { } canonicalIdText)
                throw new JsonException("Published Dry Run expected effect is missing canonicalId.");
            if (!element.TryGetProperty("field", out var fieldProp) ||
                fieldProp.ValueKind != JsonValueKind.String ||
                fieldProp.GetString() is not { } field)
                throw new JsonException("Published Dry Run expected effect is missing field.");
            if (!element.TryGetProperty("before", out var beforeProp))
                throw new JsonException("Published Dry Run expected effect is missing before.");
            if (!element.TryGetProperty("after", out var afterProp))
                throw new JsonException("Published Dry Run expected effect is missing after.");

            effects.Add(new ExpectedEffect(
                CanonicalId.Parse(canonicalIdText),
                field,
                ReadAlternatives(beforeProp, "before"),
                ReadAlternatives(afterProp, "after"),
                element.TryGetProperty("preview", out var preview) ? preview.Clone() : null));
        }
        return effects;
    }

    private static IReadOnlyDictionary<string, string> ReadAlternatives(JsonElement alternatives, string propertyName)
    {
        if (alternatives.ValueKind != JsonValueKind.Object)
            throw new JsonException($"Published Dry Run expected effect '{propertyName}' must be an object.");

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in alternatives.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
                throw new JsonException($"Published Dry Run expected effect '{propertyName}.{property.Name}' must be a string.");
            map[property.Name] = property.Value.GetString() ?? "";
        }
        return map;
    }

    private static void ValidateAnchor(BoundDryRunAnchor anchor)
    {
        if (anchor.IntentDigest is null || anchor.FootprintDigest is null ||
            anchor.EffectDigest is null || anchor.RunnerVersion is null ||
            anchor.LibLcmVersion is null || anchor.ProjectionVersion is null ||
            anchor.DryRunAtUtc is null)
            throw new JsonException("Bound Dry Run anchor is missing a required field.");
    }
}

/// <summary>The decoded wire envelope of a published Dry Run.</summary>
public sealed record PublishedDryRunEnvelope(
    [property: JsonPropertyName("intentDigest"), JsonRequired] string IntentDigest,
    [property: JsonPropertyName("baselineNote"), JsonRequired] string BaselineNote,
    [property: JsonPropertyName("expectedEffects"), JsonRequired] JsonElement ExpectedEffects,
    [property: JsonPropertyName("effectDigest"), JsonRequired] string EffectDigest,
    [property: JsonPropertyName("anchor"), JsonRequired] BoundDryRunAnchor Anchor);
