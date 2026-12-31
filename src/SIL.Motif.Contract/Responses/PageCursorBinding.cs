using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// Ties an offset cursor to the query that made it. A front end names its query for the length of one call: every
/// <see cref="ResultPaging.Cursor"/> made in that call carries the query, and a cursor of another query is told apart before
/// it can skip rows. A caller that names no query, as a library caller does, gets and gives plain cursors.
/// </summary>
public static class PageCursorBinding
{
    private static readonly AsyncLocal<Lazy<string>?> Current = new();

    // How an argument is paged or printed says nothing about which rows the query matches.
    private static readonly HashSet<string> Ignored = new(StringComparer.Ordinal)
        { "cursor", "limit", "out", "force", "format", "json", "pick", "autonomous" };

    /// <summary>
    /// The key of the query <paramref name="name"/> with these arguments, each value as its plain text or, for one that is
    /// not text, its JSON. A name may repeat, and repeats are a set. Paging and output arguments, a
    /// written-out default <c>detail</c>, a path written another way and text in another Unicode form leave the key alone.
    /// </summary>
    public static string KeyOf(string name, IEnumerable<KeyValuePair<string, string>> arguments,
        Func<string, string>? fullPath = null, Action? unreadable = null)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var pairs = arguments.Where(pair => !Ignored.Contains(pair.Key) && !IsDefault(pair))
            .Select(pair => (pair.Key, Value: Canonical(pair.Key, pair.Value, fullPath, unreadable)))
            .Distinct()
            .OrderBy(pair => pair.Key, StringComparer.Ordinal).ThenBy(pair => pair.Value, StringComparer.Ordinal);
        var text = new StringBuilder(name);
        foreach (var (argument, value) in pairs) text.Append('\0').Append(argument).Append('=').Append(value);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 8).ToLowerInvariant();
    }

    // Another detail value picks the paged rows, so only the default ones are dropped.
    private static bool IsDefault(KeyValuePair<string, string> argument) =>
        argument.Key == "detail" && argument.Value is "concise" or "detailed" or "summary";

    // What cannot be resolved goes in as typed and is reported, so the command does the refusing.
    private static string Canonical(string argument, string value, Func<string, string>? fullPath, Action? unreadable)
    {
        try
        {
            if (argument == "project" && value.Length > 0 && fullPath is not null) value = fullPath(value);
            else if (value.StartsWith("file:", StringComparison.Ordinal) && value.Length > 5 && fullPath is not null)
                value = "file:" + fullPath(value[5..]);
            else if (argument == "where" && value.StartsWith('['))
                value = "[" + string.Join(',', JsonNode.Parse(value)!.AsArray().Select(item => item?.ToJsonString() ?? "null")
                    .Order(StringComparer.Ordinal)) + "]";
            return value.Normalize(NormalizationForm.FormC);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException
            or UnauthorizedAccessException or SecurityException or JsonException or InvalidOperationException)
        {
            unreadable?.Invoke();
            return value;
        }
    }

    /// <summary>
    /// Binds the cursors made until the result is disposed to the query <paramref name="key"/> names; it is worked out at
    /// most once, and only when a cursor is made or checked, so a command without paging never pays for it.
    /// </summary>
    public static IDisposable Begin(Func<string> key)
    {
        var previous = Current.Value;
        Current.Value = new Lazy<string>(key);
        return new Scope(previous);
    }

    /// <summary>Binds the cursors made until the result is disposed to the query <paramref name="key"/>.</summary>
    public static IDisposable Begin(string key) => Begin(() => key);

    /// <summary>
    /// As <see cref="Begin(string)"/>, but the cursors stay followable by the query already bound too: for an answer that
    /// can be paged by repeating the call or by naming what it stored.
    /// </summary>
    public static IDisposable Also(string key)
    {
        var previous = Current.Value;
        Current.Value = new Lazy<string>(() =>
            previous is null || previous.Value == key ? key : previous.Value + "#" + key);
        return new Scope(previous);
    }

    /// <summary>
    /// Whether <paramref name="cursor"/> may be followed by the query <paramref name="key"/>. Only an offset cursor past the
    /// first row can skip rows, so any other text matches every query.
    /// </summary>
    public static bool Matches(string? cursor, Func<string> key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (string.IsNullOrEmpty(cursor) || !ResultPaging.TryOffset(cursor, out var offset) || offset == 0) return true;
        var padded = cursor.Replace('-', '+').Replace('_', '/');
        var text = Encoding.UTF8.GetString(Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=')));
        var stamp = text.IndexOf('@', StringComparison.Ordinal);
        return (stamp < 0 ? text : text[..stamp]).Split('#').Skip(1).Contains(key(), StringComparer.Ordinal);
    }

    /// <inheritdoc cref="Matches(string?, Func{string})"/>
    public static bool Matches(string? cursor, string key) => Matches(cursor, () => key);

    internal static string Suffix(int offset) => offset > 0 && Current.Value is { } key ? "#" + key.Value : string.Empty;

    private sealed class Scope(Lazy<string>? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
