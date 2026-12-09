namespace SIL.Motif.Commands.Requests;

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="TargetKind">What the Request is about: <c>word</c>, <c>warning</c> or <c>matrix-cell</c>.</param>
/// <param name="TargetId">The word, Warning or Compare matrix cell, as the window named it.</param>
/// <param name="TargetLabel">A short label a person or an assistant can read.</param>
/// <param name="Note">What the linguist wants, in their own words; optional.</param>
public sealed record CreateRequestRequest(
    string FwDataPath, string ProductVersion, string TargetKind, string TargetId, string TargetLabel,
    string? Note = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="Status"><c>open</c> or <c>answered</c>; leave out for both.</param>
/// <param name="Cursor">Opaque cursor from a previous response's nextCursor; omit for the first page.</param>
/// <param name="Limit">The most Requests to return, from 1 to 200. Leave it out and the page fills the read budget and names the total.</param>
public sealed record ListRequestsRequest(
    string FwDataPath, string ProductVersion, string? Status = null, string? Cursor = null, int? Limit = null)
{
    /// <summary>The rows to skip that <see cref="Cursor"/> names, or -1 when it is not a cursor this API issued. A method, so it is not a schema property.</summary>
    public int CursorOffset() => SIL.Motif.Contract.Responses.ResultPaging.OffsetOrInvalid(Cursor);
}

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="RequestId">The id of the open Request to take back.</param>
public sealed record WithdrawRequestRequest(string FwDataPath, string ProductVersion, string RequestId);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The full id of a declined Proposal that answered a Request.</param>
public sealed record AskAgainRequest(string FwDataPath, string ProductVersion, string ProposalId);
