using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Tests.Mcp;

/// <summary>An answer with each cursor reduced to its offset, to compare two front ends that bind it to their own call.</summary>
internal static class PlainCursors
{
    public static JsonNode? Of(JsonNode? answer)
    {
        if (answer is JsonArray items)
            foreach (var item in items) Of(item);
        if (answer is not JsonObject holder) return answer;
        foreach (var (_, child) in holder) Of(child);
        if (holder["nextCursor"] is JsonValue value && value.TryGetValue(out string? cursor) && ResultPaging.TryOffset(cursor, out var offset))
            holder["nextCursor"] = ResultPaging.Cursor(offset);
        return answer;
    }

    public static string Of(JsonElement answer) => Of(JsonNode.Parse(answer.GetRawText()))!.ToJsonString();
}
