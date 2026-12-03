using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>The counts of one Baseline grammar. A name says what is counted; none carries project data.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InventoryCounts(
    [property: JsonRequired] int PartsOfSpeech,
    [property: JsonRequired] int Templates,
    [property: JsonRequired] int PartsOfSpeechWithTemplates,
    [property: JsonRequired] int Slots,
    [property: JsonRequired] int InflectionClasses,
    [property: JsonRequired] int OneMemberInflectionClasses,
    [property: JsonRequired] int NaturalClasses,
    [property: JsonRequired] int PhonologicalRules,
    [property: JsonRequired] int AffixProcesses,
    [property: JsonRequired] int Features,
    [property: JsonRequired] int FeatureValues,
    [property: JsonRequired] int AdhocProhibitions,
    [property: JsonRequired] int AdhocProhibitionsInGuide,
    [property: JsonRequired] int Entries,
    [property: JsonRequired] int Glosses,
    [property: JsonRequired] int GlossesOnManyEntries,
    [property: JsonRequired] int MostEntriesOnOneGloss,
    [property: JsonRequired] int Environments,
    [property: JsonRequired] int ListedStemAlternates,
    [property: JsonRequired] int ListedStemAlternatesWithoutEnvironment,
    [property: JsonRequired] int EnvironmentsWithListedStemAlternates,
    [property: JsonRequired] int WholeWordEnvironments);

/// <summary>One row of a kind: what it names, its group, its count and a short note.</summary>
/// <param name="Name">The object the row counts.</param>
/// <param name="Group">The part of speech or kind the object belongs to, or null.</param>
/// <param name="Count">What the kind counts for this object: slots, stems, members, entries or alternates.</param>
/// <param name="Id">The object's portable id, or null for a row that names no object.</param>
/// <param name="Note">A short fact such as no Guide section, or null.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InventoryRow(
    [property: JsonRequired] string Name,
    string? Group,
    [property: JsonRequired] int Count,
    string? Id,
    string? Note);
