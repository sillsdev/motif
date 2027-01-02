using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Checks word-by-word merging and compatibility when a kept run has a larger per-word time limit.</summary>
public sealed class BeforeEvidenceMergeTests
{
    private static readonly WordCorrectness Ok = new(1, 1, "covered", [], []);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MergeDropsNonFittingOldRowsSoFreshRowsWinRegardlessOfOrder(bool freshFirst)
    {
        var oldRun = Record("old", 3_000,
            Word("quick", "analysed", elapsedMs: 50, work: 10),
            Word("slow", "analysed", elapsedMs: 2_000, work: 20),
            Word("untimed", "analysed", elapsedMs: null, work: 30),
            Word("stopped", "capped", elapsedMs: 20, work: 40) with { IsIncomplete = true });
        var freshRun = Record("fresh", 1_000,
            Word("slow", "timed-out", elapsedMs: 1_000, work: 20) with { IsIncomplete = true },
            Word("untimed", "analysed", elapsedMs: 80, work: 30),
            Word("stopped", "analysed", elapsedMs: 90, work: 40));
        var after = Record("after", 1_000,
            Word("quick", "analysed", elapsedMs: 50, work: 10),
            Word("slow", "timed-out", elapsedMs: 1_000, work: 20) with { IsIncomplete = true },
            Word("untimed", "analysed", elapsedMs: 80, work: 30),
            Word("stopped", "analysed", elapsedMs: 90, work: 40));

        var parts = freshFirst ? new[] { freshRun, oldRun } : [oldRun, freshRun];
        var merged = BeforeEvidenceMerge.Merge(parts, after)!;
        var byWord = merged.Words!.ToDictionary(w => w.Word, StringComparer.Ordinal);

        Assert.Equal(4, byWord.Count);
        Assert.Equal(50, byWord["quick"].ElapsedMs);
        Assert.Equal("timed-out", byWord["slow"].Outcome);
        Assert.True(byWord["slow"].IsIncomplete);
        Assert.Equal(80, byWord["untimed"].ElapsedMs);
        Assert.Equal("analysed", byWord["stopped"].Outcome);
        Assert.False(byWord["stopped"].IsIncomplete);
        Assert.Equal(1_000, merged.Invocation!.PerWordTimeoutMs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MergeReturnsComparableRecordWhenQuickWordReusedAndSlowWordReparsed(bool freshFirst)
    {
        var oldRun = Record("old", 3_000,
            Word("quick", "analysed", elapsedMs: 50, work: 100),
            Word("slow", "analysed", elapsedMs: 2_000, work: 200));
        var freshRun = Record("fresh", 1_000,
            Word("slow", "analysed", elapsedMs: 800, work: 210));
        var after = Record("after", 1_000,
            Word("quick", "analysed", elapsedMs: 50, work: 105),
            Word("slow", "analysed", elapsedMs: 800, work: 215));

        var parts = freshFirst ? new[] { freshRun, oldRun } : [oldRun, freshRun];
        var merged = BeforeEvidenceMerge.Merge(parts, after)!;

        Assert.True(TrialWorkComparison.AreCompatible(merged, after, sameBaseline: true));
        var compared = TrialWorkComparison.Compare(merged, after, sameBaseline: true);
        Assert.Equal(310, compared.BaselineWork);
        Assert.Equal(320, compared.TrialParserWork);
    }

    [Fact]
    public void MergeUsesNonShortenedBasisWhenFreshRunHasAnUntimedRow()
    {
        var oldRun = Record("old", 3_000,
            Word("quick", "analysed", elapsedMs: 50, work: 100),
            Word("slow", "analysed", elapsedMs: 2_000, work: 200));
        var freshRun = Record("fresh", 1_000,
            Word("slow", "analysed", elapsedMs: null, work: 210));
        var after = Record("after", 1_000,
            Word("quick", "analysed", elapsedMs: 50, work: 105),
            Word("slow", "analysed", elapsedMs: 800, work: 215));

        var merged = BeforeEvidenceMerge.Merge([oldRun, freshRun], after)!;

        Assert.True(TrialWorkComparison.AreCompatible(merged, after, sameBaseline: true));
        Assert.Equal(310, TrialWorkComparison.Compare(merged, after, sameBaseline: true).BaselineWork);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MergeCorrectnessDropsNonFittingOldRowsRegardlessOfOrder(bool freshFirst)
    {
        var oldRun = Record("old", 3_000,
            Word("quick", "analysed", elapsedMs: 50, work: 10) with { Correctness = Ok },
            Word("slow", "analysed", elapsedMs: 2_000, work: 20) with { Correctness = Ok },
            Word("untimed", "analysed", elapsedMs: null, work: 30) with { Correctness = Ok });
        var freshRun = Record("fresh", 1_000,
            Word("slow", "timed-out", elapsedMs: 1_000, work: 20) with { IsIncomplete = true },
            Word("untimed", "analysed", elapsedMs: 40, work: 30) with { Correctness = Ok });
        var candidate = Record("after", 1_000,
            Word("quick", "analysed", elapsedMs: 50, work: 10) with { Correctness = Ok },
            Word("slow", "timed-out", elapsedMs: 1_000, work: 20) with { IsIncomplete = true },
            Word("untimed", "analysed", elapsedMs: 40, work: 30) with { Correctness = Ok });

        var parts = freshFirst ? new[] { freshRun, oldRun } : [oldRun, freshRun];
        var merged = BeforeEvidenceMerge.MergeCorrectness(parts, candidate, out var uncovered)!;
        var byWord = merged.Words!.ToDictionary(w => w.Word, StringComparer.Ordinal);

        Assert.Equal(0, uncovered);
        Assert.Equal(50, byWord["quick"].ElapsedMs);
        Assert.Equal("timed-out", byWord["slow"].Outcome);
        Assert.True(byWord["slow"].IsIncomplete);
        Assert.Equal(40, byWord["untimed"].ElapsedMs);
    }

    [Fact]
    public void MergeCorrectnessCountsNonFittingRowAsUncoveredWhenNoFreshRowExists()
    {
        var oldRun = Record("old", 3_000,
            Word("quick", "analysed", elapsedMs: 50, work: 10) with { Correctness = Ok },
            Word("slow", "analysed", elapsedMs: 2_000, work: 20) with { Correctness = Ok },
            Word("untimed", "analysed", elapsedMs: null, work: 30) with { Correctness = Ok });
        var candidate = Record("after", 1_000,
            Word("quick", "analysed", elapsedMs: 50, work: 10) with { Correctness = Ok },
            Word("slow", "analysed", elapsedMs: 900, work: 20) with { Correctness = Ok },
            Word("untimed", "analysed", elapsedMs: 50, work: 30) with { Correctness = Ok });

        var merged = BeforeEvidenceMerge.MergeCorrectness([oldRun], candidate, out var uncovered)!;

        Assert.Equal(2, uncovered);
        Assert.Equal(["quick"], merged.Words!.Select(w => w.Word));
    }

    [Fact]
    public void AreCompatibleChecksLargerStoredLimitWordByWord()
    {
        var quick = Word("quick", "analysed", elapsedMs: 50, work: 10);
        var slow = Word("slow", "analysed", elapsedMs: 2_000, work: 20);
        var untimed = Word("untimed", "analysed", elapsedMs: null, work: 30);
        var stopped = Word("stopped", "capped", elapsedMs: 50, work: 40) with { IsIncomplete = true };
        var timedOut = Word("timed", "timed-out", elapsedMs: 500, work: 50) with { IsIncomplete = true };

        var afterShort = Record("after", 1_000, quick);
        var afterLong = Record("after", 3_000, quick);

        Assert.True(TrialWorkComparison.AreCompatible(Record("b", 3_000, quick), afterShort, sameBaseline: true));
        Assert.False(TrialWorkComparison.AreCompatible(Record("b", 3_000, quick, slow), afterShort, sameBaseline: true));
        Assert.False(TrialWorkComparison.AreCompatible(Record("b", 3_000, quick, untimed), afterShort, sameBaseline: true));
        Assert.False(TrialWorkComparison.AreCompatible(Record("b", 3_000, quick, stopped), afterShort, sameBaseline: true));
        Assert.True(TrialWorkComparison.AreCompatible(Record("b", 1_000, quick), afterLong, sameBaseline: true));
        Assert.False(TrialWorkComparison.AreCompatible(Record("b", 1_000, timedOut), afterLong, sameBaseline: true));
    }

    private static AssessedWord Word(string word, string outcome, int? elapsedMs, long work) =>
        new(word, outcome, [], elapsedMs) { ParserWork = work };

    private static AssessmentRecord Record(string id, int? timeoutMs, params AssessedWord[] words) =>
        new(id, null, null, "pangloss", "Coverage", "{}", "scope",
            new AssessmentSubject.Words(Selection.Create("s", [.. words.Select(w => w.Word)]), "none", "1"),
            "token", null, null, "source", null, null, null, "2027-01-01T00:00:00Z",
            new AssessmentRecordDetails.Words(words, new BatchInvocationEvidence(
                "inv-" + id, null, "source", "parser", null, "words", null, "tsv", null, "stderr",
                timeoutMs, ParserWorkLimit.Default, 1)));
}
