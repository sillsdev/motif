using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>The files <c>query corpus forms --out</c> and <c>--write-words</c> write: each row goes to the writer as it is read, so no string or node tree holds the whole file.</summary>
internal static class CorpusRowsOut
{
    private static readonly JsonSerializerOptions RowJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new NfcStringJsonConverter(), new JsonStringEnumConverter() },
    };

    /// <summary>One JSON line per row, or TSV with a header (which reads <paramref name="rows"/> twice).</summary>
    internal static void Write(TextWriter writer, IEnumerable<CorpusFormRow> rows, bool tsv)
    {
        if (tsv) CorpusRowsTsv.Write(writer, rows.Select(row => (JsonObject)JsonSerializer.SerializeToNode(row, RowJson)!));
        else foreach (var row in rows) writer.WriteLine(JsonSerializer.Serialize(row, RowJson));
    }

    /// <summary>One word per line, with its token count after a tab when <paramref name="withCounts"/>.</summary>
    internal static void WriteWords(TextWriter writer, IEnumerable<CorpusFormRow> rows, bool withCounts)
    {
        foreach (var row in rows)
        {
            writer.Write(row.Form);
            if (withCounts) { writer.Write('\t'); writer.Write(row.Tokens.ToString(CultureInfo.InvariantCulture)); }
            writer.Write('\n');
        }
    }
}
