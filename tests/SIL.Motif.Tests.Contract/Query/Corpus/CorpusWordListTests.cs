using System.Text;
using SIL.Motif.Contract.Query.Corpus;
using Xunit;

namespace SIL.Motif.Tests.Contract.Query.Corpus;

public sealed class CorpusWordListTests
{
    private static string Row(string form, int count, string state) => form + "\t" + count + "\t" + state;

    [Fact]
    public void ATsvWithAHeaderNamesItsColumnsAndKeepsTheParseState()
    {
        var corpus = CorpusWordList.ParseTsv(string.Join("\n", "form\ttokens\tstate", Row("kaon", 5, "parsed"), Row("kaonan", 3, "unparsed"), Row("baha", 2, "")));
        Assert.Equal(["baha", "kaon", "kaonan"], corpus.Words.Select(word => word.Form).ToArray());
        Assert.Equal((3, 10L), (corpus.TypeCount, corpus.TokenCount));
        Assert.Equal(["parsed"], corpus.Row(corpus.Words[1]).Get("parse.state"));
        Assert.Empty(corpus.Row(corpus.Words[0]).Get("parse.state"));
    }

    [Fact]
    public void ATsvWithoutAHeaderTakesFormAndCount_AndAMissingCountIsOne()
    {
        var corpus = CorpusWordList.ParseTsv("# note\n\nkaon\t4\nbaha\n");
        Assert.Equal((1L, 4L), (corpus.Words[0].Tokens, corpus.Words[1].Tokens));
        Assert.Null(corpus.Words[1].ParseState);
    }

    [Theory]
    [InlineData("na\t3\nsi\t1\n", true)]
    [InlineData("na\t3\nsi\n", false)]
    [InlineData("word\nna\n", false)]
    [InlineData("word\ttokens\nna\t4\n", true)]
    public void ACorpusHasCountsOnlyWhenEveryLineGaveOne(string tsv, bool counted) =>
        Assert.Equal(counted, CorpusWordList.ParseTsv(tsv).HasCounts);

    [Fact]
    public void AThirdColumnWithoutAHeaderIsRefusedNamingTheLayout()
    {
        var failure = Assert.Throws<CorpusFormatException>(() => CorpusWordList.ParseTsv("kaon\t4\nabc\t3\ttext1\n", source: "words.tsv"));
        Assert.Contains("words.tsv line 2", failure.Message);
        Assert.Contains("word<TAB>count", failure.Message);
    }

    [Fact]
    public void ATypesFileWithThreeColumnsAndNoHeaderIsRefusedListingTheShapesAnExampleAndTheHint()
    {
        var failure = Assert.Throws<CorpusFormatException>(() => CorpusWordList.ParseTsv("kaon\t7\ttext1,text2\n", source: "types.tsv"));
        Assert.Contains("types.tsv line 1", failure.Message);
        Assert.Contains("this line has 3", failure.Message);
        Assert.Contains("Hint: put a header row first", failure.Message);
        Assert.Contains(CorpusWordList.AcceptedShapes, failure.Message);
        Assert.Contains("e.g. \"na<TAB>576392\"", failure.Message);
        Assert.Contains("every other column is ignored", failure.Message);
    }

    [Fact]
    public void ATypesFileWithAHeaderNamingWordAndTokensIgnoresItsSourcesColumn()
    {
        var corpus = CorpusWordList.ParseTsv("word\ttokens\tsources\nkaon\t7\ttext1,text2\n");
        Assert.Equal(1, corpus.TypeCount);
        Assert.Equal(7, corpus.TokenCount);
        Assert.Null(corpus.Words[0].ParseState);
        Assert.Null(corpus.Words[0].LedgerState);
    }

    [Fact]
    public void ALedgerReadsItsStateColumnOnlyAndIgnoresOtherColumnsWhateverTheyHold()
    {
        var corpus = CorpusWordList.ParseTsv("word\ttokens\tstate\texpected_readings\tclass\tevidence\tprovenance\tgrammar_revision\n" +
            "na\t5\tUnverified\t\tAccepted\tMaybe\tledger2.tsv:2 (parsed)\td37e\n");
        Assert.True(corpus.TryGet("na", out var word));
        Assert.Equal("Unverified", word.LedgerState);
        Assert.Null(word.ParseState);
    }

