using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Screen;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Commands.Screen;

/// <summary>The interim backend maps each parse-index status to a screen outcome, and the summary counts them by band, reason and token.</summary>
public sealed class ScreenMappingTests
{
    private static IndexedAnalysis Reading() => new([new IndexedMorph("f", "m")]);

    private static RealizesParseIndex Fixture() => new(new Dictionary<string, IndexedWord>(StringComparer.Ordinal)
    {
        ["parses"] = new(IndexedStatus.Ok, [Reading()]),
        ["parses-twice"] = new(IndexedStatus.Ok, [Reading(), Reading()]),
        ["none"] = new(IndexedStatus.Ok, []),
        ["capped-with-reading"] = new(IndexedStatus.Capped, [Reading()]),
        ["capped-bare"] = new(IndexedStatus.Capped, []),
        ["slow"] = new(IndexedStatus.TimedOut, []),
        ["odd"] = new(IndexedStatus.Unsegmentable, []),
        ["lost"] = new(IndexedStatus.Failed, []),
    });

    [Fact]
    public void EachIndexStatusMapsToYesNoOrUnknownWithTheStatusAsTheReason()
    {
        string[] words = ["parses", "parses-twice", "none", "capped-with-reading", "capped-bare", "slow", "odd", "lost", "never-indexed"];
        var rows = FullParseScreenSource.Map(Fixture(), words);

        Assert.Equal(words, rows.Select(row => row.Word));
        Assert.Equal(Enumerable.Range(0, words.Length), rows.Select(row => row.Index));
        Assert.Equal(
            [("yes", null), ("yes", null), ("no", null), ("undecided", "capped"), ("undecided", "capped"), ("undecided", "timed-out"),
                ("undecided", "unsegmentable"), ("undecided", "failed"), ("undecided", "failed")],
            rows.Select(row => (row.Outcome, row.Reason)));
        Assert.All(rows, row => Assert.Empty(row.Segmentations));
    }

    [Theory]
    [InlineData(0, "1")]
    [InlineData(1, "1")]
    [InlineData(2, "2-4")]
    [InlineData(4, "2-4")]
    [InlineData(5, "5-19")]
    [InlineData(19, "5-19")]
    [InlineData(20, "20-99")]
    [InlineData(99, "20-99")]
    [InlineData(100, "100+")]
    [InlineData(123456, "100+")]
    public void FrequencyBandsHaveTheDocumentedEdges(long tokens, string band) => Assert.Equal(band, ScreenSummarizer.BandOf(tokens));

    [Fact]
    public void TypesTokensBandsAndUnknownReasonsAreCountedFromTheCorpusFrequencies()
    {
        ScreenWord[] corpus =
        [
            new("a", 1), new("b", 3), new("c", 150), new("d", 7), new("e", 2), new("f", 40), new("g", 1),
        ];
        var rows = FullParseScreenSource.Map(new RealizesParseIndex(new Dictionary<string, IndexedWord>
        {
            ["a"] = new(IndexedStatus.Ok, [Reading()]),
            ["b"] = new(IndexedStatus.Ok, []),
            ["c"] = new(IndexedStatus.Ok, [Reading()]),
            ["d"] = new(IndexedStatus.Capped, []),
            ["e"] = new(IndexedStatus.Capped, []),
            ["f"] = new(IndexedStatus.Unsegmentable, []),
            ["g"] = new(IndexedStatus.Ok, []),
        }), [.. corpus.Select(word => word.Form)]);

        var (types, tokens, undecided, bands) = ScreenSummarizer.Count(rows, corpus);

        Assert.Equal(new ScreenCounts(2, 2, 3), types);
        Assert.Equal(new ScreenCounts(151, 4, 49), tokens);
        Assert.Equal([new ScreenUndecidedReason("capped", 2, 9), new ScreenUndecidedReason("unsegmentable", 1, 40)], undecided);
        Assert.Equal(["1", "2-4", "5-19", "20-99", "100+"], bands.Select(band => band.Band));
        Assert.Equal(new ScreenCounts(1, 1, 0), bands[0].Types);
        Assert.Equal(new ScreenCounts(0, 1, 1), bands[1].Types);
        Assert.Equal(new ScreenCounts(0, 0, 1), bands[2].Types);
        Assert.Equal(new ScreenCounts(0, 0, 1), bands[3].Types);
        Assert.Equal(new ScreenCounts(1, 0, 0), bands[4].Types);
        Assert.Equal(new ScreenCounts(150, 0, 0), bands[4].Tokens);
        Assert.Equal(types.MayParse, bands.Sum(band => band.Types.MayParse));
        Assert.Equal(tokens.Undecided, bands.Sum(band => band.Tokens.Undecided));
    }

    [Fact]
    public void TheStatementSaysMayParseCannotParseAndUndecidedByReasonAndNeverCovered()
    {
        var statement = ScreenSummarizer.Statement(FullParseScreenSource.Name, new ScreenCounts(2, 1, 2), new ScreenCounts(5, 1, 2),
            [new ScreenUndecidedReason("capped", 1, 1), new ScreenUndecidedReason("unsegmentable", 1, 1)]);

        Assert.Contains("may parse 2 (5 tokens)", statement);
        Assert.Contains("cannot parse 1 (1 tokens)", statement);
        Assert.Contains("undecided 2 (2 tokens) (by reason: capped 1, unsegmentable 1)", statement);
        Assert.Contains("interim: full parse", statement);
        Assert.DoesNotContain("cover", statement, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheCorpusDigestIgnoresOrderAndChangesWithAFrequency()
    {
        var first = ScreenSummarizer.CorpusDigest([new("a", 1), new("b", 2)]);
        Assert.Equal(first, ScreenSummarizer.CorpusDigest([new("b", 2), new("a", 1)]));
        Assert.NotEqual(first, ScreenSummarizer.CorpusDigest([new("a", 1), new("b", 3)]));
        Assert.StartsWith("sha256:", first);
    }

    [Fact]
    public void ARowSetOfAnotherLengthThanTheCorpusIsRefusedAsAProgrammingError() =>
        Assert.Throws<ArgumentException>(() => ScreenSummarizer.Count([], [new ScreenWord("a", 1)]));

    private static readonly ScreenWord[] TwoWords = [new("a", 1), new("b", 1)];

    [Fact]
    public void ARepeatedRowIndexIsRefusedFromAnyBackend() =>
        Assert.Throws<ArgumentException>(() => ScreenSummarizer.Count(
            [new(0, "a", ScreenOutcomes.Yes, null, []), new(0, "a", ScreenOutcomes.No, null, [])], TwoWords));

    [Fact]
    public void ARowIndexOutsideTheCorpusIsRefusedFromAnyBackend() =>
        Assert.Throws<ArgumentException>(() => ScreenSummarizer.Count(
            [new(0, "a", ScreenOutcomes.Yes, null, []), new(5, "b", ScreenOutcomes.No, null, [])], TwoWords));
}
