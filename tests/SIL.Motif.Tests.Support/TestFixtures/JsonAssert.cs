using System.Text.Json.Nodes;
using Xunit;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>Asserts on parsed JSON, so a field is matched by name and value and never by a substring of the text.</summary>
public static class JsonAssert
{
    /// <summary>Parses one JSON document, or the JSON lines among prose lines into an array, and fails with the text when there is none.</summary>
    public static JsonNode Parse(string text)
    {
        Assert.False(string.IsNullOrWhiteSpace(text), "Expected JSON but the text is empty");
        try { return JsonNode.Parse(text)!; }
        catch (System.Text.Json.JsonException) { }
        var rows = new JsonArray();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line[0] is not ('{' or '[')) continue;
            try { rows.Add(JsonNode.Parse(line)); }
            catch (System.Text.Json.JsonException) { throw new Xunit.Sdk.XunitException($"Not JSON:{Environment.NewLine}{text}"); }
        }
        Assert.True(rows.Count > 0, $"No JSON in:{Environment.NewLine}{text}");
        return rows;
    }

    /// <summary>Parses the JSON object that follows <paramref name="marker"/> in prose; a literal {...} placeholder inside it reads as null.</summary>
    public static JsonNode ParseAfter(string text, string marker)
    {
        var start = text.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"\"{marker}\" is not in:{Environment.NewLine}{text}");
        start += marker.Length;
        Assert.True(start < text.Length && text[start] == '{', $"No JSON object follows \"{marker}\" in:{Environment.NewLine}{text}");
        var depth = 0;
        var inString = false;
        for (var at = start; at < text.Length; at++)
        {
            var c = text[at];
            if (inString) { if (c == '\\') at++; else if (c == '"') inString = false; continue; }
            if (c == '"') inString = true;
            else if (c == '{') depth++;
            else if (c == '}' && --depth == 0)
                return Parse(text[start..(at + 1)].Replace("{...}", "null", StringComparison.Ordinal));
        }
        throw new Xunit.Sdk.XunitException($"The JSON object after \"{marker}\" is not closed in:{Environment.NewLine}{text}");
    }

    /// <summary>Some object in the document has a member of this name with exactly this value; a JsonNode value is compared deeply, null means JSON null.</summary>
    public static void HasMember(JsonNode document, string name, object? value) =>
        Assert.True(Members(document, name).Any(found => Same(found, value)),
            $"No \"{name}\" member equals {Show(value)} in:{Environment.NewLine}{document.ToJsonString()}");

    public static void HasMember(string text, string name, object? value) => HasMember(Parse(text), name, value);

    /// <summary>No object in the document has a member of this name with this value.</summary>
    public static void LacksMember(JsonNode document, string name, object? value) =>
        Assert.False(Members(document, name).Any(found => Same(found, value)),
            $"A \"{name}\" member equals {Show(value)} in:{Environment.NewLine}{document.ToJsonString()}");

    public static void LacksMember(string text, string name, object? value) => LacksMember(Parse(text), name, value);

    /// <summary>Some object in the document has a member of this name.</summary>
    public static void HasKey(JsonNode document, string name) =>
        Assert.True(Members(document, name).Any(),
            $"No \"{name}\" member in:{Environment.NewLine}{document.ToJsonString()}");

    public static void HasKey(string text, string name) => HasKey(Parse(text), name);

    /// <summary>No object in the document has a member of this name.</summary>
    public static void LacksKey(JsonNode document, string name) =>
        Assert.False(Members(document, name).Any(),
            $"A \"{name}\" member is present in:{Environment.NewLine}{document.ToJsonString()}");

    public static void LacksKey(string text, string name) => LacksKey(Parse(text), name);

    /// <summary>True when some object in the text has a member of this name with exactly this value.</summary>
    public static bool Has(string text, string name, object? value) => Members(Parse(text), name).Any(found => Same(found, value));

    /// <summary>Some object in the document has every member of <paramref name="subset"/> with an equal value.</summary>
    public static void HasObjectWith(string text, JsonObject subset)
    {
        var document = Parse(text);
        Assert.True(Objects(document).Any(candidate => subset.All(member => candidate.TryGetPropertyValue(member.Key, out var found) && JsonNode.DeepEquals(found, member.Value))),
            $"No object holds {subset.ToJsonString()} in:{Environment.NewLine}{document.ToJsonString()}");
    }

    /// <summary>Some member of this name is an object holding every member of <paramref name="subset"/> and every key in <paramref name="requiredKeys"/>.</summary>
    public static void HasMemberObject(string text, string name, JsonObject subset, params string[] requiredKeys)
    {
        var document = Parse(text);
        Assert.True(Members(document, name).OfType<JsonObject>().Any(candidate =>
                requiredKeys.All(candidate.ContainsKey)
                && subset.All(member => candidate.TryGetPropertyValue(member.Key, out var found) && JsonNode.DeepEquals(found, member.Value))),
            $"No \"{name}\" object holds {subset.ToJsonString()} and keys [{string.Join(", ", requiredKeys)}] in:{Environment.NewLine}{document.ToJsonString()}");
    }

    /// <summary>Some object in the document has a member of this name whose value is of this JSON kind.</summary>
    public static void HasMemberOfKind(string text, string name, System.Text.Json.JsonValueKind kind)
    {
        var document = Parse(text);
        Assert.True(Members(document, name).Any(found => found?.GetValueKind() == kind),
            $"No \"{name}\" member of kind {kind} in:{Environment.NewLine}{document.ToJsonString()}");
    }

    /// <summary>No object in the document has a member of this name whose value is of this JSON kind.</summary>
    public static void LacksMemberOfKind(string text, string name, System.Text.Json.JsonValueKind kind)
    {
        var document = Parse(text);
        Assert.False(Members(document, name).Any(found => found?.GetValueKind() == kind),
            $"A \"{name}\" member of kind {kind} is present in:{Environment.NewLine}{document.ToJsonString()}");
    }

    /// <summary>Some object in the document has a string member of this name that starts with this prefix.</summary>
    public static void HasStringStartingWith(string text, string name, string prefix)
    {
        var document = Parse(text);
        Assert.True(Members(document, name).Any(found => found is JsonValue value && value.TryGetValue<string>(out var s) && s.StartsWith(prefix, StringComparison.Ordinal)),
            $"No \"{name}\" string starts with \"{prefix}\" in:{Environment.NewLine}{document.ToJsonString()}");
    }

    private static IEnumerable<JsonObject> Objects(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject members:
                yield return members;
                foreach (var (_, child) in members)
                    foreach (var inner in Objects(child)) yield return inner;
                break;
            case JsonArray items:
                foreach (var item in items)
                    foreach (var inner in Objects(item)) yield return inner;
                break;
        }
    }

    private static IEnumerable<JsonNode?> Members(JsonNode? node, string name)
    {
        switch (node)
        {
            case JsonObject members:
                foreach (var (key, child) in members)
                {
                    if (key == name) yield return child;
                    foreach (var inner in Members(child, name)) yield return inner;
                }
                break;
            case JsonArray items:
                foreach (var item in items)
                    foreach (var inner in Members(item, name)) yield return inner;
                break;
        }
    }

    private static bool Same(JsonNode? found, object? expected) => expected switch
    {
        null => found is null,
        JsonNode node => JsonNode.DeepEquals(found, node),
        _ => found is not null && found.ToJsonString() == JsonValue.Create(expected)!.ToJsonString(),
    };

    private static string Show(object? value) => value is JsonNode node ? node.ToJsonString() : JsonValue.Create(value)?.ToJsonString() ?? "null";
}
