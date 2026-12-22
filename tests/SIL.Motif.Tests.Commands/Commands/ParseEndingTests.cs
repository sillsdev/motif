using System.Linq;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Commands;

/// <summary>Every stored outcome against every evidence flag pair, and what each place that asks how the parse ended answers.</summary>
public sealed class ParseEndingTests
{
    private const string Work = "work-limit";
    private const string Time = "time-safety-net";
    private const string Both = "both";
    private const string Memory = "memory-limit";

    // Columns: the outcome, then the limit that stopped it with no flag, Capped, TimedOut, and both.
    [Theory]
    [InlineData("analysed", null, Work, Time, Both)]
    [InlineData("no-analysis", null, Work, Time, Both)]
    [InlineData("skipped", null, Work, Time, Both)]
    [InlineData("stopped", null, Work, Time, Both)]
    [InlineData("capped", Work, Work, Both, Both)]
    [InlineData("timed-out", Time, Both, Time, Both)]
    [InlineData("memory-capped", Memory, Memory, Memory, Memory)]
    public void EveryPlaceAgreesOnTheLimit(string outcome, string? none, string? capped, string? timedOut, string? both)
    {
        AssertLimit(outcome, null, none);
        AssertLimit(outcome, Evidence(), none);
        AssertLimit(outcome, Evidence(capped: true), capped);
        AssertLimit(outcome, Evidence(timedOut: true), timedOut);
        AssertLimit(outcome, Evidence(capped: true, timedOut: true), both);
    }

    private static void AssertLimit(string outcome, ParseWordEvidence? evidence, string? limit)
    {
        var stopped = limit is not null;
        var word = new AssessedWord("w", outcome, [], 5) { Morphology = evidence, ParserWork = 1 };
        var row = new AssessmentWordResult("w", outcome, stopped, "x", 5, "sig") { Morphology = evidence };

        Assert.Equal(limit, row.StoppedBy);
        Assert.Equal(stopped, AssessmentWordRows.IsIncomplete(outcome, evidence));
        Assert.Equal(stopped, CompareSemantics.StoppedAtLimit(outcome, false, evidence));
        Assert.True(CompareSemantics.StoppedAtLimit(outcome, true, evidence));
        Assert.Equal(limit switch
        {
            Memory => "INCOMPLETE — the parser reached its memory limit for the word",
            Both => "INCOMPLETE — parsing did not finish (work limit and time safety net)",
            Work => "INCOMPLETE — parsing did not finish (work limit)",
            Time => "INCOMPLETE — parsing did not finish (time safety net)",
            _ => outcome == "skipped" ? "PanGloss refused this word; no reason was recorded." : "Search completed",
        }, AssessmentWordRows.CompletionStatus(outcome, evidence));

        var workLimited = limit is Work or Both ? 1 : 0;
        Assert.Equal(workLimited, TimingAggregation.SummarizeWords([word]).ParserWorkLimitedWordCount);
        Assert.Equal(workLimited, OverviewLookFirstBuilder.Build([row], [word], null).ParserWorkLimitedWords.Count);
        Assert.Equal(limit switch
        {
            Memory => "budget:baseline-oom",
            Time or Both => "budget:baseline-timeout",
            Work => "budget:baseline-cap",
            _ => null,
        }, BaselineBudget.Of(word, new TrialBudget(1_000, 1_000)).Stopped);

        var ending = ParseEnding.Of(outcome, evidence);
        Assert.Equal((limit, stopped), (ending.StoppedBy, ending.Stopped));
        Assert.Equal(!stopped && outcome is "analysed" or "no-analysis" && evidence is not null, ending.HasCompleteEvidence);

        var side = TrialWitnessReader.ProjectSide(word, dispatched: true);
        if (stopped)
        {
            // A witness asks about time first; only a row no writer produces has both a memory stop and a time flag.
            var (status, reason) = outcome == "timed-out" || evidence is { TimedOut: true }
                ? (TrialWitnessStatus.Timeout, "time-limit")
                : (TrialWitnessStatus.Capped, limit == Memory ? "memory-limit" : "work-limit");
            Assert.Equal((status, reason), (side.Status, side.ReasonCode));
        }
        else
        {
            Assert.NotEqual(TrialWitnessStatus.Timeout, side.Status);
            Assert.NotEqual(TrialWitnessStatus.Capped, side.Status);
        }
    }

    [Theory]
    [InlineData("analysed", false, false, true)]
    [InlineData("no-analysis", false, false, true)]
    [InlineData("analysed", true, false, false)]
    [InlineData("no-analysis", false, true, false)]
    [InlineData("skipped", true, false, false)]
    [InlineData("unassessed", false, false, false)]
    public void OnlyAReadableWordWithNothingUnavailableHasCompleteEvidence(string outcome, bool invalid, bool unavailable,
        bool complete)
    {
        var evidence = Evidence(invalid: invalid, unavailable: unavailable ? ["no projection"] : []);

        Assert.Equal(complete, ParseEnding.Of(outcome, evidence).HasCompleteEvidence);
    }

    [Theory]
    [InlineData(WordOutcome.Analysed, false, false, false)]
    [InlineData(WordOutcome.NoAnalysis, false, false, false)]
    [InlineData(WordOutcome.Skipped, false, false, false)]
    [InlineData(WordOutcome.Capped, false, false, true)]
    [InlineData(WordOutcome.TimedOut, false, false, true)]
    [InlineData(WordOutcome.MemoryCapped, false, false, true)]
    [InlineData(WordOutcome.Analysed, true, false, true)]
    [InlineData(WordOutcome.NoAnalysis, false, true, true)]
    public void ARecordedWordIsStoredIncompleteWhenALimitStoppedIt(WordOutcome outcome, bool capped, bool timedOut, bool incomplete)
    {
        var batch = new BatchAnalysis([new WordAnalysis(0, "w", 5, outcome, "-") { Morphology = Evidence(capped, timedOut) }],
            null, "project", []);

        Assert.Equal(incomplete, Assert.Single(AssessmentMaterial.From(new AssessmentRaw.Batch(batch))).IsIncomplete);
    }

    // No assessor writes this pair; the time limit rule still reads it as a memory stop, not a time stop.
    [Fact]
    public void AMemoryStoppedWordWithATimedOutFlagDoesNotMakeAShorterTimeLimitIncomparable()
    {
        var word = new AssessedWord("w", "memory-capped", []) { Morphology = Evidence(timedOut: true) };

        Assert.True(TrialWorkComparison.AreCompatible(Recorded(1_000, word), Recorded(3_000, word), sameBaseline: true));
    }

    private static AssessmentRecord Recorded(int timeoutMs, AssessedWord word) => new("a", null, null, "pangloss",
        "Coverage", "{}", "scope", new AssessmentSubject.Words(Selection.Create("s", [word.Word]), "none", "1"), "token",
        null, null, "source", null, null, null, "2020-01-01T00:00:00Z",
        new AssessmentRecordDetails.Words([word], new BatchInvocationEvidence("i", null, "source", "parser", null,
            "words", null, "tsv", null, "stderr", timeoutMs, ParserWorkLimit.Default, 1)));

    private static ParseWordEvidence Evidence(bool capped = false, bool timedOut = false, bool invalid = false,
        params string[] unavailable) =>
        new("pangloss.parse-analysis", 0, "w", 5, capped, timedOut, invalid, [], unavailable);
}
