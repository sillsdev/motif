using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>Pins how two marked-screen runs are merged into one answer per word, and what each refusal does to the set.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class MarkedScreenSourceTests(PristineProjectFixture pristine)
{
    private static readonly string[] Words = ["maybe", "gone", "no", "unsure", "silent"];

    private sealed class Canned(Func<string, PanGlossRequest.Screen, (string[] Rows, string Summary)> write) : IPanGlossInvoker
    {
        public List<string> Queries { get; } = [];

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            var screen = (PanGlossRequest.Screen)request;
            Queries.Add(File.ReadAllText(screen.QueriesPath));
            var (rows, summary) = write(label, screen);
            File.WriteAllLines(screen.RowsPath, rows);
            File.WriteAllText(screen.SummaryPath, summary);
            return Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.Completed("", "", TimeSpan.Zero));
        }
    }

    private static string Row(int index, string word, string outcome, string affected, string[]? uses = null, string? reason = null, string? queryReason = null, string? name = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "screen-row", ["index"] = index, ["wordform"] = word, ["outcome"] = outcome, ["reason"] = reason, ["affected"] = affected,
            ["uses"] = uses is { Length: > 0 } ? uses : null,
            ["queryReasons"] = queryReason is null ? null : new Dictionary<string, string> { [name!] = queryReason },
        });

    private static string Summary(string name, string status = "followed", string? code = null, string build = "built", string? reason = null, bool guessEffective = false, Dictionary<string, object?>? envGate = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["guessRoots"] = new Dictionary<string, object?> { ["effective"] = guessEffective, ["source"] = "flag" },
            ["build"] = new Dictionary<string, object?> { ["status"] = build, ["reason"] = reason },
            ["queries"] = new Dictionary<string, object?> { [name] = new Dictionary<string, object?> { ["status"] = status, ["code"] = code, ["envGate"] = envGate } },
        });

    private AffectedMarks Marks(out string name)
    {
        using var cache = pristine.NewScratch();
        var marks = AffectedMarks.Compute([new OperationEnvelope(CanonicalId.Mint("op/"), "grammar/moForm/setForm",
            target: CanonicalId.FromGuid(pristine.Seed.FirstLexemeFormId), after: JsonSerializer.SerializeToElement(new { ws = "x", text = "y" }))], cache, cache);
        name = marks.Queries.Single().Name;
        return marks;
    }

    private static MarkedScreenRun Run(IPanGlossInvoker invoker, AffectedMarks marks, string[]? words = null)
    {
        var grammar = Path.GetTempFileName();
        try
        {
            return new MarkedScreenSource(invoker).Screen(new MarkedScreenInput(grammar, grammar, marks, words ?? Words, null), _ => { }, default);
        }
        finally { File.Delete(grammar); }
    }

    private static IEnumerable<string> LinesFor(string[] words, Func<int, string, string?> row) =>
        words.Select((word, index) => row(index, word)).Where(line => line is not null)!;

    [Fact]
    public void ABeforeNoAnAfterMaybeIsMaybeAndOnlyBothNoIsNoAndAMissingRowIsUndecided()
    {
        var marks = Marks(out var name);
        var invoker = new Canned((label, screen) => ((label.EndsWith("before") ? LinesFor(Words, (i, w) => w switch
        {
            "maybe" => Row(i, w, "yes", "maybe", [name]),
            "gone" => Row(i, w, "no", "no"),
            "no" => Row(i, w, "no", "no", reason: "shape.invalid"),
            "unsure" => Row(i, w, "undecided", "undecided", reason: "budget.screen-states", queryReason: "budget.screen-states", name: name),
            _ => null,
        }) : LinesFor(Words, (i, w) => w switch
        {
            "maybe" => Row(i, w, "yes", "maybe", [name]),
            "gone" => Row(i, w, "yes", "maybe", [name]),
            "no" => Row(i, w, "no", "no"),
            "unsure" => Row(i, w, "yes", "no"),
            _ => null,
        })).ToArray(), Summary(name)));

        var run = Run(invoker, marks);
        var set = AffectedSet.Compute(AffectedSet.Universe(Words, []), marks, run);

        Assert.Null(run.WholeCorpusReason);
        Assert.Equal(["maybe", "maybe", "no", "undecided", "undecided"], run.Words.Select(item => item.Verdict));
        Assert.Equal(["gone", "maybe", "silent", "unsure"], set.Rows.Select(row => row.Form));
        Assert.Equal([name], set.Rows.Single(row => row.Form == "gone").Objects);
        Assert.Equal("undecided:budget.screen-states", set.Rows.Single(row => row.Form == "unsure").Fallback);
        Assert.Equal("undecided:no-row", set.Rows.Single(row => row.Form == "silent").Fallback);
        Assert.All(invoker.Queries, text =>
        {
            using var document = JsonDocument.Parse(text);
            Assert.Equal("pangloss.screen-queries", document.RootElement.GetProperty("schema").GetString());
            Assert.Equal(name, document.RootElement.GetProperty("queries")[0].GetProperty("name").GetString());
        });
    }

    [Fact]
    public void TheEnvironmentGateAnswerOfEachSideIsReadFromTheSummary()
    {
        var marks = Marks(out var name);
        var invoker = new Canned((label, screen) => (LinesFor(Words, (i, w) => Row(i, w, "no", "no")).ToArray(),
            Summary(name, envGate: label.EndsWith("after")
                ? new() { ["status"] = "wide", ["reason"] = "wide.circumfix" }
                : new() { ["status"] = "applied", ["environments"] = 1, ["answeredNo"] = 3 })));

        var run = Run(invoker, marks);

        Assert.Equal([new MarkedEnvGate(name, "before", "applied", null), new MarkedEnvGate(name, "after", "wide", "wide.circumfix")], run.EnvGates);
    }

    [Fact]
    public void ARefusedQueryOnOneSideMakesTheWholeCorpusTheSetWithThatQueryAndSide()
    {
        var marks = Marks(out var name);
        var invoker = new Canned((label, screen) => (LinesFor(Words, (i, w) => Row(i, w, "no", "no")).ToArray(),
            label.EndsWith("after") ? Summary(name, "refused", "mark.unfollowable.phon-rule") : Summary(name)));

        var run = Run(invoker, marks);
        var set = AffectedSet.Compute(AffectedSet.Universe(Words, []), marks, run);

        Assert.Equal(new MarkedFallback(name, "after", "mark.unfollowable.phon-rule"), Assert.Single(run.Fallbacks));
        Assert.Equal("query-refused", set.WholeCorpusReason);
        Assert.Equal(Words.Length, set.Rows.Count);
    }

    [Fact]
    public void ARefusedBuildMakesTheWholeCorpusTheSetWithTheBuildsReason()
    {
        var marks = Marks(out var name);
        var invoker = new Canned((_, _) => ([], Summary(name, build: "refused", reason: "construct.unsupported")));
        var run = Run(invoker, marks);
        Assert.Equal("build-refused:before:construct.unsupported", run.WholeCorpusReason);
        Assert.Equal(Words.Length, AffectedSet.Compute(AffectedSet.Universe(Words, []), marks, run).Rows.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void ASummaryThatDoesNotReportGuessingOffMakesTheWholeCorpusTheSet(bool? effective)
    {
        var marks = Marks(out var name);
        var invoker = new Canned((_, _) => (LinesFor(Words, (i, w) => Row(i, w, "no", "no")).ToArray(),
            effective is null ? Summary(name).Replace("\"guessRoots\":{\"effective\":false,\"source\":\"flag\"},", "") : Summary(name, guessEffective: true)));
        var run = Run(invoker, marks);
        Assert.Equal("screen-guess-roots-on:before", run.WholeCorpusReason);
        Assert.Equal(Words.Length, AffectedSet.Compute(AffectedSet.Universe(Words, []), marks, run).Rows.Count);
    }

    [Fact]
    public void RowsThatCannotBeReadMakeTheWholeCorpusTheSet()
    {
        var marks = Marks(out var name);
        var run = Run(new Canned((_, _) => (["{not json"], Summary(name))), marks);
        Assert.Equal("screen-unavailable:before-unreadable", run.WholeCorpusReason);
    }

    [Fact]
    public void AnFstUndecidedRowIsUndecidedWhateverItsAffectedFieldSays()
    {
        var marks = Marks(out var name);
        var run = Run(new Canned((_, _) => (LinesFor(Words, (index, word) => Row(index, word, "undecided", "no", reason: "budget.states")).ToArray(), Summary(name))), marks);
        Assert.All(run.Words, word => Assert.Equal("undecided", word.Verdict));
    }

    [Fact]
    public void ACancelledRunEndsAsCancelledNotAsAWholeCorpusAnswer()
    {
        var marks = Marks(out _);
        var grammar = Path.GetTempFileName();
        try
        {
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() =>
                new MarkedScreenSource(new Cancelling()).Screen(new MarkedScreenInput(grammar, grammar, marks, Words, null), _ => { }, cancelled.Token));
        }
        finally { File.Delete(grammar); }
    }

    private sealed class Ending(PanGlossOutcome outcome) : IPanGlossInvoker
    {
        public TimeSpan? Cap { get; private set; }

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            Cap = wallClockCap;
            return Task.FromResult(outcome);
        }
    }

    [Fact]
    public void ARunThatPassesItsTimeLimitIsReportedAsTimedOutNotAsFailed()
    {
        var invoker = new Ending(new PanGlossOutcome.TimedOut(TimeSpan.FromSeconds(1370), "stopped"));
        var run = Run(invoker, Marks(out _));
        Assert.Equal("screen-unavailable:before-timed-out", run.WholeCorpusReason);
        Assert.Equal(MarkedScreenSource.WallClockCap(Words.Length, 1), invoker.Cap);
    }

    [Theory]
    [InlineData("before", "screen-unavailable:before-timed-out")]
    [InlineData("after", "screen-unavailable:after-timed-out")]
    public void ATimedOutRunNamesItsSide(string side, string expected) =>
        Assert.Equal(expected, MarkedScreenSource.FailureReason(side, new PanGlossOutcome.TimedOut(TimeSpan.FromMinutes(10), "stopped")));

    [Theory]
    [InlineData("before", "screen-unavailable:before-memory-killed")]
    [InlineData("after", "screen-unavailable:after-memory-killed")]
    public void ARunKilledAtTheMemoryCeilingNamesItsSide(string side, string expected) =>
        Assert.Equal(expected, MarkedScreenSource.FailureReason(side, new PanGlossOutcome.MemoryLimit(new PanGlossMemoryKill(1UL << 30, null))));

    [Fact]
    public void AnyOtherEndedRunStaysRunFailed()
    {
        Assert.Equal("screen-unavailable:after-run-failed", MarkedScreenSource.FailureReason("after", new PanGlossOutcome.Refused(1, "", "", "d")));
        Assert.Equal("screen-unavailable:before-run-failed", MarkedScreenSource.FailureReason("before", new PanGlossOutcome.Incomplete("d", "")));
        Assert.Equal("screen-unavailable:before-run-failed", MarkedScreenSource.FailureReason("before", new PanGlossOutcome.Unavailable("d")));
    }

    [Fact]
    public void TheTimeLimitScalesWithQueriesPastFiftyAndNeverFallsBelowTheBase()
    {
        var baseCap = MarkedScreenSource.CapBase;
        Assert.Equal(baseCap + TimeSpan.FromMilliseconds(5.0 * 1000), MarkedScreenSource.WallClockCap(1000, 1));
        Assert.Equal(MarkedScreenSource.WallClockCap(1000, 1), MarkedScreenSource.WallClockCap(1000, 50));
        Assert.Equal(baseCap + TimeSpan.FromMilliseconds(5.0 * 1000 * 28), MarkedScreenSource.WallClockCap(1000, 1400));
        Assert.True(MarkedScreenSource.WallClockCap(154_004, 1_413) > TimeSpan.FromHours(1));
        Assert.Equal(baseCap, MarkedScreenSource.WallClockCap(0, 5000));
        Assert.Equal(Timeout.InfiniteTimeSpan, MarkedScreenSource.WallClockCap(10_000_000, 5_000));
    }

    private sealed class Cancelling : IPanGlossInvoker
    {
        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken, TimeSpan? wallClockCap = null) =>
            Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.Cancelled());
    }
}
