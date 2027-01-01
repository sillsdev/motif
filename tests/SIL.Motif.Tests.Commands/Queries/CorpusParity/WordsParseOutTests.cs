using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Tests.Commands.Review;
using SIL.Motif.Tests.QueryScale;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands;

/// <summary>Wire parity for streamed <c>query words +parse --out</c> across TSV, JSONL, sorting, filtering, paging, approved marks, lexicon kinds and <c>--vs</c>.</summary>
public sealed class WordsParseOutParityTests
{
    private static readonly JsonSerializerOptions RawJsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static SubjectQueryRequest Request(CorpusParityFixture f, string? select = "form,tokens,parse.state,readings,+parse",
        string? where = null, string? sort = null, string? vs = null, int? limit = null, string? cursor = null, string[]? twin = null) =>
        new(null, "words", At: "file:" + f.Grammar("now"), Where: where, Select: select, Sort: sort,
            Limit: limit ?? 200, Cursor: cursor, In: "corpus:" + f.Corpus(), Vs: vs, Twin: twin);

    private static Func<CorpusFormsRequest, SIL.Motif.Contract.Commands.CommandOutcome<CorpusFormsResponse>> Engine(CorpusParityFixture f) =>
        forms => f.Forms(forms with
        {
            At = null,
            Vs = null,
            GrammarPath = QueryState.FilePathOf(forms.At),
            BaselineGrammarPath = QueryState.FilePathOf(forms.Vs),
        });

    [Theory]
    [InlineData("tsv", "form,tokens,parse.state,readings,+parse", null, null)]
    [InlineData("jsonl", "form,tokens,parse.state,readings,+parse", null, null)]
    [InlineData("tsv", "form,tokens,parse.state,readings,+parse", "tokens > 4", "form:desc")]
    [InlineData("jsonl", "form,tokens,parse.state,readings,+parse", "tokens > 4", "readings:desc")]
    [InlineData("tsv", "form,parse.state,+parse", null, "parse.state:asc")]
    [InlineData("jsonl", "+parse", null, null)]
    [InlineData("tsv", "form,shape,syllables,cause,morph-seq,ambiguity,+parse", "tokens > 3", null)]
    [InlineData("jsonl", "form,shape,syllables,cause,morph-seq,ambiguity,+parse", "tokens > 3", null)]
    [InlineData("tsv", "form,tokens,parse.state,change.kind,vs.parse.state,vs.readings,+parse", null, "change.kind")]
    [InlineData("jsonl", "form,tokens,parse.state,change.kind,vs.parse.state,vs.readings,+parse", null, "change.kind")]
    [InlineData("tsv", "form,twin.form,twin.parse.state,+parse", CorpusParityFixture.Suffix, null)]
    [InlineData("jsonl", "form,twin.form,twin.parse.state,+parse", CorpusParityFixture.Suffix, null)]
    [InlineData("tsv", null, null, null)]
    [InlineData("jsonl", null, null, null)]
    [InlineData("tsv", "form,+parse", "tokens > 999999", null)]
    [InlineData("jsonl", "form,+parse", "tokens > 999999", null)]
    public void StreamedOutBytesMatchNonOutAnswerExactly(string format, string? select, string? where, string? sort)
    {
        using var f = new CorpusParityFixture();
        var vs = select is not null && select.Contains("vs.", StringComparison.Ordinal) ? "file:" + f.Grammar("base") : null;
        var twin = select is not null && select.Contains("twin.", StringComparison.Ordinal) ? new[] { "$1il" } : null;
        var request = Request(f, select, where, sort, vs, limit: 200, twin: twin) with { ProjectPath = "p.fwdata" };

        var expectedOutcome = WordsSubject.Run(request, null, TestActors.Person, default, Engine(f));
        Assert.True(expectedOutcome.Succeeded, expectedOutcome.Refusal?.Message);
        var expected = expectedOutcome.Value!;

        // Reset cache so cold-build maxWords.reused matches on both sides of the byte-parity check.
        if (Directory.Exists(f.Cache)) Directory.Delete(f.Cache, true);
        var outPath = Path.Combine(f.Folder, $"out.{format}");
        var outOutcome = WordsSubject.Run(request with { Limit = null }, new SubjectOut(outPath, format, true), TestActors.Person, default, Engine(f));
        Assert.True(outOutcome.Succeeded, outOutcome.Refusal?.Message);
        var actualAnswer = outOutcome.Value!;

        var expectedRows = expected["rows"]!.AsArray().Select(row => row!.AsObject()).ToList();
        Assert.Equal(expectedRows.Count, actualAnswer["out"]!["rows"]!.GetValue<int>());
        Assert.Null(actualAnswer["rows"]);

        var actualText = File.ReadAllText(outPath, Encoding.UTF8);
        var expectedText = ExpectedFileText(expected, expectedRows, format, select);
        Assert.Equal(expectedText, actualText);
    }