    [Fact]
    public void AHeaderWithoutAStateColumnIgnoresAThirdColumn()
    {
        var corpus = CorpusWordList.ParseTsv("form\tcount\tsource\nabc\t3\ttext1\n");
        Assert.Null(corpus.Words[0].ParseState);
    }

    [Fact]
    public void EveryLedgerStateReadsAsALedgerStateAndNotAParseState()
    {
        var rows = LedgerStates.All.Select((state, i) => $"w{i}\t{i + 1}\t{state}\t\t\t\t\trev");
        var corpus = CorpusWordList.ParseTsv("word\ttokens\tstate\texpected_readings\tclass\tevidence\tprovenance\tgrammar_revision\n" + string.Join("\n", rows));
        Assert.Equal(LedgerStates.All.Count, corpus.TypeCount);
        for (var i = 0; i < LedgerStates.All.Count; i++)
        {
            Assert.True(corpus.TryGet($"w{i}", out var word));
            Assert.Equal(LedgerStates.All[i], word.LedgerState);
            Assert.Null(word.ParseState);
        }
    }

    [Fact]
    public void AnUnknownStateIsRefusedListingEveryValidState()
    {
        var failure = Assert.Throws<CorpusFormatException>(() => CorpusWordList.ParseTsv("word\ttokens\tstate\nabc\t1\tMaybe\n", source: "l.tsv"));
        Assert.Contains("l.tsv line 2", failure.Message);
        foreach (var state in new[] { "approved", "parsed", "unparsed" }.Concat(LedgerStates.All)) Assert.Contains(state, failure.Message);
        Assert.Contains(CorpusWordList.AcceptedShapes, failure.Message);
    }

    [Fact]
    public void AnUnknownStateUnderAHeaderIsRefusedWithItsLine()
    {
        var failure = Assert.Throws<CorpusFormatException>(() => CorpusWordList.ParseTsv("form\tcount\tstate\nabc\t1\ttext1\n", source: "words.tsv"));
        Assert.Contains("words.tsv line 2", failure.Message);
        Assert.Contains("'text1'", failure.Message);
    }

    [Fact]
    public void ABadCountNamesTheLine()
    {
        var failure = Assert.Throws<CorpusFormatException>(() => CorpusWordList.ParseTsv("kaon\t3\nbaha\tmany\n", source: "words.tsv"));
        Assert.Contains("words.tsv line 2", failure.Message);
    }

    [Fact]
    public void FormsAreNfcAndEqualFormsMerge_AndCaseFoldingIsAnOption()
    {
        var decomposed = "káon";
        var corpus = CorpusWordList.ParseTsv($"{decomposed}\t2\n{decomposed.Normalize(NormalizationForm.FormC)}\t3\nKaon\t1\n");
        Assert.Equal(["Kaon", "káon"], corpus.Words.Select(word => word.Form).ToArray());
        Assert.Equal(5, corpus.Words[1].Tokens);
        var folded = CorpusWordList.ParseTsv("Kaon\t1\nkaon\t4\n", new CorpusOptions(FoldCase: true));
        Assert.Equal([("kaon", 5L)], folded.Words.Select(word => (word.Form, word.Tokens)).ToArray());
    }

