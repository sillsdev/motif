using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands;

/// <summary>The cursor and file steps a read shares when it answers one page of rows and can write them all with <c>out</c>.</summary>
internal static class ReadPaging
{
    /// <summary>The offset <paramref name="cursor"/> names, or a refusal when this API did not issue it.</summary>
    internal static Refusal? Offset(string? cursor, out int offset) => ResultPaging.TryOffset(cursor, out offset) ? null
        : Invalid("--cursor must be the nextCursor a previous page returned.");

    private static Refusal Invalid(string message) => new(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument, message);
}
