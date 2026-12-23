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

    private static MarkedScreenRun Run(FakeSource source, double? parseSeconds, RecordedScreen? last) =>
        ScreenCostRule.Run(source, new MarkedScreenInput("before", "after", AffectedMarks.None, Words, "project"),
            parseSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null, last, CancellationToken.None);

    private static RecordedScreen Finished(double seconds, double? parse = null) => new(true, seconds, parse);

    private static RecordedScreen Unfinished(double seconds, double? parse) => new(false, seconds, parse);

    [Fact]
    public void ALastScreenUnderHalfTheParseScreensAgainStoppedAtThatHalf()
    {
        var source = new FakeSource();

        var run = Run(source, 100, Finished(49, 100));

        Assert.Equal([TimeSpan.FromSeconds(50)], source.Screens);
        Assert.Equal((TrialScreenCost.Screened, 100.0, 49.0),
            (run.Cost!.Decision, run.Cost.ParseSeconds!.Value, run.Cost.ScreenSeconds!.Value));
        Assert.Equal("Screened: the last one took 49 s, and parsing everything takes about 100 s.", run.Cost.Line);
    }

    [Fact]
    public void ALastScreenAtHalfTheParseSkips()
    {
        var source = new FakeSource();

        var run = Run(source, 1000, Finished(500, 1000));

        Assert.Empty(source.Screens);
        Assert.Equal("screen-skipped:cost", run.WholeCorpusReason);
        Assert.Equal("No screen: the last one took 500 s, not under half of parsing everything (1,000 s).", run.Cost!.Line);
    }

    [Theory]
    [InlineData(1000, 0)]
    [InlineData(501, 0)]
    [InlineData(1999, 0)]
    [InlineData(2000, 1)]
    [InlineData(500, 0)]
    public void AnUnfinishedScreenIsRememberedUntilTheParseDoublesOrHalves(double parseNow, int screens)
    {
        var source = new FakeSource();

        var run = Run(source, parseNow, Unfinished(400, 1000));

        Assert.Equal(screens, source.Screens.Count);
        if (screens == 0) Assert.Equal("screen-skipped:cost", run.WholeCorpusReason);
    }

    [Fact]
    public void AForgottenScreenIsTriedAgainOnlyOnALongParse()
    {
        var source = new FakeSource();

        Run(source, 300, Unfinished(900, 1000));

        Assert.Empty(source.Screens);
    }

    [Theory]
    [InlineData(599, 0)]
    [InlineData(600, 1)]
    public void WithNoRecordOnlyALongParseEarnsOneTry(double parse, int screens)
    {
        var source = new FakeSource();

        var run = Run(source, parse, null);

        Assert.Equal(screens, source.Screens.Count);
        if (screens == 1) Assert.Equal([TimeSpan.FromSeconds(parse / 2)], source.Screens);
        else Assert.Equal("No screen: none has paid yet, and parsing everything takes about 599 s, under the 600 s a first try needs.",
            run.Cost!.Line);
    }

    [Fact]
    public void AFailedScreenThatRecordedNoParseTimeCountsAsNoRecord()
    {
        var source = new FakeSource();

        Run(source, 700, Unfinished(900, null));

        Assert.Single(source.Screens);
    }

    [Fact]
    public void AScreenStoppedAtTheHalfSaysSo()
    {
        var run = Run(new FakeSource { ScreenWholeReason = AffectedFallbacks.ScreenStoppedCost }, 1400, null);

        Assert.Equal(TrialScreenCost.Stopped, run.Cost!.Decision);
        Assert.Equal("Screen stopped after 700 s, half the parse cost: parsing everything takes about 1,400 s.", run.Cost.Line);
    }

    [Fact]
    public void WithNoRecordedParseTimeNothingScreens()
    {
        var source = new FakeSource();

        var run = Run(source, null, Finished(1));

        Assert.Empty(source.Screens);
        Assert.Equal("No screen: this project has no recorded parse times to judge its cost by.", run.Cost!.Line);
        Assert.False(run.Cost.ParseSeconds.HasValue);
    }

    [Fact]
    public void ASkippedScreenLeavesEveryWordInTheSet()
    {
        var universe = AffectedSet.UniverseOf(Words, Array.Empty<SourceWords>());

        var set = AffectedSet.Compute(universe, AffectedMarks.None, Run(new FakeSource(), 100, null));

        Assert.Equal("screen-skipped:cost", set.WholeCorpusReason);
        Assert.Equal(Words, set.Rows.Select(row => row.Form).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheNewestRecordedScreenIsReadPastTrialsThatSayNothingAboutItsCost() => InStore(database =>
    {
        var jobs = new JobRepository(database);
        var minute = 0;
        void Trial(string backend, string? reason, double seconds, double? parse, string version = "2",
            params TrialAffectedFallback[] refused)
        {
            var affected = new TrialAffected("auto", TrialUniverse.WholeCorpus, 1, 1, "sha256:d", reason, refused,
                new TrialAffectedMarks(0, 0, 0), new TrialAffectedScreen(backend, seconds))
            {
                ScreenCost = parse is null ? null : new TrialScreenCost(TrialScreenCost.Screened, "line", parse, null),
            };
            var input = JsonSerializer.Serialize(new TrialJobInput("{}", null)
            {
                Affected = affected,
                Build = TrialBuildIdentity.Describe(null, version),
            }, MotifJson.CreateOptions());
            var at = $"2026-01-01T00:{minute++:D2}:00.0000000Z";
            jobs.Create($"job{minute}", "key", TrialJobHandler.TrialKind, input, at);
        }
        RecordedScreen? Last(string version = "2") => ScreenCostRule.LastScreen(database, version);

        Assert.Null(Last());
        Trial(MarkedScreenSource.Name, null, 10, 100);
        Assert.Equal(new RecordedScreen(true, 10, 100), Last());
        Assert.Null(Last("3"));
        Trial(MarkedScreenSource.Name, AffectedRunner.BaselineRowsMissing, 11, null);
        Assert.Equal(new RecordedScreen(true, 11, null), Last());
        Trial(MarkedScreenSource.Name, AffectedFallbacks.ScreenStoppedCost, 50, 100);
        Trial("none (cost)", AffectedFallbacks.ScreenSkippedCost, 0, 100);
        Trial("none needed", TrialUniverse.ScopeAll, 0, null);
        Trial(MarkedScreenSource.Name, AffectedBudget.SlotsReason, 600, 100);
        Trial(MarkedScreenSource.Name, AffectedFallbacks.QueryRefused, 1, 100, "2",
            new TrialAffectedFallback("q", "before", AffectedFallbacks.NonHeadRestriction));
        foreach (var transient in new[] { "unavailable", "parser-killed", "memory-killed" })
            Trial(MarkedScreenSource.Name, $"{AffectedFallbacks.ScreenUnavailable}:after-{transient}", 2, 100);
        Trial(MarkedScreenSource.Name, null, 3, 100, "1");
        Assert.Equal(new RecordedScreen(false, 50, 100), Last());
    });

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
                        "sha256:error", 1000, ParserWorkLimit.Default, 2))));
        Save("a1", "sha256:this", ("kept", 4000));
        Save("a2", "sha256:this", ("older", 2000));
        Save("a3", "sha256:other", ("unsaved", 90000));

        var parse = ScreenCostRule.StoredParse(repository, ["kept", "older", "unsaved"],
            new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), "sha256:this");

        // 4 s, 2 s and their mean for the word with no time.
        Assert.Equal(TimeSpan.FromSeconds(9.0 / ScreenCostRule.ScreenThreads).TotalSeconds, parse!.Value.TotalSeconds, 3);
        Assert.Null(ScreenCostRule.StoredParse(repository, ["kept"], null, "sha256:none"));
        // One timed word in ten is enough to go by; one in eleven is not.
        string[] Listed(int count) => ["kept", .. Enumerable.Range(1, count - 1).Select(at => $"untimed{at}")];
        Assert.NotNull(ScreenCostRule.StoredParse(repository, Listed(10), null, "sha256:this"));
        Assert.Null(ScreenCostRule.StoredParse(repository, Listed(11), null, "sha256:this"));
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
