using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands;

/// <summary>The cursor and file steps a read shares when it answers one page of rows and can write them all with <c>out</c>.</summary>
internal static class ReadPaging
{
    /// <summary>The offset <paramref name="cursor"/> names, or a refusal when this API did not issue it.</summary>
    internal static Refusal? Offset(string? cursor, out int offset) => ResultPaging.TryOffset(cursor, out offset) ? null
        : Invalid("--cursor must be the nextCursor a previous page returned.");

    /// <summary>
    /// The one page a read of a whole answer returns: exactly <paramref name="limit"/> rows when it was given, otherwise as many as fit the
    /// read budget; <paramref name="outPath"/> writes the whole answer, or the page a limit or cursor names, and the page carries the receipt.
    /// </summary>
    internal static CommandOutcome<T> Page<T>(T whole, int total, int? limit, string? cursor, string? outPath, bool force, string? project, Actor actor,
        Func<T, int, int, T> window, Func<T, Func<string, string>, T> withStep, Func<T, OutReceipt, T> withOut, Func<string, string>? nextStep, Func<T, int, int, T>? replyWindow = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (Offset(cursor, out var offset) is { } invalidCursor) return CommandOutcome<T>.Refused(invalidCursor);
        if (limit is { } asked && !ResultPaging.IsValid(offset, asked))
            return CommandOutcome<T>.Refused(Invalid($"Use a limit from 1 to {ResultPaging.MaxLimit}."));
        var reply = replyWindow ?? window;
        var report = whole;
        if (outPath is not null)
        {
            var written = OutFileGuard.WriteJson(outPath, force,
                limit is null && offset == 0 ? whole : window(whole, offset, limit ?? int.MaxValue),
                ReadFile.RowsWritten(total, offset, limit), project, actor);
            if (written.Refusal is not null) return CommandOutcome<T>.Refused(written.Refusal);
            report = withOut(whole, written.Receipt!);
        }
        T Step(T page) => nextStep is { } step ? withStep(page, step) : page;
        return CommandOutcome<T>.Success(Step(limit is { } rows
            ? reply(report, offset, rows)
            : ReadBudget.Fit(ResultPaging.MaxLimit, count => reply(report, offset, count), Step)));
    }

    /// <summary>
    /// The page of an answer whose rows are all in hand: exactly <paramref name="limit"/> rows when it was given, otherwise as many as fit the
    /// read budget with the MCP envelope held back; <paramref name="window"/> makes the page of <c>rows</c> rows from <c>offset</c> and names its next cursor.
    /// </summary>
    internal static CommandOutcome<T> Fit<T>(int? limit, string? cursor, Func<int, int, T> window, Func<T, T>? cutRow = null) where T : class
    {
        if (Offset(cursor, out var offset) is { } invalidCursor) return CommandOutcome<T>.Refused(invalidCursor);
        if (limit is { } asked && !ResultPaging.IsValid(offset, asked))
            return CommandOutcome<T>.Refused(Invalid($"Use a limit from 1 to {ResultPaging.MaxLimit}."));
        return FitAt(limit, offset, window, cutRow);
    }

    /// <summary>The page <see cref="Fit{T}"/> makes from a start the caller has already found, for a read whose cursor names a row and not an offset.</summary>
    internal static CommandOutcome<T> FitAt<T>(int? limit, int start, Func<int, int, T> window, Func<T, T>? cutRow = null) where T : class
    {
        if (limit is { } asked && !ResultPaging.IsValid(start, asked))
            return CommandOutcome<T>.Refused(Invalid($"Use a limit from 1 to {ResultPaging.MaxLimit}."));
        return CommandOutcome<T>.Success(limit is { } rows
            ? window(start, rows)
            : ReadBudget.Fit(ResultPaging.MaxLimit, count => window(start, count), reserve: ReadBudget.EnvelopeReserve, cutRow: cutRow));
    }

    internal static Refusal InvalidCursor() => Invalid("--cursor must be the nextCursor a previous page returned.");

    internal static Refusal InvalidLimit() => Invalid($"Use a limit from 1 to {ResultPaging.MaxLimit}.");

    private static Refusal Invalid(string message) => new(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument, message);
}
