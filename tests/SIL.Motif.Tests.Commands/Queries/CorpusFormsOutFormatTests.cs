using System.Text;
using System.Text.Json;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Query.Corpus;
using Xunit;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Commands;

/// <summary><c>query corpus forms --out</c> writes UTF-8 as written, never \uXXXX, and offers <c>--format tsv</c> beside the JSON lines.</summary>
public sealed class CorpusFormsOutFormatTests : IDisposable
{
    private const string Tamil = "அவர்கள்";

    private readonly string _folder = Directory.CreateTempSubdirectory("forms-out-format").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private string Corpus()
    {
        var path = Path.Combine(_folder, "words.tsv");
        File.WriteAllText(path, Tamil + "\t4\nabc\t1\n", new UTF8Encoding(false));
        return path;
    }

    private string Write(string name, string? format)
    {
        var path = Path.Combine(_folder, name);
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(), "tokens > 0", Out: path, Format: format), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return path;
    }

    [Fact]
    public void JsonLinesCarryTheTamilFormAsRawUtf8()
    {
        var bytes = File.ReadAllBytes(Write("rows.jsonl", null));
        Assert.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Tamil)) >= 0, "the Tamil form is in the file as UTF-8 bytes");
        Assert.DoesNotContain("\\u", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        var rows = Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line).RootElement).ToList();
        Assert.Equal(Tamil, rows[0].GetProperty("form").GetString());
    }

    [Fact]
    public void TsvHasAHeaderAndOneRowPerFormAndRoundTrips()
    {
        var bytes = File.ReadAllBytes(Write("rows.tsv", "tsv"));
        Assert.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Tamil)) >= 0);
        var lines = Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        var header = lines[0].Split('\t');
        Assert.Equal(["form", "tokens"], header[..2]);
        var cells = lines[1].Split('\t');
        Assert.Equal(header.Length, cells.Length);
        Assert.Equal(Tamil, CorpusRowsTsv.Unescape(cells[0]));
        Assert.Equal("4", cells[1]);
    }

    [Fact]
    public void TabsNewlinesAndBackslashesInAValueStayInTheirCell()
    {
        const string value = "a\tb\nc\r\\d" + Tamil;
        var writer = new StringWriter { NewLine = "\n" };
        CorpusRowsTsv.Write(writer, [new System.Text.Json.Nodes.JsonObject { ["form"] = value, ["tokens"] = 2 }]);
        var lines = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        var cells = lines[1].Split('\t');
        Assert.Equal(2, cells.Length);
        Assert.Equal(value, CorpusRowsTsv.Unescape(cells[0]));
    }

    [Fact]
    public void AFormatWithoutOutOrOfAnUnknownKindIsRefused()
    {
        Assert.False(CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(), "tokens > 0", Format: "tsv"), TestActors.Person).Succeeded);
        Assert.False(CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(), "tokens > 0", Out: Path.Combine(_folder, "x"), Format: "xml"), TestActors.Person).Succeeded);
    }
}
