using System.Globalization;
using System.Linq;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli;

/// <summary>The page a capped read asked for: <c>--cursor</c> and <c>--limit</c>.</summary>
/// <param name="Offset">How many rows to skip, as the cursor names it.</param>
/// <param name="Limit">The most rows to return.</param>
internal readonly record struct PagingWindow(int Offset, int Limit)
{
    /// <summary>The refusal for a window the flags did not describe, as the one registered paging refusal.</summary>
    internal static Refusal Invalid(string message) =>
        new(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument, message);
}

/// <summary>Reads the paging flags every capped read shares, with the one range <see cref="ResultPaging"/> accepts.</summary>
internal static class PagingFlags
{
    internal const string CursorMessage = "--cursor must be the nextCursor a previous page returned.";

    internal static string LimitMessage => $"--limit must be a whole number from 1 to {ResultPaging.MaxLimit}.";

    /// <summary>Reads <c>--limit</c> as a whole number, or null when it is absent so the read fills its byte budget; false when it is not a number.</summary>
    internal static bool TryOptionalLimit(IReadOnlyDictionary<string, string> flags, out int? limit) =>
        TryOptionalLimit(flags.GetValueOrDefault("limit"), out limit);

    /// <summary>Reads a raw <c>--limit</c> value as a whole number, or null when absent; false when it is not a number.</summary>
    internal static bool TryOptionalLimit(string? text, out int? limit)
    {
        limit = null;
        if (text is null) return true;
        if (!TryLimit(text, 0, out var number)) return false;
        limit = number;
        return true;
    }

    /// <summary>Reads <c>--limit</c> as a whole number, or the default when it is absent; false when it is not a number.</summary>
    internal static bool TryLimit(IReadOnlyDictionary<string, string> flags, int defaultLimit, out int limit) =>
        TryLimit(flags.GetValueOrDefault("limit"), defaultLimit, out limit);

    /// <summary>Reads a raw <c>--limit</c> value as a whole number, or the default when absent; false when it is not a number.</summary>
    internal static bool TryLimit(string? text, int defaultLimit, out int limit)
    {
        limit = defaultLimit;
        return text is null || int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out limit);
    }

    /// <summary>The window the flags name, or the refusal explaining why they do not name one.</summary>
    internal static (PagingWindow Window, Refusal? Refusal) Read(IReadOnlyDictionary<string, string> flags, int defaultLimit)
    {
        var limit = defaultLimit;
        if (flags.TryGetValue("limit", out var limitText) &&
            !int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out limit))
            return Fail(LimitMessage);
        var offset = 0;
        if (flags.TryGetValue("cursor", out var cursor) && (cursor == "true" || !ResultPaging.TryOffset(cursor, out offset)))
            return Fail(CursorMessage);
        if (!ResultPaging.IsValid(offset, limit))
            return Fail($"Use a limit from 1 to {ResultPaging.MaxLimit}.");
        return (new PagingWindow(offset, limit), null);

        static (PagingWindow, Refusal?) Fail(string message) => (default, PagingWindow.Invalid(message));
    }

    /// <summary>The page <paramref name="window"/> cuts: exactly <c>--limit</c> rows when it was given, otherwise as many as fit the default byte budget.</summary>
    internal static T Page<T>(PagingWindow window, IReadOnlyDictionary<string, string> flags, Func<int, int, T> cut, Func<T, T>? finish = null,
        bool costlyRows = false) where T : class =>
        flags.ContainsKey("limit") ? cut(window.Offset, window.Limit) : ReadBudget.Fit(window.Limit, rows => cut(window.Offset, rows), finish,
            costlyRows: costlyRows);

    /// <summary>The capped answer, and with <c>--out</c> a file holding the same page when <c>--limit</c> or <c>--cursor</c> was given and every row otherwise, beside its receipt.</summary>
    internal static CommandOutcome<T> Paged<T>(
        T whole, PagingWindow window, IReadOnlyDictionary<string, string> flags, string verb, Actor actor,
        Func<T, int, int, T> cut, Func<T, int> total, Func<T, Func<string, string>, T> withStep, Func<T, OutReceipt, T> withOut, bool costlyRows = false)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(actor);
        OutReceipt? receipt = null;
        if (flags.TryGetValue("out", out var path))
        {
            int? fileLimit = flags.ContainsKey("limit") ? window.Limit : null;
            var written = OutFileGuard.WriteJson(path, flags.ContainsKey("force"), cut(whole, window.Offset, fileLimit ?? int.MaxValue),
                ReadFile.RowsWritten(total(whole), window.Offset, fileLimit), flags.GetValueOrDefault("project"), actor);
            if (written.Refusal is not null) return CommandOutcome<T>.Refused(written.Refusal);
            receipt = written.Receipt;
        }
        var limit = flags.ContainsKey("limit") ? window.Limit : (int?)null;
        T Finish(T page)
        {
            var stepped = withStep(page, next => NextCommand(verb, [], flags, next, limit));
            return receipt is null ? stepped : withOut(stepped, receipt);
        }
        return CommandOutcome<T>.Success(Finish(Page(window, flags, (offset, rows) => cut(whole, offset, rows), Finish,
            costlyRows)));
    }

    /// <summary>The command that reads the page after this one, repeating the caller's own flags and page size.</summary>
    internal static string NextCommand(
        string verb, IReadOnlyList<string> positionals, IReadOnlyDictionary<string, string> flags, string nextCursor, int? limit)
    {
        var parts = new List<string> { "motif", verb };
        parts.AddRange(positionals.Select(Quote));
        foreach (var (name, value) in flags)
        {
            if (name is "cursor" or "limit" or "json") continue;
            AddFlag(parts, name, value);
        }
        parts.Add("--cursor");
        parts.Add(nextCursor);
        if (limit is { } rows)
        {
            parts.Add("--limit");
            parts.Add(rows.ToString(CultureInfo.InvariantCulture));
        }
        return string.Join(' ', parts);
    }

    // A repeated flag is held as one newline-joined value.
    private static void AddFlag(List<string> parts, string name, string value)
    {
        foreach (var one in value.Split('\n'))
        {
            parts.Add("--" + name);
            if (one != "true") parts.Add(Quote(one));
        }
    }

    /// <summary>The same command again, with the whole answer going to a file the caller names.</summary>
    internal static string OutCommand(string verb, IReadOnlyDictionary<string, string> flags)
    {
        var parts = new List<string> { "motif", verb };
        foreach (var (name, value) in flags)
        {
            if (name is "out" or "force" or "json" or "trend") continue;
            AddFlag(parts, name, value);
        }
        parts.Add("--out <file>");
        return string.Join(' ', parts);
    }

    private static string Quote(string text) =>
        text.Length > 0 && text.All(character => !char.IsWhiteSpace(character) && character != '"') ? text
            : "\"" + text.Replace("\"", "\\\"") + "\"";
}
