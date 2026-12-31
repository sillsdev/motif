using System.Text.Json;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>Pins when the project's records let a screen run, with no real parser.</summary>
public sealed class ScreenCostRuleTests
{
    private static readonly string[] Words = [.. Enumerable.Range(0, 1000).Select(at => $"w{at:D4}")];

    private sealed class FakeSource : IMarkedScreenSource
    {
        public string? ScreenWholeReason { get; init; }
        public List<TimeSpan?> Screens { get; } = [];

        public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken)
        {
            Screens.Add(input.CostCap);
            return new MarkedScreenRun([], [], ScreenWholeReason, "fake", 1);
        }
    }

    private static AffectedMarks Marking(string kind) => new([new OperationMarks("op", "kind", OperationDisposition.Marked, null,
        new MarkQuery("q", "op", [new MarkedObject(kind, "id", false)], []), [])]);

    private static MarkedScreenRun Run(FakeSource source, double? parseSeconds, RecordedScreen? last, string kind = "root") =>
        ScreenCostRule.Run(source, new MarkedScreenInput("before", "after", Marking(kind), Words, "project"),
            parseSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null, last, CancellationToken.None);

    [Theory]
    [InlineData("root", "lexical")]
    [InlineData("affix", "lexical")]
    [InlineData("environment", "grammar")]
    [InlineData("phon-rule", "grammar")]
    [InlineData("slot", "grammar")]
    public void AChangeThatMarksOnlyRootsAndAffixesIsLexical(string kind, string expected) =>
        Assert.Equal(expected, ScreenCostRule.ClassOf(Marking(kind)));

    [Fact]
    public void AScreenThatCostLessThanItSavedOnOneSideRunsAgainStoppedAtHalfTheParse()
    {
        var source = new FakeSource();

        var run = Run(source, 100, new RecordedScreen(39, 0.6));

        Assert.Equal([TimeSpan.FromSeconds(50)], source.Screens);
        Assert.Equal((TrialScreenCost.Screened, "lexical", 39.0), (run.Cost!.Decision, run.Cost.Class!, run.Cost.ScreenSeconds!.Value));
        Assert.Equal("Screened: the last look-up for word and affix changes took 39 s and saved 40 s.", run.Cost.Line);
    }

    [Theory]
    [InlineData(40, 0.6)]
    [InlineData(20, 0.85)]
    [InlineData(51, 0.1)]
    public void AScreenThatDidNotPayParsesEverythingAndCarriesItsFiguresForward(double seconds, double share)
    {
        var source = new FakeSource();

        var run = Run(source, 100, new RecordedScreen(seconds, share, Skips: 2), "environment");

        Assert.Empty(source.Screens);
        Assert.Equal("screen-skipped:cost", run.WholeCorpusReason);
        Assert.Equal((seconds, share, 3, "grammar"),
            (run.Cost!.ScreenSeconds!.Value, run.Cost.Share!.Value, run.Cost.Skips!.Value, run.Cost.Class!));
        Assert.Contains("for grammar changes took", run.Cost.Line);
        Assert.EndsWith("tried again after 2 more Trials.", run.Cost.Line);
    }

    [Fact]
    public void AScreenOverHalfTheParseCostIsNamedByThatLimitThoughItSavedMore()
    {
        var run = Run(new FakeSource(), 100, new RecordedScreen(51, 0.1));

        Assert.Equal("Parsed everything: the last look-up for word and affix changes took 51 s and saved 90 s, over the limit " +
            "of 50 s (half the parse cost); tried again after 4 more Trials.", run.Cost!.Line);
    }

    [Theory]
    [InlineData(true, "Screen failed (screen-unavailable:before-refused), so every word is parsed; the figures of earlier Trials stand.")]
    [InlineData(false, "Screen failed (screen-unavailable:before-refused), so every word is parsed; no screen figure is recorded.")]
    public void AFailedScreenSaysThatItFailed(bool figures, string line)
    {
        var source = new FakeSource { ScreenWholeReason = $"{AffectedFallbacks.ScreenUnavailable}:before-refused" };

        var run = Run(source, 100, figures ? new RecordedScreen(1, 0.1) : null);

        Assert.Equal(line, run.Cost!.Line);
    }

    [Theory]
    [InlineData(4, 0)]
    [InlineData(5, 1)]
    public void AfterFiveTrialsParsedEverythingTheScreenRunsOnceMore(int skips, int screens)
    {
        var source = new FakeSource();

        var run = Run(source, 100, new RecordedScreen(60, null, skips));

        Assert.Equal(screens, source.Screens.Count);
        if (screens == 0) Assert.EndsWith("did not finish in 60 s; the next one tries again.", run.Cost!.Line);
        else Assert.Equal([TimeSpan.FromSeconds(50)], source.Screens);
    }

    [Fact]
    public void WithNoFiguresTheFirstScreenRunsStoppedAtHalfTheParse()
    {
        var source = new FakeSource();

        var run = Run(source, 100, null);

        Assert.Equal([TimeSpan.FromSeconds(50)], source.Screens);
        Assert.Equal("Screened as a first try for word and affix changes, stopped at 50 s: parsing everything takes about 100 s.",
            run.Cost!.Line);
    }

    [Fact]
    public void WithNoRecordedParseTimeNothingScreens()
    {
        var source = new FakeSource();

        var run = Run(source, null, new RecordedScreen(1, 0.1));

        Assert.Empty(source.Screens);
        Assert.Equal("screen-skipped:cost", run.WholeCorpusReason);
        Assert.Equal("No screen: this project has no recorded parse times to judge its cost by.", run.Cost!.Line);
        Assert.False(run.Cost.ParseSeconds.HasValue);
        Assert.False(run.Cost.Skips.HasValue);
    }

    [Fact]
    public void AStoppedScreenSaysSoAndLeavesEveryWordInTheSet()
    {
        var universe = AffectedSet.UniverseOf(Words, Array.Empty<SourceWords>());

        var run = Run(new FakeSource { ScreenWholeReason = AffectedFallbacks.ScreenStoppedCost }, 1400, null);
        var set = AffectedSet.Compute(universe, Marking("root"), run);

        Assert.Equal(TrialScreenCost.Stopped, run.Cost!.Decision);
        Assert.Equal("Screen stopped after 700 s, half the parse cost: parsing everything takes about 1,400 s.", run.Cost.Line);
        Assert.Equal("screen-stopped:cost", set.WholeCorpusReason);
        Assert.Equal(Words, set.Rows.Select(row => row.Form).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheNewestFiguresOfTheClassAreReadPastTrialsThatSayNothingAboutItsCost() => InStore(database =>
    {
        var jobs = new JobRepository(database);
        var minute = 0;
        void Trial(string backend, string? reason, double seconds, TrialScreenCost? cost, int count = 25, string version = "2",
            params TrialAffectedFallback[] refused)
        {
            var affected = new TrialAffected("auto", TrialUniverse.WholeCorpus, count, 100, "sha256:d", reason, refused,
                new TrialAffectedMarks(0, 0, 0), new TrialAffectedScreen(backend, seconds)) { ScreenCost = cost };
            var input = JsonSerializer.Serialize(new TrialJobInput(null, null)
            {
                Affected = affected,
                Build = TrialBuildIdentity.Describe(null, version),
            }, MotifJson.CreateOptions());
            var at = $"2026-01-01T00:{minute++:D2}:00.0000000Z";
            jobs.Create($"job{minute}", "key", TrialJobHandler.TrialKind, input, at);
        }
        static TrialScreenCost Ran(string markClass) => new(TrialScreenCost.Screened, "line", 100, null) { Class = markClass };
        RecordedScreen? Last(string markClass = "grammar", string version = "2") =>
            ScreenCostRule.LastScreen(database, version, markClass);

        Assert.Null(Last());
        Trial(MarkedScreenSource.Name, null, 10, Ran("grammar"));
        Assert.Equal(new RecordedScreen(10, 0.25), Last());
        Assert.Null(Last("lexical"));
        Assert.Null(Last(version: "3"));
        Trial(MarkedScreenSource.Name, null, 1, Ran("lexical"));
        Trial(MarkedScreenSource.Name, null, 2, cost: null);
        Assert.Equal(new RecordedScreen(10, 0.25), Last());
        Trial("none (cost)", AffectedFallbacks.ScreenSkippedCost, 0,
            new TrialScreenCost(TrialScreenCost.Skipped, "line", 100, 10) { Class = "grammar", Share = 0.25, Skips = 3 }, count: 100);
        Trial(MarkedScreenSource.Name, AffectedRunner.BaselineRowsMissing, 11, Ran("lexical"), count: 100);
        Trial(MarkedScreenSource.Name, AffectedBudget.SlotsReason, 600, Ran("grammar"));
        Trial(MarkedScreenSource.Name, AffectedFallbacks.QueryRefused, 1, Ran("grammar"), refused:
            new TrialAffectedFallback("q", "before", AffectedFallbacks.NonHeadRestriction));
        foreach (var transient in new[] { "unavailable", "parser-killed", "memory-killed", "refused", "incomplete" })
            Trial(MarkedScreenSource.Name, $"{AffectedFallbacks.ScreenUnavailable}:after-{transient}", 2, Ran("grammar"));
        Assert.Equal(new RecordedScreen(10, 0.25, 3), Last());
        Assert.Equal(new RecordedScreen(1, 0.25), Last("lexical"));
        Trial(MarkedScreenSource.Name, AffectedFallbacks.ScreenStoppedCost, 50, Ran("grammar"), count: 100);
        Assert.Equal(new RecordedScreen(50, null), Last());
    });

    [Fact]
    public void ARecordWithAFieldThisBuildDoesNotKnowStillReads()
    {
        var cost = new TrialScreenCost(TrialScreenCost.Skipped, "line", 100, 10) { Class = "grammar", Skips = 1 };
        var json = JsonSerializer.Serialize(cost, MotifJson.CreateOptions()).Replace("{", "{\"addedLater\":7,", StringComparison.Ordinal);

        Assert.Equal(cost, JsonSerializer.Deserialize<TrialScreenCost>(json, MotifJson.CreateOptions()));
    }

    [Fact]
    public void StoredTimesCountOnePassOnTheScreensThreadsAndOnlyOfThisParserAndLimits() => InStore(database =>
    {
        var repository = new AssessmentRepository(database);
        void Save(string id, string parser, params (string Word, int Ms)[] rows) =>
            repository.Record(new NewAssessmentRecord(id, null, null, "pangloss", "Coverage", "{\"words\":\"all\"}", "sha256:scope",
                new AssessmentSubject.Words(Selection.Create("s", [.. rows.Select(row => row.Word)]), "whitespace", "1"),
                "token", "sha256:o", "sha256:s", "sha256:g", "f", "p", 0,
                new AssessmentRecordMaterial.Words([.. rows.Select(row => new AssessedWord(row.Word, "analysed", [], row.Ms))],
                    new BatchInvocationEvidence(id, null, "sha256:source", parser, null, "sha256:words", null, "sha256:tsv", null,
                        "sha256:error", 1000, ParserWorkLimit.Default, 2)
                    { GrammarDigest = "sha256:grammar", GrammarDigestSemantics = PanGlossInterfaceVersions.GrammarDigestSemantics })));
        Save("a1", "sha256:this", ("kept", 4000));
        Save("a2", "sha256:this", ("older", 2000));
        Save("a3", "sha256:other", ("unsaved", 90000));

        var parse = ScreenCostRule.StoredParse(repository, ["kept", "older", "unsaved"],
            new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), "sha256:this", "sha256:grammar").Parse;

        // 4 s, 2 s and their mean for the word with no time.
        Assert.Equal(TimeSpan.FromSeconds(9.0 / ScreenCostRule.ScreenThreads).TotalSeconds, parse!.Value.TotalSeconds, 3);
        Assert.Null(ScreenCostRule.StoredParse(repository, ["kept"], null, "sha256:none", "sha256:grammar").Parse);
        // One timed word in ten is enough to go by; one in eleven is not.
        string[] Listed(int count) => ["kept", .. Enumerable.Range(1, count - 1).Select(at => $"untimed{at}")];
        Assert.NotNull(ScreenCostRule.StoredParse(repository, Listed(10), null, "sha256:this", "sha256:grammar").Parse);
        Assert.Null(ScreenCostRule.StoredParse(repository, Listed(11), null, "sha256:this", "sha256:grammar").Parse);
    });

    private sealed class CostedSource : ICostedScreenSource
    {
        public int Screens { get; private set; }
        public string? ParserSha256 => "sha256:this";
        public string? ParserVersion => "2";
        public string? GrammarDigestOf(string fwDataPath) => "sha256:grammar";

        public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken)
        {
            Screens++;
            return new MarkedScreenRun([], [], null, "fake", 1);
        }
    }

    private static void Record(AssessmentRepository repository, string id, int timeoutMs,
        params AssessedWord[] rows) => Record(repository, id, "sha256:this", "sha256:grammar", ParserWorkLimit.Default, timeoutMs, rows);

    private static void Record(AssessmentRepository repository, string id, string parser, string grammar, ParserWorkLimit work,
        int timeoutMs, params AssessedWord[] rows) =>
        repository.Record(new NewAssessmentRecord(id, null, null, "pangloss", "Coverage", "{\"words\":\"all\"}", "sha256:scope",
            new AssessmentSubject.Words(Selection.Create("s", [.. rows.Select(row => row.Word)]), "whitespace", "1"),
            "token", "sha256:o", "sha256:s", "sha256:g", "f", "p", 0,
            new AssessmentRecordMaterial.Words(rows,
                new BatchInvocationEvidence(id, null, "sha256:source", parser, null, "sha256:words", null, "sha256:tsv", null,
                    "sha256:error", timeoutMs, work, 2)
                {
                    GrammarDigest = grammar,
                    GrammarDigestSemantics = PanGlossInterfaceVersions.GrammarDigestSemantics,
                })));

    [Fact]
    public void TimesOfARunUnderAShorterTimeLimitStillJudgeTheCost() => InStore(database =>
    {
        Record(new AssessmentRepository(database), "a1", 80_000,
            [.. Words.Select(word => new AssessedWord(word, "analysed", [], 40))]);
        var source = new CostedSource();

        var run = ScreenCostRule.Run(source, new MarkedScreenInput("before", "after", Marking("root"), Words, "project"),
            database, new TrialLimits(TimeSpan.FromMilliseconds(800_000_000), ParserWorkLimit.Default), CancellationToken.None);

        Assert.Equal(1, source.Screens);
        Assert.Equal(TrialScreenCost.Screened, run.Cost!.Decision);
    });

    [Fact]
    public void AStoppedWordCountsAsAtLeastItsLimitAndAFinishedRowReplacesIt() => InStore(database =>
    {
        var repository = new AssessmentRepository(database);
        var limits = new TrialLimits(TimeSpan.FromMilliseconds(800_000_000), ParserWorkLimit.Default);
        double Seconds() => ScreenCostRule.StoredParse(repository, ["slow"], limits, "sha256:this", "sha256:grammar")
            .Parse!.Value.TotalSeconds * ScreenCostRule.ScreenThreads;

        Record(repository, "short", 2000, new AssessedWord("slow", "timed-out", [], 7));
        Assert.Equal(2, Seconds(), 3);
        Record(repository, "long", 80_000, new AssessedWord("slow", "timed-out", [], 7));
        Assert.Equal(80, Seconds(), 3);
        Record(repository, "done", 800_000, new AssessedWord("slow", "analysed", [], 3000));
        Record(repository, "again", 90_000, new AssessedWord("slow", "timed-out", [], 7));
        Assert.Equal(3, Seconds(), 3);
    });

    [Theory]
    [InlineData("sha256:other", "sha256:grammar", 0, "are for another parser build")]
    [InlineData("sha256:this", "sha256:grammar", 7, "are for another parser work limit")]
    [InlineData("sha256:this", "sha256:other", 0, "are for another grammar")]
    public void TheLineSaysWhySavedTimesDoNotCount(string parser, string grammar, int work, string expected) => InStore(database =>
    {
        Record(new AssessmentRepository(database), "a1", parser, grammar,
            work == 0 ? ParserWorkLimit.Default : new ParserWorkLimit(work), 80_000,
            [.. Words.Select(word => new AssessedWord(word, "analysed", [], 40))]);
        var source = new CostedSource();

        var run = ScreenCostRule.Run(source, new MarkedScreenInput("before", "after", Marking("root"), Words, "project"),
            database, new TrialLimits(TimeSpan.FromSeconds(80), ParserWorkLimit.Default), CancellationToken.None);

        Assert.Equal(0, source.Screens);
        Assert.Equal($"No screen: the recorded parse times {expected}, so its cost cannot be judged.", run.Cost!.Line);
    });

    private static void InStore(Action<SIL.Motif.Host.Store.MotifDatabase> use)
    {
        var root = MachineScope.UniqueScratch("motif-screen-cost-");
        Directory.CreateDirectory(root);
        try
        {
            using var database = SIL.Motif.Host.Store.MotifDatabase.OpenOwned(Path.Combine(root, "p.motif.db"),
                new SIL.Motif.Contract.Projects.ProjectLocator(Path.Combine(root, "p.fwdata"), "p"),
                SIL.Motif.Host.Store.MotifSchema.CurrentSchema, new Version(1, 0));
            use(database);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch (IOException) { } }
    }
}
