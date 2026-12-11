using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>Pins that <c>query corpus forms --out</c> and <c>--write-words</c> write a row at a time with the bytes the whole-list writer gave (#1212).</summary>
public sealed class CorpusRowsOutStreamTests
{
    private const int Rows = 20_000;

    private static readonly JsonSerializerOptions RowJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new NfcStringJsonConverter(), new JsonStringEnumConverter() },
    };

    private static CorpusFormRow Row(int index) => new("w\u0BA9" + index.ToString("D6", CultureInfo.InvariantCulture), Rows - index,
        index % 3 == 0 ? "parsed" : null, Readings: index % 5 == 0 ? index % 7 : null, Signature: index % 11 == 0 ? "a\tb\\c" : null);

    private static IEnumerable<CorpusFormRow> Source(Action<int>? onYield = null)
    {
        for (var index = 0; index < Rows; index++) { onYield?.Invoke(index); yield return Row(index); }
    }

    /// <summary>A writer that keeps no text but notes the longest single piece written and the total.</summary>
    private sealed class MeasuringWriter : TextWriter
    {
        public int Longest { get; private set; }
        public long Total { get; private set; }
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) => Note(1);
        public override void Write(string? value) => Note(value?.Length ?? 0);
        public override void Write(char[] buffer, int index, int count) => Note(count);
        private void Note(int length) { Longest = Math.Max(Longest, length); Total += length; }
    }

    private static string Written(Action<TextWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n" }) write(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    [Fact]
    public void JsonLinesAreWrittenBeforeTheNextRowIsRead()
    {
        var writer = new MeasuringWriter();
        var atRead = new List<long>();
        CorpusRowsOut.Write(writer, Source(_ => atRead.Add(writer.Total)), tsv: false);
        Assert.Equal(Rows, atRead.Count);
        for (var index = 1; index < atRead.Count; index++)
            Assert.True(atRead[index] > atRead[index - 1], $"row {index} was read before row {index - 1} was written");
        Assert.True(writer.Total > 500_000, $"{writer.Total} characters written");
        Assert.True(writer.Longest < 1_000, $"one piece of {writer.Longest} characters was written");
    }

    [Fact]
    public void TsvIsWrittenAPieceAtATimeAndReadsTheRowsOnlyTwice()
    {
        var writer = new MeasuringWriter();
        var reads = 0;
        CorpusRowsOut.Write(writer, new CountingList(Source().ToList(), () => reads++), tsv: true);
        Assert.Equal(2, reads);
        Assert.True(writer.Total > 300_000, $"{writer.Total} characters written");
        Assert.True(writer.Longest < 1_000, $"one piece of {writer.Longest} characters was written");
    }

    [Fact]
    public void JsonLinesAndTsvKeepTheBytesOfTheWholeListWriter()
    {
        var rows = Source().Take(500).ToList();
        var oldJson = string.Concat(rows.Select(row => JsonSerializer.Serialize(row, RowJson) + "\n"));
        Assert.Equal(oldJson, Written(writer => CorpusRowsOut.Write(writer, rows, tsv: false)));

        var nodes = rows.Select(row => (JsonObject)JsonSerializer.SerializeToNode(row, RowJson)!).ToList();
        var oldTsv = Written(writer => OldTsv(writer, nodes));
        Assert.Equal(oldTsv, Written(writer => CorpusRowsOut.Write(writer, rows, tsv: true)));
    }

    [Fact]
    public void WordListsKeepTheBytesOfTheWholeListWriter()
    {
        var rows = Source().Take(500).ToList();
        Assert.Equal(string.Concat(rows.Select(row => row.Form + "\n")), Written(writer => CorpusRowsOut.WriteWords(writer, rows, false)));
        Assert.Equal(string.Concat(rows.Select(row => row.Form + "\t" + row.Tokens.ToString(CultureInfo.InvariantCulture) + "\n")), Written(writer => CorpusRowsOut.WriteWords(writer, rows, true)));
    }

    // The writer before #1212, kept as the reference for the bytes.
    private static void OldTsv(TextWriter writer, List<JsonObject> list)
    {
        var columns = new List<string>();
        foreach (var row in list)
            foreach (var pair in row)
                if (!columns.Contains(pair.Key, StringComparer.Ordinal)) columns.Add(pair.Key);
        if (columns.Count == 0) columns.AddRange(["form", "tokens"]);
        writer.WriteLine(string.Join('\t', columns.Select(Escape)));
        foreach (var row in list)
            writer.WriteLine(string.Join('\t', columns.Select(column => Escape(row[column] switch
            {
                null => "",
                JsonValue value when value.TryGetValue<string>(out var text) => text,
                var node => node.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
            }))));
    }

    private static string Escape(string text) => text.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "\\r");

    private sealed class CountingList(List<CorpusFormRow> rows, Action onEnumerate) : IReadOnlyList<CorpusFormRow>
    {
        public CorpusFormRow this[int index] => rows[index];
        public int Count => rows.Count;
        public IEnumerator<CorpusFormRow> GetEnumerator() { onEnumerate(); return rows.GetEnumerator(); }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
