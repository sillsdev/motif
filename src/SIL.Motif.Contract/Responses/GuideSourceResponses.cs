namespace SIL.Motif.Contract.Responses;

/// <summary>The outcome of a <c>guide source add</c> call.</summary>
/// <param name="Id">The canonical id the source item will have once the Draft is applied.</param>
/// <param name="Kind">The kind.</param>
/// <param name="Title">The title.</param>
/// <param name="ListCreated">True when the Draft also creates the "Guide Sources" list.</param>
/// <param name="KindCreated">True when the Draft also creates the kind's item in the list.</param>
/// <param name="DraftName">The Draft the operation is staged in.</param>
/// <param name="OperationCount">The Draft operations staged.</param>
public sealed record GuideSourceAddResponse(string Id, string Kind, string Title, bool ListCreated, bool KindCreated, string DraftName, int OperationCount);

/// <summary>The outcome of a <c>guide source link</c> call.</summary>
/// <param name="Section">The Guide section's canonical id.</param>
/// <param name="Abbreviation">The section number, or empty.</param>
/// <param name="Source">The source's canonical id.</param>
/// <param name="Title">The source's title.</param>
/// <param name="At">The locator written on the citation line, or null.</param>
/// <param name="Result"><c>staged</c> (a Draft operation writes the citation line) or <c>unchanged</c> (the section already cites the source at that place).</param>
/// <param name="DraftName">The Draft the operation is staged in; null when unchanged.</param>
/// <param name="OperationCount">The Draft operations staged.</param>
/// <param name="OperationId">The operation that writes the section's text, replacing the Draft's earlier one; null when unchanged.</param>
public sealed record GuideSourceLinkResponse(string Section, string Abbreviation, string Source, string Title, string? At, string Result, string? DraftName, int OperationCount, string? OperationId = null);

/// <summary>The outcome of one line of a <c>guide source link --batch</c> file.</summary>
/// <param name="Row">The 1-based line in the file.</param>
/// <param name="Section">The Guide section's canonical id.</param>
/// <param name="Abbreviation">The section number, or empty.</param>
/// <param name="Source">The source's canonical id.</param>
/// <param name="Title">The source's title.</param>
/// <param name="At">The locator written on the citation line, or null.</param>
/// <param name="Result"><c>changed</c> (the line is added) or <c>unchanged</c> (the section already cites the source at that place).</param>
public sealed record GuideSourceLinkBatchRow(int Row, string Section, string Abbreviation, string Source, string Title, string? At, string Result);

/// <summary>The outcome of a <c>guide source link --batch</c> call.</summary>
/// <param name="DraftName">The Draft the operations are staged in; null when every line was unchanged.</param>
/// <param name="Rows">One result for each line.</param>
/// <param name="OperationCount">The Draft operations staged, one for each section written.</param>
public sealed record GuideSourceLinkBatchResponse(string? DraftName, IReadOnlyList<GuideSourceLinkBatchRow> Rows, int OperationCount);

/// <summary>A Guide section that cites a source.</summary>
/// <param name="Id">The section's canonical id.</param>
/// <param name="Abbreviation">The section number, or empty.</param>
/// <param name="At">The locator on its citation line, or null.</param>
public sealed record GuideSourceCitedBy(string Id, string Abbreviation, string? At);

/// <summary>One typed source read from the Baseline.</summary>
/// <param name="Id">The source's canonical id.</param>
/// <param name="Kind">The kind, or the name of its parent item when Motif does not name it.</param>
/// <param name="Title">The title.</param>
/// <param name="Citation">The citation, or null.</param>
/// <param name="Url">The URL, or null.</param>
/// <param name="Repo">The repository, or null.</param>
/// <param name="Revision">The revision, or null.</param>
/// <param name="Author">The author, or null.</param>
/// <param name="Edition">The edition, or null.</param>
/// <param name="License">The licence, or null.</param>
/// <param name="By">Who staged it; null for a source made in FieldWorks.</param>
/// <param name="Class"><c>agent</c> or <c>person</c>; null for a source made in FieldWorks.</param>
/// <param name="CitedBy">The Guide sections that cite it.</param>
/// <param name="Problem">Why its block could not be read, or null. A source made by hand in FieldWorks has no block and still counts as a source.</param>
public sealed record GuideSourceView(string Id, string Kind, string Title, string? Citation, string? Url, string? Repo, string? Revision,
    string? Author, string? Edition, string? License, string? By, string? Class, IReadOnlyList<GuideSourceCitedBy> CitedBy, string? Problem);

/// <summary>A page of typed sources.</summary>
/// <param name="HasBaseline">False when the project has no Baseline, so nothing was read.</param>
/// <param name="Items">The sources on this page, in list order.</param>
/// <param name="Total">How many sources match, across every page.</param>
/// <param name="Limit">The page size used.</param>
/// <param name="NextCursor">The cursor for the next page, or null at the end.</param>
public sealed record GuideSourceListResponse(bool HasBaseline, IReadOnlyList<GuideSourceView> Items, int Total, int Limit, string? NextCursor = null)
{
    /// <summary>Why the list is empty when the Guide was not read; null otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    /// <summary>What Send/Receive left in the project's Guide lists: each extra "Grammar Guide" or "Guide Sources" list (its guid and how to merge it in FieldWorks) and each section number two lists hold. Every list is read; none is dropped.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
