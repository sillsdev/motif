using SIL.Motif.Commands;
using SIL.Motif.Commands.Grammar;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Projection.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary><c>--delta</c> says how the recorded numbers moved, and when two of them do not compare.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class GrammarProgressDeltaTests(PristineProjectFixture pristine)
{
    private static ProgressEvent Apply(double? share, string? list = "list", string? parser = "parser", long work = 100,
        int time = 1000, int stopped = 0, int words = 10, int entries = 5, bool? includesStopped = true) => new()
    {
        ProposalId = "proposal/a",
        Outcome = ManifestStatus.Applied,
        TypeCoverage = share,
        LexicalEntries = entries,
        Coverage = share is null ? null
            : new ProgressCoverageFacts(ProgressCoverageSource.WholeCorpus, 0, words, words, 0, words, null, stopped, 0)
            {
                ListHash = list, Parser = list is null ? null : parser, WorkLimit = work, TimeLimitMs = time,
                IncludesStoppedInTotal = includesStopped,
            },
        Unavailable = share is null
            ? new Dictionary<string, IReadOnlyList<string>> { [ProgressUnavailable.NoBase] = ["typeCoverage"] }
            : null,
    };

    [Fact]
    public void TheChangeRunsFromTheFirstApplyThatHoldsANumberToTheLastAndCountsTheOthersByReason()
    {
        var delta = Read(Apply(null, entries: 4), Apply(0.5), new ProgressEvent { ProposalId = "proposal/b", Outcome = ProgressOutcome.Discarded },
            Apply(0.75, entries: 9));

        var coverage = Number(delta, "typeCoverage");
        Assert.Equal((3, 0), (delta.Applies, delta.Undos));
        Assert.Equal((0.5, 0.75, 0.25, 2), (coverage.First, coverage.Last, coverage.Change, coverage.Applies));
        Assert.Null(coverage.Comparability);
        Assert.Equal(1, coverage.Missing![ProgressUnavailable.NoBase]);
        Assert.Equal((4, 9, 5), (Number(delta, "lexicalEntries").First, Number(delta, "lexicalEntries").Last,
            Number(delta, "lexicalEntries").Change));
        var tokens = Number(delta, "tokenCoverage");
        Assert.Equal((null, null, null), (tokens.First, tokens.Last, tokens.Change));
        Assert.Equal(3, tokens.Missing![ProgressUnavailable.NotRecorded]);
    }

    [Fact]
    public void OneApplyHasNoChangeRatherThanZero() =>
        Assert.Null(Number(Read(Apply(0.5)), "typeCoverage").Change);

    [Theory]
    [InlineData("other", "parser", 100, 1000, 0, 10, "the word list or its counts differ")]
    [InlineData("list", "other", 100, 1000, 0, 10, "the parser build differs")]
    [InlineData("list", "parser", 200, 1000, 0, 10, "the parser work limit differs")]
    [InlineData("list", "parser", 100, 2000, 1, 10, "the time limit differs and words stopped at a limit")]
    [InlineData(null, null, 100, 1000, 0, 11, "the word list differs")]
    public void SharesMeasuredDifferentlyHaveNoChange(string? list, string? parser, long work, int time, int stopped,
        int words, string reason)
    {
        var coverage = Number(Read(Apply(0.5), Apply(0.75, list, parser, work, time, stopped, words)), "typeCoverage");

        Assert.Equal(ProgressComparability.NotComparable, coverage.Comparability);
        Assert.Equal(reason, coverage.Reason);
        Assert.Null(coverage.Change);
    }

    [Fact]
    public void ARowRecordedWithoutItsWordListGivesNoChange()
    {
        var coverage = Number(Read(Apply(0.5, list: null), Apply(0.75)), "typeCoverage");

        Assert.Equal(ProgressComparability.Unverified, coverage.Comparability);
        Assert.Equal((0.5, 0.75, null), (coverage.First, coverage.Last, coverage.Change));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANumberTheNewestApplyLacksHasNoLastValueAndNoChange(bool twoHeld)
    {
        ProgressEvent[] rows = twoHeld ? [Apply(0.5), Apply(0.75), Apply(null)] : [Apply(0.5), Apply(null)];

        var coverage = Number(Read(rows), "typeCoverage");

        Assert.Equal((0.5, null, null), (coverage.First, coverage.Last, coverage.Change));
        Assert.Equal("the latest Apply does not record it", coverage.Reason);
    }

    [Fact]
    public void AnUndoneApplyIsNotCounted()
    {
        var delta = Read(Apply(0.5), Apply(0.75) with { ProposalId = "proposal/b" }, Undo("proposal/b"));

        var coverage = Number(delta, "typeCoverage");
        Assert.Equal((1, 1), (delta.Applies, delta.Undos));
        Assert.Equal((0.5, 0.5, null), (coverage.First, coverage.Last, coverage.Change));
    }

    [Fact]
    public void ARowMeasuredWithASinceUndoneApplyInTheGrammarGivesNoChange()
    {
        var delta = Read(Apply(0.5), Apply(0.75) with { ProposalId = "proposal/b", ProposalNumber = 2 },
            Apply(0.9) with { ProposalId = "proposal/c" }, Undo("proposal/b"));

        foreach (var name in new[] { "typeCoverage", "lexicalEntries" })
        {
            var number = Number(delta, name);
            Assert.Equal(ProgressComparability.NotComparable, number.Comparability);
            Assert.Contains("Apply #2", number.Reason);
            Assert.Null(number.Change);
        }
    }

    private static ProgressEvent Undo(string proposal) =>
        new() { ProposalId = proposal, Outcome = ProgressOutcome.Reverted };

    [Fact]
    public void SharesOverFolderTextsSplitUnderAnotherRuleHaveNoChange()
    {
        var before = Apply(0.5);
        var after = Apply(0.75, list: "other");

        var coverage = Number(Read(before, after with { Coverage = after.Coverage! with { WordSplitting = "1" } }), "typeCoverage");

        Assert.Equal(ProgressComparability.NotComparable, coverage.Comparability);
        Assert.StartsWith("folder Sources split into words differently", coverage.Reason);
        Assert.Null(coverage.Change);
    }

    [Fact]
    public void SharesOverFolderTextsFromBeforeTheProjectSplitThemHaveNoChange()
    {
        var before = Apply(0.5);
        var after = Apply(0.75, list: "other");

        var coverage = Number(Read(before with { Coverage = before.Coverage! with { WordSplitting = "1" } },
            after with { Coverage = after.Coverage! with { WordSplitting = CorpusWordList.FolderSplitting } }), "typeCoverage");

        Assert.Equal(ProgressComparability.NotComparable, coverage.Comparability);
        Assert.StartsWith("folder Sources split into words differently", coverage.Reason);
        Assert.Null(coverage.Change);
    }

    [Fact]
    public void AnotherTimeLimitWithNoStoppedWordStillCompares() =>
        Assert.Null(Number(Read(Apply(0.5), Apply(0.75, time: 2000)), "typeCoverage").Comparability);

    [Fact]
    public void StoppedWordsStayInApplyCoverageTotalsWithoutChangingGrammarCoverageFigure()
    {
        string[] words = ["a", "b", "c", "d", "e", "f"];
        var tokens = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["a"] = 2, ["b"] = 2, ["c"] = 2, ["d"] = 2, ["e"] = 2, ["f"] = 5,
        };
        var list = new GrammarCoverage.WordList("list", "hash", words, tokens, []);
        var identity = new TrialCoverageIdentity("g0", "g1", "parser", 100, 1000);
        // 5 parsed + 1 stopped at work limit.
        var states = new string([
            CoverageWord.Parsed, CoverageWord.Parsed, CoverageWord.Parsed,
            CoverageWord.Parsed, CoverageWord.Parsed, CoverageWord.Stopped,
        ]);

        var figures = GrammarCoverage.Figures(list, identity, states, applies: 0, carried: 0);

        Assert.Equal(5.0 / 6.0, figures.TypeShare!.Value, 10);
        Assert.Equal(10.0 / 15.0, figures.TokenShare!.Value, 10);
        Assert.Equal(6, figures.Coverage!.CountedWords);
        Assert.Equal(15, figures.Coverage.CountedTokens);
        Assert.Equal(1, figures.Coverage.StoppedAtLimit);
        Assert.True(figures.Coverage.IncludesStoppedInTotal);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    public void SameTimeLimitWithStoppedWordsOnEitherSideIsNotComparable(int firstStopped, int lastStopped)
    {
        var coverage = Number(Read(Apply(0.5, stopped: firstStopped), Apply(0.75, stopped: lastStopped)), "typeCoverage");

        Assert.Equal(ProgressComparability.NotComparable, coverage.Comparability);
        Assert.Equal("words stopped at a limit", coverage.Reason);
        Assert.Null(coverage.Change);
        Assert.Equal(firstStopped > 0 ? firstStopped : null, coverage.FirstStoppedAtLimit);
        Assert.Equal(lastStopped > 0 ? lastStopped : null, coverage.LastStoppedAtLimit);
    }

    [Fact]
    public void AnOlderRowWithoutIncludesStoppedInTotalIsUnverified()
    {
        var coverage = Number(Read(Apply(0.5, includesStopped: null), Apply(0.75, includesStopped: true)), "typeCoverage");

        Assert.Equal(ProgressComparability.Unverified, coverage.Comparability);
        Assert.Equal("an older row did not record whether stopped words were counted in the total", coverage.Reason);
        Assert.Null(coverage.Change);
        Assert.True(coverage.LegacyShareExcludesStopped);
    }

    [Fact]
    public void DeltaWithoutSinceIsRefused()
    {
        var read = GrammarProgressCommand.Run(new GrammarProgressRequest(pristine.CopyProjectFile(), Delta: true),
            TestActors.Person);

        Assert.Equal(RefusalCodes.ProgressSinceInvalid, read.Refusal?.Code);
    }

    private static GrammarProgressChange Number(GrammarProgressDelta delta, string name) =>
        Assert.Single(delta.Numbers, number => number.Name == name);

    private GrammarProgressDelta Read(params ProgressEvent[] rows)
    {
        var path = pristine.CopyProjectFile();
        var seeded = ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText, (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            for (var day = 0; day < rows.Length; day++)
                ProgressEventStore.TryAppend(connection, transaction, rows[day],
                    new DateTimeOffset(2026, 3, day + 1, 9, 0, 0, TimeSpan.Zero),
                    exception => Assert.Fail(exception.ToString()));
            transaction.Commit();
            return CommandOutcome<string>.Success("seeded");
        });
        Assert.True(seeded.Succeeded, seeded.Refusal?.Message);
        var read = GrammarProgressCommand.Run(new GrammarProgressRequest(path, Since: "2026-03-01", Delta: true),
            TestActors.Person);
        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Null(read.Value!.Events);
        return read.Value.Delta!;
    }
}
