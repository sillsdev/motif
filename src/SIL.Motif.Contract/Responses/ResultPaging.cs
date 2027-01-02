using System;
using System.Collections.Generic;
using System.Linq;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// The offset and limit rules every capped read shares: a window over a full list, the offset of the next window,
/// and the one rule for a window past the end, which is an empty page that still names the total.
/// </summary>
public static class ResultPaging
{
    /// <summary>The page size a capped read returns when the caller gives none.</summary>
    public const int DefaultLimit = 25;

    /// <summary>The page size for rows that run to several lines each, such as operations and grammar findings.</summary>
    public const int HeavyRowLimit = 10;

    /// <summary>The most rows one page may ask for.</summary>
    public const int MaxLimit = 200;

    /// <summary>Whether <paramref name="offset"/> and <paramref name="limit"/> name a page; the one range every capped read accepts.</summary>
    public static bool IsValid(int offset, int limit) => offset >= 0 && limit is >= 1 and <= MaxLimit;

    /// <summary>The cursor that starts the page after one of <paramref name="returned"/> rows, or null at the end.</summary>
    public static string? NextCursor(int offset, int returned, int total) =>
        offset + returned < total ? Cursor(offset + returned) : null;

    /// <summary>An opaque cursor for the page that starts <paramref name="offset"/> rows in.</summary>
    public static string Cursor(int offset) =>
        Encode("p" + offset.ToString(System.Globalization.CultureInfo.InvariantCulture) + PageCursorBinding.Suffix(offset));

    private static string Encode(string text) =>
        System.Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>An opaque cursor for a page that starts <paramref name="offset"/> rows in of the read named by <paramref name="stamp"/>, so a read that changed since is told from the one the cursor came from.</summary>
    public static string StampedCursor(int offset, string stamp) =>
        Encode("p" + offset.ToString(System.Globalization.CultureInfo.InvariantCulture) + PageCursorBinding.Suffix(offset) + "@" + stamp);

    /// <summary>The cursor of the page after one of <paramref name="returned"/> rows of a stamped read, or null at the end.</summary>
    public static string? NextStampedCursor(int offset, int returned, int total, string stamp) =>
        offset + returned < total ? StampedCursor(offset + returned, stamp) : null;

    /// <summary>The offset and stamp of a cursor from <see cref="StampedCursor"/>; a missing cursor is the first page with no stamp, a malformed or unstamped one is not valid.</summary>
    public static bool TryStamped(string? cursor, out int offset, out string? stamp)
    {
        offset = 0;
        stamp = null;
        if (string.IsNullOrEmpty(cursor)) return true;
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
            var text = System.Text.Encoding.UTF8.GetString(System.Convert.FromBase64String(padded));
            var at = text.IndexOf('@', System.StringComparison.Ordinal);
            if (text.Length < 4 || text[0] != 'p' || at < 2 || at == text.Length - 1) return false;
            stamp = text[(at + 1)..];
            return TryNumber(text[1..at], out offset);
        }
        catch (System.FormatException)
        {
            return false;
        }
    }

    /// <summary>The stamp of a cursor from <see cref="StampedCursor"/>, or null when it has none.</summary>
    public static string? StampOf(string? cursor) => TryStamped(cursor, out _, out var stamp) ? stamp : null;

    /// <summary>The offset a cursor from <see cref="Cursor"/> or <see cref="StampedCursor"/> names; a missing cursor is the first page, a malformed one is not valid.</summary>
    public static bool TryOffset(string? cursor, out int offset)
    {
        offset = 0;
        if (string.IsNullOrEmpty(cursor)) return true;
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
            var text = System.Text.Encoding.UTF8.GetString(System.Convert.FromBase64String(padded));
            var stamp = text.IndexOf('@', System.StringComparison.Ordinal);
            return text.Length > 1 && text[0] == 'p' && TryNumber(text[1..(stamp < 0 ? text.Length : stamp)], out offset);
        }
        catch (System.FormatException)
        {
            return false;
        }
    }

    private static bool TryNumber(string bound, out int offset)
    {
        var query = bound.IndexOf('#', System.StringComparison.Ordinal);
        return int.TryParse(query < 0 ? bound : bound[..query], System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out offset);
    }

    /// <summary>The offset <paramref name="cursor"/> names, or -1 when it is not a cursor this API issued.</summary>
    public static int OffsetOrInvalid(string? cursor) => TryOffset(cursor, out var offset) ? offset : -1;

    /// <summary>
    /// Where a page of <paramref name="limit"/> rows starting at <paramref name="offset"/> falls in one of several lists read as one run of rows:
    /// the list holds <paramref name="count"/> rows and follows <paramref name="before"/> rows of the lists before it.
    /// </summary>
    public static (int Start, int Take) Slice(int offset, int limit, int before, int count)
    {
        var start = Math.Max(offset, before) - before;
        var end = Math.Min((long)offset + limit, (long)before + count) - before;
        return (Math.Min(start, count), (int)Math.Max(0, end - start));
    }

    /// <summary>The rows from <paramref name="offset"/> on, at most <paramref name="limit"/> of them.</summary>
    public static IReadOnlyList<T> Window<T>(IReadOnlyList<T> all, int offset, int limit) =>
        all is IDeferredRows<T> deferred ? deferred.Slice(offset, limit) : all.Skip(offset).Take(limit).ToArray();
}

/// <summary>Rows that are built only when taken, so a page costs what its own rows do.</summary>
public interface IDeferredRows<out T> : IReadOnlyList<T>
{
    /// <summary>The rows from <paramref name="offset"/>, at most <paramref name="limit"/>, building no other.</summary>
    IReadOnlyList<T> Slice(int offset, int limit);

    /// <summary>The rows from <paramref name="offset"/>, at most <paramref name="limit"/>, reporting the next slot offset and total slots.</summary>
    IReadOnlyList<T> Slice(int offset, int limit, out int nextOffset, out int total)
    {
        var items = Slice(offset, limit);
        nextOffset = offset + items.Count;
        total = Count;
        return items;
    }
}

/// <summary>What a capped answer left out, under <c>truncated</c>: how many rows, and the cursor that reads them when the read pages.</summary>
/// <param name="Rows">How many rows were left out.</param>
/// <param name="Shown">How many rows the answer holds.</param>
/// <param name="Total">How many rows the read matched, so a reader never counts the rows it was given to learn the total.</param>
/// <param name="NextCursor">The cursor that reads them; absent for a read that has no paging, where dropping or raising the limit reads them.</param>
public sealed record RowsTruncated(int Rows, int Shown, int Total,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);
