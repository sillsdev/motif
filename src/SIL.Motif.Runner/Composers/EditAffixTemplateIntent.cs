using System.Collections.Generic;
using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;

namespace SIL.Motif.Runner.Composers;

/// <summary>Sets the ordered prefix and suffix slots of one affix template, renames it, or both.</summary>
/// <param name="Target">Canonical id of the existing template.</param>
/// <param name="ExpectedPrefixSlots">The ordered prefix slots that must still be present in the project; null when slots are not edited.</param>
/// <param name="PrefixSlots">The requested ordered prefix slots; null when slots are not edited.</param>
/// <param name="ExpectedSuffixSlots">The ordered suffix slots that must still be present in the project; null when slots are not edited.</param>
/// <param name="SuffixSlots">The requested ordered suffix slots; null when slots are not edited.</param>
/// <param name="Rename">The requested new name with the name it must still have; null when the template is not renamed.</param>
public sealed record EditAffixTemplateIntent(CanonicalId Target,
    IReadOnlyList<CanonicalId>? ExpectedPrefixSlots, IReadOnlyList<CanonicalId>? PrefixSlots,
    IReadOnlyList<CanonicalId>? ExpectedSuffixSlots, IReadOnlyList<CanonicalId>? SuffixSlots,
    EditAffixTemplateRename? Rename = null);

/// <summary>A guarded template rename in one writing system.</summary>
/// <param name="WritingSystem">Tag of the writing system whose name changes.</param>
/// <param name="ExpectedName">The name the template must still have there; empty when it has none.</param>
/// <param name="Name">The new, nonblank name.</param>
public sealed record EditAffixTemplateRename(string WritingSystem, string ExpectedName, string Name);

/// <summary>Parses the closed JSON intent for changing an existing template's slots, name, or both.</summary>
public static class EditAffixTemplateIntentParser
{
    private const string ConstructName = "EditAffixTemplate";

    /// <summary>Reads the target and whichever of slot sequences and rename the intent supplies.</summary>
    public static EditAffixTemplateIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "target", "expectedPrefixSlots", "prefixSlots",
            "expectedSuffixSlots", "suffixSlots", "writingSystem", "expectedName", "name");
        var hasSlots = authored.TryGetProperty("expectedPrefixSlots", out _) ||
                       authored.TryGetProperty("prefixSlots", out _) ||
                       authored.TryGetProperty("expectedSuffixSlots", out _) ||
                       authored.TryGetProperty("suffixSlots", out _);
        var hasRename = authored.TryGetProperty("writingSystem", out _) ||
                        authored.TryGetProperty("expectedName", out _) ||
                        authored.TryGetProperty("name", out _);
        if (!hasSlots && !hasRename)
            throw new ContractParseException(
                $"'{ConstructName}': give expectedPrefixSlots, prefixSlots, expectedSuffixSlots and suffixSlots, or writingSystem with expectedName and name, or both.");
        var rename = hasRename
            ? new EditAffixTemplateRename(SoundSystemIntentParsing.Text(authored, "writingSystem"),
                RequiredString(authored, "expectedName"), SoundSystemIntentParsing.Text(authored, "name"))
            : null;
        return new EditAffixTemplateIntent(SoundSystemIntentParsing.Id(authored, "target"),
            hasSlots ? SoundSystemIntentParsing.Ids(authored, "expectedPrefixSlots", ordered: true) : null,
            hasSlots ? SoundSystemIntentParsing.Ids(authored, "prefixSlots", ordered: true) : null,
            hasSlots ? SoundSystemIntentParsing.Ids(authored, "expectedSuffixSlots", ordered: true) : null,
            hasSlots ? SoundSystemIntentParsing.Ids(authored, "suffixSlots", ordered: true) : null,
            rename);
    }

    private static string RequiredString(JsonElement authored, string propertyName)
    {
        if (!authored.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String)
            throw new ContractParseException($"'{ConstructName}': '{propertyName}' is required and must be a string.");
        return value.GetString()!;
    }
}
