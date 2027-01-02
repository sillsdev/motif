namespace SIL.Motif.Contract.Requests;

/// <summary>
/// Plans an edited record file against the project and lowers it to operations. Without a Draft name it is a dry run
/// that writes nothing; with one it stages the operations in a new Draft. It never applies.
/// </summary>
/// <param name="ProjectPath">The FieldWorks project the file was exported from.</param>
/// <param name="FilePath">The record file to import; null when <paramref name="DirPath"/> names a folder instead.</param>
/// <param name="DraftName">The new Draft to stage the operations in, or <see langword="null"/> for a dry run.</param>
/// <param name="Cursor">Opaque cursor from a previous response's nextCursor; giving a cursor or a limit asks for a page of changes, operations and refusals instead of the counts-only summary. For a folder it also lists the file rows.</param>
/// <param name="Strict">Refuse to stage when any change is refused, instead of staging the changes that are not. For a folder, any refused file or change.</param>
/// <param name="DirPath">A folder whose <c>*.fw.md</c> files, searched recursively, are imported as one Proposal; exclusive with <paramref name="FilePath"/>.</param>
/// <param name="Rows">For a folder, list the file rows, a page at a time, instead of only the summary.</param>
/// <param name="RefusedOnly">For a folder, list only the refused rows.</param>
/// <param name="ReportPath">For a folder, a JSONL file to write every row to; the command line only.</param>
/// <param name="Source">Where a folder's records came from, kept with the Proposal.</param>
/// <param name="Revision">The revision of <paramref name="Source"/>, kept with the Proposal.</param>
/// <param name="Licence">The licence of <paramref name="Source"/>, kept with the Proposal.</param>
/// <param name="Autonomous">True when an agent, not a person, is importing; it may not stage an approval.</param>
/// <param name="Limit">How many of each list, or for a folder how many file rows, a page holds at most. The default is <see cref="RecordImportPaging.PageSize"/>, the most is 200, and a page holds fewer when it would pass <see cref="RecordImportPaging.PageBytes"/>.</param>
/// <param name="Append">When true with <paramref name="DraftName"/>, add the staged operations to that existing open Draft instead of creating a new one.</param>
public sealed record RecordImportRequest(string ProjectPath, string? FilePath, string? DraftName = null, string? Cursor = null,
    bool Strict = false, string? DirPath = null, bool? Rows = null, bool? RefusedOnly = null, string? ReportPath = null,
    string? Source = null, string? Revision = null, string? Licence = null, int? Limit = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Always)] bool Autonomous = false,
    bool Append = false)
{
    /// <summary>The rows to skip that <see cref="Cursor"/> names, or -1 when it is not a cursor this API issued. A method, so it is not a schema property.</summary>
    public int CursorOffset() => SIL.Motif.Contract.Responses.ResultPaging.OffsetOrInvalid(Cursor);
}

/// <summary>
/// How a record import response is split. The first response is a counts-only summary within <see cref="SummaryBytes"/>; a request
/// that gives a cursor or a limit gets a page of whole changes, operations and refusals, or of file rows for a folder, kept within
/// <see cref="PageBytes"/> by returning fewer entries, never shorter values (a page holds at least one entry).
/// </summary>
public static class RecordImportPaging
{
    /// <summary>The changes, and separately the operations and the refusals, or for a folder the file rows, on one page when the caller gives no limit.</summary>
    public const int PageSize = 25;

    /// <summary>The longest text kept in the name of a summary count, before the summary is fitted to <see cref="SummaryBytes"/>.</summary>
    public const int TextLength = 90;

    /// <summary>The size the counts-only summary must stay within.</summary>
    public const int SummaryBytes = 2048;

    /// <summary>The size a page of changes or file rows must stay within; a page holds fewer entries rather than shorten a value.</summary>
    public const int PageBytes = 32 * 1024;

    /// <summary>The renumbered entries, and separately the back-referenced entries, a folder summary lists.</summary>
    public const int SummaryReviewRows = 3;

    /// <summary>The incomplete new records, and the missing fields of each, an answer names.</summary>
    public const int SummaryIncompleteRows = 3;

    /// <summary>The most files one folder import takes.</summary>
    public const int MaxFiles = 10_000;

    /// <summary>The longest <c>--source</c>, <c>--revision</c> or <c>--licence</c> text.</summary>
    public const int MaxOptionLength = 200;

    /// <summary>The most operations one folder import takes.</summary>
    public const int MaxOperations = 250_000;
}
