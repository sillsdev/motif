using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// What the current Baseline's grammar holds. The summary is counts only and always present; a kind adds the rows behind
/// one count, so the summary stays small however large the grammar is.
/// </summary>
/// <param name="Baseline">Which Baseline was counted: the last captured one, never a Draft.</param>
/// <param name="Counts">Every count, each read from a FieldWorks object collection.</param>
/// <param name="Kinds">The kinds a caller may ask for, each with its row total.</param>
/// <param name="Listing">The rows of the kind asked for, or null for the summary.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InventoryResponse(
    [property: JsonRequired] InventoryCounts Counts,
    [property: JsonRequired] InventoryBaseline Baseline,
    [property: JsonRequired] IReadOnlyList<InventoryKindSummary> Kinds,
    InventoryListing? Listing = null);

/// <summary>The Baseline an inventory counted.</summary>
/// <param name="Digest">The Baseline's bundle digest, which names it.</param>
/// <param name="CapturedUtc">When the Baseline was captured.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InventoryBaseline(
    [property: JsonRequired] string Digest,
    [property: JsonRequired] DateTimeOffset CapturedUtc);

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

/// <summary>One kind a caller may ask for.</summary>
/// <param name="Name">The value of the request's kind.</param>
/// <param name="Rows">How many rows the kind holds.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InventoryKindSummary(
    [property: JsonRequired] string Name,
    [property: JsonRequired] int Rows);

/// <summary>One window of one kind's rows.</summary>
/// <param name="Name">The kind.</param>
/// <param name="Total">All rows of the kind.</param>
/// <param name="Returned">The rows in this window.</param>
/// <param name="NextCursor">The cursor for the next window, or null at the end.</param>
/// <param name="Rows">The rows.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InventoryListing(
    [property: JsonRequired] string Name,
    [property: JsonRequired] int Total,
    [property: JsonRequired] int Returned,
    string? NextCursor,
    [property: JsonRequired] IReadOnlyList<InventoryRow> Rows);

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
