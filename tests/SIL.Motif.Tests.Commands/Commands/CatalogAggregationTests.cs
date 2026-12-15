using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Worker.Store;
using System.Text.Json;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class CatalogAggregationTests
{

    [Fact]
    public void OverviewTimingUsesMedianNearestRankAndSlowestWords()
    {
        var result = TimingAggregation.SummarizeWords(
        [
            new AssessedWord("a", "analysed", [], 10),
            new AssessedWord("b", "analysed", [], 20),
            new AssessedWord("c", "analysed", [], 30),
            new AssessedWord("d", "capped", [], 40) { IsIncomplete = true },
            new AssessedWord("e", "skipped", [], null),
        ], top: 2);

        Assert.Equal(25, result.MedianMs);
        Assert.Equal(40, result.Percentile95Ms);
        Assert.Equal(1, result.ParserWorkLimitedWordCount);
        Assert.Equal(["d", "c"], result.SlowestWords.Select(word => word.Word));
    }

    [Fact]
    public void OverviewTimingSummarizesParserWorkAndCarriesThemOnTheSlowestWords()
    {
        var result = TimingAggregation.SummarizeWords(
        [
            new AssessedWord("a", "analysed", [], 90) { ParserWork = 10 },
            new AssessedWord("b", "analysed", [], 20) { ParserWork = 20 },
            new AssessedWord("c", "analysed", [], 30) { ParserWork = 30 },
            new AssessedWord("d", "capped", [], 40) { IsIncomplete = true, ParserWork = 40 },
            new AssessedWord("e", "analysed", [], 50),
        ], top: 2);

        Assert.Equal(4, result.Work.MeasuredWordCount);
        Assert.Equal(100, result.Work.TotalParserWork);
        Assert.Equal(25, result.Work.MedianParserWork);
        Assert.Equal(40, result.Work.Percentile95ParserWork);
        Assert.Equal([(string?)"d", "c"], result.SlowestWords.Select(word => (string?)word.Word));
        Assert.Equal([(long?)40, 30], result.SlowestWords.Select(word => word.ParserWork));
    }

    [Fact]
    public void ASkippedWordWithAStoredWorkCountIsNotInTheWorkMedianP95OrWordCount()
    {
        AssessedWord[] words =
        [
            new("a", "analysed", [], 10) { ParserWork = 10 },
            new("b", "analysed", [], 20) { ParserWork = 20 },
            new("c", "analysed", [], 30) { ParserWork = 30 },
            new("never", "skipped", [], 5) { ParserWork = 1_000_000 },
        ];

        var overview = TimingAggregation.SummarizeWords(words, top: 4);
        var timingCommandWork = TimingAggregation.SummarizeWork(words.Select(TimingAggregation.WorkOf));

        foreach (var work in new[] { overview.Work, timingCommandWork })
        {
            Assert.Equal(3, work.MeasuredWordCount);
            Assert.Equal(60, work.TotalParserWork);
            Assert.Equal(20, work.MedianParserWork);
            Assert.Equal(30, work.Percentile95ParserWork);
        }
        Assert.Null(overview.SlowestWords.Single(word => word.Word == "never").ParserWork);
        Assert.Equal("c", overview.SlowestWords[0].Word);
    }

    [Fact]
    public void TheSlowestWordsHaveTheMostParserWorkThenTheMostTimeThenTheSpellingAndUncountedWordsComeLast()
    {
        var words = new[]
        {
            new AssessedWord("e", "analysed", [], 900),
            new AssessedWord("d", "analysed", [], 5) { ParserWork = 50 },
            new AssessedWord("c", "analysed", [], 7) { ParserWork = 50 },
            new AssessedWord("b", "analysed", [], 7) { ParserWork = 50 },
            new AssessedWord("f", "analysed", [], null) { ParserWork = 999 },
        };

        var slowest = TimingAggregation.SelectSlowestWords(words, 5);

        Assert.Equal(["b", "c", "d", "e"], slowest.Select(word => word.Word));
    }

    [Fact]
    public void WordWorkSummaryIsEmptyWhenNoWordRecordedAWorkCount()
    {
        var result = TimingAggregation.SummarizeWork([null, null]);

        Assert.Equal(0, result.MeasuredWordCount);
        Assert.Equal(0, result.TotalParserWork);
        Assert.Null(result.MedianParserWork);
        Assert.Null(result.Percentile95ParserWork);
    }

    [Fact]
    public void OverviewTimingUsesExactWordTimesForStatisticsAndSlowestOrdering()
    {
        AssessedWord[] words =
        [
            new("z", "analysed", [], 0) { ElapsedNs = 800_000 },
            new("a", "analysed", [], 0) { ElapsedNs = 200_000 },
            new("nanosecond-only", "analysed", [], null) { ElapsedNs = 500_000 },
            new("exact-zero", "analysed", [], 9) { ElapsedNs = 0 },
            new("missing", "skipped", [], null),
        ];

        var result = TimingAggregation.SummarizeWords(words, top: 4);

        Assert.Equal(4, result.MeasuredWordCount);
        Assert.Equal(0.35, result.MedianMs);
        Assert.Equal(0.8, result.Percentile95Ms);
        Assert.Equal(["z", "nanosecond-only", "a", "exact-zero"],
            result.SlowestWords.Select(word => word.Word));
        Assert.Equal([0.8, 0.5, 0.2, 0], result.SlowestWords.Select(word => (double)word.ElapsedMs));
    }

    [Fact]
    public void WordTimeUsesRecordedZeroAndFallsBackOnlyWhenNanosecondsAreMissing()
    {
        var exactZero = new AssessedWord("zero", "analysed", [], 9) { ElapsedNs = 0 };
        var legacyTime = new AssessedWord("legacy", "analysed", [], 7);
        var missing = new AssessedWord("missing", "skipped", [], null);

        Assert.Equal(0, TimingAggregation.WordTimeMs(exactZero));
        Assert.Equal(7, TimingAggregation.WordTimeMs(legacyTime));
        Assert.Null(TimingAggregation.WordTimeMs(missing));
    }

    [Fact]
    public void TimedOutApprovedWordIsUnknownRatherThanAViolation()
    {
        var word = new AssessedWord("approved-form", "analysed", [], 900)
        {
            ProjectStanding = ProjectStanding.Approved,
            IsIncomplete = true,
            ReadingGrades = ["no-opinion"],
            MissedApprovedCount = 1,
        };

        var result = OverviewMetrics.Build([word.Word], null, [word]);

        Assert.Equal(1, result.TextCoverage.UnknownWords);
        Assert.Equal(1, result.Accuracy.UnknownWords);
        Assert.Equal(0, result.Accuracy.Violations);
    }

    [Fact]
    public void OverviewCoverageSeparatesSameAndDifferentCompletedParses()
    {
        var same = new AssessedWord("same", "analysed", [], 10)
        {
            ProjectStanding = SIL.Motif.Contract.Responses.ProjectStanding.Candidate,
            Morphology = Parsed(1),
            ReadingGrades = [ReadingGrade.Candidate],
        };
        var different = new AssessedWord("different", "analysed", [], 20)
        {
            ProjectStanding = SIL.Motif.Contract.Responses.ProjectStanding.Approved,
            Morphology = Parsed(1),
            ReadingGrades = [ReadingGrade.NoOpinion],
        };

        var result = OverviewMetrics.Build([same.Word, different.Word], null, [same, different]);

        Assert.Equal(2, result.TextCoverage.ParsedWords);
        Assert.Equal((1, 1), (result.TextCoverage.SameWords, result.TextCoverage.DifferentWords));
    }

    [Fact]
    public void OverviewLookFirstUsesStoredLostWordsWarningsAndParserWorkLimitTimes()
    {
        static ParserReadingMorph Morph(string form, string key) => new(form, form, "v", null, false, null)
        {
            AllomorphId = "form-" + key,
            GrammaticalInfoId = "msa-" + key,
        };
        var kat = Morph("kat", "kat");
        var ja = Morph("ja-", "ja");
        var suffix = Morph("-a", "suffix");
        AssessmentWordResult Lost(string word, ParserReadingMorph distinctive) =>
            new(word, "no-analysis", false, "No parse", null, null)
        {
            ProjectStanding = ProjectStanding.Approved,
            StoredAnalyses = [new ParserReading([distinctive, suffix]) { StoredAnalysisOpinion = ReadingGrade.Approved }],
        };
        var limited = new AssessmentWordResult("limited", "capped", true, "INCOMPLETE — parsing did not finish (work limit)", 400, null);
        var different = new AssessmentWordResult("different", "analysed", false, "Completed", 10, null)
        {
            ProjectStanding = ProjectStanding.Candidate,
            Morphology = Parsed(1),
        };
        var approvedMorph = Morph("tabu", "stored") with { Gloss = "book", Entry = "stored entry" };
        var parserMorph = approvedMorph with
        {
            AllomorphId = "form-parser",
            GrammaticalInfoId = "msa-parser",
            Entry = "parser entry",
        };
        var approvedAnalysis = new ParserReading([approvedMorph])
        {
            StoredAnalysisId = "stored-analysis",
            StoredAnalysisOpinion = ReadingGrade.Approved,
            Identity = new ApprovedMorphology([new ApprovedMorph(
                approvedMorph.AllomorphId, approvedMorph.GrammaticalInfoId, null, [])]),
        };
        var differentEntry = new AssessmentWordResult("same-text", "analysed", false, "Completed", 10, null)
        {
            ProjectStanding = ProjectStanding.Approved,
            ExpectedAnalysis = approvedAnalysis,
            StoredAnalyses = [approvedAnalysis],
            StoredAnalysesAvailable = true,
            Readings = [new ParserReading([parserMorph])],
            ReadingGrades = [ReadingGrade.NoOpinion],
            Morphology = new ParseWordEvidence("v1", 0, "same-text", 10, false, false, false,
                [new ParseAnalysis([new ParseMorph(parserMorph.AllomorphId!, parserMorph.GrammaticalInfoId, null, null)])], []),
        };
        var warning = new GrammarWarning(GrammarDiagnosticLevel.Warning, "shared-morpheme",
            [new GrammarWarningPart("kat", GrammarWarningPartRole.Object)
            {
                Reach = new WarningReach(WarningWordsPath.Uses) { AllomorphIds = ["form-kat"] },
            }], [], "warning");

        var lost = new[]
        {
            Lost("walikata", kat), Lost("anakata", kat), Lost("wamekata", kat),
            Lost("hawajafika", ja), Lost("hatujaona", ja), Lost("hamjafika", ja),
        };
        var result = OverviewLookFirstBuilder.Build([.. lost, limited, different, differentEntry],
            [new AssessedWord("limited", "capped", [], 400) { ParserWork = 2_500 }], new GrammarCheckResponse([warning], true));

        Assert.Equal(["walikata", "anakata", "wamekata", "hawajafika", "hatujaona", "hamjafika"],
            result.ApprovedLostWords);
        Assert.Equal([("kat", 3, true), ("ja-", 3, false)],
            result.SharedLostMorphemes.Select(item => (item.Form, item.WordCount, item.NamedByWarning)));
        Assert.Equal(["limited"], result.ParserWorkLimitedWords);
        Assert.Equal(400d, result.ParserWorkLimitedWordTimeMs);
        Assert.Equal(2_500, result.ParserWorkLimitedWordParserWork);
        Assert.Equal(1, result.UnknownDifferentWordCount);
        Assert.Equal(["same-text"], result.ApprovedSameTextDifferentEntryWords);
        Assert.True(result.ApprovedSameTextDifferentEntryAvailable);
    }

    private static ParseWordEvidence Parsed(int readings) => new("v1", 0, "word", 1, false, false, false,
        Enumerable.Range(0, readings).Select(index => new ParseAnalysis(
            [new ParseMorph($"form-{index}", "v", null, null)])).ToArray(), []);

    [Fact]
    public void ComparePlacementRequiresEveryApprovedAnalysisAndUsesTimeoutAsUnknown()
    {
        var complete = CompareSemantics.Place(new CompareWordFacts(
            ProjectStanding.Approved, "analysed", false, Parsed(1), ["approved"], MissedApprovedCount: 0));
        var partial = CompareSemantics.Place(new CompareWordFacts(
            ProjectStanding.Approved, "analysed", false, Parsed(1), ["approved"], MissedApprovedCount: 1));
        var timeout = CompareSemantics.Place(new CompareWordFacts(
            ProjectStanding.Approved, "analysed", true, null, ["approved"], MissedApprovedCount: 1));
        var extra = CompareSemantics.Place(new CompareWordFacts(
            ProjectStanding.Approved, "analysed", false, Parsed(2), ["approved", "no-opinion"], MissedApprovedCount: 0));

        Assert.Equal(CompareColumnKind.Match, complete.Column);
        Assert.Equal(CompareColumnKind.NoMatch, partial.Column);
        Assert.Equal(CompareColumnKind.Timeout, timeout.Column);
        Assert.Equal(CompareColumnKind.NoMatch, extra.Column);
        Assert.Equal(CompareFamilyKind.Unknown,
            CompareSemantics.MeaningOf(timeout.Standing, timeout.Column).Family);
    }

    [Fact]
    public void FixFirstPriorityComesFromOneCommandRuleTable()
    {
        static ParserReading Reading(string form, string gloss) =>
            new([new ParserReadingMorph(form, gloss, "v", null, false, null)]);

        var oneMissed = new[] { Reading("o-", "up") };
        var twoMissed = new[] { Reading("o-", "up"), Reading("ka", "walk") };
        var cases = new[]
        {
            (new CompareWordFacts(ProjectStanding.Approved, "no-analysis", false, null, [], 2), twoMissed,
                FixFirstCategory.ApprovedNoParse, 1, "Approved × No parse", "Expected o- up, not built (2 approved analyses missed)."),
            (new CompareWordFacts(ProjectStanding.Approved, "analysed", false, Parsed(1), ["no-opinion"], 1), oneMissed,
                FixFirstCategory.ApprovedNoMatch, 2, "Approved × No match", "Expected o- up, not built."),
            (new CompareWordFacts(ProjectStanding.Rejected, "analysed", false, Parsed(1), ["disapproved"], 0), Array.Empty<ParserReading>(),
                FixFirstCategory.RejectedRebuilt, 3, "Rejected but rebuilt", "The parser rebuilt an analysis the project rejected."),
            (new CompareWordFacts(ProjectStanding.Candidate, "no-analysis", false, null, [], 0), Array.Empty<ParserReading>(),
                FixFirstCategory.CandidateNoParse, 4, "Candidate × No parse", "The parser could not rebuild this candidate."),
        };

        foreach (var (facts, missed, category, rank, label, explanation) in cases)
        {
            var priority = CompareSemantics.FixFirst(facts, missed);

            Assert.NotNull(priority);
            Assert.Equal(category, priority.Category);
            Assert.Equal(rank, priority.Rank);
            Assert.Equal(label, priority.Label);
            Assert.Equal(explanation, priority.Explanation);
            Assert.DoesNotContain(Environment.NewLine, priority.Explanation);
        }

        Assert.Null(CompareSemantics.FixFirst(
            new CompareWordFacts(ProjectStanding.Approved, "timed-out", true, null, [], 1), oneMissed));
    }
}
