using SIL.Motif.Host;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Turns an explain answer into the JSON both surfaces print: the whole document when it fits 8 KB, otherwise its
/// header and counts plus as many rows as fit, with a cursor for the rest. Rows are the elements of the arrays that
/// sit on the document's property chain; counts and totals are never cut. The full document goes to a file with out.
/// </summary>
public static class ExplainOutput
{
    /// <summary>The most bytes a reply may take.</summary>
    public const int BudgetBytes = 8192;

    private const int Reserve = 700;
    private const int LongString = 1500;
    private const int KeptOfLongString = 200;

    /// <summary>The JSON of a typed explain answer as the one-document form, before any budget.</summary>
    public static JsonObject Document(object value) => value switch
    {
        SIL.Motif.Contract.Responses.WordTraceResponse trace => StepsDocument(trace),
        _ => (JsonObject)ProjectionJson.ToNode(value)!,
    };

    private static JsonObject StepsDocument(SIL.Motif.Contract.Responses.WordTraceResponse trace)
    {
        var document = (JsonObject)ProjectionJson.ToNode(StandaloneTraceProjection.From(trace))!;
        document["tracedAgainst"] = trace.Subject is { } subject ? subject.TracedAgainst + ", built from " + subject.BuiltFrom : "baseline";
        if (trace.Before is { } before) document["before"] = JsonSerializer.SerializeToNode(before);
        return document;
    }

