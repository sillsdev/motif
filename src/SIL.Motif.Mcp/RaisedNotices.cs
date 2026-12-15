using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using SIL.Motif.Host.Output;

namespace SIL.Motif.Mcp;

/// <summary>
/// Carries the human lines a tool call raised in its result as <c>notices[]</c>, the list the CLI's <c>--json</c>
/// envelope carries, so an assistant reads them where it reads the answer and nothing reaches the server's console.
/// </summary>
internal static class RaisedNotices
{
    public static CallToolResult Apply(IReadOnlyList<InvocationNotice> notices, CallToolResult result)
    {
        if (notices.Count == 0) return result;
        if (result.StructuredContent is { } structured && JsonNode.Parse(structured.GetRawText()) is JsonObject envelope)
        {
            envelope["notices"] = new JsonArray([.. notices.Select(notice =>
                (JsonNode)new JsonObject { ["kind"] = notice.Kind, ["text"] = notice.Text })]);
            result.StructuredContent = JsonSerializer.SerializeToElement(envelope);
        }
        else
        {
            result.Content = [.. result.Content, .. notices.Select(notice => new TextContentBlock { Text = notice.Text })];
        }
        return result;
    }
}
