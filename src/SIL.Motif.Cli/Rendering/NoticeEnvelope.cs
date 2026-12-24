using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Host.Output;

namespace SIL.Motif.Cli.Rendering;

/// <summary>
/// Puts the human lines of a <c>--json</c> call into the one envelope it writes, as <c>notices[]</c>, so standard
/// error carries the failure envelope or nothing, after any wait lines already written there. The envelope goes where the call put its document: a failure on
/// standard error, anything else on standard output. When neither holds one JSON object (an array, lines, nothing),
/// the notices go to the log passed in, because standard error must stay clean and a notice must not be lost.
/// </summary>
internal static class NoticeEnvelope
{
    public static void Write(TextWriter output, TextWriter error, string stdout, string stderr,
        IReadOnlyList<InvocationNotice> notices, Action<string> log)
    {
        if (notices.Count > 0)
        {
            if (TryAdd(stderr, notices, out var onError)) stderr = onError;
            else if (TryAdd(stdout, notices, out var onOutput)) stdout = onOutput;
            else foreach (var notice in notices) log($"{notice.Kind}: {notice.Text}");
        }
        output.Write(stdout);
        error.Write(stderr);
    }

    private static bool TryAdd(string text, IReadOnlyList<InvocationNotice> notices, out string result)
    {
        result = text;
        if (string.IsNullOrWhiteSpace(text) || ParseObject(text) is not { } envelope) return false;
        envelope["notices"] = new JsonArray([.. notices.Select(notice =>
            (JsonNode)new JsonObject { ["kind"] = notice.Kind, ["text"] = notice.Text })]);
        result = SIL.Motif.Contract.Responses.ProjectionJson.Serialize(envelope) + Environment.NewLine;
        return true;
    }

    private static JsonObject? ParseObject(string text)
    {
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }
}
