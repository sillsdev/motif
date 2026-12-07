using System.Text.Json;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.Scripture;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class CorpusQueryCliTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("corpus-cli").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private string Write(string name, string text)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static (int Code, string Output, string Error) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = SIL.Motif.Cli.Program.Run(args, output, error, new Dictionary<string, string?>(), (_, _) => { });
        return (code, output.ToString(), error.ToString());
    }

    private static string Tsv(params (string Form, int Count)[] rows) =>
        "form\tcount\n" + string.Concat(rows.Select(row => row.Form + "\t" + row.Count + "\n"));

    private string Words() => Write("words.tsv", Tsv(("kaon", 5), ("kaonan", 3), ("kaonin", 1), ("baha", 2), ("bahaan", 4), ("lis", 1), ("lisan", 4)));

    private string ManyWords(int count) => Write("many.tsv", Tsv([.. Enumerable.Range(1, count).Select(i => ("w" + i.ToString("D3"), 1000 - i))]));

    [Fact]
    public void CorpusFormsRefusesAnUnknownWhereColumnListingTheValidOnes()
    {
        var (code, output, error) = Run("query", "--corpus", Words(), "forms", "--where", "nonsense = lost", "--json");
        Assert.NotEqual(0, code);
        Assert.Contains("form, tokens, parse.state", output + error);
    }

    [Fact]
    public void CorpusFormsOverTheDefaultLimitSaysItTruncatedAndTheCursorReadsTheRest()
    {
        var corpus = ManyWords(155);
        var (code, json, error) = Run("query", "--corpus", corpus, "forms", "--where", "tokens > 0", "--json");
        Assert.True(code == 0, error);
        using var first = JsonDocument.Parse(json);
        var root = first.RootElement;
        Assert.Equal(155, root.GetProperty("matched").GetInt32());
        Assert.Equal(100, root.GetProperty("rows").GetArrayLength());
        Assert.Equal(55, root.GetProperty("truncated").GetProperty("rows").GetInt32());
        var cursor = root.GetProperty("nextCursor").GetString()!;
        Assert.Equal(cursor, root.GetProperty("truncated").GetProperty("nextCursor").GetString());

        var (_, text, _) = Run("query", "--corpus", corpus, "forms", "--where", "tokens > 0");
        Assert.Contains("TRUNCATED: showing 100 of 155 words, 55 more. Next: repeat the command with --cursor " + cursor, text);

        var (_, rest, _) = Run("query", "--corpus", corpus, "forms", "--where", "tokens > 0", "--cursor", cursor, "--json");
        using var second = JsonDocument.Parse(rest);
        Assert.Equal(55, second.RootElement.GetProperty("rows").GetArrayLength());
        Assert.False(second.RootElement.TryGetProperty("truncated", out _));
        Assert.False(second.RootElement.TryGetProperty("nextCursor", out _));
        var seen = root.GetProperty("rows").EnumerateArray().Concat(second.RootElement.GetProperty("rows").EnumerateArray())
            .Select(row => row.GetProperty("form").GetString()).ToList();
        Assert.Equal(155, seen.Distinct().Count());
    }

    [Fact]
    public void OutWritesTheLimitedPageAndEveryMatchedRowWithNoLimit()
    {
        var corpus = ManyWords(155);
        var file = Path.Combine(_folder, "page.jsonl");
        var (code, json, error) = Run("query", "--corpus", corpus, "forms", "--where", "tokens > 0", "--limit", "10", "--out", file, "--json");
        Assert.True(code == 0, error);
        using var answer = JsonDocument.Parse(json);
        Assert.Equal(10, answer.RootElement.GetProperty("rows").GetArrayLength());
        Assert.Equal(10, answer.RootElement.GetProperty("rowsWritten").GetProperty("words").GetInt32());
        Assert.Equal(155, answer.RootElement.GetProperty("matched").GetInt32());
        var lines = File.ReadAllLines(file);
        Assert.Equal(10, lines.Length);
        Assert.Equal(answer.RootElement.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("form").GetString()),
            lines.Select(line => JsonDocument.Parse(line).RootElement.GetProperty("form").GetString()));

        var all = Path.Combine(_folder, "all.jsonl");
        var (whole, _, wholeError) = Run("query", "--corpus", corpus, "forms", "--where", "tokens > 0", "--out", all, "--json");
        Assert.True(whole == 0, wholeError);
        var everything = File.ReadAllLines(all);
        Assert.Equal(155, everything.Length);
        Assert.Equal(155, everything.Select(line => JsonDocument.Parse(line).RootElement.GetProperty("form").GetString()).Distinct().Count());

        var (again, _, refused) = Run("query", "--corpus", corpus, "forms", "--where", "tokens > 0", "--out", all, "--json");
        Assert.NotEqual(0, again);
        Assert.Contains("--force", refused + json);
    }

    [Fact]
    public void CorpusFormsThatFitSayNothingOfTruncation()
    {
        var (code, json, error) = Run("query", "--corpus", ManyWords(100), "forms", "--where", "tokens > 0", "--json");
        Assert.True(code == 0, error);
        using var document = JsonDocument.Parse(json);
        Assert.False(document.RootElement.TryGetProperty("truncated", out _));
        Assert.False(document.RootElement.TryGetProperty("nextCursor", out _));
    }

    [Fact]
    public void ABadCursorIsRefused()
    {
        var (code, _, error) = Run("query", "--corpus", ManyWords(3), "forms", "--where", "tokens > 0", "--cursor", "nonsense!");
        Assert.NotEqual(0, code);
        Assert.Contains("cursor", error);
    }

    [Fact]
    public void ApprovedIsAFlagOfCorpusFormsAndAMalformedFileIsRefusedWithItsLine()
    {
        var approved = Write("approved.jsonl", "{\"type\": \"kaon\", \"readings\": [{\"gloss\": \"k/a\", \"class\": \"correct\"}]}\nnot json\n");
        var (code, output, error) = Run("query", "--corpus", Words(), "forms", "--approved", approved, "--at", "file:" + Write("grammar.fwdata", "x"), "--json");
        Assert.NotEqual(0, code);
        Assert.Equal("", output);
        Assert.Contains("query.approved-invalid", error);
        Assert.Contains("Line 2", error);
    }

    [Fact]
    public void PairsPrintsAReadableTableWithNoProject()
    {
        var (code, output, error) = Run("query", "--corpus", Words(), "pairs", "--differ", "suffix");
        Assert.Equal(0, code);
        Assert.Equal("", error);
        Assert.Contains("7 types, 20 tokens, segmentation approximate", output);
        Assert.Contains("kaon > kaonan", output);
        Assert.Matches(@"an\s+3\s+11\s+8\s", output);
        Assert.DoesNotContain("TRUNCATED", output);
    }

    private string SourceProject(bool registered)
    {
        using var cache = pristine.NewScratch();
        if (registered) SeededSourceList.AddList(cache, new SeededSourceList.Item("W1", "Words", "", "word-list", null, null, "words.tsv"));
        else SeededSourceList.AddList(cache);
        var project = cache.ProjectId.Path;
        new FwDataProjectLoader().Save(cache);
        var corpora = Path.Combine(Path.GetDirectoryName(project)!, "corpora");
        Directory.CreateDirectory(corpora);
        File.Copy(Words(), Path.Combine(corpora, "words.tsv"), overwrite: true);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project), Directory.CreateTempSubdirectory("cli-baseline").FullName).Succeeded);
        return project;
    }

    [Fact]
    public void WithoutCorpusTheRegisteredSourceIsReadAndTheOutputSaysSo()
    {
        var project = SourceProject(registered: true);
        var words = Path.Combine(Path.GetDirectoryName(project)!, "corpora", "words.tsv");

        var pairs = Run("query", "pairs", "--project", project, "--differ", "suffix");
        Assert.Equal(0, pairs.Code);
        Assert.Contains($"corpus: {words} (from Sources: W1)", pairs.Output);

        var forms = Run("query", "corpus", "forms", "--project", project, "forms", "where", "form ~ \"kaon.*\"");
        Assert.Equal(0, forms.Code);
        Assert.Contains($"corpus: {words} (from Sources: W1)", forms.Output);
        Assert.Contains("kaonan", forms.Output);

        var named = Run("query", "corpus", "forms", "--corpus", "source:W1", "--project", project, "forms", "where", "form ~ \"kaon.*\"");
        Assert.Equal(0, named.Code);

        var given = Run("query", "corpus", "forms", "--corpus", words, "--project", project, "forms", "where", "form ~ \"kaon.*\"");
        Assert.DoesNotContain("from Sources", given.Output);
    }

    [Fact]
    public void WithNeitherCorpusNorSourceTheRefusalNamesTheFlagAndSourceAdd()
    {
        var project = SourceProject(registered: false);
        foreach (var run in new[]
        {
            Run("query", "pairs", "--project", project, "--differ", "suffix", "--json"),
            Run("query", "corpus", "forms", "--project", project, "forms", "where", "form ~ \"a\"", "--json"),
        })
        {
            Assert.Equal(1, run.Code);
            Assert.Contains("--corpus", run.Error);
            Assert.Contains("source add", run.Error);
        }
    }

    [Fact]
    public void JsonIsVersionedAndHavingSelectsBases()
    {
        var (code, output, _) = Run("query", "--corpus", Words(), "pairs", "--differ", "suffix", "--having", "an,in", "--json");
        Assert.Equal(0, code);
        using var json = JsonDocument.Parse(output);
        var root = json.RootElement;
        Assert.Equal("motif.query.pairs.v1", root.GetProperty("schema").GetString());
        Assert.Equal(["kaon"], root.GetProperty("bases").EnumerateArray().Select(b => b.GetProperty("base").GetString()!).ToArray());
        Assert.False(root.GetProperty("truncation").GetProperty("truncated").GetBoolean());
        Assert.Equal("approximate", root.GetProperty("corpus").GetProperty("segmentation").GetString());
    }

    [Fact]
    public void FoldCaseAndSplitHyphensAreSwitchesAndFoldTheHavingValues()
    {
        var corpus = Write("fold.tsv", Tsv(("Kaon", 1), ("KAONAN", 2)));
        var (code, output, _) = Run("query", "--corpus", corpus, "--fold-case", "--split-hyphens", "pairs", "--differ", "suffix", "--having", "AN", "--json");
        Assert.Equal(0, code);
        using var json = JsonDocument.Parse(output);
        Assert.Equal(1, json.RootElement.GetProperty("pairCount").GetInt32());
    }

    [Fact]
    public void ATruncatedResultSaysSo()
    {
        var (_, output, _) = Run("query", "--corpus", Words(), "pairs", "--differ", "suffix", "--limit", "1");
        Assert.Contains("TRUNCATED: showing 1 of", output);
    }

    [Fact]
    public void RegexAndSegmentFileAndPrefixAreHonoured()
    {
        var segments = Write("seg.txt", "ng");
        var corpus = Write("w.tsv", Tsv(("ka", 1), ("kang", 2), ("maka", 1)));
        var (code, output, _) = Run("query", "--corpus", corpus, "pairs", "--differ", "suffix", "--x", "ng", "--segments", segments, "--max-x", "1", "--json");
        Assert.Equal(0, code);
        using var json = JsonDocument.Parse(output);
        Assert.Equal(["ng"], json.RootElement.GetProperty("xs").EnumerateArray().Select(x => x.GetProperty("x").GetString()!).ToArray());
        Assert.Equal("segment-file", json.RootElement.GetProperty("corpus").GetProperty("segmentation").GetString());
        var prefix = Run("query", "--corpus", corpus, "pairs", "--differ", "prefix");
        Assert.Contains("ma", prefix.Output);
    }

    [Fact]
    public void ALaneLedgerIsReadAsACorpusForAFormsQueryAndAnUnknownStateIsRefusedWithTheList()
    {
        var header = "word\ttokens\tstate\texpected_readings\tclass\tevidence\tprovenance\tgrammar_revision";
        string Line(string word, string state) => $"{word}\t3\t{state}\t\t\t\t\trev1";
        var ledger = Path.Combine(_folder, "ledger.tsv");
        File.WriteAllText(ledger, header + "\n" + string.Join("\n", new[] { "Expected", "Unverified", "Disposition", "Open", "Lost" }
            .Select((state, i) => Line("kaon" + new string('a', i), state))) + "\n");
        var forms = Run("query", "--corpus", ledger, "forms", "--where", "tokens > 0", "--json");
        Assert.Equal(0, forms.Code);
        Assert.Contains("kaonaaaa", forms.Output);

        var bad = Path.Combine(_folder, "bad-ledger.tsv");
        File.WriteAllText(bad, header + "\n" + Line("kaon", "Accepted") + "\n");
        var refused = Run("query", "--corpus", bad, "forms", "--where", "tokens > 0", "--json");
        Assert.Equal(1, refused.Code);
        Assert.Contains("query.corpus-unreadable", refused.Error);
        Assert.Contains("Unverified", refused.Error);
    }

    [Fact]
    public void ABadInvocationPrintsUsage_AnUnreadableCorpusAndABadPatternAreRefused()
    {
        Assert.Equal(1, Run("query", "--corpus", Words(), "pairs").Code);
        Assert.Contains("query pairs [--corpus", Run("query", "--corpus", Words(), "pairs").Error);
        Assert.Equal(0, Run("query", "pairs", "--corpus", Words(), "--differ", "suffix").Code);
        Assert.Equal(1, Run("query", "--corpus", Words(), "forms", "--differ", "suffix").Code);
        var missing = Run("query", "--corpus", Path.Combine(_folder, "nope.tsv"), "pairs", "--differ", "suffix", "--json");
        Assert.Equal(1, missing.Code);
        Assert.Contains("query.corpus-unreadable", missing.Error);
        var pattern = Run("query", "--corpus", Words(), "pairs", "--differ", "suffix", "--x", "(", "--json");
        Assert.Contains("query.corpus-invalid", pattern.Error);
        Assert.Contains("query.corpus-invalid", Run("query", "--corpus", Words(), "pairs", "--differ", "infix", "--json").Error);
    }

    [Fact]
    public void GroupByCauseAndRetireNeedAGrammarAndSayWhichFlag()
    {
        var (code, _, error) = Run("query", "--corpus", Words(), "forms", "--group-by", "cause", "--json");
        Assert.NotEqual(0, code);
        Assert.Contains("query.readings-needs-grammar", error);
        var (retireCode, retireOutput, retireError) = Run("query", "--corpus", Words(), "forms", "--at", "retire:msa:00000000-0000-0000-0000-000000000001,form:00000000-0000-0000-0000-000000000002", "--json");
        Assert.NotEqual(0, retireCode);
        Assert.Contains("--at", retireOutput + retireError);
    }

    [Fact]
    public void DraftStateNeedsAGrammarAndAProject()
    {
        var (code, output, error) = Run("query", "--corpus", Words(), "forms", "--at", "draft:merge", "--json");
        Assert.NotEqual(0, code);
        Assert.Contains("--project", output + error);
        var (noGrammarCode, noGrammarOutput, noGrammarError) = Run("query", "--corpus", Words(), "forms", "--at", "draft:merge", "--project", Write("p.fwdata", "x"), "--json");
        Assert.NotEqual(0, noGrammarCode);
        Assert.Contains("query.state-unavailable", noGrammarOutput + noGrammarError);
    }

    [Fact]
    public void AReadingsQueryWithNeitherWhereNorFlagIsStillUsageAndAnUnknownGroupIsRefused()
    {
        Assert.Equal(1, Run("query", "--corpus", Words(), "forms").Code);
        var (code, output, error) = Run("query", "--corpus", Words(), "forms", "--group-by", "word", "--at", "file:" + Write("g.json", "g"), "--json");
        Assert.NotEqual(0, code);
        Assert.Contains("cause", output + error);
    }

    [Fact]
    public void GroupByAColumnPrintsTheGroupsAndTotalsAndRepeatedCorpusFlagsAreOneCorpus()
    {
        var other = Write("more.weights.json", "{\"kaon\":10,\"zed\":2}");
        var (code, output, error) = Run("query", "--corpus", Words(), "--corpus", other, "forms", "--group-by", "syllables", "--sum", "tokens");
        Assert.Equal(0, code);
        Assert.Equal("", error);
        Assert.Contains("source " + other + " (weights.json): 2 types, 12 tokens", output);
        Assert.Contains("Totals: 8 types, 32 tokens", output);
        Assert.Contains("Groups by syllables", output);
        var (_, json, _) = Run("query", "--corpus", Words() + "," + other, "forms", "--group-by", "syllables", "--json");
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(2, root.GetProperty("corpus").GetProperty("sources").GetArrayLength());
        Assert.Equal(8, root.GetProperty("totals").GetProperty("types").GetInt32());
        Assert.Equal(32, root.GetProperty("totals").GetProperty("tokens").GetInt64());
        var first = root.GetProperty("groups").GetProperty("groups")[0];
        Assert.True(first.TryGetProperty("key", out _) && first.TryGetProperty("types", out _) && first.TryGetProperty("tokens", out _));
    }

    [Fact]
    public void SampleSeedAndWriteWordsWorkFromTheCommandLineAndWriteWordsNeedsForce()
    {
        var file = Path.Combine(_folder, "set.txt");
        var (code, output, _) = Run("query", "--corpus", Words(), "forms", "--sample", "3", "--seed", "5", "--write-words", file, "--with-counts");
        Assert.Equal(0, code);
        Assert.Contains("Sample: 3 of 7 matching words, seed 5", output);
        Assert.Contains("Wrote 3 words to " + file + " (form, count)", output);
        Assert.DoesNotContain("TRUNCATED", output);
        Assert.All(File.ReadAllLines(file), line => Assert.Equal(2, line.Split('\t').Length));
        var again = Run("query", "--corpus", Words(), "forms", "--sample", "3", "--write-words", file);
        Assert.NotEqual(0, again.Code);
        Assert.Contains("nothing was written", again.Output + again.Error);
        var asJson = Run("query", "--corpus", Words(), "forms", "--sample", "3", "--write-words", file, "--json");
        Assert.Contains("query.write-words-exists", asJson.Output + asJson.Error);
        Assert.Equal(0, Run("query", "--corpus", Words(), "forms", "--sample", "3", "--write-words", file, "--force").Code);
        Assert.Equal(3, File.ReadAllLines(file).Length);
        Assert.Equal(1, Run("query", "--corpus", Words(), "forms", "--sample", "many").Code);
        Assert.Equal(1, Run("query", "--corpus", Words(), "forms", "--seed", "x", "--sample", "2").Code);
    }

    [Fact]
    public void MorphSeqCountByAdjacentAndByMorphAreAcceptedAndNeedAGrammarOrARealizes()
    {
        var seq = Run("query", "--corpus", Words(), "forms", "where", "seq(a, b)", "--adjacent");
        Assert.NotEqual(0, seq.Code);
        Assert.Contains("Pass --at", seq.Output + seq.Error);
        var count = Run("query", "--corpus", Words(), "forms", "--count-by", "morph-seq", "--json");
        Assert.Contains("query.readings-needs-grammar", count.Output + count.Error);
        var byMorph = Run("query", "--corpus", Words(), "forms", "where", "form ~ a", "--by-morph", "--json");
        Assert.Contains("query.corpus-invalid", byMorph.Output + byMorph.Error);
        var other = Run("query", "--corpus", Words(), "forms", "--count-by", "other", "--json");
        Assert.Contains("query.corpus-invalid", other.Output + other.Error);
    }

    [Fact]
    public void RepeatedTwinTemplatesRewriteTheMatchesAndAMissingGroupIsRefused()
    {
        var twin = Run("query", "--corpus", Words(), "forms", "where", "form ~ \"^(ba)h\"", "--twin", "${1}X", "--twin", "$1Y", "--json");
        Assert.Equal(0, twin.Code);
        Assert.Contains("baX", twin.Output, StringComparison.Ordinal);
        Assert.Contains("baY", twin.Output, StringComparison.Ordinal);
        Assert.Contains("twin2", twin.Output, StringComparison.Ordinal);
        var missing = Run("query", "--corpus", Words(), "forms", "where", "form ~ \"^(ba)h\"", "--twin", "$2", "--json");
        Assert.NotEqual(0, missing.Code);
        Assert.Contains("query.twin-group-unknown", missing.Output + missing.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ForceIsASwitchSoItMayComeBeforeWhereOrLast()
    {
        var file = Path.Combine(_folder, "force.txt");
        Assert.Equal(0, Run("query", "--corpus", Words(), "forms", "--write-words", file, "where", "form ~ \"kaon.*\"").Code);
        var before = Run("query", "--corpus", Words(), "forms", "--force", "where", "form ~ \"bah.*\"", "--write-words", file);
        Assert.Equal(0, before.Code);
        Assert.Equal(["bahaan", "baha"], File.ReadAllLines(file));
        Assert.Equal(0, Run("query", "--corpus", Words(), "forms", "where", "form ~ \"lis.*\"", "--write-words", file, "--force").Code);
        Assert.Equal(["lisan", "lis"], File.ReadAllLines(file));
        Assert.NotEqual(0, Run("query", "--corpus", Words(), "forms", "where", "form ~ \"kaon.*\"", "--write-words", file, "--force", "false").Code);
    }

    [Fact]
    public void ARepeatedCorpusFlagOnAnotherVerbStaysLastWins()
    {
        var once = Run("corpus-open", "--project", Path.Combine(_folder, "p.fwdata"), "--corpus", "b", "--doc", "d", "--json");
        var twice = Run("corpus-open", "--project", Path.Combine(_folder, "p.fwdata"), "--corpus", "a", "--corpus", "b", "--doc", "d", "--json");
        Assert.Equal(once.Code, twice.Code);
        Assert.Equal(once.Output + once.Error, twice.Output + twice.Error);
    }

    [Theory]
    [InlineData("--grammar", "g.fwdata", "--at file:")]
    [InlineData("--baseline-grammar", "g.fwdata", "--vs")]
    [InlineData("--what-if-draft", "merge", "--at draft:")]
    [InlineData("--what-if-retire", "msa:00000000-0000-0000-0000-000000000001", "--at retire:")]
    public void ARemovedStateFlagIsRefusedNamingWhatItBecame(string flag, string value, string now)
    {
        var (code, output, error) = Run("query", "--corpus", Words(), "forms", flag, value, "--json");
        Assert.NotEqual(0, code);
        Assert.Contains("query.state-invalid", output + error);
        Assert.Contains(now, output + error);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("final")]
    public void AtAMorphPositionIsRefusedAsAGrammarState(string position)
    {
        var (code, output, error) = Run("query", "--corpus", Words(), "forms", "--at", position, "--group-by", "parse.state", "--json");
        Assert.NotEqual(0, code);
        Assert.Contains("query.state-invalid", output + error);
    }
}