    [Theory]
    [InlineData("tsv")]
    [InlineData("jsonl")]
    public void LimitAndCursorProduceSameRowsAsFullOutAndMatchNonOutCursor(string format)
    {
        using var f = new CorpusParityFixture();
        var request = Request(f, "form,tokens,parse.state,+parse", sort: "tokens:desc", limit: 3) with { ProjectPath = "p.fwdata" };

        var nonOutPage1 = WordsSubject.Run(request, null, TestActors.Person, default, Engine(f)).Value!;
        var cursor1 = nonOutPage1["nextCursor"]!.GetValue<string>();
        // Finish the one-time failed-word retry so fullOut and p1Out both read a settled cache (same maxWords.reused).
        _ = WordsSubject.Run(request, null, TestActors.Person, default, Engine(f));

        var fullPath = Path.Combine(f.Folder, $"full.{format}");
        var page1Path = Path.Combine(f.Folder, $"page1.{format}");
        var page2Path = Path.Combine(f.Folder, $"page2.{format}");

        var fullOut = WordsSubject.Run(request with { Limit = null }, new SubjectOut(fullPath, format, true), TestActors.Person, default, Engine(f)).Value!;
        var p1Out = WordsSubject.Run(request, new SubjectOut(page1Path, format, true, Limit: 3), TestActors.Person, default, Engine(f)).Value!;
        Assert.Equal(cursor1, p1Out["nextCursor"]!.GetValue<string>());
        var p2Out = WordsSubject.Run(request with { Limit = null, Cursor = cursor1 }, new SubjectOut(page2Path, format, true), TestActors.Person, default, Engine(f)).Value!;
        Assert.Null(p2Out["nextCursor"]);

        var fullLines = File.ReadAllLines(fullPath);
        var p1Lines = File.ReadAllLines(page1Path);
        var p2Lines = File.ReadAllLines(page2Path);
        Assert.Equal(4, p1Lines.Length);
        Assert.Equal<string>(fullLines, [.. p1Lines, .. p2Lines.Skip(1)]);
        Assert.Equal(fullLines.Length - 1, fullOut["out"]!["rows"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("tsv")]
    [InlineData("jsonl")]
    public void ApprovedMarkAndLexiconKindsArePreservedInStreamedOut(string format)
    {
        using var f = new CorpusParityFixture();
        var approved = CorpusParityFixture.Fused;
        var allomorph = approved.Replace("a", "c");
        var catalog = CorpusParityFixture.Catalog().WithApproved([("tofauti", [ApprovedAnalysisKey.Of([(allomorph, approved, null)])])]);

        var outPath = Path.Combine(f.Folder, $"approved.{format}");
        var request = Request(f, "form,parse.state,+parse", where: "form is tofauti") with { ProjectPath = "p.fwdata" };
        var outcome = WordsSubject.Run(request with { Limit = null }, new SubjectOut(outPath, format, true), TestActors.Person, default,
            forms => CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = QueryState.FilePathOf(forms.At) }, TestActors.Person, null, default, f.Builder, f.Cache, catalog: catalog));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);

