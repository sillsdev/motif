using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>Which readings of a parsed corpus word a query holds as one.</summary>
public sealed class EqualIndexedReadingsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("equal-indexed-readings").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static string Analysis(string? guessed)
    {
        var text = guessed is null ? "null" : $"\"{guessed}\"";
        return """{"morphs":[{"form":"pattern","msa":"m-pattern","guessedString":""" + text +
            """}],"morphSpans":{"surface":"tat","segmentCount":3,"morphemes":[{"item":0,"reason":null,"rule":null,"spans":[{"segments":[0,3],"offsets":[0,3],"text":"tat"}]}],"unattributed":[]}}""";
    }

    private RealizesParseIndex Index(params string?[] guesses)
    {
        var path = Path.Combine(_folder, "analyses.jsonl");
        File.WriteAllText(path, """{"schema":"pangloss.parse-analysis","schemaVersion":1,"word":"tat","capped":false,"timedOut":false,"invalidShape":false,"analyses":["""
            + string.Join(",", guesses.Select(Analysis)) + "]}\n");
        return RealizesParseIndex.FromBatch(path, ["tat"]);
    }

    private static RealizesParseIndex Stored(RealizesParseIndex index)
    {
        using var stream = new MemoryStream();
        index.Write(stream);
        return RealizesParseIndex.Read(new MemoryStream(stream.ToArray()))!;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("tad")]
    public void CopiesOfAReadingAreOneInTheIndex(string? guessed)
    {
        var index = Index(guessed, guessed);

        Assert.Single(index.Get("tat")!.Analyses);
        Assert.Single(Stored(index).Get("tat")!.Analyses);
    }

    [Fact]
    public void ReadingsThatDifferOnlyInTheirGuessedTextStayTwo()
    {
        var index = Index("tat", "tad");

        foreach (var read in new[] { index, Stored(index) })
        {
            Assert.Equal(2, read.Get("tat")!.Analyses.Count);
            Assert.Equal(2, new ParsedReadings(read, null).Get("tat")!.Readings.Count);
        }
    }

    [Fact]
    public void AnExportKeepsGuessedReadingsApart()
    {
        var readings = new ParsedReadings(Index("tat", "tad"), null).Get("tat")!;
        var path = Path.Combine(_folder, "export.jsonl");
        using (var writer = new StreamWriter(path))
        {
            WordsExportFile.Write(writer, WordsExportFile.HeaderOf("sha256:test", "baseline", "corpus", null, null, 1, null),
                [new WordsExportWord("tat", 1, readings.State, [.. readings.Readings.Select(reading =>
                    new WordsExportReading(reading with { Identity = "same" }, "same", [null]))])]);
        }

        var read = new ExportReadings(WordsExportFile.Read(path), SignatureForm.Allomorphs).Get("tat")!;

        Assert.Equal(2, read.Readings.Count);
    }
}
