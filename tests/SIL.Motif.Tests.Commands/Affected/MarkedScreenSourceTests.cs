using SIL.Motif.Contract.Settings;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Screen;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>Pins how two marked-screen runs are merged into one answer per word, and what each refusal does to the set.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class MarkedScreenSourceTests(PristineProjectFixture pristine)
{
    private static readonly string[] Words = ["maybe", "gone", "no", "unsure", "silent"];

    private sealed class Canned(Func<string, PanGlossRequest.Screen, (string[] Rows, string Summary)> write) : IPanGlossInvoker
    {
        public List<string> Queries { get; } = [];
        public List<TimeSpan?> Caps { get; } = [];

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            var screen = (PanGlossRequest.Screen)request;
            Queries.Add(File.ReadAllText(screen.QueriesPath!));
            Caps.Add(wallClockCap);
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

    private static string Summary(string name, string status = "followed", string? code = null, string build = "built", string? reason = null, Dictionary<string, object?>? envGate = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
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

    private static MarkedScreenRun Run(IPanGlossInvoker invoker, AffectedMarks marks, string[]? words = null, string? scratchRoot = null, bool? keepScratch = null, List<string>? notices = null)
    {
        using var temp = TestTempDirectory.Create("motif-marked-screen-");
        var grammar = temp.Combine("grammar.fwdata");
        File.WriteAllBytes(grammar, []);
        return new MarkedScreenSource(invoker, scratchRoot: scratchRoot, keepScratch: keepScratch).Screen(new MarkedScreenInput(grammar, grammar, marks, words ?? Words, null), notices is null ? _ => { } : notices.Add, default);
    }

    private static IEnumerable<string> LinesFor(string[] words, Func<int, string, string?> row) =>
        words.Select((word, index) => row(index, word)).Where(line => line is not null)!;

    [Fact]
    public void KeepingTheScratchLeavesTheInputsAndNamesThePathOnEveryRequest_AndTheDefaultDeletesThem()
    {
        var marks = Marks(out var name);
        var kept = new List<string?>();
        var root = MachineScope.UniqueScratch("motif-keep-scratch-");
        try
        {
            var invoker = new Canned((_, screen) =>
            {
                kept.Add(screen.KeptScratch);
                return ([], Summary(name));
            });
            var notices = new List<string>();
            Run(invoker, marks, scratchRoot: root, keepScratch: true, notices: notices);
            Assert.Equal(2, kept.Count);
            var scratch = Assert.Single(kept.Distinct()!);
            Assert.Equal(root, Path.GetDirectoryName(scratch));
            Assert.True(File.Exists(Path.Combine(scratch!, "words.tsv")));
            Assert.True(File.Exists(Path.Combine(scratch!, "queries-before.json")));

            kept.Clear();
            Assert.Contains(notices, notice => notice.Contains("never prunes") && notice.Contains(scratch!));
            var defaultNotices = new List<string>();
            Run(invoker, marks, scratchRoot: root, keepScratch: false, notices: defaultNotices);
            Assert.DoesNotContain(defaultNotices, notice => notice.StartsWith("Kept scratch"));
            Assert.All(kept, path => Assert.Null(path));
            Assert.Single(Directory.GetDirectories(root));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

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

    [Fact]
    public void AnUnknownBuildStatusMakesTheWholeCorpusTheSetAndNoWordIsANo()
    {
        var marks = Marks(out var name);
        var invoker = new Canned((_, _) => (LinesFor(Words, (i, w) => Row(i, w, "no", "no")).ToArray(), Summary(name, build: "paused")));
        var run = Run(invoker, marks);
        Assert.Equal("build-unknown-status:before:paused", run.WholeCorpusReason);
        Assert.Equal(Words.Length, AffectedSet.Compute(AffectedSet.Universe(Words, []), marks, run).Rows.Count);
    }

    [Theory]
    [InlineData("interrupted")]
    [InlineData("cancelled")]
    [InlineData("shutdown")]
    public void AStoppedBuildWhoseReasonIsNotTheDeadlineIsLabelledStopped(string reason)
    {
        var marks = Marks(out var name);
        var stopped = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["stopReason"] = reason,
            ["build"] = new Dictionary<string, object?> { ["status"] = "stopped", ["reason"] = reason },
        });
        var invoker = new Canned((_, _) => ([], stopped));
        Assert.Equal($"{AffectedFallbacks.ScreenUnavailable}:before-stopped", Run(invoker, marks).WholeCorpusReason);
    }

    [Fact]
    public void AStoppedBuildWhoseReasonIsTheDeadlineIsLabelledTimedOut()
    {
        var marks = Marks(out var name);
        var stopped = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["stopReason"] = "deadline",
            ["build"] = new Dictionary<string, object?> { ["status"] = "stopped", ["reason"] = "deadline" },
        });
        var invoker = new Canned((_, _) => ([], stopped));
        Assert.Equal($"{AffectedFallbacks.ScreenUnavailable}:before-timed-out", Run(invoker, marks).WholeCorpusReason);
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
    public void AWordNeitherScreenAskedAboutBecauseEveryQueryAnswersNoStaysOutOfTheSet()
    {
        var marks = Marks(out var name);
        var run = Run(new Canned((_, _) => (LinesFor(Words, (index, word) => Row(index, word, "undecided", "no", reason: "screen.not-asked")).ToArray(), Summary(name))), marks);

        Assert.All(run.Words, word => Assert.Equal("no", word.Verdict));
        Assert.All(run.Words, word => Assert.False(word.ScreenDiffers));
        Assert.Empty(AffectedSet.Compute(AffectedSet.Universe(Words, []), marks, run).Rows);
    }

    [Theory]
    [InlineData("screen.not-asked", "no", "screen.not-asked", "no", "no", null)]
    [InlineData("screen.not-asked", "no", null, "maybe", "maybe", null)]
    [InlineData("screen.not-asked", "no", "lexicon.supplied-roots", "no", "undecided", "lexicon.supplied-roots")]
    [InlineData("screen.not-asked", "no", "screen.something-new", "no", "undecided", "screen.something-new")]
    [InlineData("screen.not-asked", "no", null, "no", "undecided", "no-row")]
    [InlineData("screen.not-asked", "maybe", "screen.not-asked", "no", "maybe", null)]
    [InlineData("screen.not-asked", "undecided", "screen.not-asked", "no", "undecided", "screen.not-asked")]
    public void OnlyARowThatSaysItWasNotAskedKeepsItsNoWhenItsOutcomeIsUndecided(
        string beforeReason, string beforeAffected, string? afterReason, string afterAffected, string verdict, string? reason)
    {
        // A maybe with no reason is a word the screen was asked about and accepted.
        static PanGlossScreenRow Row(string? why, string affected) =>
            new(0, "word", why is null && affected == "maybe" ? ScreenOutcomes.Yes : ScreenOutcomes.Undecided, why, affected, [], null);

        var merged = Assert.Single(MarkedScreenSource.Merge(["word"], [Row(beforeReason, beforeAffected)], [Row(afterReason, afterAffected)]));

        Assert.Equal(verdict, merged.Verdict);
        Assert.Equal(reason, merged.Reason);
    }

    [Fact]
    public void ACancelledRunEndsAsCancelledNotAsAWholeCorpusAnswer()
    {
        var marks = Marks(out _);
        using var temp = TestTempDirectory.Create("motif-marked-screen-");
        var grammar = temp.Combine("grammar.fwdata");
        File.WriteAllBytes(grammar, []);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            new MarkedScreenSource(new Cancelling()).Screen(new MarkedScreenInput(grammar, grammar, marks, Words, null), _ => { }, cancelled.Token));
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
    public void EachOtherEndedRunHasItsOwnSuffixAndAnythingElseStaysRunFailed()
    {
        // A signal or crash status is parser-killed; the OOM exit is parser-oom; other nonzero exits are refused.
        Assert.Equal("screen-unavailable:after-parser-killed", MarkedScreenSource.FailureReason("after", new PanGlossOutcome.Refused(137, "", "", "d") { TerminationSignal = 9 }));
        Assert.Equal("screen-unavailable:after-parser-oom", MarkedScreenSource.FailureReason("after", new PanGlossOutcome.Refused(PanGlossError.OutOfMemoryExit, "", "", "d")));
        Assert.Equal("screen-unavailable:after-refused", MarkedScreenSource.FailureReason("after", new PanGlossOutcome.Refused(1, "", "", "d")));
        Assert.Equal("screen-unavailable:before-incomplete", MarkedScreenSource.FailureReason("before", new PanGlossOutcome.Incomplete("d", "")));
        Assert.Equal("screen-unavailable:before-unavailable", MarkedScreenSource.FailureReason("before", new PanGlossOutcome.Unavailable("d")));
        Assert.Equal("screen-unavailable:before-run-failed", MarkedScreenSource.FailureReason("before", new PanGlossOutcome.Cancelled()));
    }

    [Fact]
    public void ARunThatEndsWithoutAnAnswerKeepsWhatThePanGlossSaid()
    {
        var run = Run(new Ending(new PanGlossOutcome.Refused(3, "boom", "", "pangloss said no")), Marks(out _));
        Assert.Equal("screen-unavailable:before-refused", run.WholeCorpusReason);
        Assert.Equal("pangloss said no", run.FailureDetail);
    }

    private static string NewRoot() => MachineScope.UniqueScratch("motif-affected-test-");

    [Fact]
    public void ARefusedQueryOnTheBeforeSideReadsNoRowsAndRunsNoAfterScreenAndTheSetIsTheSame()
    {
        var marks = Marks(out var name);
        var labels = new List<string>();
        var invoker = new Canned((label, _) =>
        {
            labels.Add(label);
            // Unparseable rows: reading them would give "unreadable", not query-refused.
            return (["{not json"], Summary(name, "refused", "budget.query-answers"));
        });

        var run = Run(invoker, marks);
        var set = AffectedSet.Compute(AffectedSet.Universe(Words, []), marks, run);

        Assert.Equal(["affected-before"], labels);
        Assert.Null(run.WholeCorpusReason);
        Assert.Equal(new MarkedFallback(name, "before", "budget.query-answers"), Assert.Single(run.Fallbacks));
        Assert.Equal("query-refused", set.WholeCorpusReason);
        Assert.Equal(Words.Length, set.Rows.Count);
        Assert.All(set.Rows, row => Assert.Equal("query-refused", row.Fallback));
    }

    [Fact]
    public void ARefusedQueryOnTheAfterSideIsNotReadEitherAndKeepsTheBeforeSidesGates()
    {
        var marks = Marks(out var name);
        var invoker = new Canned((label, _) => label.EndsWith("after")
            ? (["{not json"], Summary(name, "refused", "budget.query-answers"))
            : (LinesFor(Words, (i, w) => Row(i, w, "no", "no")).ToArray(), Summary(name, envGate: new() { ["status"] = "applied" })));

        var run = Run(invoker, marks);

        Assert.Equal(new MarkedFallback(name, "after", "budget.query-answers"), Assert.Single(run.Fallbacks));
        Assert.Equal([new MarkedEnvGate(name, "before", "applied", null)], run.EnvGates);
        Assert.Equal("query-refused", AffectedSet.Compute(AffectedSet.Universe(Words, []), marks, run).WholeCorpusReason);
    }

    [Fact]
    public void ASidesRowsAreDeletedBeforeTheOtherSideRunsAndTheScratchIsRemovedOnSuccess()
    {
        var marks = Marks(out var name);
        var root = NewRoot();
        string? beforeRows = null;
        var beforeGoneWhenAfterRuns = false;
        var invoker = new Canned((label, screen) =>
        {
            if (label.EndsWith("before")) beforeRows = screen.RowsPath; else beforeGoneWhenAfterRuns = !File.Exists(beforeRows!);
            return (LinesFor(Words, (i, w) => Row(i, w, "no", "no")).ToArray(), Summary(name));
        });
        try
        {
            var run = Run(invoker, marks, scratchRoot: root);
            Assert.Null(run.WholeCorpusReason);
            Assert.True(beforeGoneWhenAfterRuns);
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void TheScratchIsRemovedWhenARunFailsOrIsCancelled()
    {
        var marks = Marks(out var name);
        var root = NewRoot();
        try
        {
            Run(new Ending(new PanGlossOutcome.Refused(1, "", "", "d")), marks, scratchRoot: root);
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
            Run(new Canned((_, _) => (["{not json"], Summary(name))), marks, scratchRoot: root);
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
            Assert.ThrowsAny<Exception>(() => Run(new Throwing(), marks, scratchRoot: root));
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
            Assert.ThrowsAny<OperationCanceledException>(() => Run(new Cancelling(), marks, scratchRoot: root));
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void AnUnwritableScratchRootFailsLoudlyAndNamesTheVariable()
    {
        var marks = Marks(out _);
        using var temp = TestTempDirectory.Create("motif-marked-screen-");
        var blocker = temp.Combine("blocker");
        File.WriteAllBytes(blocker, []);
        var failure = Assert.Throws<AffectedScratchException>(() =>
            Run(new Ending(new PanGlossOutcome.Cancelled()), marks, scratchRoot: Path.Combine(blocker, "scratch")));
        Assert.Contains("MOTIF_WORKER_ROOT", failure.Message);
        Assert.Contains(Path.Combine(blocker, "scratch"), failure.Message);
    }

    [Fact]
    public void TheScratchRootAndCacheDirDefaultUnderTheWorkerRootAndPassCacheDirToInvoker()
    {
        using (MotifSettings.Push((MotifSettings.WorkerRoot, "/w/root")))
        {
            Assert.Equal(Path.GetFullPath(Path.Combine("/w/root", "scratch", "affected-screen")), MarkedScreenSource.DefaultScratchRoot());
            Assert.Equal(Path.GetFullPath(Path.Combine("/w/root", "scratch", "affected-screen-cache")), MarkedScreenSource.DefaultCacheDir());
        }

        var marks = Marks(out var name);
        var cacheDirs = new List<string?>();
        var invoker = new Canned((_, screen) =>
        {
            cacheDirs.Add(screen.CacheDir);
            return ([], Summary(name));
        });
        using var temp = TestTempDirectory.Create("motif-screen-cache-dir-");
        var scratchRoot = temp.Combine("scratch");
        var grammar = temp.Combine("grammar.fwdata");
        File.WriteAllBytes(grammar, []);
        new MarkedScreenSource(invoker, scratchRoot: scratchRoot).Screen(new MarkedScreenInput(grammar, grammar, marks, ["maybe"], null), _ => { }, default);
        Assert.Equal(2, cacheDirs.Count);
        Assert.Equal(temp.Combine("scratch-cache"), cacheDirs[0]);
        Assert.Null(cacheDirs[1]);
    }

    [Fact]
    public void AnEmptyWordListSkipsTheParserAndReturnsNoneNeeded()
    {
        var marks = Marks(out _);
        var run = Run(new Throwing(), marks, words: []);
        Assert.Null(run.WholeCorpusReason);
        Assert.Equal("none needed", run.Backend);
        Assert.Empty(run.Words);
    }

    private sealed class Throwing : IPanGlossInvoker
    {
        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken, TimeSpan? wallClockCap = null) =>
            throw new InvalidOperationException("boom");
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

    private static OperationMarks MarkedOp(string opId, string primaryGuid, IReadOnlyList<MarkedObject> before, IReadOnlyList<MarkedObject> after)
    {
        var query = new MarkQuery($"{opId}/{primaryGuid}", opId, before, after);
        return new OperationMarks(opId, "lexical/lexEntry/synthetic", OperationDisposition.Marked, null, query, []);
    }

    private static string[] SentQueryNames(string queriesJson)
    {
        using var document = JsonDocument.Parse(queriesJson);
        return [.. document.RootElement.GetProperty("queries").EnumerateArray().Select(item => item.GetProperty("name").GetString()!)];
    }

    private static string SummaryMany(Dictionary<string, Dictionary<string, object?>> queries) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["build"] = new Dictionary<string, object?> { ["status"] = "built", ["reason"] = null },
            ["queries"] = queries,
        });

    [Fact]
    public void SixOpsSharingOneNewRootSendOneQueryPerSideAndFanOutRowsAndOperationCounts()
    {
        var rootId = Guid.NewGuid().ToString("D");
        var ops = Enumerable.Range(0, 6).Select(i => MarkedOp($"op-{i}", Guid.NewGuid().ToString("D"),
            [new MarkedObject("root", rootId, true)],
            [new MarkedObject("root", rootId, false)])).ToArray();
        var marks = new AffectedMarks(ops);
        var expectedNames = ops.Select(op => op.Query!.Name).Order(StringComparer.Ordinal).ToArray();
        var canonical = ops[0].Query!.Name;

        var invoker = new Canned((label, _) =>
        {
            if (label.EndsWith("before"))
                return (LinesFor(Words, (i, w) => Row(i, w, "undecided", "no", reason: "screen.not-asked")).ToArray(),
                    SummaryMany(new() { [canonical] = new() { ["status"] = "absent" } }));
            return (LinesFor(Words, (i, w) => w is "maybe" or "gone"
                ? Row(i, w, "yes", "maybe", [canonical])
                : Row(i, w, "no", "no")).ToArray(),
                SummaryMany(new() { [canonical] = new() { ["status"] = "followed" } }));
        });

        var run = Run(invoker, marks);
        var set = AffectedSet.Compute(AffectedSet.Universe(Words, []), marks, run);

        Assert.Equal(2, invoker.Queries.Count);
        Assert.Equal([canonical], SentQueryNames(invoker.Queries[0]));
        Assert.Equal([canonical], SentQueryNames(invoker.Queries[1]));
        Assert.Equal(2, run.MarksSent);
        Assert.Equal(0, run.MarksRefused);
        Assert.Null(run.WholeCorpusReason);
        Assert.Empty(run.Fallbacks);
        Assert.Equal(expectedNames, set.Rows.Single(row => row.Form == "maybe").Objects);
        Assert.Equal(expectedNames, set.Rows.Single(row => row.Form == "gone").Objects);
        Assert.All(set.Operations, op => Assert.Equal(2, op.Words));
    }

    [Fact]
    public void RefusalAndEnvGateFanOutToEveryAliasedQueryNameAndKeepMarksRefusedUnique()
    {
        var rootId = Guid.NewGuid().ToString("D");
        var ops = Enumerable.Range(0, 6).Select(i => MarkedOp($"op-{i}", Guid.NewGuid().ToString("D"),
            [new MarkedObject("root", rootId, true)],
            [new MarkedObject("root", rootId, false)])).ToArray();
        var marks = new AffectedMarks(ops);
        var canonical = ops[0].Query!.Name;

        var invoker = new Canned((label, _) => label.EndsWith("after")
            ? (["{not json"], SummaryMany(new()
            {
                [canonical] = new()
                {
                    ["status"] = "refused",
                    ["code"] = AffectedFallbacks.NonHeadRestriction,
                    ["envGate"] = new Dictionary<string, object?> { ["status"] = "wide", ["reason"] = "wide.circumfix" },
                },
            }))
            : (LinesFor(Words, (i, w) => Row(i, w, "no", "no")).ToArray(),
                SummaryMany(new()
                {
                    [canonical] = new()
                    {
                        ["status"] = "absent",
                        ["envGate"] = new Dictionary<string, object?> { ["status"] = "applied" },
                    },
                })));

        var run = Run(invoker, marks);
        var set = AffectedSet.Compute(AffectedSet.Universe(Words, []), marks, run);

        Assert.Equal(2, run.MarksSent);
        Assert.Equal(1, run.MarksRefused);
        Assert.Equal(ops.Select(op => new MarkedFallback(op.Query!.Name, "after", AffectedFallbacks.NonHeadRestriction)), run.Fallbacks);
        Assert.Equal(
            ops.Select(op => new MarkedEnvGate(op.Query!.Name, "before", "applied", null))
                .Concat(ops.Select(op => new MarkedEnvGate(op.Query!.Name, "after", "wide", "wide.circumfix"))),
            run.EnvGates);
        Assert.Equal(AffectedFallbacks.QueryRefused, set.WholeCorpusReason);
        Assert.All(set.Operations, op =>
        {
            Assert.Equal("unmarkable", op.Disposition);
            Assert.Equal(AffectedFallbacks.NonHeadRestriction, op.Reason);
            Assert.Null(op.Words);
        });
    }

    [Fact]
    public void DistinctPayloadsAreNotCollapsedAndPerSideDeduplicationTracksEachSideIndependently()
    {
        var idA = Guid.NewGuid().ToString("D");
        var idB = Guid.NewGuid().ToString("D");
        var ops = new[]
        {
            // Shares before payload with op-1, differs on after payload.
            MarkedOp("op-0", idA, [new MarkedObject("root", idA, true)], [new MarkedObject("root", idA, false)]),
            MarkedOp("op-1", idB, [new MarkedObject("root", idA, true)], [new MarkedObject("root", idB, false)]),
            // Differs by mayBeAbsent, kind, null id vs empty id, and object list length on both sides.
            MarkedOp("op-2", idA, [new MarkedObject("root", idA, false)], [new MarkedObject("root", idA, true)]),
            MarkedOp("op-3", idA, [new MarkedObject("affix", idA, false)], [new MarkedObject("affix", idA, false)]),
            MarkedOp("op-4", idA, [new MarkedObject("compound-default", null, false)], [new MarkedObject("compound-default", null, false)]),
            MarkedOp("op-5", idA, [new MarkedObject("compound-default", "", false)], [new MarkedObject("compound-default", "", false)]),
            MarkedOp("op-6", idA, [new MarkedObject("root", idA, false), new MarkedObject("root", idB, false)],
                [new MarkedObject("root", idA, false), new MarkedObject("root", idB, false)]),
        };
        var marks = new AffectedMarks(ops);

        var invoker = new Canned((label, _) =>
        {
            var queries = label.EndsWith("before")
                ? new[] { ops[0], ops[2], ops[3], ops[4], ops[5], ops[6] }
                : ops;
            return (LinesFor(Words, (i, w) => (label.EndsWith("before"), w) switch
            {
                (true, "maybe") => Row(i, w, "yes", "maybe", [ops[0].Query!.Name]),
                (true, "gone") => Row(i, w, "yes", "maybe", [ops[0].Query!.Name, ops[3].Query!.Name]),
                (false, "no") => Row(i, w, "yes", "maybe", [ops[1].Query!.Name]),
                _ => Row(i, w, "no", "no"),
            }).ToArray(),
                SummaryMany(queries.ToDictionary(op => op.Query!.Name, _ => new Dictionary<string, object?> { ["status"] = "followed" })));
        });

        var run = Run(invoker, marks);
        var set = AffectedSet.Compute(AffectedSet.Universe(Words, []), marks, run);

        Assert.Equal(6, SentQueryNames(invoker.Queries[0]).Length);
        Assert.Equal(7, SentQueryNames(invoker.Queries[1]).Length);
        Assert.Equal(13, run.MarksSent);
        Assert.Equal(0, run.MarksRefused);
        Assert.Equal(
            new[] { ops[0].Query!.Name, ops[1].Query!.Name }.Order(StringComparer.Ordinal),
            set.Rows.Single(row => row.Form == "maybe").Objects);
        Assert.Equal(
            new[] { ops[0].Query!.Name, ops[1].Query!.Name, ops[3].Query!.Name }.Order(StringComparer.Ordinal),
            set.Rows.Single(row => row.Form == "gone").Objects);
        Assert.Equal([ops[1].Query!.Name], set.Rows.Single(row => row.Form == "no").Objects);
        Assert.Equal(2, set.Operations.Single(op => op.Operation == "op-0").Words);
        Assert.Equal(3, set.Operations.Single(op => op.Operation == "op-1").Words);
        Assert.Equal(1, set.Operations.Single(op => op.Operation == "op-3").Words);
    }

    [Fact]
    public void WallClockCapUsesTheDeduplicatedQueryCountForEachSide()
    {
        var rootId = Guid.NewGuid().ToString("D");
        // 150 ops collapse to 1 query on before and stay 150 distinct queries on after.
        var ops = Enumerable.Range(0, 150).Select(i =>
        {
            var uniqueId = Guid.NewGuid().ToString("D");
            return MarkedOp($"op-{i}", uniqueId,
                [new MarkedObject("root", rootId, true)],
                [new MarkedObject("root", uniqueId, false)]);
        }).ToArray();
        var marks = new AffectedMarks(ops);

        var invoker = new Canned((label, _) => (LinesFor(Words, (i, w) => Row(i, w, "no", "no")).ToArray(),
            SummaryMany((label.EndsWith("before") ? ops.Take(1) : ops)
                .ToDictionary(op => op.Query!.Name, _ => new Dictionary<string, object?> { ["status"] = "followed" }))));

        var run = Run(invoker, marks);

        Assert.Equal(2, invoker.Caps.Count);
        Assert.Equal(MarkedScreenSource.WallClockCap(Words.Length, 1), invoker.Caps[0]);
        Assert.Equal(MarkedScreenSource.WallClockCap(Words.Length, 150), invoker.Caps[1]);
        Assert.Equal(151, run.MarksSent);
    }

    private sealed class Cancelling : IPanGlossInvoker
    {
        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken, TimeSpan? wallClockCap = null) =>
            Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.Cancelled());
    }
}
