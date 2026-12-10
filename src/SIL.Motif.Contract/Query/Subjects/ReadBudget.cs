using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Query.Subjects;

/// <summary>The size a read answers in: a response stops at 8 KB, with its header and totals whole and rows filling the rest.</summary>
public static class ReadBudget
{
    /// <summary>The most bytes of JSON one answer holds.</summary>
    public const int Bytes = 8 * 1024;

    /// <summary>
    /// How many of <paramref name="items"/> fit beside <paramref name="header"/>. The header is never cut, and the first item is
    /// kept whatever its size so a page always moves.
    /// </summary>
    /// <param name="header">The answer without its items.</param>
    /// <param name="items">The items in order, as the answer will carry them.</param>
    public static int Fit(JsonObject header, IReadOnlyList<JsonNode?> items)
    {
        var used = Encoding.UTF8.GetByteCount(header.ToJsonString()) + 64;
        var fitted = 0;
        foreach (var item in items)
        {
            used += Encoding.UTF8.GetByteCount(item?.ToJsonString() ?? "null") + 1;
            if (used > Bytes && fitted > 0) break;
            fitted++;
        }
        return fitted;
    }

    /// <summary>
    /// The page of the most rows, up to <paramref name="limit"/>, whose emitted answer fits the budget; never fewer than one row so a page
    /// always moves. <paramref name="finish"/> adds what the caller attaches after paging (a next-step command, an out receipt), so the
    /// measure is of the bytes the CLI writes: the indented JSON and its trailing line break.
    /// </summary>
    public static T Fit<T>(int limit, Func<int, T> page, Func<T, T>? finish = null, int reserve = 0) where T : class
    {
        var low = 1;
        var high = limit;
        var best = page(1);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            var candidate = page(middle);
            if (EmittedBytes(finish is null ? candidate : finish(candidate)) + reserve <= Bytes)
            {
                best = candidate;
                low = middle;
            }
            else high = middle - 1;
        }
        return best;
    }

    /// <summary>
    /// How many of <paramref name="items"/> fit as the <paramref name="key"/> array of <paramref name="header"/> when the answer is emitted
    /// (indented, with the <c>nextCursor</c> that names the rest, which starts at row <paramref name="offset"/> of <paramref name="all"/>); at least one.
    /// </summary>
    public static int FitEmitted(JsonObject header, string key, IReadOnlyList<JsonNode?> items, int offset, int all)
    {
        JsonObject Page(int count)
        {
            var page = (JsonObject)header.DeepClone();
            page[key] = new JsonArray([.. items.Take(count).Select(item => item?.DeepClone())]);
            if (offset + count < all) page["nextCursor"] = ResultPaging.Cursor(offset + count);
            return page;
        }
        return items.Count == 0 ? 0 : Fit(items.Count, Page, reserve: EnvelopeReserve)[key]!.AsArray().Count;
    }

    /// <summary>Bytes held back for what an MCP call or the CLI wraps around the page: the ok envelope, the next-step field and its text line.</summary>
    public const int EnvelopeReserve = 640;

    /// <summary>The bytes the answer takes on stdout, as measured against the read budget.</summary>
    public static int EmittedBytes<T>(T answer) =>
        Encoding.UTF8.GetByteCount(ProjectionJson.Serialize(answer)) + Encoding.UTF8.GetByteCount(Environment.NewLine);
}
