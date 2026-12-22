using SIL.Motif.Commands.Affected;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>Pins when a screen is worth its cost, on a clock the test moves and with no real parser.</summary>
public sealed class ScreenCostRuleTests
{
    private static readonly string[] Words = [.. Enumerable.Range(0, 1000).Select(at => $"w{at:D4}")];

    private sealed class FakeSource : IProbedScreenSource
    {
        public ParseSample? Sample { get; init; }
        public Queue<ScreenProbe> Probes { get; init; } = new();
        public string? ScreenWholeReason { get; init; }
        public List<(int Words, TimeSpan Limit)> Probed { get; } = [];
        public List<string[]> Sampled { get; } = [];
        public List<string> ProbedWords { get; } = [];
        public List<TimeSpan?> Screens { get; } = [];

        public string? ParserSha256 => "sha256:fake";

        public ScreenProbe Probe(MarkedScreenInput input, TimeSpan limit, CancellationToken cancellationToken)
        {
            Probed.Add((input.Words.Count, limit));
            ProbedWords.AddRange(input.Words);
            return Probes.Dequeue();
        }

        public ParseSample? SampleParse(MarkedScreenInput input, TrialLimits? limits, TimeSpan window, CancellationToken cancellationToken)
        {
            Sampled.Add([.. input.Words]);
            return Sample;
        }

