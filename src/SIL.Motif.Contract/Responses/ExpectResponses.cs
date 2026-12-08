namespace SIL.Motif.Contract.Responses;

/// <summary>What one row of a <c>wordform expect</c> call came to.</summary>
/// <param name="Row">The one-based row: the form's place in the call, or its line in the file.</param>
/// <param name="Form">The form as it was given.</param>
/// <param name="Key">The word type key the row is about.</param>
/// <param name="Result"><c>staged</c> (a Draft operation writes it), <c>unchanged</c> (the Baseline already holds an active row with the same sections, or an earlier row of the call is the same word) or <c>refused</c>.</param>
/// <param name="Code">The refusal code of a refused row; null otherwise.</param>
/// <param name="Reason">Why, for an unchanged or refused row; null for a staged row.</param>
public sealed record ExpectRowResult(int Row, string Form, string Key, string Result, string? Code = null, string? Reason = null);

/// <summary>One evidence sub-item a stage call writes: the batch of words, under the section that owns it.</summary>
/// <param name="Item">The canonical id of the evidence sub-item the Draft creates.</param>
/// <param name="Section">The canonical id of the Guide section that owns it, the first section its rows cite.</param>
/// <param name="Words">How many words the batch holds.</param>
public sealed record ExpectBatchStaged(string Item, string Section, int Words);

/// <summary>The outcome of a <c>wordform expect</c> call (a typed stage or a file).</summary>
/// <param name="Role">Always <c>expected</c>.</param>
/// <param name="DryRun">True when nothing was staged.</param>
/// <param name="Rows">How many rows the call considered.</param>
/// <param name="Staged">How many rows a Draft operation writes, or would write on a dry run.</param>
/// <param name="Unchanged">How many rows changed nothing.</param>
/// <param name="Refused">How many rows were refused.</param>
/// <param name="Batches">The evidence sub-items staged, one per cited section and note.</param>
/// <param name="Refusals">The refused rows, each with its code and where it was.</param>
/// <param name="Results">A result for every row; empty for a file unless every row was asked for.</param>
/// <param name="DraftName">The Draft the operations are staged in; null on a dry run or when nothing was staged.</param>
/// <param name="OperationCount">The Draft operations staged.</param>
public sealed record ExpectResponse(
    string Role, bool DryRun, int Rows, int Staged, int Unchanged, int Refused, IReadOnlyList<ExpectBatchStaged> Batches,
    IReadOnlyList<ExpectRowResult> Refusals, IReadOnlyList<ExpectRowResult> Results, string? DraftName, int OperationCount);

/// <summary>A Grammar Guide section an evidence row cites.</summary>
/// <param name="Id">The section's canonical id.</param>
/// <param name="Abbreviation">The section's <c>GDR-n</c> number, or empty when it has none.</param>
public sealed record ExpectGuideRef(string Id, string Abbreviation);

/// <summary>One active evidence row, read from the Baseline's Grammar Guide.</summary>
/// <param name="Form">The word form.</param>
/// <param name="Key">The word type key.</param>
/// <param name="Role">Always <c>expected</c> for now.</param>
/// <param name="WordId">The FieldWorks wordform's canonical id, or null when the project has none.</param>
/// <param name="Readings">The Reading signature ids the row names; empty when it names the word only.</param>
/// <param name="Guides">The Guide sections the row cites.</param>
/// <param name="Note">The batch's note, or null.</param>
/// <param name="By">Who staged the row.</param>
/// <param name="Class"><c>agent</c> or <c>person</c>.</param>
/// <param name="At">When the batch was staged, UTC.</param>
/// <param name="Item">The canonical id of the evidence sub-item that holds the row.</param>
/// <param name="SupersededBy">For an older row that a newer batch replaced, the id of the winning batch's sub-item; null for a row in force.</param>
public sealed record ExpectedRowView(
    string Form, string Key, string Role, string? WordId, IReadOnlyList<string> Readings, IReadOnlyList<ExpectGuideRef> Guides,
    string? Note, string By, string Class, string At, string Item, string? SupersededBy = null);

/// <summary>A page of active evidence rows, newest batch first for a word two batches name.</summary>
/// <param name="HasBaseline">False when the project has no Baseline, so nothing was read.</param>
/// <param name="Items">The rows on this page, in word type key order.</param>
/// <param name="Total">How many rows match, across every page.</param>
/// <param name="Limit">The page size used.</param>
/// <param name="Unreadable">Evidence sub-items whose block could not be read, each as the item id and why; their rows are not listed.</param>
/// <param name="NextCursor">The cursor for the next page, or null at the end.</param>
public sealed record ExpectListResponse(
    bool HasBaseline, IReadOnlyList<ExpectedRowView> Items, int Total, int Limit, IReadOnlyList<string> Unreadable, string? NextCursor = null)
{
    /// <summary>What Send/Receive left in the project's Guide lists: each extra "Grammar Guide" or "Guide Sources" list (its guid and how to merge it in FieldWorks) and each section number two lists hold. Every list is read; none is dropped.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>One word's evidence rows.</summary>
/// <param name="Form">The form as it was asked for.</param>
/// <param name="Key">The word type key.</param>
/// <param name="Current">The active row, or null when the word has none.</param>
/// <param name="Superseded">Older rows of the same word that a later batch replaced, newest first; they stay until cleared.</param>
/// <param name="SupersededTotal">How many older rows the word has in all.</param>
/// <param name="NextCursor">The cursor of the next page of older rows, or null when this is the last.</param>
public sealed record ExpectShowResponse(
    string Form, string Key, ExpectedRowView? Current, IReadOnlyList<ExpectedRowView> Superseded, int SupersededTotal = 0, string? NextCursor = null);

/// <summary>What one form of a <c>wordform expect clear</c> call came to.</summary>
/// <param name="Form">The form as it was given.</param>
/// <param name="Key">The word type key.</param>
/// <param name="Result"><c>cleared</c> (a Draft operation removes its rows) or <c>not-found</c> (the Baseline holds no row for it).</param>
public sealed record ExpectClearResult(string Form, string Key, string Result);

/// <summary>The outcome of a <c>wordform expect clear</c> call.</summary>
/// <param name="Results">One entry per distinct word type, in the order first given.</param>
/// <param name="Cleared">How many words lose their rows.</param>
/// <param name="NotFound">How many words had none.</param>
/// <param name="DraftName">The Draft the operations are staged in; null when nothing was staged.</param>
/// <param name="OperationCount">The Draft operations staged.</param>
public sealed record ExpectClearResponse(
    IReadOnlyList<ExpectClearResult> Results, int Cleared, int NotFound, string? DraftName, int OperationCount);
