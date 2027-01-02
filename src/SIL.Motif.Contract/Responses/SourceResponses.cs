using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Query.Subjects;

namespace SIL.Motif.Contract.Responses;

/// <summary>The wire version of the Source responses, raised when their shape changes.</summary>
public static class SourceWire
{
    public const int SchemaVersion = 1;
}

/// <summary>The chapters of one book in a Source's Context.</summary>
/// <param name="Book">The three-letter book id.</param>
/// <param name="Chapters"><c>all</c> or the chapter text, such as <c>13-15</c>.</param>
public sealed record SourceContextRange(string Book, string Chapters);

/// <summary>One Source as the list shows it. Wire values are strings, so this record carries no Scripture types.</summary>
/// <param name="Id">The Source id.</param>
/// <param name="Name">The display name.</param>
/// <param name="Kind"><c>paratext</c>, <c>corpus</c>, <c>word-list</c> or <c>non-word</c>.</param>
/// <param name="Status"><c>Active</c> or <c>Removed</c>.</param>
/// <param name="Versification">The versification name as stored; empty when the item has none.</param>
/// <param name="Context">The Context text as stored.</param>
/// <param name="ContextRanges">The parsed Context; empty when <paramref name="Error"/> is set.</param>
/// <param name="Folder">The folder of the Source on this machine, or null when none is recorded.</param>
/// <param name="Error">Why the item cannot be used, or null.</param>
/// <param name="Place">Where the asked chapter sits (<c>InContext</c>, <c>Current</c>, <c>Later</c>); null when no chapter was asked or it cannot be told.</param>
/// <param name="Path">The folder or file of a Source that is not Paratext; empty otherwise.</param>
/// <param name="Origin">Where its material came from; empty when not recorded.</param>
/// <param name="Licence">Its licence; empty when not recorded.</param>
/// <param name="Filter">Its filter, a query expression; empty for none.</param>
/// <param name="ItemId">The canonical id of the underlying list item when <paramref name="Id"/> is empty, so a damaged Source can still be addressed and repaired.</param>
public sealed record SourceSummary(
    string Id, string Name, string Kind, string Status, string Versification, string Context,
    IReadOnlyList<SourceContextRange> ContextRanges, string? Folder, string? Error, string? Place = null,
    string Path = "", string Origin = "", string Licence = "", string Filter = "",
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ItemId = null)
{
    /// <summary>This Source with its Context ranges and the long text fields cut by <paramref name="cut"/>.</summary>
    public SourceSummary Cut(RowCut cut) => this with
    {
        Name = cut.Text(Name, "name")!,
        ContextRanges = cut.List(ContextRanges, "contextRanges")!,
        Context = cut.Text(Context, "context")!,
        Folder = cut.Text(Folder, "folder"),
        Error = cut.Text(Error, "error"),
        Path = cut.Text(Path, "path")!,
        Origin = cut.Text(Origin, "origin")!,
        Licence = cut.Text(Licence, "licence")!,
        Filter = cut.Text(Filter, "filter")!,
    };
}

/// <summary>The Sources of the current Baseline.</summary>
public sealed record SourceListResponse(IReadOnlyList<SourceSummary> Sources)
{
    /// <summary>Why the list is empty when no Baseline was read; null when the Baseline was read, even if it holds none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    public int SchemaVersion { get; init; } = SourceWire.SchemaVersion;
    public BaselineToken? Baseline { get; init; }
    /// <summary>Whether the live file has been saved since this Baseline.</summary>
    public bool IsStale { get; init; }
    /// <summary>One warning for each extra "Motif Sources" list Send/Receive left (its name, guid and how to merge it in FieldWorks). Every list is read; none is dropped.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>How many Sources the Baseline holds, so a page that stops at the budget says how many it leaves.</summary>
    public int Total { get; init; }

    /// <summary>The cursor for the next page, or null at the end.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }

    /// <summary>The corpus of the one Source a list of one was asked for, its Documents paged by <see cref="NextCursor"/>; null for any other list.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CorpusDetailProjection? Corpus { get; init; }

    /// <summary>With a row over the read budget, how many items or characters of each of its fields were left out to fit it, by field name; null when none were.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, int>? NotShown { get; init; }

    /// <summary>With <see cref="NotShown"/>, the read that returns the row whole; null otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NextStep { get; init; }

    /// <summary>The one Source of a one-row page with its own lists and text cut by <paramref name="cut"/>; <paramref name="nextStep"/> names the read that shows it whole.</summary>
    public SourceListResponse Cut(RowCut cut, string nextStep)
    {
        var rows = Sources.Select((row, index) => index == 0 ? row.Cut(cut) : row).ToArray();
        return this with { Sources = rows, NotShown = cut.Left, NextStep = cut.Left is null ? null : nextStep };
    }

    /// <summary>The page of <paramref name="rows"/> Sources from <paramref name="offset"/>.</summary>
    public SourceListResponse Window(int offset, int rows)
    {
        var page = Sources.Skip(offset).Take(rows).ToArray();
        return this with { Sources = page, Total = Sources.Count, NextCursor = ResultPaging.NextCursor(offset, page.Length, Sources.Count) };
    }
}