    [Fact]
    public void AFolderIsTokenisedOnLettersAndMarks_AndCountsTypesAndTokens()
    {
        var folder = Directory.CreateTempSubdirectory("corpus-test").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "a.txt"), "Kaon, kaon! 12 kaonan baha; káon\n");
            File.WriteAllText(Path.Combine(folder, "b.txt"), "baha 'baha'");
            File.WriteAllText(Path.Combine(folder, "skip.md"), "ignored");
            var corpus = CorpusWordList.Load(folder);
            Assert.Equal(new[] { ("Kaon", 1L), ("baha", 3L), ("kaon", 1L), ("kaonan", 1L), ("káon", 1L) },
                corpus.Words.Select(word => (word.Form, word.Tokens)).ToArray());
            Assert.Equal(7, corpus.TokenCount);
            Assert.Equal(["kaon", "baha"], CorpusWordList.Tokenize("Kaon baha", foldCase: true).ToArray());
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void ApostrophesAndHyphensBetweenLettersStayInTheWord_AndHyphensCanBeSplit()
    {
        const string text = "ng'ombe ng\u2019ombe ng\u02BCombe 'quoted' a-b -x y- well-known";
        Assert.Equal(["ng'ombe", "ng\u2019ombe", "ng\u02BCombe", "quoted", "a-b", "x", "y", "well-known"], CorpusWordList.Tokenize(text).ToArray());
        Assert.Equal(["a", "b", "well", "known"], CorpusWordList.Tokenize("a-b well-known", splitHyphens: true).ToArray());
    }

    [Fact]
    public void RowsCarryTheFormsSourceColumns()
    {
        var corpus = CorpusWordList.ParseTsv("kaonan\t7\n");
        var row = corpus.Row(corpus.Words[0]);
        Assert.Equal(["kaonan"], row.Get("form"));
        Assert.Equal(["7"], row.Get("tokens"));
        Assert.Equal(["CVVCVC"], row.Get("shape"));
        Assert.Equal(["3"], row.Get("syllables"));
        Assert.Equal(["ka"], row.Get("initial:2"));
        Assert.Equal(["an"], row.Get("final:2"));
        Assert.Empty(row.Get("final:8"));
    }

    [Fact]
    public void SegmentationIsApproximateUnlessASegmentFileListsGraphemes_LongestMatchWins()
    {
        var plain = CorpusWordList.ParseTsv("ngana\t1\n");
        Assert.Equal("approximate", plain.SegmentationLabel);
        Assert.Equal(["n", "g", "a", "n", "a"], plain.Row(plain.Words[0]).Segments.ToArray());

        var segments = CorpusSegments.Parse("# digraphs\nng, ngg\tch\n\n");
        var corpus = CorpusWordList.ParseTsv("nggana\t1\nngana\t1\n", new CorpusOptions(Segments: segments));
        Assert.Equal("segment-file", corpus.SegmentationLabel);
        Assert.Equal(["ch", "ng", "ngg"], segments.Graphemes.ToArray());
        Assert.Equal(["ng", "a", "n", "a"], corpus.Row(corpus.Words[0]).Segments.ToArray());
        Assert.Equal(["ngg", "a", "n", "a"], corpus.Row(corpus.Words[1]).Segments.ToArray());
        Assert.Equal(["ngg"], corpus.Row(corpus.Words[1]).Get("initial:1"));
    }

    [Fact]
    public void AWeightsFileIsOneObjectOfFormToCountAndNormalisesLikeAnyList()
    {
        var corpus = CorpusWordList.ParseWeights("{\"Kaon\":5,\"kaon\":2,\"baha\":0,\"lis\":3}", new CorpusOptions(FoldCase: true));
        Assert.Equal(["kaon", "lis"], corpus.Words.Select(word => word.Form).ToArray());
        Assert.Equal((2, 10L), (corpus.TypeCount, corpus.TokenCount));
        Assert.True(CorpusWordList.IsWeightsFile("x.WEIGHTS.JSON"));
        Assert.Throws<CorpusFormatException>(() => CorpusWordList.ParseWeights("[\"kaon\"]"));
        Assert.Throws<CorpusFormatException>(() => CorpusWordList.ParseWeights("{\"kaon\":1.5}"));
        Assert.Throws<CorpusFormatException>(() => CorpusWordList.ParseWeights("{\"kaon\":"));
    }

    [Fact]
    public void LoadManySumsFormsAcrossSourcesAndReportsEachOnItsOwn()
    {
        var folder = Directory.CreateTempSubdirectory("sources").FullName;
        try
        {
            var a = Path.Combine(folder, "a.json");
            var b = Path.Combine(folder, "b.tsv");
            File.WriteAllText(a, "{\"kaon\":4,\"baha\":1}");
            File.WriteAllText(b, "kaon\t3\nlis\t2\n");
            var corpus = CorpusWordList.LoadMany(CorpusWordList.SplitSources(a + "," + b), null, out var sources);
            Assert.Equal((3, 10L), (corpus.TypeCount, corpus.TokenCount));
            Assert.True(corpus.TryGet("kaon", out var kaon));
            Assert.Equal(7, kaon.Tokens);
            Assert.Equal([(a, "weights.json", 2, 5L), (b, "tsv", 2, 5L)], sources.Select(source => (source.Path, source.Kind, source.Types, source.Tokens)));
            Assert.Equal([a], CorpusWordList.SplitSources(a));
            Assert.Equal([a, b], CorpusWordList.SplitSources(a + "\n" + b));
        }
        finally { Directory.Delete(folder, true); }
    }
}
