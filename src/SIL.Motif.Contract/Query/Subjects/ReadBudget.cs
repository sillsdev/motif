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
    /// The most bytes of JSON a read that selects <c>+detail</c> holds. A detail cell is a whole grammar item, often 500 to 1,500 bytes,
    /// so under <see cref="Bytes"/> a default page of 25 rows was cut to 11 or fewer.
    /// </summary>
    public const int DetailBytes = 32 * 1024;

    /// <summary>
    /// How many of <paramref name="items"/> fit beside <paramref name="header"/>. The header is never cut, and the first item is
    /// kept whatever its size so a page always moves.
    /// </summary>
    /// <param name="header">The answer without its items.</param>
    /// <param name="items">The items in order, as the answer will carry them.</param>
    /// <param name="bytes">The budget, <see cref="Bytes"/> unless the rows carry detail.</param>
    public static int Fit(JsonObject header, IReadOnlyList<JsonNode?> items, int bytes = Bytes)
    {
        var used = Encoding.UTF8.GetByteCount(header.ToJsonString()) + 64;
        var fitted = 0;
        foreach (var item in items)
        {
            used += Encoding.UTF8.GetByteCount(item?.ToJsonString() ?? "null") + 1;
            if (used > bytes && fitted > 0) break;
            fitted++;
        }
        return fitted;
    }

    /// <summary>Room kept in a typed page for the command that reads the next one.</summary>
    private const int NextStepReserve = 192;

    /// <summary>The page of the most rows, up to <paramref name="limit"/>, whose JSON fits the budget; never fewer than one row so a page always moves.</summary>
    public static T Fit<T>(int limit, Func<int, T> page) where T : class
    {
        var low = 1;
        var high = limit;
        var best = page(1);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            var candidate = page(middle);
            if (Encoding.UTF8.GetByteCount(ProjectionJson.Serialize(candidate)) <= Bytes - NextStepReserve)
            {
                best = candidate;
                low = middle;
            }
            else high = middle - 1;
        }
        return best;
    }
}