/// <summary>One Source with its chapter count.</summary>
/// <param name="Source">The Source.</param>
/// <param name="ChapterCount">How many chapters its Context selects; 0 when the Context is unusable.</param>
public sealed record SourceShowResponse(SourceSummary Source, int ChapterCount)
{
    /// <summary>For a corpus Source: its provenance, licence capabilities and Documents from the corpus sidecar; null when it has none yet.</summary>
    public CorpusDetailProjection? Corpus { get; init; }

    public int SchemaVersion { get; init; } = SourceWire.SchemaVersion;
    public BaselineToken? Baseline { get; init; }
    public bool IsStale { get; init; }

    /// <summary>How many Documents the corpus holds, so a page that stops at the budget says how many it leaves; 0 for a Source with no corpus.</summary>
    public int Total { get; init; }

    /// <summary>The cursor for the next page of Documents, or null at the end.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }

    /// <summary>With a row over the read budget, how many items or characters of each of its fields were left out to fit it, by field name; null when none were.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, int>? NotShown { get; init; }

    /// <summary>With <see cref="NotShown"/>, the read that returns the row whole; null otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NextStep { get; init; }

    /// <summary>The page of one Document with the Source's own lists and the Document's text cut by <paramref name="cut"/>; <paramref name="nextStep"/> names the read that shows it whole.</summary>
    public SourceShowResponse Cut(RowCut cut, string nextStep) => this with
    {
        Source = Source.Cut(cut),
        Corpus = Corpus is null ? null : Corpus with
        {
            DerivationStatement = cut.Text(Corpus.DerivationStatement, "derivationStatement")!,
            Documents = [.. Corpus.Documents.Select(document => document with
            {
                Title = cut.Text(document.Title, "documentTitle")!, Licence = cut.Text(document.Licence, "documentLicence"),
            })],
        },
        NotShown = cut.Left,
        NextStep = cut.Left is null ? null : nextStep,
    };

    /// <summary>The page of <paramref name="rows"/> corpus Documents from <paramref name="offset"/>; the Source and the corpus facts stay whole.</summary>
    public SourceShowResponse Window(int offset, int rows)
    {
        if (Corpus is null) return this;
        var page = Corpus.Documents.Skip(offset).Take(rows).ToArray();
        return this with
        {
            Corpus = Corpus with { Documents = page }, Total = Corpus.Documents.Count,
            NextCursor = ResultPaging.NextCursor(offset, page.Length, Corpus.Documents.Count),
        };
    }
}

/// <summary>Where the chapter sits in one Source.</summary>
/// <param name="Source">The Source id.</param>
/// <param name="Place"><c>InContext</c>, <c>Current</c> or <c>Later</c>; null when it cannot be told.</param>
/// <param name="Error">Why it cannot be told, or null.</param>
public sealed record SourcePlace(string Source, string? Place, string? Error);

/// <summary>Where a chapter sits in each asked Source.</summary>
/// <param name="Ref">The chapter, normalized to <c>MAT 5</c>.</param>
/// <param name="Places">One row per Source.</param>
public sealed record SourceWhereResponse(string Ref, IReadOnlyList<SourcePlace> Places)
{
    public int SchemaVersion { get; init; } = SourceWire.SchemaVersion;
    public BaselineToken? Baseline { get; init; }
    public bool IsStale { get; init; }

    /// <summary>How many Sources were placed, so a page that stops at the budget says how many it leaves.</summary>
    public int Total { get; init; }

    /// <summary>The cursor for the next page, or null at the end.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }

    /// <summary>The page of <paramref name="rows"/> places from <paramref name="offset"/>.</summary>
    public SourceWhereResponse Window(int offset, int rows)
    {
        var page = Places.Skip(offset).Take(rows).ToArray();
        return this with { Places = page, Total = Places.Count, NextCursor = ResultPaging.NextCursor(offset, page.Length, Places.Count) };
    }
}

/// <summary>A Source's Current chapter.</summary>
/// <param name="Source">The Source id.</param>
/// <param name="Chapter">The chapter, such as <c>MAT 5</c>.</param>
/// <param name="Place">Where it sits against the Context (<c>InContext</c> or <c>Current</c>); null when the Source or its text is unavailable.</param>
public sealed record CurrentChapter(string Source, string Chapter, string? Place);

/// <summary>The Current chapters recorded on this machine; empty is fine.</summary>
public sealed record CurrentGetResponse(IReadOnlyList<CurrentChapter> Current)
{
    public int SchemaVersion { get; init; } = SourceWire.SchemaVersion;
    public BaselineToken? Baseline { get; init; }
    public bool IsStale { get; init; }
}

/// <summary>What a local Source setting now holds. Nothing here reaches the project or a Draft.</summary>
/// <param name="Source">The Source id as the list spells it.</param>
/// <param name="Folder">The folder now recorded, or null when none.</param>
/// <param name="Chapter">The Current chapter now recorded (<c>MAT 5</c>), or null when none; unused by the folder commands.</param>
public sealed record SourceLocalResponse(string Source, string? Folder, string? Chapter)
{
    public int SchemaVersion { get; init; } = SourceWire.SchemaVersion;
}
