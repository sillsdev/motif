using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands;

/// <summary>The expanded batch produced by applying one or more intent templates across input rows.</summary>
/// <param name="RowCount">Number of input rows expanded.</param>
/// <param name="IntentCount">Number of expanded intents emitted (rows × templates).</param>
/// <param name="Intents">Expanded intent entries in row-major order.</param>
/// <param name="IntentsJson">The <c>{"intents":[...]}</c> envelope ready for <see cref="ProposalCommands.ComposeBatch"/>.</param>
public sealed record BatchTemplateExpansion(
    int RowCount,
    int IntentCount,
    IReadOnlyList<JsonObject> Intents,
    string IntentsJson);

/// <summary>
/// Expands a single intent template (or array of intent templates) across rows loaded from an IDs file,
/// a JSONL rows file, or a subject query result. Missing <c>{row.field}</c> references refuse the whole
/// batch before anything is staged; whole-string placeholders preserve the resolved JSON value type.
/// </summary>
public static class BatchTemplateExpander
{
    private const int RefusedItemLimit = 1000;
    private const int RefusedItemsInMessage = 3;

    private static readonly Regex RowPlaceholder = new(
        @"\{row\.(?<path>[A-Za-z0-9_@-]+(?:\.[A-Za-z0-9_@-]+)*)\}",
        RegexOptions.CultureInvariant);

    private static readonly Regex AnyRowToken = new(
        @"\{row(?:\.[^{}]*)?\}",
        RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions RefusedItemOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private sealed record MissingField(int RowIndex, int TemplateIndex, string Field, string Reason);

    /// <summary>
    /// Tokenizes a command string such as <c>query entries --where "pos is Noun"</c>, honoring single quotes,
    /// double quotes, and escapes for quotes or whitespace while preserving Windows path backslashes.
    /// </summary>
    public static CommandOutcome<string[]> SplitArguments(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return CommandOutcome<string[]>.Refused(Refuse(RefusalCodes.DraftForEachEmpty,
                "The --for-each query is empty; pass @<ids-file> or a 'query <subject> ...' command."));

        var tokens = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        var quote = '\0';

        for (var i = 0; i < commandLine.Length; i++)
        {
            var ch = commandLine[i];
            if (quote == '\'')
            {
                if (ch == '\'') quote = '\0';
                else current.Append(ch);
                continue;
            }
            if (quote == '"')
            {
                if (ch == '"')
                {
                    quote = '\0';
                    continue;
                }
                if (ch == '\\')
                {
                    var backslashes = 0;
                    while (i + backslashes < commandLine.Length && commandLine[i + backslashes] == '\\')
                        backslashes++;
                    if (i + backslashes < commandLine.Length && commandLine[i + backslashes] == '"')
                    {
                        current.Append('\\', backslashes / 2);
                        if (backslashes % 2 == 1)
                        {
                            current.Append('"');
                            i += backslashes;
                        }
                        else
                        {
                            i += backslashes - 1;
                        }
                    }
                    else
                    {
                        current.Append('\\', backslashes);
                        i += backslashes - 1;
                    }
                    continue;
                }
                current.Append(ch);
                continue;
            }
            if (char.IsWhiteSpace(ch))
            {
                if (inToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
                continue;
            }
            inToken = true;
            if (ch is '\'' or '"')
            {
                quote = ch;
                continue;
            }
            if (ch == '\\')
            {
                if (i + 1 < commandLine.Length &&
                    (char.IsWhiteSpace(commandLine[i + 1]) || commandLine[i + 1] is '"' or '\''))
                {
                    current.Append(commandLine[++i]);
                    continue;
                }
                current.Append(ch);
                continue;
            }
            current.Append(ch);
        }

        if (quote != '\0')
            return CommandOutcome<string[]>.Refused(Refuse(RefusalCodes.DraftInvalid,
                $"The --for-each query has an unclosed {quote} quote."));
        if (inToken) tokens.Add(current.ToString());
        return CommandOutcome<string[]>.Success(tokens.ToArray());
    }

    /// <summary>
    /// Reads one ID per non-empty, non-<c>#</c>-comment line into rows shaped <c>{"id": "&lt;line&gt;"}</c>.
    /// </summary>
    public static CommandOutcome<IReadOnlyList<JsonObject>> ReadIdsRows(string content)
    {
        var rows = new List<JsonObject>();
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            rows.Add(new JsonObject { ["id"] = line });
        }
        return rows.Count == 0
            ? CommandOutcome<IReadOnlyList<JsonObject>>.Refused(Refuse(RefusalCodes.DraftForEachEmpty,
                "The IDs file contains no IDs after skipping blank and '#' comment lines; nothing was staged."))
            : CommandOutcome<IReadOnlyList<JsonObject>>.Success(rows);
    }

    /// <summary>
    /// Reads a JSONL file where every non-empty line is a JSON object row.
    /// </summary>
    public static CommandOutcome<IReadOnlyList<JsonObject>> ReadJsonlRows(string content)
    {
        var rows = new List<JsonObject>();
        using var reader = new StringReader(content);
        var lineNumber = 0;
        while (reader.ReadLine() is { } raw)
        {
            lineNumber++;
            var line = raw.Trim();
            if (line.Length == 0) continue;
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(line);
            }
            catch (JsonException exception)
            {
                return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(Refuse(RefusalCodes.DraftInvalid,
                    $"Rows JSONL line {lineNumber} is not valid JSON: {exception.Message}",
                    ("line", lineNumber.ToString(CultureInfo.InvariantCulture))));
            }
            if (parsed is not JsonObject obj)
                return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(Refuse(RefusalCodes.DraftInvalid,
                    $"Rows JSONL line {lineNumber} must be a JSON object.",
                    ("line", lineNumber.ToString(CultureInfo.InvariantCulture))));
            rows.Add(obj);
        }
        return rows.Count == 0
            ? CommandOutcome<IReadOnlyList<JsonObject>>.Refused(Refuse(RefusalCodes.DraftForEachEmpty,
                "The --rows file contains no JSON object rows; nothing was staged."))
            : CommandOutcome<IReadOnlyList<JsonObject>>.Success(rows);
    }

