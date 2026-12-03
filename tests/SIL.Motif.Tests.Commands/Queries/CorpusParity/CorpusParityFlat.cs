using System.Text;
using System.Text.Json.Nodes;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// A JSON answer as one <c>path TAB value</c> line per scalar, so a golden can be compared after a key map renames paths and the file is
/// not itself a JSON record store.
/// </summary>
internal static class CorpusParityFlat
{
    /// <summary>The lines of <paramref name="node"/>, in document order.</summary>
    public static string Of(JsonNode? node)
    {
        var text = new StringBuilder();
        foreach (var (path, value) in Lines(node)) text.Append(path).Append('\t').Append(value).Append('\n');
        return text.ToString();
    }

    /// <summary>Each scalar of <paramref name="node"/> with its path; <c>a.b[2].c</c>, and an empty list or object as <c>[]</c> or <c>{}</c>.</summary>
    public static IEnumerable<(string Path, string Value)> Lines(JsonNode? node, string path = "")
    {
        switch (node)
        {
            case JsonObject obj when obj.Count == 0: yield return (path, "{}"); break;
            case JsonObject obj:
                foreach (var pair in obj)
                    foreach (var line in Lines(pair.Value, path.Length == 0 ? pair.Key : path + "." + pair.Key)) yield return line;
                break;
            case JsonArray array when array.Count == 0: yield return (path, "[]"); break;
            case JsonArray array:
                for (var at = 0; at < array.Count; at++)
                    foreach (var line in Lines(array[at], path + "[" + at + "]")) yield return line;
                break;
            case null: yield return (path, "null"); break;
            default: yield return (path, node.ToJsonString()); break;
        }
    }
}
