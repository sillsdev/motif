using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.Motif.Contract.Parsing;

namespace SIL.Motif.Contract.Model;

/// <summary>
/// The Grammar Guide sections a change rests on, kept as the FieldWorks GUIDs of the sections, and who staged the change.
/// </summary>
/// <remarks>
/// It is one entry of the operation's <c>provenance</c> array:
/// <c>{"type":"guideRefs","by":"agent","sections":["3f2c0d6e-..."]}</c>. Like a citation it is review metadata outside the
/// intent digest, and an operation carries at most one. An agent's operation always carries the entry; a person's carries it only
/// when the person cited a section, so a person's operation without one is uncited.
/// </remarks>
/// <param name="By">Who staged the operation, <see cref="Agent"/> or <see cref="Person"/>.</param>
/// <param name="Sections">The FieldWorks GUIDs of the cited Guide sections, in the order given; empty when none were cited.</param>
public sealed record OperationGuideRefs(string By, IReadOnlyList<Guid> Sections)
{
    /// <summary>The <c>type</c> value that marks a <c>provenance</c> entry as guide references.</summary>
    public const string ProvenanceType = "guideRefs";

    /// <summary>The <see cref="By"/> value of an operation an agent staged.</summary>
    public const string Agent = "agent";

    /// <summary>The <see cref="By"/> value of an operation a person staged.</summary>
    public const string Person = "person";

    /// <summary>The <c>provenance</c> entry that records these references.</summary>
    public JsonElement ToProvenanceEntry() => JsonSerializer.SerializeToElement(new Dictionary<string, object>
    {
        ["type"] = ProvenanceType,
        ["by"] = By,
        ["sections"] = Sections.Select(section => section.ToString("D")).ToArray(),
    });

    /// <summary>The operation's references, or <c>null</c> when no <c>provenance</c> entry holds them.</summary>
    /// <exception cref="ContractParseException">An entry is malformed, or there is more than one.</exception>
    public static OperationGuideRefs? FromProvenance(IEnumerable<JsonElement> provenance)
    {
        OperationGuideRefs? found = null;
        foreach (var entry in provenance)
        {
            if (!IsEntry(entry)) continue;
            if (found is not null)
                throw new ContractParseException("An operation carries at most one 'guideRefs' entry in 'provenance'.");
            found = Parse(entry);
        }
        return found;
    }

    /// <summary>
    /// Returns <paramref name="provenance"/> with its references replaced by <paramref name="refs"/>, or removed when that is
    /// <c>null</c>, keeping every other entry in place.
    /// </summary>
    public static IReadOnlyList<JsonElement> Replace(IEnumerable<JsonElement> provenance, OperationGuideRefs? refs)
    {
        var result = provenance.Where(entry => !IsEntry(entry)).ToList();
        if (refs is not null) result.Add(refs.ToProvenanceEntry());
        return result;
    }

    private static bool IsEntry(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("type", out var type) &&
        type.ValueKind == JsonValueKind.String && type.GetString() == ProvenanceType;

    private static OperationGuideRefs Parse(JsonElement entry)
    {
        var by = entry.TryGetProperty("by", out var byValue) && byValue.ValueKind == JsonValueKind.String ? byValue.GetString() : null;
        if (by is not (Agent or Person))
            throw new ContractParseException($"A 'guideRefs' entry has 'by' of '{Agent}' or '{Person}'.");
        if (!entry.TryGetProperty("sections", out var sections) || sections.ValueKind != JsonValueKind.Array)
            throw new ContractParseException("A 'guideRefs' entry has 'sections', an array of Guide section GUIDs.");
        var parsed = new List<Guid>();
        foreach (var section in sections.EnumerateArray())
        {
            if (section.ValueKind != JsonValueKind.String || !Guid.TryParse(section.GetString(), out var guid))
                throw new ContractParseException("A 'guideRefs' section is a GUID string.");
            parsed.Add(guid);
        }
        return new OperationGuideRefs(by, parsed);
    }
}
