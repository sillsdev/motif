using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// What a cursor remembers of the parse its first page read: the stored list's key and a digest of the word states, so a later page reads the
/// same rows or is refused.
/// </summary>
internal static class PageMark
{
    internal static string Of(string listKey, IEnumerable<string> states) =>
        listKey + "." + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', states))))[..16];

    internal static string? ListKey(string? mark) => mark?.Split('.')[0];

    /// <summary>Why a later page cannot be shown; <paramref name="readInPart"/> is the note of a grammar that was read only in part.</summary>
    internal static Refusal Changed(string? readInPart) => new(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
        readInPart is null ? "the stored words changed since the first page or could not be stored; start again without --cursor"
            : "the grammar was read only in part, so nothing is stored for a later page; start again without --cursor, with a larger --limit or with --out");

    /// <summary>One line for the grammar and one per word, sorted, saying how the index holds it.</summary>
    internal static IEnumerable<string> States(string side, string grammarDigest, IReadOnlyList<string> words, RealizesParseIndex index) =>
        words.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(word => word + "\0" + (index.Get(word) is { } held ? ((int)held.Status).ToString() : "-"))
            .Prepend(side + "\0" + grammarDigest);

    /// <summary>Adds <paramref name="mark"/> to every cursor <paramref name="answer"/> hands out.</summary>
    internal static void Stamp(JsonObject answer, string? mark)
    {
        if (mark is null) return;
        Restamp(answer, "nextCursor", mark);
        if (answer["truncated"] is JsonObject truncated) Restamp(truncated, "nextCursor", mark);
    }

    private static void Restamp(JsonObject holder, string name, string mark)
    {
        if (holder[name] is JsonValue value && value.TryGetValue(out string? cursor) && ResultPaging.TryOffset(cursor, out var offset))
            holder[name] = ResultPaging.StampedCursor(offset, mark);
    }
}
