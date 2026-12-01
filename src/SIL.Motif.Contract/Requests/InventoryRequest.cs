namespace SIL.Motif.Contract.Requests;

/// <summary>
/// Counts what the current Baseline's grammar holds, read from FieldWorks' own objects. With no page it returns one summary
/// of counts that stays under 2 KB; a page lists the rows behind one count. It reads and never writes.
/// </summary>
/// <param name="ProjectPath">The known project whose current Baseline is counted.</param>
/// <param name="Page">One of templates, inflection-classes, prohibitions, glosses, alternates or whole-word-environments; omit for the summary.</param>
/// <param name="Limit">The most rows on one page. The default is 25 and the cap is 200.</param>
/// <param name="Cursor">Opaque cursor from a previous page's nextCursor; omit for the first page.</param>
public sealed record InventoryRequest(string ProjectPath, string? Page = null, int? Limit = null, string? Cursor = null)
{
    /// <summary>The rows to skip that <see cref="Cursor"/> names, or -1 when it is not a cursor this API issued. A method, so it is not a schema property.</summary>
    public int CursorOffset() => SIL.Motif.Contract.Responses.ResultPaging.OffsetOrInvalid(Cursor);
}
