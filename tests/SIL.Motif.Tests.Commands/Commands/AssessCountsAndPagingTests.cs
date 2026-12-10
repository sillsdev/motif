using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Trait("MotifTestLevel", "Unit")]
public sealed class AssessCountsAndPagingTests
{
    private static AssessmentWordResult Word(string word, string outcome, params string?[][] readings) =>
        new(word, outcome, outcome is "timed-out" or "capped" or "memory-capped", "Search completed", 1, null)
        {
            Morphology = new ParseWordEvidence("s", 0, word, 1, false, false, false,
                readings.Select(reading => new ParseAnalysis(reading.Select(guess =>
                    new ParseMorph("form", null, null, guess)).ToArray())).ToArray(), []),
        };

    private static readonly string?[] Identified = [null, null];
    private static readonly string?[] WithGuess = [null, "?baga"];

    private static AssessmentWordResult[] Fixture() =>
    [
        Word("kaon", "analysed", Identified),
        Word("a+baga", "analysed", WithGuess),
        Word("mixed", "analysed", WithGuess, Identified),
        Word("zzz", "no-analysis"),
        Word("slow", "timed-out"),
        Word("big", "capped"),
        Word("memory", "memory-capped"),
        Word("bad", "skipped"),
    ];

    [Fact]
    public void CountsSplitOutcomesAndSeparateAcceptedFromGuessOnly()
    {
        var counts = AssessmentCounts.Of(Fixture());

        Assert.Equal(new AssessmentCounts(8, 3, 1, 1, 2, 1, Accepted: 2, GuessOnly: 1), counts);
    }

    [Fact]
    public void RecordedWordsUseTheSameStopCountsAsTheAssessmentResponse()
    {
        var recorded = new[]
        {
            new AssessedWord("finished", "no-analysis", []),
            new AssessedWord("time", "timed-out", []),
            new AssessedWord("cap", "capped", []),
            new AssessedWord("memory", "memory-capped", []),
            new AssessedWord("invalid", "skipped", []),
        };
        var responseRows = recorded.Select(word => Word(word.Word, word.Outcome));
        var expected = AssessmentCounts.Of(responseRows);

        Assert.Equal(expected, AssessSummary.Counts(recorded));
        Assert.Equal(1, expected.TimedOut);
        Assert.Equal(2, expected.Capped);
        Assert.Equal(expected.Words, expected.Analysed + expected.NoAnalysis + expected.TimedOut + expected.Capped + expected.Skipped);
        Assert.Equal(1, expected.Skipped);
    }

    [Fact]
    public void TheResponseCarriesCountsInItsJson()
    {
        var response = new AssessCommandResponse(null!, null!, [], "") { Words = Fixture() };

        var json = JsonNode.Parse(ProjectionJson.Serialize(response))!;

        Assert.Equal(2, json["counts"]!["accepted"]!.GetValue<int>());
        Assert.Equal(1, json["counts"]!["guessOnly"]!.GetValue<int>());
        Assert.Equal(2, json["counts"]!["capped"]!.GetValue<int>());
        var page = AssessSummary.Page(response, 0, 25, false);
        Assert.Equal(2, page["counts"]!["capped"]!.GetValue<int>());
    }

    [Fact]
    public void ThePageAndTheFullJsonNameTheWordsThatStoppedAtALimit()
    {
        var response = new AssessCommandResponse(null!, null!, ["a-1"], "") { Words = Fixture(), Measurements = [new ProducedAssessmentReference("a-1", "ParseTime", "inv")] };

        // The page shows only the first word, yet names every stopped word, with the limit that stopped each.
        var page = AssessSummary.Page(response, 0, 1, false);
        Assert.Equal(3, page["stoppedWords"]!["total"]!.GetValue<int>());
        Assert.Equal(["slow", "big", "memory"], page["stoppedWords"]!["words"]!.AsArray().Select(row => row!["word"]!.GetValue<string>()));
        Assert.Equal(3, AssessSummary.Full(response)["stoppedWords"]!["total"]!.GetValue<int>());
        Assert.Null(AssessSummary.Page(new AssessCommandResponse(null!, null!, [], "") { Words = [Word("kaon", "analysed", Identified)] }, 0, 25, false)["stoppedWords"]);
    }

    [Fact]
    public void TheStoppedWordsAreCappedAtTheFirstTwentyFiveAndTheTotalStaysExact()
    {
        var many = Enumerable.Range(0, 40).Select(index => Word("slow" + index, "capped")).ToArray();

        var stopped = AssessSummary.Stopped(many)!;

        Assert.Equal(40, stopped.Total);
        Assert.Equal(AssessSummary.StoppedWordsShown, stopped.Words.Count);
        Assert.Equal("slow0", stopped.Words[0].Word);
    }

