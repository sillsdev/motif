using System.Diagnostics;
using System.Text.Json;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Platform;
using SIL.Motif.Tests.Samples;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Parser;

/// <summary>How a test needs the parser to treat the slow words and the grammar.</summary>
public enum ParserScenario
{
    AllFinish,
    SlowWordsDoNotFinish,
    SlowWordsReachTheWorkLimit,
    SlowWordsReachTheTimeLimit,
    GrammarDoesNotLoad,
}

/// <summary>
/// What a <c>pangloss batch</c> run leaves for Motif to read, held alike to the fake and the pinned parser.
/// Each subclass declares every case as a fact.
/// </summary>
public abstract class ParserRunContract : IDisposable
{
    private const string Quick = "ab";
    private const string OtherQuick = "abg";
    private const string Unparsable = "ba";

    // Each takes the pinned parser seconds on the sample grammar, so a stop always lands before the last one.
    private static readonly string[] Slow = Enumerable.Range(9, 12).Select(count => Quick + new string('g', count))
        .ToArray();

    private readonly string _root = MachineScope.UniqueScratch("motif-parser-contract-");

    protected ParserRunContract() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The parser and the grammar that make it behave as <paramref name="scenario"/> says.</summary>
    protected abstract Task<(string Executable, string Grammar)> ArrangeAsync(
        ParserScenario scenario, IReadOnlyList<string> words, string folder);

    protected async Task CompletedRunAsync(int threads)
    {
        string[] words = [Quick, OtherQuick, Unparsable];

        var run = await RunAsync(ParserScenario.AllFinish, words, threads);

        Assert.True(run.Outcome is PanGlossOutcome.Completed, run.Outcome.Message);
        var lines = Lines(run.Rows);
        Assert.Equal(
            words.SelectMany((word, index) => threads == 1
                ? new[] { $"{index} {word} STARTED", $"{index} {word} done" }
                : [$"{index} {word} done"]),
            lines.Select(line => line.Split('\t'))
                .Select(cells => $"{cells[0]} {cells[1]} {(cells.Length == 3 ? cells[2] : "done")}"));
        var rows = BatchTsvParser.Parse(File.ReadAllText(run.Rows));
        Assert.Equal(words, rows.Select(row => row.Word));
        Assert.Equal([WordOutcome.Analysed, WordOutcome.Analysed, WordOutcome.NoAnalysis],
            rows.Select(row => row.Outcome));
        var evidence = ParseMorphEvidence.Read(File.ReadAllText(run.Analyses), words);
        Assert.Equal([0, 1, 2], evidence.Select(row => row.Index));
        Assert.Equal(words.Length, new BatchProgressReader(words).Read(run.Rows)!.Completed);
    }

    protected async Task StoppedOneThreadRunAsync()
    {
        string[] words = [Quick, OtherQuick, .. Slow];

        var run = await RunAsync(ParserScenario.SlowWordsDoNotFinish, words, threads: 1,
            stopWhen: progress => progress.Completed >= 2 && progress.CurrentWord is not null);

        Assert.IsType<PanGlossOutcome.Cancelled>(run.Outcome);
        var finished = BatchTsvParser.Parse(File.ReadAllText(run.Rows));
        Assert.InRange(finished.Count, 2, words.Length - 1);
        Assert.Equal(words.Take(finished.Count), finished.Select(row => row.Word));
        var kept = Keep(run, words);
        // The stop may land between a word's two writes, so only the rows seen before it are certain.
        Assert.InRange(kept.Count, 2, finished.Count);
        Assert.Equal(words.Take(kept.Count).Order(StringComparer.Ordinal), kept.Order(StringComparer.Ordinal));
        Assert.Equal(words.Take(2), run.Partial.Take(2));
    }

    protected async Task StoppedSeveralThreadRunAsync()
    {
        string[] words = [Quick, OtherQuick, .. Slow, Unparsable];
        TrialWordProgress? atStop = null;

        var run = await RunAsync(ParserScenario.SlowWordsDoNotFinish, words, threads: 4,
            stopWhen: progress =>
            {
                if (progress.Completed < 2) return false;
                atStop = progress;
                return true;
            });

        Assert.IsType<PanGlossOutcome.Cancelled>(run.Outcome);
        Assert.Null(atStop!.CurrentWord);
        var finished = BatchTsvParser.Parse(File.ReadAllText(run.Rows));
        // Rows come in word order, so the last word waits for the slow ones ahead of it.
        Assert.InRange(finished.Count, 2, words.Length - 2);
        Assert.Equal(words.Take(finished.Count), finished.Select(row => row.Word));
        Assert.All(Lines(run.Rows), line => Assert.True(line.Split('\t').Length >= 5, line));
        var kept = Keep(run, words);
        // The stop may land between a word's two writes, so only the rows seen before it are certain.
        Assert.InRange(kept.Count, 2, finished.Count);
        Assert.Equal(words.Take(kept.Count).Order(StringComparer.Ordinal), kept.Order(StringComparer.Ordinal));
        Assert.Equal(words.Take(2), run.Partial.Take(2));
    }

