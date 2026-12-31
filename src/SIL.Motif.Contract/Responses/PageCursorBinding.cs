using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// Ties an offset cursor to the query that made it. A front end names its query for the length of one call: every
/// <see cref="ResultPaging.Cursor"/> made in that call carries the query, and a cursor of another query is told apart before
/// it can skip rows. A caller that names no query, as a library caller does, gets and gives plain cursors.
/// </summary>
public static class PageCursorBinding
{
    private static readonly AsyncLocal<string?> Current = new();

    // How an argument is paged or printed says nothing about which rows the query matches.
    private static readonly HashSet<string> Ignored = new(StringComparer.Ordinal)
        { "cursor", "limit", "out", "force", "json", "pick", "autonomous" };

    /// <summary>The key of the query <paramref name="name"/> with these arguments; paging and output arguments do not change it.</summary>
    public static string KeyOf(string name, IEnumerable<KeyValuePair<string, string>> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var text = new StringBuilder(name);
        foreach (var (argument, value) in arguments.Where(pair => !Ignored.Contains(pair.Key) && !PrintsOnly(pair)).OrderBy(pair => pair.Key, StringComparer.Ordinal))
            text.Append('\0').Append(argument).Append('=').Append(value);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 8).ToLowerInvariant();
    }

    // Another tool's detail argument picks which rows are paged, so only these two values are left out.
    private static bool PrintsOnly(KeyValuePair<string, string> argument) =>
        argument.Key == "detail" && argument.Value.Trim('"') is "concise" or "detailed";

    /// <summary>Binds the cursors made until the result is disposed to the query <paramref name="key"/>.</summary>
    public static IDisposable Begin(string key)
    {
        var previous = Current.Value;
        Current.Value = key;
        return new Scope(previous);
    }

    /// <summary>
    /// Whether <paramref name="cursor"/> may be followed by the query <paramref name="key"/>. Only an offset cursor past the
    /// first row can skip rows, so any other text matches every query.
    /// </summary>
    public static bool Matches(string? cursor, string key)
    {
        if (string.IsNullOrEmpty(cursor) || !ResultPaging.TryOffset(cursor, out var offset) || offset == 0) return true;
        var padded = cursor.Replace('-', '+').Replace('_', '/');
        var text = Encoding.UTF8.GetString(Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=')));
        var stamp = text.IndexOf('@', StringComparison.Ordinal);
        return (stamp < 0 ? text : text[..stamp]).EndsWith("#" + key, StringComparison.Ordinal);
    }

    internal static string Suffix(int offset) => offset > 0 && Current.Value is { } key ? "#" + key : string.Empty;

    private sealed class Scope(string? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