    private static AssessCommandResponse Big(int count) => new(null!, null!, ["a-1"], "")
    {
        Words = Enumerable.Range(0, count).Select(index => Word("w" + index, index % 3 == 0 ? "no-analysis"
            : "analysed", index % 2 == 0 ? WithGuess : Identified)).ToArray(),
        Measurements = [new ProducedAssessmentReference("a-1", "ParseTime", "inv")],
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AssessWithNoLimitFillsTheReadBudgetAndPagesToEveryWord(bool detailed)
    {
        const int words = 1000;
        var response = Big(words);
        var seen = new List<string>();
        var offset = 0;
        var pages = 0;
        while (true)
        {
            var page = AssessSummary.Page(response, offset, null, detailed);
            Assert.True(SIL.Motif.Contract.Query.Subjects.ReadBudget.EmittedBytes(page) <= SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes,
                "an assess page with no limit must fit the 8 KB read budget");
            Assert.Equal(words, page["total"]!.GetValue<int>());
            var rows = page["words"]!.AsArray();
            Assert.NotEmpty(rows);
            seen.AddRange(rows.Select(row => row!["word"]!.GetValue<string>()));
            pages++;
            if (page["nextCursor"] is not { } next) break;
            Assert.True(SIL.Motif.Contract.Responses.ResultPaging.TryOffset(next.GetValue<string>(), out offset));
        }

        Assert.True(pages > 1, "a thousand words must not fit one 8 KB page");
        Assert.Equal(Enumerable.Range(0, words).Select(index => "w" + index), seen);
        Assert.Equal(7, AssessSummary.Page(response, 0, 7, detailed)["words"]!.AsArray().Count);
    }

    [Fact]
    public void AStoredAssessmentWithNoLimitFillsTheReadBudgetAndPagesToEveryWord()
    {
        var recorded = Enumerable.Range(0, 800).Select(index => new AssessedWord("stored" + index, "no-analysis", [])).ToArray();
        var seen = 0;
        var offset = 0;
        while (true)
        {
            var page = AssessSummary.PageStored("a-1", recorded, offset, null, detailed: false);
            Assert.True(SIL.Motif.Contract.Query.Subjects.ReadBudget.EmittedBytes(page) <= SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes);
            seen += page["words"]!.AsArray().Count;
            if (page["nextCursor"] is not { } next) break;
            Assert.True(SIL.Motif.Contract.Responses.ResultPaging.TryOffset(next.GetValue<string>(), out offset));
        }

        Assert.Equal(800, seen);
        Assert.True(offset > 0);
    }

    [Fact]
    public void AConcisePageSaysShowingXOfNAndHowToReadTheRest()
    {
        var page = AssessSummary.Page(Big(97), offset: 0, limit: 25, detailed: false);

        Assert.Equal("showing 1-25 of 97", page["showing"]!.GetValue<string>());
        Assert.Equal(25, page["words"]!.AsArray().Count);
        Assert.Equal(SIL.Motif.Contract.Responses.ResultPaging.Cursor(25), page["nextCursor"]!.GetValue<string>());
        Assert.Equal("a-1", page["assessment"]!.GetValue<string>());
        Assert.Equal(97, page["counts"]!["words"]!.GetValue<int>());
    }

    [Fact]
    public void ALaterPageStartsWhereTheOffsetSaysAndTheLastPageHasNoNext()
    {
        var page = AssessSummary.Page(Big(97), offset: 75, limit: 25, detailed: false);

        Assert.Equal("showing 76-97 of 97", page["showing"]!.GetValue<string>());
        Assert.Equal("w75", page["words"]![0]!["word"]!.GetValue<string>());
        Assert.Null(page["nextCursor"]);
    }

    [Fact]
    public void TheFullJsonEqualsASerialBuildNodeForNodeIncludingWorkShares()
    {
        var response = Big(1500);
        response = response with
        {
            Words = response.Words.Select((word, index) => word with
            {
                ParserWork = 10 + index % 7, BaselineWorkUnits = 5 + index % 11,
            }).ToArray(),
        };

        var parallel = AssessSummary.Full(response, degree: 8)["words"]!.AsArray();
        var serial = AssessSummary.Full(response, degree: 1)["words"]!.AsArray();

        Assert.Equal(response.Words.Select(word => word.Word),
            parallel.Select(node => node!["word"]!.GetValue<string>()));
        Assert.NotNull(parallel[3]!["workSharePercent"]);
        Assert.NotNull(parallel[3]!["workSharePointsDelta"]);
        Assert.Equal(serial.Select(node => node!.ToJsonString()), parallel.Select(node => node!.ToJsonString()));
    }

    [Fact]
    public void AConcisePageStaysSmallForAThousandWords()
    {
        var page = AssessSummary.Page(Big(1000), offset: 0, limit: 25, detailed: false);

        Assert.True(page.ToJsonString().Length < 8 * 1024, page.ToJsonString().Length.ToString());
    }

    [Fact]
    public void AConciseRowNamesTheOutcomeAndWhetherTheReadingWasAcceptedOrGuessed()
    {
        var rows = AssessSummary.Page(new AssessCommandResponse(null!, null!, [], "") { Words = Fixture() },
            0, 25, false)["words"]!.AsArray();

        Assert.Equal("accepted", rows[0]!["reading"]!.GetValue<string>());
        Assert.Equal("guess-only", rows[1]!["reading"]!.GetValue<string>());
        Assert.Equal("no-analysis", rows[3]!["outcome"]!.GetValue<string>());
        Assert.Null(rows[3]!["reading"]);
    }

    [Fact]
    public void AConciseRowOmitsParserWorkAndNamesWhichLimitStoppedIt()
    {
        var words = new[]
        {
            Word("kaon", "analysed", Identified) with { ParserWork = 1_200 },
            Word("big", "capped") with { ParserWork = 20_000_000 },
            Word("slow", "timed-out"),
        };

        var rows = AssessSummary.Page(new AssessCommandResponse(null!, null!, [], "") { Words = words },
            0, 25, false)["words"]!.AsArray();

        Assert.Null(rows[0]!["parserWork"]);
        Assert.Null(rows[0]!["stoppedBy"]);
        Assert.Equal("work-limit", rows[1]!["stoppedBy"]!.GetValue<string>());
        Assert.Null(rows[1]!["parserWork"]);
        Assert.Equal("time-safety-net", rows[2]!["stoppedBy"]!.GetValue<string>());
        Assert.Null(rows[2]!["parserWork"]);
    }

    [Fact]
    public void AStoppedWordNamesTheLimitFromItsOutcomeAndEvidenceTogetherAndASkippedWordHasNoWork()
    {
        ParseWordEvidence Evidence(bool capped, bool timedOut) =>
            new("s", 0, "w", 1, capped, timedOut, false, [], []);
        var words = new[]
        {
            Word("a", "analysed") with { Morphology = Evidence(true, false), ParserWork = 9 },
            Word("b", "analysed") with { Morphology = Evidence(false, true) },
            Word("c", "capped") with { Morphology = Evidence(false, true) },
            Word("d", "analysed") with { Morphology = Evidence(true, true) },
            Word("e", "skipped") with { ParserWork = 0 },
        };

        var rows = AssessSummary.Page(new AssessCommandResponse(null!, null!, [], "") { Words = words },
            0, 25, false)["words"]!.AsArray();

        Assert.Equal("work-limit", rows[0]!["stoppedBy"]!.GetValue<string>());
        Assert.Equal("time-safety-net", rows[1]!["stoppedBy"]!.GetValue<string>());
        Assert.Equal("both", rows[2]!["stoppedBy"]!.GetValue<string>());
        Assert.Equal("both", rows[3]!["stoppedBy"]!.GetValue<string>());
        Assert.Null(rows[4]!["stoppedBy"]);
        Assert.Null(rows[4]!["parserWork"]);
    }

    [Fact]
    public void ADetailedPageAddsReadingsForTheRowsOfThatPageOnly()
    {
        var page = AssessSummary.Page(Big(100), offset: 0, limit: 5, detailed: true);

        var rows = page["words"]!.AsArray();
        Assert.Equal(5, rows.Count);
        Assert.All(rows, row => Assert.NotNull(row!["morphology"]));
    }

    private static string Temp(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), "motif-words-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void AWordsFileHoldsOneWordPerLineAndBlankLinesAreDropped()
    {
        var path = Temp("kaon\n\n  baga  \r\nlakaw\n");
        try
        {
            var outcome = WordListFile.Resolve(null, path);

            Assert.True(outcome.Succeeded);
            Assert.Equal(["kaon", "baga", "lakaw"], outcome.Value!);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void WordsAloneOrNeitherPassThrough()
    {
        Assert.Equal(["a"], WordListFile.Resolve(["a"], null).Value!);
        Assert.Empty(WordListFile.Resolve(null, null).Value!);
    }

    [Fact]
    public void ARefusalNamesAMissingEmptyOrDoubledWordList()
    {
        var empty = Temp("\n  \n");
        try
        {
            Assert.Equal("assess.words-file-unreadable",
                WordListFile.Resolve(null, Path.Combine(Path.GetTempPath(), "motif-nope.txt")).Refusal!.Code);
            Assert.Equal("assess.words-file-empty", WordListFile.Resolve(null, empty).Refusal!.Code);
            Assert.Equal("assess.words-ambiguous", WordListFile.Resolve(["a"], empty).Refusal!.Code);
        }
        finally { File.Delete(empty); }
    }
}
