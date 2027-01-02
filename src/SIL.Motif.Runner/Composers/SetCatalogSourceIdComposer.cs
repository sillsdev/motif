using System;
using System.Collections.Generic;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Sets or clears <c>CatalogSourceId</c> on one supported grammar object.</summary>
/// <param name="Target">Canonical id of a <c>PartOfSpeech</c>, <c>FsComplexFeature</c>, <c>FsClosedFeature</c>, <c>FsFeatStrucType</c>, or <c>FsSymFeatVal</c>.</param>
/// <param name="CatalogSourceId">The catalog source identifier to set, or null/empty to clear it.</param>
public sealed record SetCatalogSourceIdIntent(CanonicalId Target, string? CatalogSourceId);

/// <summary>Parses the closed JSON intent for setting or clearing <c>CatalogSourceId</c>.</summary>
public static class SetCatalogSourceIdIntentParser
{
    private const string ConstructName = "SetCatalogSourceId";

    /// <summary>Reads the required <c>target</c> id and required nullable <c>catalogSourceId</c>; any other property is refused.</summary>
    public static SetCatalogSourceIdIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "target", "catalogSourceId");
        var target = SoundSystemIntentParsing.Id(authored, "target");
        if (!authored.TryGetProperty("catalogSourceId", out var value))
            throw new ContractParseException($"'{ConstructName}': 'catalogSourceId' is required (string, empty string, or null).");
        string? catalogSourceId;
        if (value.ValueKind == JsonValueKind.Null)
            catalogSourceId = null;
        else if (value.ValueKind == JsonValueKind.String)
            catalogSourceId = value.GetString();
        else
            throw new ContractParseException($"'{ConstructName}': 'catalogSourceId' must be a string or null.");
        return new SetCatalogSourceIdIntent(target, catalogSourceId);
    }
}

/// <summary>Builds the operation that sets or clears <c>CatalogSourceId</c>, or none when it already matches.</summary>
public static class SetCatalogSourceIdComposer
{
    private const string ConstructName = "SetCatalogSourceId";
    private const string Rationale =
        "Authored by the SetCatalogSourceId composer: records the catalog source identifier on the grammar object " +
        "so exporters and word-level glossing tools can map categories, features, and feature values.";

    internal static string RequireValue(string value, string constructName)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            throw new InvalidOperationException(
                $"'{constructName}': a catalogSourceId, when given, must not be blank.");
        return trimmed;
    }

    /// <summary>Builds the single write, or an empty list when the object already holds that value.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, SetCatalogSourceIdIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);

        var target = CatalogSourceIdAccess.Resolve(cache, intent.Target, ConstructName);
        var current = CatalogSourceIdAccess.Read(target);
        var desired = string.IsNullOrWhiteSpace(intent.CatalogSourceId) ? string.Empty : intent.CatalogSourceId.Trim();
        if (string.Equals(current, desired, StringComparison.Ordinal)) return [];

        if (desired.Length == 0)
        {
            return [new OperationEnvelope(
                operationId: CanonicalId.Mint(),
                kind: CatalogSourceIdOperationKinds.Clear,
                target: intent.Target,
                after: JsonSerializer.SerializeToElement(new { }),
                rationale: Rationale)];
        }

        return [new OperationEnvelope(
            operationId: CanonicalId.Mint(),
            kind: CatalogSourceIdOperationKinds.Set,
            target: intent.Target,
            after: JsonSerializer.SerializeToElement(new { value = desired }),
            rationale: Rationale)];
    }
}