    protected async Task WordsPastTheMaximumAsync()
    {
        string[] words = [Quick, OtherQuick, Unparsable];
        foreach (var threads in new[] { 1, 4 })
        {
            var folder = Folder();
            var (executable, grammar) = await ArrangeAsync(ParserScenario.AllFinish, words, folder);
            var wordList = Path.Combine(folder, "words.txt");
            File.WriteAllLines(wordList, words);
            var rows = Path.Combine(folder, "out.tsv");
            var analyses = Path.Combine(folder, "analyses.jsonl");
            // Motif always asks for every word, so it meets these rows only from a parser that ignores that.
            var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[]
                     {
                         "batch", grammar, wordList, "--out", rows, "--analyses", analyses, "--max-words", "1",
                         "--threads", threads.ToString(),
                     })
                start.ArgumentList.Add(argument);

            var process = ToolProcess.Run(start);

            Assert.True(process.ExitCode == 0, process.Error);
            var lines = Lines(rows);
            Assert.Equal(threads == 1 ? 4 : 3, lines.Length);
            Assert.All(lines.TakeLast(2), line => Assert.Equal("NOTPARSED", line.Split('\t')[3]));
            Assert.Equal(2, BatchNotParsed.Count(rows, null));
            Assert.Equal(2, BatchNotParsed.Count(null, analyses));
            Assert.Equal(3, Lines(analyses).Length);
        }
    }

    protected async Task WorkLimitAsync()
    {
        string[] words = [Quick, Slow[0]];

        var run = await RunAsync(ParserScenario.SlowWordsReachTheWorkLimit, words, threads: 4, work: 200);

        Assert.True(run.Outcome is PanGlossOutcome.Completed, run.Outcome.Message);
        var rows = BatchTsvParser.Parse(File.ReadAllText(run.Rows));
        Assert.Equal([WordOutcome.Analysed, WordOutcome.Capped], rows.Select(row => row.Outcome));
        var evidence = ParseMorphEvidence.Read(File.ReadAllText(run.Analyses), words);
        Assert.Equal([false, true], evidence.Select(row => row.Capped));
        Assert.Equal([false, false], evidence.Select(row => row.TimedOut));
    }

    protected async Task TimeLimitAsync()
    {
        string[] words = [Quick, Slow[0]];

        var run = await RunAsync(ParserScenario.SlowWordsReachTheTimeLimit, words, threads: 4,
            perWord: TimeSpan.FromMilliseconds(100));

        Assert.True(run.Outcome is PanGlossOutcome.Completed, run.Outcome.Message);
        var rows = BatchTsvParser.Parse(File.ReadAllText(run.Rows));
        Assert.Equal([WordOutcome.Analysed, WordOutcome.TimedOut], rows.Select(row => row.Outcome));
        var evidence = ParseMorphEvidence.Read(File.ReadAllText(run.Analyses), words);
        Assert.Equal([false, true], evidence.Select(row => row.TimedOut));
        Assert.Equal([false, false], evidence.Select(row => row.Capped));
    }

    protected async Task GrammarThatDoesNotLoadAsync()
    {
        var run = await RunAsync(ParserScenario.GrammarDoesNotLoad, [Quick], threads: 4);

        var refused = Assert.IsType<PanGlossOutcome.Refused>(run.Outcome);
        Assert.Equal(1, refused.ExitCode);
        var error = PanGlossCompileError.TryRead(refused.StandardError!);
        Assert.NotNull(error);
        Assert.Contains(error.Issues, issue => issue is { Fatal: true, Code: "grammar.compile.failed" });
        Assert.Contains("it could not load the grammar", refused.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(run.Rows));
        Assert.False(File.Exists(run.Analyses));
    }

    private sealed record Run(PanGlossOutcome Outcome, string Folder, IReadOnlyList<string> Partial)
    {
        public string Rows => Path.Combine(Folder, "out.tsv");
        public string Analyses => Path.Combine(Folder, "analyses.jsonl");
    }

    private string Folder() =>
        Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;

    private async Task<Run> RunAsync(ParserScenario scenario, IReadOnlyList<string> words, int threads,
        TimeSpan? perWord = null, int? work = null, Func<TrialWordProgress, bool>? stopWhen = null)
    {
        var folder = Folder();
        var (executable, grammar) = await ArrangeAsync(scenario, words, folder);
        var outputs = Path.Combine(folder, "run");
        IReadOnlyList<string> partial = [];
        using var stop = new CancellationTokenSource();
        using var invoker = new PanGlossInvoker(executable);
        var batch = new PanGlossRequest.Batch(grammar, words, perWord,
            work is { } limit ? limit : ParserWorkLimit.Unbounded)
        {
            CollectAnalyses = true,
            ThreadCount = threads,
            WorkDirectory = outputs,
            OnPartial = rows => partial = rows.Select(row => row.Word).ToArray(),
            OnProgress = stopWhen is null ? null : progress =>
            {
                if (!stop.IsCancellationRequested && stopWhen(progress)) stop.Cancel();
            },
        };
        var outcome = await Wait.Bound(
            invoker.RunAsync(batch, "test:parser-run-contract", stop.Token, wallClockCap: TimeSpan.FromMinutes(5)),
            "the parser run to end", TimeSpan.FromMinutes(3));
        return new Run(outcome, outputs, partial);
    }

    private static IReadOnlyList<string> Keep(Run run, IReadOnlyList<string> words)
    {
        var store = Path.Combine(run.Folder, "resume");
        const string key = "abc123";
        ParseResumeStore.Keep(store, key, run.Folder, words);
        return ParseResumeStore.Read(store, key).Select(kept => kept.Word).ToArray();
    }

    private static string[] Lines(string path) =>
        File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r')).ToArray();
}

