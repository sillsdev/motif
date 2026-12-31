using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary><c>query &lt;subject&gt; --out</c> keeps the rows <c>--limit</c> and <c>--cursor</c> name, as stdout does, and every row when neither is given.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class SubjectOutLimitTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _file = pristine.CopyProjectFile();
    private readonly string _folder = Directory.CreateTempSubdirectory("subject-out-limit").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    public static TheoryData<string, string> SubjectsAndFormats()
    {
        var data = new TheoryData<string, string>();
        foreach (var subject in new[] { "entries", "msas", "senses", "objects", "uses" })
            foreach (var format in new[] { "tsv", "jsonl", "words" })
                data.Add(subject, format);
        return data;
    }

    private SubjectQueryRequest Request(string subject) => new(null, subject, "file:" + _file);

    private string[] Lines(string path, string format)
    {
        var lines = File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var header = format == "tsv" || format == "jsonl" && lines.Length > 0 && (string?)JsonNode.Parse(lines[0])!["type"] == "header";
        return header ? lines[1..] : lines;
    }

    [Theory]
    [MemberData(nameof(SubjectsAndFormats))]
    public void AFileHoldsTheLimitedPageTheCursorNamesAndSaysHowManyExist(string subject, string format)
    {
        var all = SubjectQueryCommand.Run(Request(subject) with { Limit = 200 }, TestActors.Person).Value!;
        var total = all["total"]!.GetValue<int>();
        Assert.True(total >= 2, $"{subject} needs two rows to cut");

        var path = Path.Combine(_folder, $"{subject}-{format}-page.txt");
        var written = SubjectQueryCommand.Run(Request(subject) with { Limit = 1, Out = path, Format = format }, TestActors.Person);
        Assert.True(written.Succeeded, written.Refusal?.Message);
        Assert.Single(Lines(path, format));
        Assert.Equal(1, written.Value!["out"]!["rows"]!.GetValue<int>());
        Assert.Equal(total, written.Value["total"]!.GetValue<int>());
        Assert.NotNull(written.Value["nextCursor"]);
        var onStdout = SubjectQueryCommand.Run(Request(subject) with { Limit = 1 }, TestActors.Person).Value!;
        Assert.Equal(onStdout["nextCursor"]!.GetValue<string>(), written.Value["nextCursor"]!.GetValue<string>());

        var second = Path.Combine(_folder, $"{subject}-{format}-second.txt");
        var cursor = written.Value["nextCursor"]!.GetValue<string>();
        var next = SubjectQueryCommand.Run(Request(subject) with { Limit = 1, Cursor = cursor, Out = second, Format = format }, TestActors.Person);
        Assert.True(next.Succeeded, next.Refusal?.Message);
        Assert.Single(Lines(second, format));
        Assert.NotEqual(Lines(path, format)[0], Lines(second, format)[0]);

        var every = Path.Combine(_folder, $"{subject}-{format}-all.txt");
        var whole = SubjectQueryCommand.Run(Request(subject) with { Out = every, Format = format }, TestActors.Person);
        Assert.True(whole.Succeeded, whole.Refusal?.Message);
        Assert.Equal(total, Lines(every, format).Length);
        Assert.Equal(total, whole.Value!["out"]!["rows"]!.GetValue<int>());
        Assert.Null(whole.Value["nextCursor"]);
        Assert.Equal(Lines(path, format)[0], Lines(every, format)[0]);
        Assert.Equal(Lines(second, format)[0], Lines(every, format)[1]);

        var fromCursor = Path.Combine(_folder, $"{subject}-{format}-tail.txt");
        var tail = SubjectQueryCommand.Run(Request(subject) with { Cursor = cursor, Out = fromCursor, Format = format }, TestActors.Person);
        Assert.Equal(total - 1, Lines(fromCursor, format).Length);
        Assert.Equal(total - 1, tail.Value!["out"]!["rows"]!.GetValue<int>());
    }

    [Fact]
    public void WordsWritesTheLimitedPageToo()
    {
        var corpus = Path.Combine(_folder, "words.tsv");
        File.WriteAllText(corpus, "aaa\t5\nbbb\t4\nccc\t3\nddd\t2\neee\t1\n", new UTF8Encoding(false));
        SubjectQueryRequest Words(string? path, int? limit, string? cursor = null, string format = "words") =>
            new(null, "words", Where: "tokens > 0", In: "corpus:" + corpus, Limit: limit, Cursor: cursor, Out: path, Format: path is null ? null : format);

        foreach (var format in new[] { "words", "tsv", "jsonl" })
        {
            var path = Path.Combine(_folder, "w-" + format);
            var page = SubjectQueryCommand.Run(Words(path, 2, format: format), TestActors.Person);
            Assert.True(page.Succeeded, page.Refusal?.Message);
            Assert.Equal(2, Lines(path, format).Length);
            Assert.Equal(2, page.Value!["out"]!["rows"]!.GetValue<int>());
            Assert.Equal(5, page.Value["total"]!.GetValue<int>());
            var cursor = page.Value["nextCursor"]!.GetValue<string>();
            Assert.Equal(SubjectQueryCommand.Run(Words(null, 2), TestActors.Person).Value!["nextCursor"]!.GetValue<string>(), cursor);

            var rest = Path.Combine(_folder, "r-" + format);
            var tail = SubjectQueryCommand.Run(Words(rest, null, cursor, format), TestActors.Person);
            Assert.Equal(3, Lines(rest, format).Length);
            Assert.Null(tail.Value!["nextCursor"]);

            var every = Path.Combine(_folder, "a-" + format);
            Assert.True(SubjectQueryCommand.Run(Words(every, null, format: format), TestActors.Person).Succeeded);
            Assert.Equal(5, Lines(every, format).Length);
        }
    }

    [Fact]
    public void CorpusFormsWritesTheLimitedPageToo()
    {
        var corpus = Path.Combine(_folder, "forms.tsv");
        File.WriteAllText(corpus, "aaa\t5\nbbb\t4\nccc\t3\nddd\t2\neee\t1\n", new UTF8Encoding(false));
        var page = Path.Combine(_folder, "forms-page.jsonl");
        var cut = CorpusQueryCommand.Forms(new CorpusFormsRequest(corpus, "tokens > 0", Limit: 2, Out: page), TestActors.Person);
        Assert.True(cut.Succeeded, cut.Refusal?.Message);
        Assert.Equal(2, File.ReadAllLines(page).Length);
        Assert.Equal(2, cut.Value!.RowsWritten!.Words);
        Assert.Equal(5, cut.Value.Matched);
        var tail = Path.Combine(_folder, "forms-tail.jsonl");
        var rest = CorpusQueryCommand.Forms(new CorpusFormsRequest(corpus, "tokens > 0", Cursor: cut.Value.NextCursor, Out: tail), TestActors.Person);
        Assert.Equal(3, File.ReadAllLines(tail).Length);
        Assert.Contains("ccc", File.ReadAllLines(tail)[0], StringComparison.Ordinal);
        var every = Path.Combine(_folder, "forms-all.jsonl");
        Assert.True(CorpusQueryCommand.Forms(new CorpusFormsRequest(corpus, "tokens > 0", Out: every), TestActors.Person).Succeeded);
        Assert.Equal(5, File.ReadAllLines(every).Length);
        Assert.True(rest.Succeeded);
    }

    [Fact]
    public void ATakenOutFileIsRefusedBeforeTheProjectIsRead()
    {
        var taken = Path.Combine(_folder, "taken.tsv");
        File.WriteAllText(taken, "kept");

        var outcome = SubjectQueryCommand.Run(
            new SubjectQueryRequest(null, "words", Path.Combine(_folder, "absent.fwdata"), Out: taken), TestActors.Person);

        Assert.Contains("--force", outcome.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal("kept", File.ReadAllText(taken));
    }

    [Fact]
    public void AWordComesBackInTheFormItWasAskedInNotDecomposed()
    {
        var composed = "\u0b95\u0bca\U0001D11E".Normalize(NormalizationForm.FormC);
        var corpus = Path.Combine(_folder, "nfc.tsv");
        File.WriteAllText(corpus, composed + "\t3\n", new UTF8Encoding(false));

        var answer = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "words", Where: "tokens > 0", In: "corpus:" + corpus, Select: "form"), TestActors.Person);

        Assert.True(answer.Succeeded, answer.Refusal?.Message);
        var form = (string)answer.Value!["rows"]!.AsArray().Single()!["form"]!;
        Assert.Equal(composed, form);
    }
}
