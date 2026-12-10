namespace SIL.Motif.Contract.Requests;

/// <summary>The references a Difference can be read against.</summary>
public static class ProposalDifferenceReferences
{
    /// <summary>FieldWorks' recorded human decisions.</summary>
    public const string Human = "human";

    /// <summary>
    /// The decisions a named non-human agent staged from cited sources through Applied Proposals, never a person's.
    /// </summary>
    public const string SourceValidated = "source-validated";
}

/// <summary>Compares a completed Trial's parses with FieldWorks' recorded human decisions for one Text.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="ProposalId">The Proposal whose Trial is compared.</param>
/// <param name="TextId">The GUID of the Text whose words and human decisions are compared.</param>
/// <param name="JobId">The completed Trial job; omitted takes the Proposal's latest completed Trial.</param>
/// <param name="Cursor">Opaque cursor from a previous response's nextCursor; omit for the first page of words. With a word it pages that word's Text places; with saved, the saved Differences. It names the Difference it came from and is refused once that Difference was made again.</param>
/// <param name="Limit">How many words to return; omitted, the page fills the 8 KB read budget and names the total. With a word, how many of its Text places.</param>
/// <param name="Word">One exact word whose full detail (its parse facts and Text places) is returned instead of the word list.</param>
/// <param name="Saved">Lists the Proposal's saved Differences, a page at a time, instead of the word list.</param>
public sealed record ProposalDifferenceProduceRequest(string ProjectPath, string ProposalId, string TextId,
    string? JobId = null, string? Cursor = null, int? Limit = null, string? Word = null, bool Saved = false)
{
    /// <summary>The rows to skip that <see cref="Cursor"/> names, or -1 when it is not a cursor this read issued. A method, so it is not a schema property.</summary>
    public int CursorOffset() =>
        SIL.Motif.Contract.Responses.ResultPaging.TryStamped(Cursor, out var offset, out var stamp) && (Cursor is null || stamp is not null) ? offset : -1;

    /// <summary>The id of the Difference <see cref="Cursor"/> came from, or null for the first page. A method, so it is not a schema property.</summary>
    public string? CursorDifference() =>
        SIL.Motif.Contract.Responses.ResultPaging.TryStamped(Cursor, out _, out var stamp) ? stamp : null;
}

/// <summary>Reads a saved Proposal Difference: its summary first, then one page of changed words.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="ProposalId">
/// The Proposal whose newest Difference is read, narrowed by <paramref name="TextId"/> and
/// <paramref name="Reference"/>; ignored when a Difference id is given.
/// </param>
/// <param name="DifferenceId">The saved Difference to read.</param>
/// <param name="CouldBeBad">Whether to list only words filed under a could-be-bad category.</param>
/// <param name="Bucket">The stable category code that listed words must belong to.</param>
/// <param name="BeforeState">The approval state a listed word had before the Proposal.</param>
/// <param name="AfterState">The approval state a listed word has after the Proposal.</param>
/// <param name="Cursor">Opaque cursor from a previous response's nextCursor; omit for the first page. With a word it pages that word's Text occurrences.</param>
/// <param name="Limit">How many matching words to return, or with a word how many of its Text occurrences.</param>
/// <param name="Limitation">The limitation code that either side of a listed word must carry, such as <c>capped</c>.</param>
/// <param name="Word">One exact word to list, whose Text occurrences are then returned a page at a time.</param>
/// <param name="TextId">Read the Proposal's Difference for this Text GUID; only with a Proposal.</param>
/// <param name="Reference">Read the Proposal's Difference against <c>human</c> or <c>source-validated</c> decisions; only with a Proposal.</param>
public sealed record ProposalDifferenceShowRequest(string ProjectPath, string? ProposalId = null,
    string? DifferenceId = null, bool CouldBeBad = false, string? Bucket = null, string? BeforeState = null,
    string? AfterState = null, string? Cursor = null, int Limit = 25, string? Limitation = null, string? Word = null,
    string? TextId = null, string? Reference = null)
{
    /// <summary>The rows to skip that <see cref="Cursor"/> names, or -1 when it is not a cursor this API issued. A method, so it is not a schema property.</summary>
    public int CursorOffset() => SIL.Motif.Contract.Responses.ResultPaging.OffsetOrInvalid(Cursor);
}
