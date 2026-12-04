using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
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

    /// <summary>Reads <c>--limit</c> as a whole number, or the default when it is absent; false when it is not a number.</summary>
    internal static bool TryLimit(IReadOnlyDictionary<string, string> flags, int defaultLimit, out int limit)
    {
        limit = defaultLimit;
        return !flags.TryGetValue("limit", out var text) ||
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out limit);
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
    /// <param name="finish">Adds what the printed page carries beyond its rows, so the budget measures it too.</param>
    internal static T Page<T>(PagingWindow window, IReadOnlyDictionary<string, string> flags, Func<int, int, T> cut, Func<T, T> finish)
        where T : class =>
        flags.ContainsKey("limit")
            ? finish(cut(window.Offset, window.Limit))
            : ReadBudget.Fit(window.Limit, rows => finish(cut(window.Offset, rows)));

    /// <summary>The capped answer, and with <c>--out</c> a file holding every row beside its receipt.</summary>
    internal static CommandOutcome<T> Paged<T>(
        T whole, PagingWindow window, IReadOnlyDictionary<string, string> flags, string verb,
        Func<T, int, int, T> cut, Func<T, int> total, Func<T, Func<string, string>, T> withStep, Func<T, OutReceipt, T> withOut)
        where T : class
    {
        OutReceipt? receipt = null;
        if (flags.TryGetValue("out", out var path))
        {
            var written = WriteWhole(path, flags.ContainsKey("force"), cut(whole, 0, int.MaxValue), total(whole));
            if (written.Refusal is not null) return CommandOutcome<T>.Refused(written.Refusal);
            receipt = written.Receipt;
        }
        var limit = flags.ContainsKey("limit") ? window.Limit : (int?)null;
        var page = Page(window, flags, (offset, rows) => cut(whole, offset, rows), cutPage =>
        {
            var stepped = withStep(cutPage, next => NextCommand(verb, [], flags, next, limit));
            return receipt is null ? stepped : withOut(stepped, receipt);
        });
        return CommandOutcome<T>.Success(page);
    }

    private static (OutReceipt? Receipt, Refusal? Refusal) WriteWhole<T>(string path, bool force, T whole, int rows)
    {
        if (path is "true" or "")
            return (null, PagingInvalid("--out needs a file path."));
        try
        {
            var full = Path.GetFullPath(path);
            if (File.Exists(full) && !force) return (null, PagingInvalid($"--out '{full}' exists. Pass --force to replace it."));
            var bytes = Encoding.UTF8.GetBytes(ProjectionJson.Serialize(whole) + "\n");
            if (Path.GetDirectoryName(full) is { Length: > 0 } folder) Directory.CreateDirectory(folder);
            File.WriteAllBytes(full, bytes);
            return (new OutReceipt(full, "json", rows, "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes))), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, PagingInvalid($"--out '{path}' could not be written: {exception.Message}"));
        }

        static Refusal PagingInvalid(string message) => PagingWindow.Invalid(message);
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
            parts.Add("--" + name);
            if (value != "true") parts.Add(Quote(value));
        }
        parts.Add("--cursor");
        parts.Add(nextCursor);
        if (limit is { } rows)
        {
            parts.Add("--limit");
            parts.Add(rows.ToString(CultureInfo.InvariantCulture));
        }
        return string.Join(' ', parts);

        static string Quote(string text) =>
            text.Length > 0 && text.All(character => !char.IsWhiteSpace(character) && character != '"') ? text
                : "\"" + text.Replace("\"", "\\\"") + "\"";
    }
}
