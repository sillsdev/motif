using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>The identity of the structure-debt report's shape.</summary>
public static class GrammarStructureDebtSchema
{
    /// <summary>The schema id every <see cref="GrammarStructureDebtResponse"/> carries.</summary>
    public const string Id = "motif.grammar-structure-debt.v1";
}

/// <summary>The summary counts of the structure-debt item report.</summary>
/// <param name="Entries">How many lexical entries the project holds.</param>
/// <param name="DistinctGlosses">How many distinct non-empty glosses the entries carry.</param>
/// <param name="EntriesPerGloss">Entries divided by distinct glosses, rounded to 3 decimal places; 0 when there are no glosses.</param>
/// <param name="SharedGlosses">How many glosses are shared by two or more distinct entries.</param>
/// <param name="OneMemberInflectionClasses">How many inflection classes have exactly one member entry (counting subclasses).</param>
/// <param name="ClasslessEntries">How many entries have no inflection class in a category with no default class and class-restricted affixes.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GrammarStructureDebtCounts(
    int Entries,
    int DistinctGlosses,
    double EntriesPerGloss,
    int SharedGlosses,
    int OneMemberInflectionClasses,
    int ClasslessEntries);

/// <summary>One lexical entry named by a structure-debt item.</summary>
/// <param name="EntryId">The entry's canonical id.</param>
/// <param name="Headword">The entry's headword.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StructureDebtEntryRef(string EntryId, string Headword);

/// <summary>One gloss shared by two or more distinct lexical entries.</summary>
/// <param name="Gloss">The shared gloss.</param>
/// <param name="EntryCount">How many distinct entries carry this gloss.</param>
/// <param name="Entries">The entries sharing this gloss, ordered by headword then canonical id.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SharedGlossItem(
    string Gloss,
    int EntryCount,
    IReadOnlyList<StructureDebtEntryRef> Entries)
{
    /// <summary>How many entries were left out of this row to stay inside the read budget; null when none was.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? EntriesNotShown { get; init; }
}

/// <summary>One inflection class that has exactly one member entry.</summary>
/// <param name="ClassId">The inflection class's canonical id.</param>
/// <param name="ClassName">The inflection class's name.</param>
/// <param name="Category">The part of speech that owns the class.</param>
/// <param name="EntryId">The single member entry's canonical id.</param>
/// <param name="Headword">The single member entry's headword.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OneMemberInflectionClassItem(
    string ClassId,
    string ClassName,
    string Category,
    string EntryId,
    string Headword);

/// <summary>One entry with no inflection class whose category has no default class and class-restricted affixes.</summary>
/// <param name="EntryId">The entry's canonical id.</param>
/// <param name="Headword">The entry's headword.</param>
/// <param name="Category">The stem's part of speech name.</param>
/// <param name="RestrictedAffixes">How many class-restricted affix allomorphs belong to the category or one above it.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ClasslessEntryItem(
    string EntryId,
    string Headword,
    string Category,
    int RestrictedAffixes);

/// <summary>
/// The itemized structure-debt report of one project: full counts plus the sorted items behind each count.
/// Reports shared glosses (entries per gloss), one-member inflection classes, and classless entries in
/// class-restricted categories, without blocking on debt.
/// </summary>
/// <param name="Schema"><see cref="GrammarStructureDebtSchema.Id"/>.</param>
/// <param name="Project">The project's name.</param>
/// <param name="Counts">The full counts across the whole project.</param>
/// <param name="SharedGlosses">One page slice of glosses shared by two or more distinct entries.</param>
/// <param name="OneMemberClasses">One page slice of inflection classes with exactly one member entry.</param>
/// <param name="ClasslessEntries">One page slice of classless entries in class-restricted categories.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GrammarStructureDebtResponse(
    [property: JsonRequired] string Schema,
    [property: JsonRequired] string Project,
    [property: JsonRequired] GrammarStructureDebtCounts Counts,
    [property: JsonRequired] IReadOnlyList<SharedGlossItem> SharedGlosses,
    [property: JsonRequired] IReadOnlyList<OneMemberInflectionClassItem> OneMemberClasses,
    [property: JsonRequired] IReadOnlyList<ClasslessEntryItem> ClasslessEntries)
{
    /// <summary>How many items the three lists hold together when paged; null when all items are shown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ItemsTotal { get; init; }

    /// <summary>The cursor that starts the next page of items; null at the end.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }

    /// <summary>The command that reads the next page with the caller's own flags; null at the end.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextStep { get; init; }

    /// <summary>The file holding every item, when <c>out</c> asked for one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OutReceipt? Out { get; init; }

    /// <summary>This page with the command for the next one, built from its cursor; unchanged at the end.</summary>
    public GrammarStructureDebtResponse WithNextStep(Func<string, string> step) =>
        NextCursor is { } next ? this with { NextStep = step(next) } : this;

    /// <summary>One page across the three item lists in report order; counts always stay whole.</summary>
    public GrammarStructureDebtResponse Window(int offset, int limit)
    {
        var total = SharedGlosses.Count + OneMemberClasses.Count + ClasslessEntries.Count;
        var (glossStart, glossTake) = ResultPaging.Slice(offset, limit, 0, SharedGlosses.Count);
        var (classStart, classTake) = ResultPaging.Slice(offset, limit, SharedGlosses.Count, OneMemberClasses.Count);
        var (entryStart, entryTake) = ResultPaging.Slice(offset, limit, SharedGlosses.Count + OneMemberClasses.Count, ClasslessEntries.Count);
        var returned = glossTake + classTake + entryTake;
        return this with
        {
            SharedGlosses = SharedGlosses.Skip(glossStart).Take(glossTake).ToArray(),
            OneMemberClasses = OneMemberClasses.Skip(classStart).Take(classTake).ToArray(),
            ClasslessEntries = ClasslessEntries.Skip(entryStart).Take(entryTake).ToArray(),
            ItemsTotal = total,
            NextCursor = ResultPaging.NextCursor(offset, returned, total),
        };
    }
}
