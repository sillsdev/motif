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
    /// The page of the most rows, up to <paramref name="limit"/>, whose emitted answer fits the budget; never fewer than one row so a page
    /// always moves. <paramref name="finish"/> adds what the caller attaches after paging (a next-step command, an out receipt), so the
    /// measure is of the bytes the CLI writes: the indented JSON and its trailing line break.
    /// </summary>
    public static T Fit<T>(int limit, Func<int, T> page, Func<T, T>? finish = null, int reserve = 0,
        Func<T, T>? cutRow = null, bool costlyRows = false) where T : class
    {
        var low = 1;
        var high = limit;
        var best = page(1);
        // Costly rows are tried in doubling counts, so few beyond those returned are built.
        for (var probe = 2; costlyRows && probe < high; probe *= 2)
        {
            var candidate = page(probe);
            if (EmittedBytes(finish is null ? candidate : finish(candidate)) + reserve <= Bytes) (best, low) = (candidate, probe);
            else high = probe - 1;
        }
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
        // One row is the least a page holds; when it alone passes the budget, cutRow cuts its lists.
        return cutRow is not null && low == 1 && EmittedBytes(finish is null ? best : finish(best)) + reserve > Bytes
            ? cutRow(best) : best;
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

    /// <summary>
    /// The page with its row's lists and long text cut until it fits the budget, for a page of one row that is over it. Each read says
    /// which fields of its row are lists by building the page through the <see cref="RowCut"/> it is given; the counts left out are
    /// recorded there for the read to name. A page already within the budget comes back as it is.
    /// </summary>
    /// <param name="page">The one-row page as it stands.</param>
    /// <param name="reserve">Bytes held back for what is wrapped around the page.</param>
    /// <param name="build">The page again with each list and text field passed through the given cut.</param>
    public static T CutRow<T>(T page, int reserve, Func<RowCut, T> build) =>
        EmittedBytes(page) + reserve <= Bytes ? page : build(new RowCut(KeepFor(reserve, build)));

    /// <summary>
    /// The longest list length, from the steps <see cref="RowCut"/> tries, at which <paramref name="build"/> fits the budget beside
    /// <paramref name="reserve"/>; <see cref="int.MaxValue"/> when nothing needs cutting and 0 when even bare lists do not fit.
    /// </summary>
    public static int KeepFor<T>(int reserve, Func<RowCut, T> build)
    {
        if (EmittedBytes(build(new RowCut(int.MaxValue))) + reserve <= Bytes) return int.MaxValue;
        foreach (var keep in RowCut.Steps)
            if (EmittedBytes(build(new RowCut(keep))) + reserve <= Bytes) return keep;
        return 0;
    }

    /// <summary>The line telling a reader what <see cref="CutRow{T}"/> left out of an oversized row; null when it left nothing.</summary>
    public static string? NotShownLine(IReadOnlyDictionary<string, int>? notShown) => notShown is not { Count: > 0 } ? null
        : "Left out to keep the row within the read budget: " + string.Join("; ", notShown.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Value:N0} of {pair.Key}"));

    /// <summary>Bytes held back for what an MCP call or the CLI wraps around the page: the ok envelope, the next-step field and its text line.</summary>
    public const int EnvelopeReserve = 640;

    /// <summary>The bytes the answer takes on stdout, as measured against the read budget.</summary>
    public static int EmittedBytes<T>(T answer) =>
        Encoding.UTF8.GetByteCount(ProjectionJson.Serialize(answer)) + Encoding.UTF8.GetByteCount(Environment.NewLine);
}

/// <summary>What one pass of <see cref="ReadBudget.CutRow{T}"/> keeps of a row: how many items of each list and how many characters of each text.</summary>
public sealed class RowCut(int keep)
{
    /// <summary>The list lengths tried, longest first; the last drops the lists whole.</summary>
    internal static readonly int[] Steps = [100, 50, 25, 10, 5, 2, 1, 0];

    private readonly Dictionary<string, int> _left = new(StringComparer.Ordinal);

    /// <summary>How many items of each list this pass keeps.</summary>
    public int Keep { get; } = keep;

    /// <summary>The items and characters left out so far, by field name; null when nothing was.</summary>
    public IReadOnlyDictionary<string, int>? Left => _left.Count == 0 ? null : _left;

    /// <summary>The first <see cref="Keep"/> items of <paramref name="list"/>, counting the rest under <paramref name="name"/>; null stays null.</summary>
    public IReadOnlyList<T>? List<T>(IReadOnlyList<T>? list, string name)
    {
        if (list is null || list.Count <= Keep) return list;
        _left[name] = list.Count - Keep;
        return [.. list.Take(Keep)];
    }

    /// <summary>How many characters of a text this pass keeps.</summary>
    public int TextLength => Keep >= 1000 ? int.MaxValue : Keep * 40 + 40;

    /// <summary>The first <see cref="TextLength"/> characters of <paramref name="text"/>, counting the rest under <paramref name="name"/>.</summary>
    public string? Text(string? text, string name)
    {
        if (text is null || text.Length <= TextLength) return text;
        _left[name] = text.Length - TextLength;
        return text[..TextLength];
    }
}
