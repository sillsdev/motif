using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;

namespace SIL.Motif.Runner.Composers;

/// <summary>Changes the segment members of one existing natural class, renames it or changes its abbreviation, or both.</summary>
/// <param name="Target">The existing natural class identity.</param>
/// <param name="ExpectedMembers">The exact segment identities the class currently contains; null when members are not edited.</param>
/// <param name="Members">The distinct existing segment identities the class should contain; null when members are not edited.</param>
/// <param name="Rename">Guarded name and/or abbreviation changes in one writing system; null when neither is edited.</param>
public sealed record EditNaturalClassIntent(CanonicalId Target,
    IReadOnlyList<CanonicalId>? ExpectedMembers = null, IReadOnlyList<CanonicalId>? Members = null,
    NaturalClassRename? Rename = null);

/// <summary>Parses the closed intent for an existing segment-class edit.</summary>
public static class EditNaturalClassIntentParser
{
    private const string ConstructName = "EditNaturalClass";

    /// <summary>Parses a natural-class edit request with optional member lists and/or rename fields.</summary>
    /// <param name="authored">The JSON object authored by the caller.</param>
    /// <exception cref="ContractParseException">The object contains unsupported fields or malformed identities.</exception>
    public static EditNaturalClassIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "target", "expectedMembers", "members",
            "writingSystem", "expectedName", "name", "expectedAbbreviation", "abbreviation");
        var hasExpected = authored.TryGetProperty("expectedMembers", out _);
        var hasMembers = authored.TryGetProperty("members", out _);
        if (hasExpected != hasMembers)
            throw new ContractParseException(
                $"'{ConstructName}': 'expectedMembers' and 'members' must be supplied together.");
        var rename = NaturalClassRenameAuthoring.Parse(authored, ConstructName);
        if (!hasMembers && rename is null)
            throw new ContractParseException(
                $"'{ConstructName}': give expectedMembers with members, or writingSystem with expectedName/name and/or expectedAbbreviation/abbreviation, or both.");
        return new(SoundSystemIntentParsing.Id(authored, "target"),
            hasExpected ? Ids(authored, "expectedMembers") : null,
            hasMembers ? Ids(authored, "members") : null,
            rename);
    }

    private static CanonicalId[] Ids(JsonElement authored, string name)
    {
        var values = SoundSystemIntentParsing.Array(authored, name).Select(element =>
            element.ValueKind == JsonValueKind.String && CanonicalId.TryParse(element.GetString(), out var id)
                ? id
                : throw new ContractParseException($"'{name}' must contain canonical id strings.")).ToArray();
        if (values.Distinct().Count() != values.Length)
            throw new ContractParseException($"'{name}' must not contain duplicate ids.");
        return values;
    }
}