        var lines = File.ReadAllLines(outPath);
        Assert.Equal(2, lines.Length);
        JsonNode parse = format == "jsonl"
            ? JsonNode.Parse(lines[1])!["parse"]!
            : JsonNode.Parse(lines[1].Split('\t')[2])!;
        var readings = parse["readings"]!.AsArray();
        Assert.Single(readings, r => (bool)r!["approved"]!);
        Assert.Single(readings, r => !(bool)r!["approved"]!);
        var kinds = readings.SelectMany(r => r!["morphs"]!.AsArray()).Select(m => (string)m!["lexicon"]!["kind"]!).ToHashSet();
        Assert.Contains(MorphKinds.Stem, kinds);
        Assert.Contains(MorphKinds.Derivational, kinds);
    }

    [Theory]
    [InlineData("tsv", "form,vs.parse.state,vs.parse.state,vs.readings")]
    [InlineData("jsonl", "form,vs.parse.state,vs.parse.state,vs.readings")]
    [InlineData("tsv", "form,twin.form,twin.form")]
    [InlineData("jsonl", "form,twin.form,twin.form")]
    public void DuplicateNestedSelectColumnsDeduplicateLikeNonOutPick(string format, string select)
    {
        using var f = new CorpusParityFixture();
        var vs = select.Contains("vs.", StringComparison.Ordinal) ? "file:" + f.Grammar("base") : null;
        var twin = select.Contains("twin.", StringComparison.Ordinal) ? new[] { "$1il" } : null;
        var where = twin is null ? null : CorpusParityFixture.Suffix;
        var request = Request(f, select, where, vs: vs, limit: 200, twin: twin) with { ProjectPath = "p.fwdata" };

        var expected = WordsSubject.Run(request, null, TestActors.Person, default, Engine(f)).Value!;
        var expectedRows = expected["rows"]!.AsArray().Select(row => row!.AsObject()).ToList();

        // Reset cache so cold-build maxWords.reused matches on both sides of the byte-parity check.
        if (Directory.Exists(f.Cache)) Directory.Delete(f.Cache, true);
        var outPath = Path.Combine(f.Folder, $"dedup.{format}");
        var outcome = WordsSubject.Run(request with { Limit = null }, new SubjectOut(outPath, format, true), TestActors.Person, default, Engine(f));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);

        var actualText = File.ReadAllText(outPath, Encoding.UTF8);
        Assert.Equal(ExpectedFileText(expected, expectedRows, format, select), actualText);
    }

    [Fact]
    public void MidStreamCancellationAndNonIoExceptionsAbandonTempFileAndLeaveNoTarget()
    {
        using var f = new CorpusParityFixture();
        var outPath = Path.Combine(f.Folder, "canceled.tsv");
        using var cts = new CancellationTokenSource();
        var reads = 0;
        var request = Request(f, "form,+parse") with { ProjectPath = "p.fwdata", Limit = null };

        Assert.Throws<OperationCanceledException>(() => WordsSubject.Run(request, new SubjectOut(outPath, "tsv", true), TestActors.Person, cts.Token, forms =>
        {
            var real = Engine(f)(forms);
            var wrapped = new CountingRowList(real.Value!.Rows, () => { if (++reads == 2) cts.Cancel(); });
            return SIL.Motif.Contract.Commands.CommandOutcome<CorpusFormsResponse>.Success(real.Value! with { Rows = wrapped });
        }));

        Assert.False(File.Exists(outPath));
        Assert.Empty(Directory.GetFiles(f.Folder, "*.tmp"));

        var streamFailPath = Path.Combine(f.Folder, "failed-stream.tsv");
        Assert.Throws<InvalidOperationException>(() => SubjectFiles.TryWriteStream(streamFailPath, true, null, TestActors.Person, stream =>
        {
            stream.Write("partial"u8);
            throw new InvalidOperationException("boom");
        }, out _, out _));

        Assert.False(File.Exists(streamFailPath));
        Assert.Empty(Directory.GetFiles(f.Folder, "*.tmp"));
    }

    [Fact]
    public void StreamedOutUsesLazyRowsAndDoesNotMaterializeSkippedRows()
    {
        using var f = new CorpusParityFixture();
        var outPath = Path.Combine(f.Folder, "paged.tsv");
        bool? lazyFlag = null;
        var built = 0;
        var request = Request(f, "form,+parse", limit: 2) with { ProjectPath = "p.fwdata" };

        var outcome = WordsSubject.Run(request, new SubjectOut(outPath, "tsv", true, Limit: 2), TestActors.Person, default, forms =>
        {
            lazyFlag = forms.LazyRows;
            var real = Engine(f)(forms);
            var orig = real.Value!.Rows;
            var wrapped = new CountingRowList(orig, () => built++);
            return SIL.Motif.Contract.Commands.CommandOutcome<CorpusFormsResponse>.Success(real.Value! with { Rows = wrapped });
        });

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.True(lazyFlag);
        Assert.Equal(2, built);
    }

    private sealed class CountingRowList(IReadOnlyList<CorpusFormRow> inner, Action onRead) : IReadOnlyList<CorpusFormRow>
    {
        public CorpusFormRow this[int index] { get { onRead(); return inner[index]; } }
        public int Count => inner.Count;
        public IEnumerator<CorpusFormRow> GetEnumerator() { for (var i = 0; i < inner.Count; i++) yield return this[i]; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static string ExpectedFileText(JsonObject expectedAnswer, List<JsonObject> rows, string format, string? rawSelect)
    {
        var sb = new StringBuilder();
        if (format == "jsonl")
        {
            var header = new JsonObject { ["type"] = "header" };
            foreach (var pair in expectedAnswer.Where(pair => pair.Key != "rows")) header[pair.Key] = pair.Value?.DeepClone();
            sb.Append(header.ToJsonString(RawJsonOptions)).Append('\n');
            foreach (var row in rows)
            {
                var typed = new JsonObject { ["type"] = "row" };
                foreach (var pair in row) typed[pair.Key] = pair.Value?.DeepClone();
                sb.Append(typed.ToJsonString(RawJsonOptions)).Append('\n');
            }
            return sb.ToString();
        }
        var columns = rows.Count > 0
            ? rows[0].Select(pair => pair.Key).ToList()
            : [.. (SubjectEngine.SplitList(rawSelect) is { Count: > 0 } chosen ? chosen.Select(SubjectNaming.CamelCase) : ReadSubjects.Words.DefaultSelect.Select(SubjectNaming.CamelCase))];
        if (rows.Count == 0 && rawSelect is not null && rawSelect.Contains("+parse", StringComparison.Ordinal))
        {
            var plain = SubjectEngine.SplitList(rawSelect).Where(t => !t.StartsWith('+')).Select(SubjectNaming.CamelCase).ToList();
            if (plain.Count == 0) plain = [.. ReadSubjects.Words.DefaultSelect.Select(SubjectNaming.CamelCase)];
            plain.Add("parse");
            columns = plain;
        }
        sb.Append(string.Join('\t', columns)).Append('\n');
        foreach (var row in rows)
            sb.Append(string.Join('\t', columns.Select(col =>
                col == WordsAnswer.ParsePreset && row[col] is { } parses
                    ? parses.ToJsonString(RawJsonOptions)
                    : SubjectRunner.Cell(row[col], ';')))).Append('\n');
        return sb.ToString();
    }
}

/// <summary>Scale and memory bounds for <c>query words +parse --out</c> on tens and hundreds of thousands of word types.</summary>
[Collection(BudgetedWorkCollection.Name)]
public sealed class WordsParseOutScaleTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("words-parse-out-scale").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private sealed class SyntheticBuilder(string parentFolder, int parsedCount, int readingsPerParsed, int msaCount) : IRealizesIndexBuilder
    {
        public string Identity => $"synthetic-{parsedCount}-{readingsPerParsed}-{msaCount}".PadRight(24, '0');

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var dir = Directory.CreateDirectory(Path.Combine(parentFolder, "batch-" + Guid.NewGuid().ToString("N"))).FullName;
            var path = Path.Combine(dir, "analyses.jsonl");
            var msaIds = Enumerable.Range(0, msaCount).Select(i => new Guid(i + 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1).ToString("D")).ToArray();
            var formIds = Enumerable.Range(0, msaCount).Select(i => new Guid(i + 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2).ToString("D")).ToArray();
            using var writer = new StreamWriter(path, false, new UTF8Encoding(false), 1 << 16);
            for (var index = 0; index < words.Count; index++)
            {
                var word = words[index];
                var parsed = index < parsedCount;
                writer.Write("{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":");
                writer.Write(index.ToString(CultureInfo.InvariantCulture));
                writer.Write(",\"word\":\"");
                writer.Write(word);
                writer.Write("\",\"elapsedMs\":0,\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"analyses\":[");
                if (parsed)
                {
                    for (var r = 0; r < readingsPerParsed; r++)
                    {
                        if (r > 0) writer.Write(',');
                        writer.Write("{\"morphs\":[");
                        for (var m = 0; m < 3; m++)
                        {
                            if (m > 0) writer.Write(',');
                            var idIdx = (index + r + m) % msaCount;
                            writer.Write("{\"form\":\"");
                            writer.Write(formIds[idIdx]);
                            writer.Write("\",\"msa\":\"");
                            writer.Write(msaIds[idIdx]);
                            writer.Write("\",\"inflType\":null,\"guessedString\":null}");
                        }
                        writer.Write("],\"morphSpans\":{\"morphemes\":[");
                        var pos = 0;
                        var part = Math.Max(1, word.Length / 3);
                        for (var m = 0; m < 3; m++)
                        {
                            if (m > 0) writer.Write(',');
                            var end = m == 2 ? word.Length : Math.Min(word.Length, pos + part);
                            var piece = word[pos..end];
                            writer.Write("{\"item\":");
                            writer.Write(m.ToString(CultureInfo.InvariantCulture));
                            writer.Write(",\"reason\":null,\"rule\":null,\"spans\":[{\"offsets\":[");
                            writer.Write(pos.ToString(CultureInfo.InvariantCulture));
                            writer.Write(',');
                            writer.Write(end.ToString(CultureInfo.InvariantCulture));
                            writer.Write("],\"segments\":[");
                            writer.Write(pos.ToString(CultureInfo.InvariantCulture));
                            writer.Write(',');
                            writer.Write(end.ToString(CultureInfo.InvariantCulture));
                            writer.Write("],\"text\":\"");
                            writer.Write(piece);
                            writer.Write("\"}]}");
                            pos = end;
                        }
                        writer.Write("],\"segmentCount\":");
                        writer.Write(word.Length.ToString(CultureInfo.InvariantCulture));
                        writer.Write(",\"surface\":\"");
                        writer.Write(word);
                        writer.Write("\",\"unattributed\":[]}}");
                    }
                }
                writer.Write("],\"unavailable\":[]}\n");
            }
            return path;
        }
    }

    private static MorphCatalog BuildCatalog(int msaCount)
    {
        var rows = new List<LexiconAnalysis>(msaCount);
        for (var i = 0; i < msaCount; i++)
        {
            var msa = new Guid(i + 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1).ToString("D");
            var entry = new Guid(i + 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3).ToString("D");
            var senseId = new Guid(i + 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 4).ToString("D");
            var kind = (i % 3) switch { 0 => MorphKinds.Inflectional, 1 => MorphKinds.Stem, _ => MorphKinds.Derivational };
            var senses = new[] { new LexiconSense(senseId, new Dictionary<string, string?> { ["en"] = "gloss" + i }) };
            rows.Add(new LexiconAnalysis(msa, entry, kind, "head" + i, kind == MorphKinds.Stem ? "stem" : "affix", senses,
                Category: kind == MorphKinds.Derivational ? null : "N",
                FromCategory: kind == MorphKinds.Derivational ? "V" : null,
                ToCategory: kind == MorphKinds.Derivational ? "N" : null));
        }
        return MorphCatalog.From(rows, "en");
    }

    [Theory]
    [InlineData(90_000, 33_000, 3, "tsv", 450)]
    [InlineData(90_000, 33_000, 3, "jsonl", 450)]
    public void PlusParseOutStreamsLargeCorporaWellBelowBudget(int totalTypes, int parsedTypes, int readingsPerParsed, string format, int maxPeakMb) =>
        RunScaleCase(totalTypes, parsedTypes, readingsPerParsed, format, maxPeakMb);

    [SlowScaleFact]
    [Trait("Category", "SlowScale")]
    public void PlusParseOutStreamsTwoHundredEightyThousandTypesWellBelowBudget() =>
        RunScaleCase(280_000, 100_000, 3, "tsv", 780);

    private void RunScaleCase(int totalTypes, int parsedTypes, int readingsPerParsed, string format, int maxPeakMb)
    {
        const int msaCount = 1_000;
        var corpusPath = Path.Combine(_folder, $"corpus-{totalTypes}.tsv");
        using (var writer = new StreamWriter(corpusPath, false, new UTF8Encoding(false), 1 << 16))
        {
            for (var i = 0; i < totalTypes; i++)
            {
                writer.Write("word");
                writer.Write(i.ToString("D6", CultureInfo.InvariantCulture));
                writer.Write('\t');
                writer.Write((totalTypes - i).ToString(CultureInfo.InvariantCulture));
                writer.Write('\n');
            }
        }
        var grammarPath = Path.Combine(_folder, "grammar.fwdata");
        File.WriteAllText(grammarPath, "grammar");
        var outPath = Path.Combine(_folder, $"out-{totalTypes}.{format}");
        var cacheRoot = Path.Combine(_folder, $"cache-{totalTypes}");
        var catalog = BuildCatalog(msaCount);
        var builder = new SyntheticBuilder(_folder, parsedTypes, readingsPerParsed, msaCount);
        var request = new SubjectQueryRequest("p.fwdata", "words", "file:" + grammarPath, Select: "form,tokens,parse.state,readings,+parse", In: "corpus:" + corpusPath, MaxWords: "all");

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var before = GC.GetTotalMemory(true);

        using var peak = new HeapPeak();
        using var budget = new BudgetedWork(maxPeakMb * (1L << 20));
        var outcome = WordsSubject.Run(request, new SubjectOut(outPath, format, true), TestActors.Person, default,
            forms => CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = grammarPath }, TestActors.Person, null, default, builder, cacheRoot, catalog: catalog));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var peakAboveStartMb = (peak.Peak - before) >> 20;
        var heldMb = (GC.GetTotalMemory(true) - before) >> 20;
        var fileMb = new FileInfo(outPath).Length >> 20;
        output.WriteLine($"format={format}, types={totalTypes}, parsed={parsedTypes}, readings={readingsPerParsed}: peakAboveStart={peakAboveStartMb} MB, held={heldMb} MB, file={fileMb} MB");
        Assert.Equal(totalTypes, outcome.Value!["out"]!["rows"]!.GetValue<int>());
        Assert.Equal(0, outcome.Value!["readingsInfo"]?["notParsed"]?.GetValue<int>() ?? 0);
        Assert.True(peakAboveStartMb < maxPeakMb, $"Peak managed memory above start was {peakAboveStartMb} MB (expected < {maxPeakMb} MB)");
    }
}
