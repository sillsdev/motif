using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// What the current Baseline's grammar holds. The summary is counts only and always present; a page adds the rows behind
/// one count, so the summary stays small however large the grammar is.
/// </summary>
/// <param name="Counts">Every count, each read from a FieldWorks object collection.</param>
/// <param name="Pages">The pages a caller may ask for, each with its row total.</param>
/// <param name="Page">The rows of the page asked for, or null for the summary.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InventoryResponse(
    [property: JsonRequired] InventoryCounts Counts,
    [property: JsonRequired] IReadOnlyList<InventoryPageSummary> Pages,
    InventoryPage? Page = null);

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

/// <summary>One page a caller may ask for.</summary>
/// <param name="Name">The value of the request's page.</param>
/// <param name="Rows">How many rows the page holds.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InventoryPageSummary(
    [property: JsonRequired] string Name,
    [property: JsonRequired] int Rows);

/// <summary>One window of one page's rows.</summary>
/// <param name="Name">The page.</param>
/// <param name="Total">All rows of the page.</param>
/// <param name="Returned">The rows in this window.</param>
/// <param name="NextCursor">The cursor for the next window, or null at the end.</param>
/// <param name="Rows">The rows.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InventoryPage(
    [property: JsonRequired] string Name,
    [property: JsonRequired] int Total,
    [property: JsonRequired] int Returned,
    string? NextCursor,
    [property: JsonRequired] IReadOnlyList<InventoryRow> Rows);

/// <summary>One row of a page: what it names, its group, its count and a short note.</summary>
/// <param name="Name">The object the row counts.</param>
/// <param name="Group">The part of speech or kind the object belongs to, or null.</param>
/// <param name="Count">What the page counts for this object: slots, stems, members, entries or alternates.</param>
/// <param name="Id">The object's portable id, or null for a row that names no object.</param>
/// <param name="Note">A short fact such as no Guide section, or null.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InventoryRow(
    [property: JsonRequired] string Name,
    string? Group,
    [property: JsonRequired] int Count,
    string? Id,
    string? Note);