    // Text is written as written; the apostrophe and angle brackets stay escaped, as in the parse trace.
    private static readonly System.Text.Encodings.Web.JavaScriptEncoder RawEncoder =
        System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All);

    /// <summary>Writes the full document to a file and returns its receipt.</summary>
    public static (JsonObject? Receipt, Refusal? Refusal) WriteFull(JsonObject document, string path, bool force, Actor actor, string? project = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var existing = MachineScope.FullPath(path);
        if (File.Exists(existing) && !force)
            return (null, new Refusal(RefusalCodes.ExplainRequestInvalid, FailureReason.InvalidArgument,
                $"'{existing}' exists. Add --force to overwrite it or choose another --out. Next: repeat the call with --force.",
                new Dictionary<string, string> { ["allowed"] = "--force", ["next"] = "repeat the call with --force" }));
        var (full, confined) = OutFileGuard.Prepare(path, force, project, actor);
        if (confined is not null) return (null, confined);
        var bytes = Encoding.UTF8.GetBytes(document.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = RawEncoder }) + "\n");
        try
        {
            if (File.Exists(full) && !force)
                return (null, new Refusal(RefusalCodes.ExplainRequestInvalid, FailureReason.InvalidArgument,
                    $"'{full}' exists. Add --force to overwrite it or choose another --out. Next: repeat the call with --force.",
                    new Dictionary<string, string> { ["allowed"] = "--force", ["next"] = "repeat the call with --force" }));
            if (OutFileGuard.WriteFile(full, bytes, force, project, actor) is { } blocked) return (null, blocked);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, new Refusal(RefusalCodes.ExplainRequestInvalid, FailureReason.InvalidArgument,
                $"Motif could not write '{full}': {exception.Message}"));
        }
        return (new JsonObject
        {
            ["path"] = full,
            ["bytes"] = bytes.Length,
            ["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
        }, null);
    }

    /// <summary>
    /// Fits the document to the budget. <paramref name="key"/> names the question, so a cursor from another call is
    /// refused; <paramref name="cursor"/> is the nextCursor of the previous page.
    /// </summary>
    public static (JsonObject? Document, Refusal? Refusal) Fit(JsonObject document, string key, string? cursor, int? limit = null)
    {
        var offsets = new Dictionary<string, int>(StringComparer.Ordinal);
        if (cursor is not null && !TryReadCursor(cursor, key, offsets))
            return (null, new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                "The cursor is not the nextCursor of an earlier page of this same explain call. Next: repeat the call without --cursor.",
                new Dictionary<string, string> { ["next"] = "repeat the call without --cursor" }));

        var arrays = new List<(string Path, JsonArray Array)>();
        Collect(document, "", arrays);
        var totals = arrays.ToDictionary(item => item.Path, item => item.Array.Count, StringComparer.Ordinal);
        foreach (var (path, array) in arrays)
            if (offsets.TryGetValue(path, out var skip))
                for (var i = 0; i < skip && array.Count > 0; i++) array.RemoveAt(0);

        var cutStrings = new List<string>();
        CutLongStrings(document, "", cutStrings);

        var target = BudgetBytes - Reserve;
        var shown = arrays.ToDictionary(item => item.Path, item => item.Array.Count, StringComparer.Ordinal);
        if (limit is { } most)
            foreach (var (_, array) in arrays)
                while (array.Count > most) array.RemoveAt(array.Count - 1);
        while (Size(document) > target)
        {
            var biggest = arrays.Where(item => item.Array.Count > 0)
                .OrderByDescending(item => Size(item.Array)).Select(item => ((string, JsonArray)?)item).FirstOrDefault();
            if (biggest is null) break;
            var (path, array) = biggest.Value;
            var remove = Size(document) > target * 2 ? Math.Max(1, array.Count / 4) : 1;
            for (var i = 0; i < remove && array.Count > 0; i++) array.RemoveAt(array.Count - 1);
        }

        var cut = arrays.Where(item => item.Array.Count < shown[item.Path]).ToList();
        if (cut.Count == 0 && cutStrings.Count == 0 && offsets.Count == 0) return (document, null);
        var truncated = new JsonObject();
        if (cut.Count > 0 || offsets.Count > 0)
        {
            var rows = new JsonObject();
            var next = new Dictionary<string, int>(StringComparer.Ordinal);
            var more = false;
            foreach (var (path, array) in arrays)
            {
                var start = offsets.GetValueOrDefault(path);
                var end = start + array.Count;
                if (totals[path] == 0) continue;
                rows[path] = new JsonObject { ["from"] = start, ["to"] = end, ["total"] = totals[path] };
                if (end < totals[path]) { next[path] = end; more = true; }
                else if (start > 0) next[path] = end;
            }
            truncated["rows"] = rows;
            if (more) truncated["nextCursor"] = WriteCursor(key, next);
        }
        if (cutStrings.Count > 0) truncated["shortenedText"] = new JsonArray(cutStrings.Select(path => (JsonNode)path).ToArray());
        var named = string.Join("; ", cut.Select(item => item.Path + " " + item.Array.Count + " of " + totals[item.Path] + (item.Path == "outputs" ? " (each output with its morphs)" : "")));
        truncated["note"] = (named.Length > 0 ? "Cut to fit 8 KB: " + named + ". " : "") +
            "Counts and totals are whole. Page on with --cursor (--limit sets the rows per list), or write everything with --out <file>.";
        document["truncated"] = truncated;
        return (document, null);
    }

    private static int Size(JsonNode node) => Encoding.UTF8.GetByteCount(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

    private static void Collect(JsonObject node, string prefix, List<(string, JsonArray)> found)
    {
        foreach (var (name, value) in node)
        {
            var path = prefix.Length == 0 ? name : prefix + "." + name;
            if (value is JsonArray array && array.Count > 1) found.Add((path, array));
            else if (value is JsonObject child) Collect(child, path, found);
        }
    }

    private static void CutLongStrings(JsonNode? node, string path, List<string> cut)
    {
        if (node is JsonObject obj)
            foreach (var name in obj.Select(pair => pair.Key).ToArray())
            {
                if (obj[name] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > LongString)
                {
                    obj[name] = text[..KeptOfLongString] + "... (" + text.Length + " characters; --out writes all)";
                    cut.Add(path.Length == 0 ? name : path + "." + name);
                }
                else CutLongStrings(obj[name], path.Length == 0 ? name : path + "." + name, cut);
            }
        else if (node is JsonArray array)
            for (var i = 0; i < array.Count; i++) CutLongStrings(array[i], path + "[" + i + "]", cut);
    }

    private static string WriteCursor(string key, Dictionary<string, int> offsets)
    {
        var json = JsonSerializer.Serialize(new { k = key, o = offsets });
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static bool TryReadCursor(string cursor, string key, Dictionary<string, int> offsets)
    {
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(padded));
            if (document.RootElement.GetProperty("k").GetString() != key) return false;
            foreach (var property in document.RootElement.GetProperty("o").EnumerateObject())
                offsets[property.Name] = property.Value.GetInt32();
            return true;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or KeyNotFoundException
                                              or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>A key that names the question a cursor belongs to: everything but the cursor and the out file.</summary>
    public static string KeyOf(ExplainRequest request) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\u001f",
        request.ProjectPath, request.Word, request.Morpheme, string.Join("\u001e", request.With ?? []),
        string.Join("\u001e", request.Expect ?? []), request.Batch, request.Load, request.At, request.Vs, request.Show,
        request.MaxPaths, request.MaxWork, request.TimeoutMs)))).ToLowerInvariant()[..16];

    /// <summary>
    /// Shapes an answer for a JSON surface: the document, fitted to the budget, with the out receipt when a file was
    /// asked for. A batch writes its own rows file and answers with its bounded summary, so out is not applied twice.
    /// </summary>
    public static CommandOutcome<JsonObject> Shape(ExplainRequest request, object answer, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var document = Document(answer);
        if (request.Batch is not null) return CommandOutcome<JsonObject>.Success(document);
        if (request.Out is not null)
        {
            var (receipt, refusal) = WriteFull(document, request.Out, request.Force, actor, request.ProjectPath);
            if (refusal is not null) return CommandOutcome<JsonObject>.Refused(refusal);
            var (fitted, paged) = Fit((JsonObject)document.DeepClone(), KeyOf(request), request.Cursor, request.Limit);
            if (paged is not null) return CommandOutcome<JsonObject>.Refused(paged);
            fitted!["out"] = receipt;
            return CommandOutcome<JsonObject>.Success(fitted);
        }
        var (page, error) = Fit(document, KeyOf(request), request.Cursor, request.Limit);
        return error is null ? CommandOutcome<JsonObject>.Success(page!) : CommandOutcome<JsonObject>.Refused(error);
    }
}