        public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken)
        {
            Screens.Add(input.CostCap);
            return new MarkedScreenRun([], [], ScreenWholeReason, "fake", 1);
        }
    }

    private static ScreenProbe Answered(double elapsed, double runSeconds, double build = 0) =>
        new(true, TimeSpan.FromSeconds(elapsed), runSeconds, build);

    private static ScreenProbe Unanswered(double elapsed) => new(false, TimeSpan.FromSeconds(elapsed), 0, 0);

    private static MarkedScreenRun Run(FakeSource source, double? storedParseSeconds, long seed = 7, params string[] analysed)
    {
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), new SteppedClock(DateTimeOffset.UnixEpoch));
        var input = new MarkedScreenInput("before", "after", AffectedMarks.None, Words, "project") { Budget = budget };
        return ScreenCostRule.Run(source, input,
            storedParseSeconds is { } seconds ? new StoredParseTimes(TimeSpan.FromSeconds(seconds), analysed.ToHashSet()) : null,
            null, seed, CancellationToken.None);
    }

    [Theory]
    [InlineData(1.5, "1.5")]
    [InlineData(60, "60")]
    public void AShortParseSkipsWithoutATestAndSaysSoPlainly(double parse, string shown)
    {
        var source = new FakeSource();

        var run = Run(source, parse);

        Assert.Empty(source.Probed);
        Assert.Empty(source.Screens);
        Assert.Equal("screen-skipped:cost", run.WholeCorpusReason);
        Assert.Equal($"No screen: parsing everything takes about {shown} s, too short for a screen to pay.", run.Cost!.Line);
        Assert.Null(run.Cost.ScreenSeconds);
    }

    [Fact]
    public void ASampleParseIsScaledToBothSidesAndReported()
    {
        // 250 words in one second of parsing: 1000 words and two sides take 8 s.
        var source = new FakeSource { Sample = new ParseSample(250, TimeSpan.FromSeconds(1)) };

        var run = Run(source, null);

        Assert.Equal((8.0, "sample-parse", 250, 0, 7L), (run.Cost!.ParseSeconds, run.Cost.ParseBasis, run.Cost.ParseSampleWords,
            run.Cost.ScreenSampleWords, run.Cost.Seed));
        Assert.Equal(TrialScreenCost.Skipped, run.Cost.Decision);
    }

    [Fact]
    public void AnExpensiveParseKeepsTheScreenCappedAtHalfOfIt()
    {
        var source = new FakeSource();
        source.Probes.Enqueue(Answered(3, 1.1, 1));
        source.Probes.Enqueue(Answered(3.2, 1.3, 1));

        var run = Run(source, 500);

        Assert.Null(run.WholeCorpusReason);
        Assert.Equal([TimeSpan.FromSeconds(250)], source.Screens);
        Assert.Equal(TrialScreenCost.Screened, run.Cost!.Decision);
        Assert.Equal((1, 201), (source.Probed[0].Words, source.Probed[1].Words));
        Assert.Equal(201, run.Cost.ScreenSampleWords);
    }

    [Fact]
    public void TheBuildIsPaidOnceASideAndKeptOutOfTheTimePerWord()
    {
        var source = new FakeSource();
        // The one-word run built nothing, as when its word is a plain no; the longer one built for 4 s.
        source.Probes.Enqueue(Answered(10, 0));
        source.Probes.Enqueue(Answered(12, 4.201, 4));

        var run = Run(source, 500);

        // Two sides of 10 s start-up, 4 s build and 1000 words at 1 ms each.
        Assert.Equal(30, run.Cost!.ScreenSeconds);
        Assert.Equal("Screened: it costs about 30 s, parsing everything about 500 s.", run.Cost.Line);
    }

    [Fact]
    public void AnEstimateAtHalfTheParseSkips()
    {
        var source = new FakeSource();
        source.Probes.Enqueue(Answered(10, 1, 1));
        source.Probes.Enqueue(Answered(11, 9.04, 1));

        var run = Run(source, 100);

        // 9 s start-up, 1 s build and 40 ms a word: 2 x (9 + 1 + 40) = 100 s against a 50 s cap.
        Assert.Equal("screen-skipped:cost", run.WholeCorpusReason);
        Assert.Empty(source.Screens);
        Assert.Equal("No screen: it would cost about 100 s, parsing everything about 100 s.", run.Cost!.Line);
    }

    [Fact]
    public void WhenNoQueryBuildWasMeasuredNoEstimateIsClaimedAndTheCapGuardsTheScreen()
    {
        var source = new FakeSource();
        source.Probes.Enqueue(Answered(3, 0));
        source.Probes.Enqueue(Answered(3.1, 0.2));

        var run = Run(source, 500);

        Assert.Equal([TimeSpan.FromSeconds(250)], source.Screens);
        Assert.Null(run.Cost!.ScreenSeconds);
        Assert.Equal("Screened: its test could not measure the query build, parsing everything about 500 s.", run.Cost.Line);
    }

    [Fact]
    public void StartUpAloneReachingHalfTheParseSkipsAfterOneProbe()
    {
        var source = new FakeSource();
        source.Probes.Enqueue(Answered(20, 1, 1));

        var run = Run(source, 70);

        Assert.Single(source.Probed);
        Assert.Empty(source.Screens);
        Assert.Equal("No screen: starting it on both sides takes about 40 s, parsing everything about 70 s.", run.Cost!.Line);
    }

    [Fact]
    public void TheSecondProbeGetsStartUpAndASmallMarginNotTheRestOfThirtySeconds()
    {
        var source = new FakeSource();
        source.Probes.Enqueue(Answered(4, 1, 1));
        source.Probes.Enqueue(Unanswered(6.5));

        Run(source, 1500);

        Assert.Equal([ScreenCostRule.ProbeLimit, TimeSpan.FromSeconds(6.5)], source.Probed.Select(probe => probe.Limit));
    }

    [Fact]
    public void AnUnansweredSecondProbeSkipsWhenTheRateItProvesReachesHalfTheParse()
    {
        var source = new FakeSource();
        source.Probes.Enqueue(Answered(4, 1, 1));
        source.Probes.Enqueue(Unanswered(6));

        // 200 words took over 2 s: two 4 s start-ups and 1000 words at 10 ms are 28 s or more, under 35.
        Assert.Null(Run(source, 70).WholeCorpusReason);

        source.Probes.Enqueue(Answered(4, 1, 1));
        source.Probes.Enqueue(Unanswered(8));
        var run = Run(source, 70);

        Assert.Equal("screen-skipped:cost", run.WholeCorpusReason);
        Assert.Equal("No screen: it would cost at least about 48 s, parsing everything about 70 s.", run.Cost!.Line);
    }

    [Fact]
    public void AnUnansweredSecondProbeProvesNoRateWhenTheFirstMeasuredNoBuild()
    {
        var source = new FakeSource();
        source.Probes.Enqueue(Answered(4, 0));
        source.Probes.Enqueue(Unanswered(30));

        var run = Run(source, 70);

        Assert.Null(run.WholeCorpusReason);
        Assert.Equal([TimeSpan.FromSeconds(35)], source.Screens);
    }

    [Fact]
    public void AnUnansweredFirstProbeRunsTheScreenStoppedAtHalfTheParse()
    {
        var source = new FakeSource();
        source.Probes.Enqueue(Unanswered(30));

        var run = Run(source, 1500);

        Assert.Equal(ScreenCostRule.ProbeLimit, Assert.Single(source.Probed).Limit);
        Assert.Equal([TimeSpan.FromSeconds(750)], source.Screens);
        Assert.Equal(TrialScreenCost.Screened, run.Cost!.Decision);
    }

    [Fact]
    public void AScreenThatPassesTheTestAndRunsPastHalfTheParseIsReportedStopped()
    {
        var source = new FakeSource { ScreenWholeReason = AffectedFallbacks.ScreenStoppedCost };
        source.Probes.Enqueue(Answered(3, 1.1, 1));
        source.Probes.Enqueue(Answered(3.1, 1.3, 1));

        var run = Run(source, 500);

        Assert.Equal("screen-stopped:cost", run.WholeCorpusReason);
        Assert.Equal(TrialScreenCost.Stopped, run.Cost!.Decision);
        Assert.Equal("Screen stopped after 250 s, half the parse cost: parsing everything about 500 s.", run.Cost.Line);
    }

    [Fact]
    public void TheFirstProbeAsksAboutAWordThatParsedWhenOneIsKnown()
    {
        var source = new FakeSource();
        source.Probes.Enqueue(Unanswered(30));

        Run(source, 500, 7, "w0500");

        Assert.Equal(["w0500"], source.ProbedWords);
    }

    [Fact]
    public void TheSameSeedDrawsTheSameSampleAndAnotherSeedDrawsAnother()
    {
        string[] Drawn(long seed)
        {
            var source = new FakeSource();
            source.Probes.Enqueue(Answered(1, 0));
            source.Probes.Enqueue(Unanswered(1));
            Run(source, 500, seed);
            return [.. source.ProbedWords];
        }

        Assert.Equal(Drawn(11), Drawn(11));
        Assert.NotEqual(Drawn(11), Drawn(12));
    }

    // A grammar whose probes take this long; the screen runs until it is stopped.
    private sealed class TimedSource(SteppedClock clock, double one, double many, double sample, double slotWait) : IProbedScreenSource
    {
        public List<TimeSpan> Limits { get; } = [];
        public int Screens { get; private set; }

        /// <summary>The parsing the probes and the screen used, without slot waits.</summary>
        public TimeSpan Charged { get; private set; }

        public string? ParserSha256 => "sha256:fake";

        public ScreenProbe Probe(MarkedScreenInput input, TimeSpan limit, CancellationToken cancellationToken)
        {
            Limits.Add(limit);
            var needs = TimeSpan.FromSeconds(Limits.Count == 1 ? one : many);
            var took = needs < limit ? needs : limit;
            Charged += took;
            var waited = TimeSpan.FromSeconds(slotWait);
            clock.Advance(took + waited);
            input.Budget!.AddSlotWait(waited);
            return new ScreenProbe(needs <= limit, took, 0.1, 0.05);
        }

        public ParseSample? SampleParse(MarkedScreenInput input, TrialLimits? limits, TimeSpan window, CancellationToken cancellationToken)
        {
            clock.Advance(TimeSpan.FromSeconds(sample));
            return null;
        }

        public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken)
        {
            Screens++;
            Charged += input.CostCap!.Value;
            return new MarkedScreenRun([], [], AffectedFallbacks.ScreenStoppedCost, "fake", 1);
        }
    }

    public static TheoryData<double, double, double> Grammars()
    {
        var data = new TheoryData<double, double, double>();
        foreach (var parse in new double[] { 61, 90, 115, 120, 135, 213, 500, 1600 })
            foreach (var (one, many) in new (double, double)[] { (9999, 9999), (29, 9999), (20, 29), (3, 9999), (3, 3.2) })
                data.Add(parse, one, many);
        return data;
    }

    [Theory]
    [MemberData(nameof(Grammars))]
    public void ProbesAndScreenTogetherStayWithinHalfTheParse(double parse, double one, double many)
    {
        using var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), clock);
        var source = new TimedSource(clock, one, many, 0, 0);
        var input = new MarkedScreenInput("before", "after", AffectedMarks.None, Words, "project") { Budget = budget };

        ScreenCostRule.Run(source, input, new StoredParseTimes(TimeSpan.FromSeconds(parse), new HashSet<string>()), null, 7,
            CancellationToken.None);

        Assert.InRange(source.Charged, TimeSpan.Zero, TimeSpan.FromSeconds(parse * ScreenCostRule.Share));
        Assert.Equal(TimeSpan.FromSeconds(Math.Min(30, parse / 4)), source.Limits[0]);
    }

    [Theory]
    [InlineData(61)]
    [InlineData(120)]
    public void AFirstProbeUnansweredAtHalfTheCapSkips(double parse)
    {
        var source = new FakeSource();
        source.Probes.Enqueue(Unanswered(parse / 4));

        var run = Run(source, parse);

        Assert.Empty(source.Screens);
        Assert.Equal("screen-skipped:cost", run.WholeCorpusReason);
    }

    [Fact]
    public void SlotWaitsAreNotTakenOutOfTheCap()
    {
        using var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), clock);
        var source = new TimedSource(clock, 3, 3.2, 0, 100);
        var input = new MarkedScreenInput("before", "after", AffectedMarks.None, Words, "project") { Budget = budget };

        ScreenCostRule.Run(source, input, new StoredParseTimes(TimeSpan.FromSeconds(500), new HashSet<string>()), null, 7,
            CancellationToken.None);

        // Two probes waited 100 s each; only their 6.2 s of parsing count against the 250 s.
        Assert.Equal(1, source.Screens);
        Assert.Equal(TimeSpan.FromSeconds(250), source.Charged);
    }

    [Fact]
    public void AParseThatCannotBeEstimatedSkipsAndSaysSo()
    {
        var source = new FakeSource();

        var run = Run(source, null);

        Assert.Empty(source.Probed);
        Assert.Empty(source.Screens);
        Assert.Equal("screen-skipped:cost", run.WholeCorpusReason);
        Assert.Equal((TrialScreenCost.Skipped, "none"), (run.Cost!.Decision, run.Cost.ParseBasis));
        object? estimate = run.Cost.ParseSeconds;
        Assert.Null(estimate);
        Assert.Equal("No screen: the time to parse everything could not be estimated, so a screen's cost cannot be judged.", run.Cost.Line);
    }

    [Fact]
    public void StoredTimesCountBothSidesLessTheRowsATrialReusesAndOnlyOfThisParserAndLimits()
    {
        var root = MachineScope.UniqueScratch("motif-screen-cost-");
        Directory.CreateDirectory(root);
        try
        {
            using var database = SIL.Motif.Host.Store.MotifDatabase.OpenOwned(Path.Combine(root, "p.motif.db"),
                new SIL.Motif.Contract.Projects.ProjectLocator(Path.Combine(root, "p.fwdata"), "p"),
                SIL.Motif.Host.Store.MotifSchema.CurrentSchema, new Version(1, 0));
            var repository = new AssessmentRepository(database);
            void Save(string id, string token, string parser, int threads, params (string Word, int Ms)[] rows) =>
                repository.Record(new NewAssessmentRecord(id, null, null, "pangloss", "Coverage", "{\"words\":\"all\"}", "sha256:scope",
                    new AssessmentSubject.Words(Selection.Create("s", [.. rows.Select(row => row.Word)]), "whitespace", "1"),
                    token, "sha256:o", "sha256:s", "sha256:g", "f", "p", 0,
                    new AssessmentRecordMaterial.Words([.. rows.Select(row => new AssessedWord(row.Word, "analysed", [], row.Ms))],
                        new BatchInvocationEvidence(id, null, "sha256:source", parser, null, "sha256:words", null, "sha256:tsv", null,
                            "sha256:error", 1000, ParserWorkLimit.Default, threads))));
            Save("a1", "current", "sha256:this", 2, ("kept", 4000));
            Save("a2", "older", "sha256:this", 1, ("stale", 3000));
            Save("a3", "current", "sha256:other", 1, ("unsaved", 90000));

            var stored = ScreenCostRule.StoredParse(repository, ["kept", "stale", "unsaved"],
                new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), "sha256:this", "current");

            // 2 s once for the reused row, 3 s twice, and their mean twice for the word with no time.
            Assert.Equal(TimeSpan.FromSeconds(2 + 6 + 5), stored!.Parse);
            Assert.Equal(["kept", "stale"], stored.Analysed.Order(StringComparer.Ordinal));
            Assert.Null(ScreenCostRule.StoredParse(repository, ["kept"], null, "sha256:none", "current"));
            // One timed word in ten is enough to go by; one in eleven is not.
            string[] Listed(int count) => ["kept", .. Enumerable.Range(1, count - 1).Select(at => $"untimed{at}")];
            Assert.NotNull(ScreenCostRule.StoredParse(repository, Listed(10), null, "sha256:this", "current"));
            Assert.Null(ScreenCostRule.StoredParse(repository, Listed(11), null, "sha256:this", "current"));
        }
        finally { try { Directory.Delete(root, recursive: true); } catch (IOException) { } }
    }
}
