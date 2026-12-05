using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SIL.Motif.Commands.Queries;

/// <summary>The rows of <c>query corpus forms --out --format tsv</c>: a header line, then one line per word with the JSON row's columns.</summary>
internal static class CorpusRowsTsv
{
    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Writes the header (the properties any row carries, in first-seen order) and a line per row. A scalar is its text, a nested value is
    /// compact JSON, a missing value is empty; backslash, tab, newline and carriage return are escaped so a value stays in its cell.
    /// </summary>
    internal static void Write(TextWriter writer, IEnumerable<JsonObject> rows)
    {
        var list = rows.ToList();
        var columns = new List<string>();
        foreach (var row in list)
            foreach (var pair in row)
                if (!columns.Contains(pair.Key, StringComparer.Ordinal)) columns.Add(pair.Key);
        if (columns.Count == 0) columns.AddRange(["form", "tokens"]);
        writer.WriteLine(string.Join('\t', columns.Select(Escape)));
        foreach (var row in list)
            writer.WriteLine(string.Join('\t', columns.Select(column => Escape(Cell(row[column])))));
    }

    /// <summary>Reads a cell back: the inverse of the escaping.</summary>
    internal static string Unescape(string cell)
    {
        var text = new StringBuilder(cell.Length);
        for (var i = 0; i < cell.Length; i++)
        {
            if (cell[i] != '\\' || i + 1 == cell.Length) { text.Append(cell[i]); continue; }
            i++;
            text.Append(cell[i] switch { 't' => '\t', 'n' => '\n', 'r' => '\r', var other => other });
        }
        return text.ToString();
    }

    private static string Cell(JsonNode? node) => node switch
    {
        null => "",
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => node.ToJsonString(Compact),
    };

    private static string Escape(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal);
}