public sealed class FakeParserRunContractTests : ParserRunContract
{
    [Fact]
    public Task ACompletedOneThreadRun() => CompletedRunAsync(threads: 1);

    [Fact]
    public Task ACompletedSeveralThreadRun() => CompletedRunAsync(threads: 4);

    [Fact]
    public Task AStoppedOneThreadRunKeepsItsFinishedWords() => StoppedOneThreadRunAsync();

    [Fact]
    public Task AStoppedSeveralThreadRunKeepsItsFinishedWords() => StoppedSeveralThreadRunAsync();

    [Fact]
    public Task WordsPastTheMaximumAreRowsSayingNotParsed() => WordsPastTheMaximumAsync();

    [Fact]
    public Task AWordAtTheWorkLimitIsCapped() => WorkLimitAsync();

    [Fact]
    public Task AWordAtTheTimeLimitIsTimedOut() => TimeLimitAsync();

    [Fact]
    public Task AGrammarThatDoesNotLoadIsRefused() => GrammarThatDoesNotLoadAsync();

    protected override Task<(string Executable, string Grammar)> ArrangeAsync(
        ParserScenario scenario, IReadOnlyList<string> words, string folder)
    {
        var grammar = Path.Combine(folder, "grammar.json");
        File.WriteAllText(grammar, "never read");
        var release = Path.Combine(folder, "release");
        // The words before the first slow one are released; a slow word is held until the run is stopped.
        for (var index = 0; index < words.Count && !IsSlow(words[index]); index++)
            File.WriteAllText(release + "." + index, string.Empty);
        var slowOutcome = scenario switch
        {
            ParserScenario.SlowWordsReachTheWorkLimit => "capped",
            ParserScenario.SlowWordsReachTheTimeLimit => "timed-out",
            _ => "no-analysis",
        };
        FakeParser.Behave(folder, new
        {
            mode = scenario == ParserScenario.GrammarDoesNotLoad ? "fail" : "succeed",
            exitCode = scenario == ParserScenario.GrammarDoesNotLoad ? 1 : 0,
            standardError = scenario == ParserScenario.GrammarDoesNotLoad ? CompileError : null,
            streamProgress = scenario == ParserScenario.SlowWordsDoNotFinish,
            holdEachWordUntil = scenario == ParserScenario.SlowWordsDoNotFinish ? release : null,
            words = words.Select(word => new
            {
                word,
                outcome = IsSlow(word) ? slowOutcome : word == "ba" ? "no-analysis" : "complete",
            }).ToArray(),
        });
        return Task.FromResult((FakeParser.ExecutablePath, grammar));
    }

    private static bool IsSlow(string word) => word.Length > 3;

