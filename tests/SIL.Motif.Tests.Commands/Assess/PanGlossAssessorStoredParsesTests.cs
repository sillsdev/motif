using SIL.LCModel.Core.WritingSystems;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Assess;

/// <summary>Words offered from an earlier run are taken, sampled or parsed, and the rows say what a parse would.</summary>
[Collection(LcmCacheTestCollection.Name)]
public sealed class PanGlossAssessorStoredParsesTests : IDisposable
{
    private static readonly string Digest = "sha256:" + new string('a', 64);
    private static readonly string[] Stored = [.. Enumerable.Range(0, 25).Select(index => $"word{index:00}")];
    private static readonly string[] All = [.. Stored, "extra"];
    private readonly string _root = MachineScope.UniqueScratch("motif-stored-parses-");
    private readonly string _candidate;
    private readonly string _parser;
    private readonly AssessmentRunStore _paths;
    private readonly PanGlossInvoker _invoker;
    private readonly LowercasePass _casing = LowercasePass.For(new CoreWritingSystemDefinition("ceb"));

    private readonly ITestOutputHelper output;

    public PanGlossAssessorStoredParsesTests(ITestOutputHelper output)
    {
        this.output = output;
        _candidate = Path.Combine(_root, "candidate");
        Directory.CreateDirectory(_candidate);
        File.WriteAllText(Path.Combine(_candidate, "project.fwdata"), "fake grammar bytes");
        _paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker")));
        _parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "parser"));
        FakeParser.BehaveBesideExecutable(_parser, new { words = Array.Empty<object>() });
        _invoker = new PanGlossInvoker(_parser,
            new MachinePanGlossQueue(["Local\\MotifStoredParsesTests-" + Guid.NewGuid().ToString("N")]));
    }

    public void Dispose()
    {
        _invoker.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private int Batches => FakeParser.Invocations(_parser).Count(command => command == "batch");

    private async Task<(WordAnalysis[] Rows, BatchInvocationEvidence Evidence)> RunAsync(
        IReadOnlyList<string> words, StoredParses? stored = null, List<TrialWordProgress>? progress = null,
        TrialLimits? secondPass = null)
    {
        // Words an earlier run of the test parsed would otherwise be resumed instead of reaching the parser.
        if (Directory.Exists(_paths.ParseResumeDirectory))
            Directory.Delete(_paths.ParseResumeDirectory, recursive: true);
        var assessor = new PanGlossAssessor(_paths, _invoker, BatchInvocationEvidence.DigestFile, (_, _) => new LowercasePassLookup.Resolved(_casing));
        var produced = await assessor.ProduceAsync(new AssessmentScope.Words(words, [AssessmentKind.Coverage],
            TimeSpan.FromMilliseconds(700), 123) { SecondPass = secondPass }, _candidate,
            progress is null ? null : report => { lock (progress) progress.Add(report); },
            null, CancellationToken.None, null, stored: stored);
        var coverage = produced.Single(item => item.Kind == AssessmentKind.Coverage);
        var rows = Assert.IsType<AssessmentRaw.Batch>(coverage.Raw).Analysis.Words.ToArray();
        coverage.ArtifactLease?.Dispose();
        return (rows, coverage.Invocation!);
    }

    private async Task<StoredParses> StoredFromARunAsync()
    {
        var (rows, evidence) = await RunAsync(Stored);
        return new StoredParses(Digest, "job/earlier", rows.Select(row => (new AssessedWord(row.Word, "no-analysis", [], row.ElapsedMs)
            { Morphology = row.Morphology, ParserWork = row.ParserWork }, evidence)));
    }

    private static object[] Answered(IEnumerable<WordAnalysis> rows) =>
        [.. rows.Select(row => (object)(row.Index, row.Word, row.Outcome, row.Morphology!.Analyses.Count))];

    [Fact]
    public async Task ADifferenceAfterWordsWereTakenParsesThemTooAndReportsProgressOverEveryWord()
    {
        var stored = await StoredFromARunAsync();
        var odd = stored.Sample(Stored)[0];
        FakeParser.BehaveBesideExecutable(_parser, new { words = new[] { new { word = odd, outcome = "complete" } } });
        var full = await RunAsync(All);
        var batches = Batches;
        var progress = new List<TrialWordProgress>();

        var second = await RunAsync(All, stored, progress);

        Assert.Equal((0, StoredParses.SampleSize, 1), (stored.Taken, stored.Compared, stored.Differences));
        Assert.Equal(batches + 2, Batches);
        Assert.Equal(Answered(full.Rows), Answered(second.Rows));
        Assert.All(progress, report => Assert.Equal(All.Length, report.Total));
        Assert.All(progress, report => Assert.InRange(report.Completed, 0, All.Length));
        Assert.Equal(All.Length, progress[^1].Completed);
    }

    [Fact]
    public async Task ASecondPassCountsItsOwnWordsAndTheFirstCountsTheTakenOnesAsDone()
    {
        var stored = await StoredFromARunAsync();
        FakeParser.BehaveBesideExecutable(_parser, new { words = new[] { new { word = "extra", outcome = "capped" } } });
        var progress = new List<TrialWordProgress>();

        await RunAsync(All, stored, progress, new TrialLimits(TimeSpan.FromSeconds(5), 456));

        Assert.Equal(Stored.Length - StoredParses.SampleSize, stored.Taken);
        var second = progress.Where(report => report.SecondPass).ToArray();
        Assert.NotEmpty(second);
        Assert.All(second, report => Assert.Equal(1, report.Total));
        Assert.All(progress.Where(report => !report.SecondPass), report => Assert.Equal(All.Length, report.Total));
    }

    [Fact]
    public async Task AListHeldWholeIsSampledWhenAnotherListOfTheRunParses()
    {
        var stored = await StoredFromARunAsync();
        stored.BatchRunsAnyway = true;
        var batches = Batches;

        var second = await RunAsync(Stored, stored);

        Assert.Equal((Stored.Length - StoredParses.SampleSize, StoredParses.SampleSize, 0),
            (stored.Taken, stored.Compared, stored.Differences));
        Assert.Equal(batches + 1, Batches);
        Assert.Equal(Stored.Length, second.Rows.Length);
    }

    [Fact]
    public async Task AListWhoseWholeSampleTimesOutTakesNothing()
    {
        var stored = await StoredFromARunAsync();
        stored.BatchRunsAnyway = true;
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            words = Stored.Select(word => new { word, outcome = "timed-out" }).ToArray(),
        });
        var full = await RunAsync(Stored);

        var second = await RunAsync(Stored, stored);

        Assert.Equal((0, 0), (stored.Taken, stored.Compared));
        Assert.Null(second.Evidence.TakenOver);
        Assert.Equal(Answered(full.Rows), Answered(second.Rows));
    }

    [Fact]
    public async Task TheRecordNamesTheWordsItTookAndReportsNoSecondPassOfItsOwn()
    {
        var (rows, evidence) = await RunAsync(Stored);
        var limit = new ParserWorkLimit(999);
        var source = evidence with { SecondPassScreen = new SecondPassScreen(1, 1, 0, 0, 1, limit, "") };
        var stored = new StoredParses(Digest, "job/earlier", rows.Select(row =>
            (new AssessedWord(row.Word, "no-analysis", [], row.ElapsedMs) { Morphology = row.Morphology }, source)));

        var second = await RunAsync(All, stored);

        Assert.Equal(new TakenOverParses("job/earlier", Stored.Length - StoredParses.SampleSize)
            { SecondPassWorkLimit = limit },
            second.Evidence.TakenOver);
        Assert.Null(second.Evidence.SecondPassScreen);
        Assert.Null(second.Evidence.StoppedWordRetry);
        // Reuse still sees the limit the taken words were settled under.
        Assert.Equal(limit, second.Evidence.SecondPassWorkLimit);
    }

    [Fact]
    public async Task AWordOfInvalidShapeProvesNothingAboutTheRunThatGaveIt()
    {
        var (_, evidence) = await RunAsync(["motifa"]);
        var words = Enumerable.Range(0, StoredParses.OtherFileFloor).Select(index => $"word{index:000}").ToArray();
        ParseWordEvidence Row(string word, bool invalid) =>
            new(ParseMorphEvidence.Schema, 0, word, 0, false, false, invalid, [], []);
        var stored = new StoredParses(Digest, null, []);
        stored.AddFromOtherFile(words.Select(word =>
            (new AssessedWord(word, "no-analysis", [], 0) { Morphology = Row(word, false) }, evidence)));
        var sample = stored.Sample(words);

        stored.Compare(sample.Select(word => new WordAnalysis(0, word, 0, WordOutcome.NoAnalysis, "-")
            { Morphology = Row(word, true) }));

        Assert.Equal(StoredParses.OtherFileSampleSize, sample.Count);
        Assert.Equal((0, true), (stored.Compared, stored.Rejected));
    }

    [Fact]
    public async Task WhatIsKeptOfAStoredWordIsSmall()
    {
        var (_, evidence) = await RunAsync(["motifa"]);
        const int count = 20_000;
        var before = GC.GetAllocatedBytesForCurrentThread();

        var stored = new StoredParses(Digest, "job/earlier", Enumerable.Range(0, count).Select(index =>
        {
            var word = $"word{index:000000}";
            var morphs = Enumerable.Range(0, 3)
                .Select(morph => new ParseMorph($"m{index}-{morph}", Guid.NewGuid().ToString(), null, null)).ToArray();
            var morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, index, word, 3, false, false, false,
                [new ParseAnalysis(morphs)], []);
            return (new AssessedWord(word, "analysed", [], 3) { Morphology = morphology, ParserWork = 100 }, evidence);
        }));

        var bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / count;
        output.WriteLine($"stored word: at most {bytes} bytes ({count} words, one reading of three morphs)");
        Assert.Equal(count, stored.Offered);
        // Allocation, so it counts what was read and dropped as well as what is kept.
        Assert.InRange(bytes, 1, 6_000);
    }
}