    /// <summary>
    /// Parses a template file containing either one intent JSON object or a non-empty array of intent JSON objects.
    /// </summary>
    public static CommandOutcome<IReadOnlyList<JsonObject>> ReadTemplateIntents(string templateJson)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(templateJson);
        }
        catch (JsonException exception)
        {
            return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(Refuse(RefusalCodes.DraftInvalid,
                $"The --template file is not valid JSON: {exception.Message}"));
        }

        IReadOnlyList<JsonObject> templates;
        if (parsed is JsonObject single)
        {
            templates = [single];
        }
        else if (parsed is JsonArray array)
        {
            if (array.Count == 0)
                return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(Refuse(RefusalCodes.DraftInvalid,
                    "The --template array is empty; provide one intent object or a non-empty array of intent objects."));
            var list = new List<JsonObject>(array.Count);
            for (var i = 0; i < array.Count; i++)
            {
                if (array[i] is not JsonObject item)
                    return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(Refuse(RefusalCodes.DraftInvalid,
                        $"Template entry {i} must be a JSON object with 'verb' and 'intent'.",
                        ("templateIndex", i.ToString(CultureInfo.InvariantCulture))));
                list.Add(item);
            }
            templates = list;
        }
        else
        {
            return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(Refuse(RefusalCodes.DraftInvalid,
                "The --template file must be one intent JSON object or an array of intent JSON objects."));
        }

        for (var i = 0; i < templates.Count; i++)
        {
            var entry = templates[i];
            if (entry["verb"] is not JsonValue verbValue || !verbValue.TryGetValue<string>(out var verb) ||
                string.IsNullOrWhiteSpace(verb) || !entry.ContainsKey("intent"))
                return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(Refuse(RefusalCodes.DraftInvalid,
                    $"Template entry {i} must have a non-empty string 'verb' and an 'intent' property.",
                    ("templateIndex", i.ToString(CultureInfo.InvariantCulture))));
        }

        return CommandOutcome<IReadOnlyList<JsonObject>>.Success(templates);
    }

    /// <summary>
    /// Expands <paramref name="templates"/> across <paramref name="rows"/> in row-major order.
    /// Whole-string <c>{row.field}</c> placeholders preserve JSON types (arrays, objects, numbers, booleans,
    /// null); embedded placeholders interpolate in a single pass. Any missing field fails the whole batch
    /// with <c>draft.foreach-missing-field</c>.
    /// </summary>
    public static CommandOutcome<BatchTemplateExpansion> Expand(
        IReadOnlyList<JsonObject> rows,
        IReadOnlyList<JsonObject> templates)
    {
        if (rows.Count == 0)
            return CommandOutcome<BatchTemplateExpansion>.Refused(Refuse(RefusalCodes.DraftForEachEmpty,
                "No rows to expand; nothing was staged."));
        if (templates.Count == 0)
            return CommandOutcome<BatchTemplateExpansion>.Refused(Refuse(RefusalCodes.DraftInvalid,
                "No intent templates to expand; nothing was staged."));

        for (var templateIndex = 0; templateIndex < templates.Count; templateIndex++)
        {
            if (FindMalformedPlaceholder(templates[templateIndex]) is { } bad)
                return CommandOutcome<BatchTemplateExpansion>.Refused(Refuse(
                    RefusalCodes.DraftForEachUnknownPlaceholder,
                    $"Template {templateIndex} has malformed placeholder '{bad}'; use {{row.field}} or {{row.a.b}}.",
                    ("templateIndex", templateIndex.ToString(CultureInfo.InvariantCulture)),
                    ("placeholder", bad)));
        }

        var missing = new List<MissingField>();
        var expanded = new List<JsonObject>(rows.Count * templates.Count);
        var array = new JsonArray();

        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var row = rows[rowIndex];
            for (var templateIndex = 0; templateIndex < templates.Count; templateIndex++)
            {
                var node = SubstituteNode(templates[templateIndex], row, rowIndex, templateIndex, missing);
                if (node is JsonObject obj)
                {
                    expanded.Add(obj);
                    array.Add(obj.DeepClone());
                }
            }
        }

        if (missing.Count > 0)
            return CommandOutcome<BatchTemplateExpansion>.Refused(MissingFieldRefusal(missing));

        var envelope = new JsonObject { ["intents"] = array };
        return CommandOutcome<BatchTemplateExpansion>.Success(
            new BatchTemplateExpansion(rows.Count, expanded.Count, expanded, envelope.ToJsonString()));
    }

    /// <summary>
    /// Resolves a dot-separated field path against a row object, supporting nested objects and integer array indices.
    /// Distinguishes an absent key (returns <see langword="false"/>) from a present key with JSON <see langword="null"/>.
    /// </summary>
    public static bool TryResolvePath(JsonObject row, string path, out JsonNode? value)
    {
        JsonNode? current = row;
        foreach (var segment in path.Split('.'))
        {
            if (current is JsonObject obj)
            {
                if (!obj.TryGetPropertyValue(segment, out current))
                {
                    value = null;
                    return false;
                }
            }
            else if (current is JsonArray array &&
                     int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                     index >= 0 && index < array.Count)
            {
                current = array[index];
            }
            else
            {
                value = null;
                return false;
            }
        }
        value = current;
        return true;
    }

    private static string? FindMalformedPlaceholder(JsonNode? node)
    {
        switch (node)
        {
            case JsonValue value when value.TryGetValue<string>(out var text):
                foreach (Match match in AnyRowToken.Matches(text))
                {
                    var full = RowPlaceholder.Match(match.Value);
                    if (!full.Success || full.Length != match.Length) return match.Value;
                }
                return null;
            case JsonObject obj:
                foreach (var property in obj)
                    if (FindMalformedPlaceholder(property.Value) is { } found) return found;
                return null;
            case JsonArray array:
                foreach (var item in array)
                    if (FindMalformedPlaceholder(item) is { } found) return found;
                return null;
            default:
                return null;
        }
    }

    private static JsonNode? SubstituteNode(
        JsonNode? node,
        JsonObject row,
        int rowIndex,
        int templateIndex,
        List<MissingField> missing)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
            {
                var copy = new JsonObject();
                foreach (var property in obj)
                    copy[property.Key] = SubstituteNode(property.Value, row, rowIndex, templateIndex, missing);
                return copy;
            }
            case JsonArray array:
            {
                var copy = new JsonArray();
                foreach (var item in array)
                    copy.Add(SubstituteNode(item, row, rowIndex, templateIndex, missing));
                return copy;
            }
            case JsonValue value when value.TryGetValue<string>(out var text):
            {
                var matches = RowPlaceholder.Matches(text);
                if (matches.Count == 0) return JsonValue.Create(text);
                if (matches.Count == 1 && matches[0].Index == 0 && matches[0].Length == text.Length)
                {
                    var path = matches[0].Groups["path"].Value;
                    if (!TryResolvePath(row, path, out var resolved))
                    {
                        missing.Add(new(rowIndex, templateIndex, $"row.{path}",
                            $"Row {rowIndex} is missing referenced field 'row.{path}' (template {templateIndex})."));
                        return JsonValue.Create(text);
                    }
                    return resolved?.DeepClone();
                }
                // Single-pass replacement ensures substituted text is never expanded again.
                var replaced = RowPlaceholder.Replace(text, match =>
                {
                    var path = match.Groups["path"].Value;
                    if (!TryResolvePath(row, path, out var resolved))
                    {
                        missing.Add(new(rowIndex, templateIndex, $"row.{path}",
                            $"Row {rowIndex} is missing referenced field 'row.{path}' (template {templateIndex})."));
                        return match.Value;
                    }
                    return FormatScalar(resolved);
                });
                return JsonValue.Create(replaced);
            }
            default:
                return node.DeepClone();
        }
    }

    private static string FormatScalar(JsonNode? node) => node switch
    {
        null => string.Empty,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => node.ToJsonString(),
    };

    private static Refusal MissingFieldRefusal(IReadOnlyList<MissingField> missing)
    {
        var first = missing[0];
        var listed = missing.Take(RefusedItemLimit).ToArray();
        var message = missing.Count == 1
            ? $"{first.Reason} Nothing was staged."
            : $"{missing.Count} missing template field reference(s); the first {Math.Min(missing.Count, RefusedItemsInMessage)}:" +
              string.Concat(missing.Take(RefusedItemsInMessage).Select(item => $"{Environment.NewLine}  {item.Reason}")) +
              $"{Environment.NewLine}Nothing was staged.";

        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["rowIndex"] = first.RowIndex.ToString(CultureInfo.InvariantCulture),
            ["templateIndex"] = first.TemplateIndex.ToString(CultureInfo.InvariantCulture),
            ["field"] = first.Field,
            ["problemCount"] = missing.Count.ToString(CultureInfo.InvariantCulture),
            ["items"] = JsonSerializer.Serialize(listed, RefusedItemOptions),
        };
        if (listed.Length < missing.Count)
            facts["itemsOmitted"] = (missing.Count - listed.Length).ToString(CultureInfo.InvariantCulture);

        return new Refusal(RefusalCodes.DraftForEachMissingField, FailureReason.InvalidArgument, message, facts);
    }

    private static Refusal Refuse(string code, string message, params (string Key, string Value)[] extra)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in extra) facts[key] = value;
        return new Refusal(code, FailureReason.InvalidArgument, message, facts);
    }
}