    private static readonly string CompileError = JsonSerializer.Serialize(new
    {
        schema = PanGlossCompileError.SchemaId,
        schemaVersion = PanGlossCompileError.SchemaVersion,
        status = "compile_error",
        message = "the fake grammar does not load",
        issues = new[]
        {
            new { code = "grammar.compile.failed", text = "the fake grammar does not load", fatal = true },
        },
    });
}

/// <summary>A sample project whose repeated optional suffixes make a long word costly to parse.</summary>
public sealed class CostlyWordSampleProject : IDisposable
{
    private readonly string _root = Path.Combine(TestTempDirectory.RunRoot, "ParserRunContract",
        Guid.NewGuid().ToString("N"));
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _projectPath;

    internal async Task<string> ProjectPathAsync()
    {
        await _gate.WaitAsync();
        try { return _projectPath ??= await BuildAsync(); }
        finally { _gate.Release(); }
    }

    private async Task<string> BuildAsync()
    {
        var fixture = RuntimeSampleProjectFixture.Create("parser-contract");
        var sample = fixture.Sample;
        var tokens = fixture.Tokens;
        sample.Stems = [sample.Stems[0]];
        sample.PartsOfSpeech = [sample.PartsOfSpeech[0]];
        var slots = Enumerable.Range(0, 28).Select(index => tokens.Id + "-slot-" + index).ToArray();
        sample.AffixSlots.AddRange(slots.Select((slot, index) =>
            new RuntimeAffixSlotSpec(slot, tokens.Id + " slot " + index, tokens.NounId, Optional: true)));
        sample.AffixTemplates = [sample.AffixTemplates[0] with { SuffixSlots = slots }];
        // One suffix per slot, all spelled alike, so a word of n suffixes has as many readings as choices of n slots.
        sample.Affixes.AddRange(slots.Select((slot, index) => new RuntimeAffixSpec(
            tokens.Id + "-suffix-" + index, tokens.NounId, [slot], tokens.Id + " suffix " + index,
            [new RuntimeAllomorphSpec(tokens.Id + "-suffix-form-" + index, tokens.SuffixForm)])));
        Directory.CreateDirectory(_root);
        var specPath = Path.Combine(_root, "sample.json");
        await RuntimeSampleProjectFixture.WriteSampleAsync(specPath, sample);
        var builder = new ProcessStartInfo(Path.Combine(BuildOutput.ProductDirectory,
            HostPlatform.IsWindows ? "SIL.Motif.SampleProjects.exe" : "SIL.Motif.SampleProjects"));
        builder.ArgumentList.Add("build");
        builder.ArgumentList.Add(specPath);
        builder.ArgumentList.Add(Path.Combine(_root, "output"));
        var built = ToolProcess.Run(builder);
        Assert.True(built.ExitCode == 0, built.Error);
        using var project = JsonDocument.Parse(built.Output);
        return project.RootElement.GetProperty("projectPath").GetString()!;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        _gate.Dispose();
    }
}

public sealed class RealParserRunContractTests(CostlyWordSampleProject sample)
    : ParserRunContract, IClassFixture<CostlyWordSampleProject>
{
    [RealParserFact]
    public Task ACompletedOneThreadRun() => CompletedRunAsync(threads: 1);

    [RealParserFact]
    public Task ACompletedSeveralThreadRun() => CompletedRunAsync(threads: 4);

    [RealParserFact]
    public Task AStoppedOneThreadRunKeepsItsFinishedWords() => StoppedOneThreadRunAsync();

    [RealParserFact]
    public Task AStoppedSeveralThreadRunKeepsItsFinishedWords() => StoppedSeveralThreadRunAsync();

    [RealParserFact]
    public Task WordsPastTheMaximumAreRowsSayingNotParsed() => WordsPastTheMaximumAsync();

    [RealParserFact]
    public Task AWordAtTheWorkLimitIsCapped() => WorkLimitAsync();

    [RealParserFact]
    public Task AWordAtTheTimeLimitIsTimedOut() => TimeLimitAsync();

    [RealParserFact]
    public Task AGrammarThatDoesNotLoadIsRefused() => GrammarThatDoesNotLoadAsync();

    protected override async Task<(string Executable, string Grammar)> ArrangeAsync(
        ParserScenario scenario, IReadOnlyList<string> words, string folder)
    {
        var executable = PanGlossExecutable.TryLocate()!;
        if (scenario != ParserScenario.GrammarDoesNotLoad) return (executable, await sample.ProjectPathAsync());
        var broken = Path.Combine(folder, "grammar.xml");
        File.WriteAllText(broken, "<nonsense");
        return (executable, broken);
    }
}
