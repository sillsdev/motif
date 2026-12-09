using System.Text.RegularExpressions;
using System.Text.Json;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.PanGloss;

/// <summary>
/// The invocation module against the fake executable: argument shaping per subcommand, both streams
/// drained, admission and containment, the wall-clock cap, cancellation, and every failure as an outcome.
/// </summary>
public sealed class PanGlossInvokerTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "motif-invoker-" + Guid.NewGuid().ToString("N"));

    public PanGlossInvokerTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException exception)
        {
            _output.WriteLine($"Temporary parser cleanup refused (HRESULT 0x{exception.HResult:X8}): {exception.Message}");
        }
    }

    [Fact]
    public async Task TerminalWaitReportsWhenContainmentCannotConfirmRootExit()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var containment = new StalledContainment();
        using var child = new PanGlossChildProcess(new StalledChild(release.Task));
        var confirmation = containment.TerminateAndConfirmAsync(child);
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                confirmation.WaitAsync(Wait.Scaled(TimeSpan.FromSeconds(15))));
        }
        finally
        {
            release.TrySetResult();
            try { await confirmation; }
            catch (OperationCanceledException) { }
        }
    }

    private sealed class StalledContainment() : PanGlossContainmentJob(new(null, null, false, "", "", "", []))
    {
        public override PanGlossChildProcess Start(ProcessStartInfo startInfo) => throw new NotSupportedException();
        public override void Terminate(PanGlossChildProcess process) { }
        public override void Dispose() { }
    }

    private sealed class StalledChild(Task release) : IPanGlossChildProcess
    {
        public int Id => 1;
        public int ExitCode => 0;
        public PanGlossMemoryKill? MemoryKill => null;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => release.WaitAsync(cancellationToken);
        public Task<string> ReadStandardOutputAsync() => Task.FromResult("");
        public Task<string> ReadStandardErrorAsync() => Task.FromResult("");
        public void KillProcessTree() { }
        public void Dispose() { }
    }

    [Fact]
    public void FlushedResultsRetainTheSlowestWordWhileTheNextWordIsStillRunning()
    {
        var path = Path.Combine(_root, "slowest-progress.tsv");
        var reader = new BatchProgressReader(["fast", "slow", "held"]);
        File.WriteAllText(path, "0\tfast\t2500\tok\t-\n1\tslow\t54000\tok\t-\n2\theld\tSTARTED\n");
        var progress = reader.Read(path);
        Assert.Equal(2, progress?.Completed);
        Assert.Equal("held", progress?.CurrentWord);
        var json = JsonSerializer.Serialize(progress, SIL.Motif.Contract.MotifJson.CreateOptions());
        Assert.Contains("\"SlowestWord\":", json);
        using var document = JsonDocument.Parse(json);
        Assert.Equal("slow", document.RootElement.GetProperty("SlowestWord").GetProperty("Word").GetString());
        Assert.Equal(54000, document.RootElement.GetProperty("SlowestWord").GetProperty("ElapsedMs").GetDouble());
    }

    [Fact]
    public void ProgressReadsParserWorkFromTheLastColumnAndRanksTheSlowestWordByThem()
    {
        var path = Path.Combine(_root, "work-progress.tsv");
        var reader = new BatchProgressReader(["quick", "heavy", "stopped"]);
        // Headerless work-column rows end with the parser work; the slow wall clock belongs to the light word.
        File.WriteAllText(path,
            "0\tquick\t90000\tok\t-\t40\n" +
            "1\theavy\t10\tok\tsig\t9000\n" +
            "2\tstopped\t20\tCAP\tsig\t7000\n");

        var progress = reader.Read(path);

        Assert.Equal(new ParseWordTiming("heavy", 10) { ParserWork = 9000 }, progress?.SlowestWord);
        Assert.Equal([new StoppedParseWord("stopped", "CAP", 20) { ParserWork = 7000 }], progress?.StoppedWords);
    }

    [Fact]
    public void MemoryCappedWordIsReportedAsStoppedInProgress()
    {
        var path = Path.Combine(_root, "memory-progress.tsv");
        var reader = new BatchProgressReader(["word"]);
        File.WriteAllText(path, "0\tword\t12\tMEMCAP\t-\n");
        Assert.Equal([new StoppedParseWord("word", "MEMCAP", 12)], reader.Read(path)?.StoppedWords);
    }

    [Fact]
    public void ProgressReadsParserWorkByNameWhenTheBatchHasAHeader()
    {
        var path = Path.Combine(_root, "headed-progress.tsv");
        var reader = new BatchProgressReader(["one"]);
        File.WriteAllText(path, "index\tword\telapsed_ms\tstatus\tsignature\twork_steps\n0\tone\t12\tTIMEOUT\tsig\t321\n");

        var progress = reader.Read(path);

        Assert.Equal([new StoppedParseWord("one", "TIMEOUT", 12) { ParserWork = 321 }], progress?.StoppedWords);
    }

    [Fact]
    public void BatchProgressTracksTheLatestStartedUnfinishedWord()
    {
        var path = Path.Combine(_root, "progress.tsv");
        File.WriteAllText(path, "0\tone\tSTARTED\n0\tone\t12\tanalysed\tsig\n1\ttwo\tSTARTED\n");
        var reader = new BatchProgressReader(["one", "two"]);

        var progress = reader.Read(path);

        Assert.Equal(1, progress?.Completed);
        Assert.Equal(2, progress?.Total);
        Assert.Equal("two", progress?.CurrentWord);

        File.AppendAllText(path, "1\ttwo\t8\tanalysed\tsig");
        Assert.Equal(1, reader.Read(path)?.Completed);

        File.AppendAllText(path, "\n");
        var finished = reader.Read(path);
        Assert.Equal(2, finished?.Completed);
        Assert.Null(finished?.CurrentWord);
    }

    [Fact]
    public void BatchProgressCountsParallelCompletionsAndReturnsToTheOtherActiveWord()
    {
        var path = Path.Combine(_root, "parallel-progress.tsv");
        File.WriteAllText(path,
            "0\tone\tSTARTED\n1\ttwo\tSTARTED\n2\tthree\tSTARTED\n2\tthree\t12\tCAP\tsig\n");
        var reader = new BatchProgressReader(["one", "two", "three"]);

        var progress = reader.Read(path);

        Assert.Equal(1, progress?.Completed);
        Assert.Equal(3, progress?.Total);
        Assert.Equal("two", progress?.CurrentWord);
        Assert.Equal([new StoppedParseWord("three", "CAP", 12)], progress?.StoppedWords);
        Assert.Equal(new ParseWordTiming("three", 12), progress?.SlowestWord);

        File.AppendAllText(path, "1\ttwo\t12\tTIMEOUT\tsig\n");
        var parallelCompletion = reader.Read(path);
        Assert.Equal(2, parallelCompletion?.Completed);
        Assert.Equal("one", parallelCompletion?.CurrentWord);
        Assert.Equal(new[]
        {
            new StoppedParseWord("two", "TIMEOUT", 12),
            new StoppedParseWord("three", "CAP", 12),
        }, parallelCompletion?.StoppedWords);
        Assert.Equal(new ParseWordTiming("two", 12), parallelCompletion?.SlowestWord);

        File.AppendAllText(path, "0\tone\t12\tanalysed\tsig\n");
        var finished = reader.Read(path);
        Assert.Equal(3, finished?.Completed);
        Assert.Null(finished?.CurrentWord);
        Assert.Equal(parallelCompletion?.StoppedWords, finished?.StoppedWords);
        Assert.Equal(new ParseWordTiming("one", 12), finished?.SlowestWord);
    }

    [Fact]
    public void BatchProgressReaderPreservesAppendedPartialUtf8RowsInSequence()
    {
        var path = Path.Combine(_root, "incremental-progress.tsv");
        var word = "māŋ";
        var reader = new BatchProgressReader([word, "two"]);
        File.WriteAllBytes(path, []);

        Assert.Null(reader.Read(path));
        AppendBytes(path, Encoding.UTF8.GetBytes($"0\t{word}\tSTARTED\n"));
        var started = new TrialWordProgress(0, 2, word);
        Assert.Equal(started, reader.Read(path));

        var nextRows = Encoding.UTF8.GetBytes($"0\t{word}\t12\tanalysed\tñ\n1\ttwo\tSTARTED\n");
        var split = Array.IndexOf(nextRows, (byte)0xC3) + 1;
        AppendBytes(path, nextRows[..split]);
        Assert.Equal(started, reader.Read(path));
        AppendBytes(path, nextRows[split..]);
        var secondStarted = new TrialWordProgress(1, 2, "two") { SlowestWord = new ParseWordTiming(word, 12) };
        Assert.Equal(secondStarted, reader.Read(path));
        Assert.Equal(secondStarted, reader.Read(path));

        var finalRow = Encoding.UTF8.GetBytes("1\ttwo\t8\tanalysed\tfinal\n");
        AppendBytes(path, finalRow[..^1]);
        Assert.Equal(secondStarted, reader.Read(path));
        AppendBytes(path, finalRow[^1..]);
        Assert.Equal(new TrialWordProgress(2, 2, null) { SlowestWord = new ParseWordTiming(word, 12) }, reader.Read(path));
    }

    [Fact]
    public void TextSnapshotKeepsUtf8BomDecodingAndHashesTheOriginalBytes()
    {
        var path = Path.Combine(_root, "bom.tsv");
        var text = "0\tword\t5\tok\tsignature\n";
        var body = Encoding.UTF8.GetBytes(text);
        var bytes = new byte[Encoding.UTF8.Preamble.Length + body.Length];
        Encoding.UTF8.Preamble.CopyTo(bytes.AsSpan());
        body.CopyTo(bytes.AsSpan(Encoding.UTF8.Preamble.Length));
        File.WriteAllBytes(path, bytes);

        var snapshot = BatchInvocationEvidence.ReadTextWithDigest(path);

        Assert.Equal(text, snapshot.Text);
        Assert.Equal(BatchInvocationEvidence.DigestFile(path), snapshot.Sha256);
        Assert.True(BatchInvocationEvidence.TextMatchesDigest(snapshot.Text, snapshot.Sha256));
    }

    [Fact]
    public void TextDigestStreamsASurrogatePairAcrossTheBufferBoundary()
    {
        var path = Path.Combine(_root, "unicode.tsv");
        var text = new string('a', 4095) + char.ConvertFromUtf32(0x1F642) + new string('z', 4097);
        File.WriteAllBytes(path, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text));

        var snapshot = BatchInvocationEvidence.ReadTextWithDigest(path);

        Assert.Equal(text, snapshot.Text);
        Assert.True(BatchInvocationEvidence.TextMatchesDigest(snapshot.Text, snapshot.Sha256));
    }

    [Fact]
    public async Task BatchReportsTheCurrentWordBeforeTheNextOneCompletes()
    {
        var project = Project("batch-progress");
        var release = Path.Combine(_root, "release-word");
        FakeParser.Behave(_root, new { streamProgress = true, holdEachWordUntil = release });
        using var invoker = Invoker();
        var seen = new ConcurrentQueue<TrialWordProgress>();

        var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(project,
            ["one", "two"], TimeSpan.FromSeconds(1))
        {
            OnProgress = progress =>
            {
                seen.Enqueue(progress);
                // The fake finishes a word only once Motif has reported that the parser is on it.
                if (progress.CurrentWord is not null)
                    File.WriteAllText(release + "." + progress.Completed, string.Empty);
            },
        }, "test:batch-progress", CancellationToken.None);

        Assert.True(outcome is PanGlossOutcome.Completed, outcome.Message);
        var updates = seen.ToArray();
        Assert.Contains(new TrialWordProgress(0, 2, "one"), updates);
        Assert.Contains(new TrialWordProgress(1, 2, "two") { SlowestWord = new ParseWordTiming("one", 3) }, updates);
        Assert.Equal(new TrialWordProgress(2, 2, null) { SlowestWord = new ParseWordTiming("one", 3) }, updates[^1]);
        Assert.Equal(updates.Distinct(), updates);
        Assert.All(updates.Zip(updates.Skip(1)), pair => Assert.True(pair.First.Completed <= pair.Second.Completed));
    }

    [Fact]
    public async Task ProgressCallbackFailureDoesNotFailTheCompletedBatch()
    {
        var project = Project("batch-progress-callback-failure");
        FakeParser.Behave(_root, new { streamProgress = true, delayMilliseconds = 50 });
        using var invoker = Invoker();
        var callbacks = 0;

        var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(project,
            ["one"], TimeSpan.FromSeconds(1))
        {
            OnProgress = _ =>
            {
                Interlocked.Increment(ref callbacks);
                throw new InvalidOperationException("progress sink unavailable");
            },
        }, "test:batch-progress-callback-failure", CancellationToken.None);

        Assert.IsType<PanGlossOutcome.Completed>(outcome);
        Assert.True(callbacks > 0);
    }

    [Fact]
    public void ProgressMatchesTheParserTrimmedWord()
    {
        var path = Path.Combine(_root, "trimmed-progress.tsv");
        File.WriteAllText(path, "0\tone\tSTARTED\n");

        Assert.Equal(" one ", new BatchProgressReader([" one "]).Read(path)?.CurrentWord);
    }

    [Fact]
    public async Task FastBatchPublishesItsFinalWordCount()
    {
        var project = Project("fast-batch-progress");
        using var invoker = Invoker();
        var seen = new ConcurrentQueue<TrialWordProgress>();

        var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(project,
            ["one", "two"], TimeSpan.FromSeconds(1)) { OnProgress = seen.Enqueue },
            "test:fast-batch-progress", CancellationToken.None);

        Assert.IsType<PanGlossOutcome.Completed>(outcome);
        Assert.Contains(seen, item => item.Completed == 2 && item.Total == 2 && item.CurrentWord is null);
    }

    [Fact]
    public async Task Stats_ArgvIsStatsGrammarCacheThenForwardedInOrder_AndCompletedCarriesBothStreams()
    {
        var grammar = Project("stats");
        var cache = Path.Combine(_root, "stats.cache");
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Stats(grammar, cache, ["--group", "word", "--json"]),
            "test:stats", CancellationToken.None);

        var completed = Assert.IsType<PanGlossOutcome.Completed>(outcome);
        Assert.Contains("\"orientation\":\"word\"", completed.Output, StringComparison.Ordinal);
        Assert.Equal(["stats", grammar, "--cache", cache, "--group", "word", "--json"], Argv(grammar));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task GrammarHealthRefusesWithTheTypedErrorWhenPanGlossExitsWithAnErrorDocument(int exitCode)
    {
        var grammar = Project("grammar-health-typed-error");
        FakeParser.Behave(_root, new { mode = "fail", exitCode, standardError = "the grammar could not be read" });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.GrammarHealth(grammar, "p"), "test:grammar-health-typed-error", CancellationToken.None);

        var refused = Assert.IsType<PanGlossOutcome.Refused>(outcome);
        Assert.Equal(exitCode, refused.ExitCode);
        Assert.Contains("\"schema\":\"pangloss.error\"", refused.StandardOutput, StringComparison.Ordinal);
        Assert.Contains($"pangloss grammar-health exited {exitCode}", refused.Detail, StringComparison.Ordinal);
        Assert.Contains("the grammar could not be read", refused.Detail, StringComparison.Ordinal);
        Assert.Contains("See pangloss --help.", refused.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GrammarHealthReturnsItsReportWhenPanGlossExitsNonzero()
    {
        var grammar = Project("grammar-health-error");
        const string report = "{\"schema\":\"pangloss.grammar-health\",\"schemaVersion\":6,\"locale\":\"en\",\"fieldworks_project\":{\"name\":\"p\",\"source\":\"argument\"},\"summary\":[],\"diagnostics\":[]}";
        FakeParser.Behave(_root, new { ExitCode = 1, GrammarHealthReportJson = report });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.GrammarHealth(grammar, "p"), "test:grammar-health-error", CancellationToken.None);

        var completed = Assert.IsType<PanGlossOutcome.Completed>(outcome);
        Assert.Equal(report, completed.Output);
    }

    [Fact]
    public async Task ChildEnvironmentKeepsDotnetRootSoAnApphostParserFindsItsRuntime()
    {
        var grammar = Project("dotnet-root-environment");
        var previous = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        // The running runtime's own root, so the fake apphost still starts with the variable set.
        var runtimeRoot = Path.GetFullPath(Path.Combine(
            System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        Environment.SetEnvironmentVariable("DOTNET_ROOT", previous ?? runtimeRoot);
        try
        {
            using var invoker = Invoker();
            var outcome = await invoker.RunAsync(
                new PanGlossRequest.Stats(grammar, Path.Combine(_root, "cache"), []),
                "test:dotnet-root-environment", CancellationToken.None);

            Assert.IsType<PanGlossOutcome.Completed>(outcome);
            Assert.Contains("DOTNET_ROOT", EnvironmentNames(grammar));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_ROOT", previous);
        }
    }

    [Fact]
    public async Task ChildEnvironmentDoesNotReceiveAnUnrelatedParentVariable()
    {
        var grammar = Project("minimal-environment");
        var sentinel = "MOTIF_TEST_SENTINEL_" + Guid.NewGuid().ToString("N");
        var previous = Environment.GetEnvironmentVariable(sentinel);
        Environment.SetEnvironmentVariable(sentinel, "must-not-cross-process-boundary");
        try
        {
            using var invoker = Invoker();
            var outcome = await invoker.RunAsync(
                new PanGlossRequest.Stats(grammar, Path.Combine(_root, "cache"), []),
                "test:minimal-environment", CancellationToken.None);

            Assert.IsType<PanGlossOutcome.Completed>(outcome);
            Assert.DoesNotContain(sentinel, EnvironmentNames(grammar));
        }
        finally
        {
            // The real process variable is the boundary this test is proving.
            Environment.SetEnvironmentVariable(sentinel, previous);
        }
    }

    [Fact]
    public async Task AWrongDescriptionRefusesBeforeTheFirstBatch()
    {
        var project = Project("wrong-description");
        var executable = FakeParser.CopyWithWrongDescription(Path.Combine(_root, "wrong-parser"));
        using var queue = NewQueue();
        using var invoker = new PanGlossInvoker(executable, queue);

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Batch(project, ["motifa"], TimeSpan.FromSeconds(1)),
            "test:wrong-description", CancellationToken.None);

        var unavailable = Assert.IsType<PanGlossOutcome.Unavailable>(outcome);
        Assert.Contains(executable, unavailable.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(project)!, "_pangloss-argv.json")));
    }

    [Fact]
    public async Task BatchChecksAnalysesAgainstTheCachedDescriptionBeforeLaunchingThatRequest()
    {
        var project = Project("batch-capability-cache");
        var executable = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "batch-capability-parser"));
        FakeParser.OmitDescribeEntries(executable, "batch --analyses");
        using var queue = NewQueue();
        using var invoker = new PanGlossInvoker(executable, queue);

        var ordinary = await invoker.RunAsync(
            new PanGlossRequest.Batch(project, ["motifa"], TimeSpan.FromSeconds(1)),
            "test:batch-capability-cache", CancellationToken.None);
        var morphology = await invoker.RunAsync(
            new PanGlossRequest.Batch(project, ["motifa"], TimeSpan.FromSeconds(1)) { CollectAnalyses = true },
            "test:batch-capability-cache", CancellationToken.None);

        Assert.IsType<PanGlossOutcome.Completed>(ordinary);
        var unavailable = Assert.IsType<PanGlossOutcome.Unavailable>(morphology);
        Assert.Contains("batch --analyses", unavailable.Message, StringComparison.Ordinal);
        Assert.Equal(["describe", "batch"], FakeParser.Invocations(executable));
    }

    [Fact]
    public async Task GrammarHealthAsksForTheShadowedReport()
    {
        var project = Project("shadowed-declared");
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.GrammarHealth(project, "p") { Shadowed = true }, "test:shadowed-declared", CancellationToken.None);

        var completed = Assert.IsType<PanGlossOutcome.Completed>(outcome);
        Assert.Contains("--shadowed", Argv(project));
        Assert.NotNull(GrammarHealthReportReader.ReadResponse(completed.Output, shadowedRequested: true).ShadowedAlternates);
    }

    [Fact]
    public async Task TraceChecksItsEmittedFlagsBeforeLaunchingParse()
    {
        var grammar = Project("trace-capability");
        var executable = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "trace-capability-parser"));
        FakeParser.OmitDescribeEntries(executable, "parse --trace-details");
        using var queue = NewQueue();
        using var invoker = new PanGlossInvoker(executable, queue);

        var outcome = await invoker.RunAsync(new PanGlossRequest.Trace(grammar, "motifa"),
            "test:trace-capability", CancellationToken.None);

        var unavailable = Assert.IsType<PanGlossOutcome.Unavailable>(outcome);
        Assert.Contains("parse --trace-details", unavailable.Message, StringComparison.Ordinal);
        Assert.Equal(["describe"], FakeParser.Invocations(executable));
    }

    [Fact]
    public async Task TraceAllowsTheDescribedOptionalValueToBeOmittedBeforeItsOtherFlags()
    {
        var grammar = Project("trace-optional-value");
        var executable = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "trace-optional-parser"));
        using var queue = NewQueue();
        using var invoker = new PanGlossInvoker(executable, queue);

        var outcome = await invoker.RunAsync(new PanGlossRequest.Trace(grammar, "motifa"),
            "test:trace-optional-value", CancellationToken.None);

        Assert.IsType<PanGlossOutcome.Completed>(outcome);
        Assert.Equal(["parse", grammar, "motifa", "--trace", "--json", "--trace-details"],
            Argv(grammar));
        Assert.Equal(["describe", "parse"], FakeParser.Invocations(executable));
    }

    [Fact]
    public async Task ATraceWithAParserWorkLimitPassesItAfterTheTraceFlags()
    {
        var grammar = Project("trace-parser-work-limit");
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(new PanGlossRequest.Trace(grammar, "motifa") { ParserWorkLimit = 700 },
            "test:trace-parser-work-limit", CancellationToken.None);

        Assert.IsType<PanGlossOutcome.Completed>(outcome);
        Assert.Equal(["parse", grammar, "motifa", "--trace", "--json", "--trace-details",
            "--work-cap", "700"], Argv(grammar));
    }

    [Fact]
    public async Task ARuleCostsRequestAsksForTheCostliestObjectsUnderTheWorkLimitWithoutATrace()
    {
        var grammar = Project("rule-costs");
        FakeParser.Behave(_root, new
        {
            RuleCostsJson = "{\"topN\":25,\"objectCount\":1,\"workSteps\":100,\"attributedWorkSteps\":90,\"unattributedWorkSteps\":10," +
                "\"stopped\":false,\"reproducible\":true,\"objects\":[{\"kind\":\"morphRule\",\"key\":\"mr1\",\"label\":\"N+V compound\"," +
                "\"stratum\":\"Main\",\"direction\":\"analysis\",\"work_steps\":90,\"attempts\":4,\"outputs\":1,\"selfElapsedNs\":null}]}",
        });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(new PanGlossRequest.RuleCosts(grammar, "motifa", 25) { ParserWorkLimit = 700 },
            "test:rule-costs", CancellationToken.None);

        var completed = Assert.IsType<PanGlossOutcome.Completed>(outcome);
        Assert.Equal(["parse", grammar, "motifa", "--rule-costs=25", "--work-cap", "700"], Argv(grammar));
        Assert.True(PanGlossRuleCosts.TryRead(completed.Output, out var costs, out _));
        Assert.Equal(90, Assert.Single(costs!.Objects).WorkSteps);
        Assert.Equal("N+V compound", costs.Objects[0].Label);
    }

    [Fact]
    public async Task ARuleCostsRequestIsUnavailableWhenTheParserDoesNotDeclareTheFlag()
    {
        var grammar = Project("rule-costs-capability");
        var executable = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "rule-costs-capability-parser"));
        FakeParser.OmitDescribeEntries(executable, "parse --rule-costs");
        using var queue = NewQueue();
        using var invoker = new PanGlossInvoker(executable, queue);

        var outcome = await invoker.RunAsync(new PanGlossRequest.RuleCosts(grammar, "motifa", 25),
            "test:rule-costs-capability", CancellationToken.None);

        var unavailable = Assert.IsType<PanGlossOutcome.Unavailable>(outcome);
        Assert.Contains("parse --rule-costs", unavailable.Message, StringComparison.Ordinal);
        Assert.Equal(["describe"], FakeParser.Invocations(executable));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ATraceWhoseSearchStoppedKeepsItsDocumentWhenPanGlossExitsZero(bool capped, bool timedOut)
    {
        var grammar = Project("trace-stopped-nonzero");
        FakeParser.Behave(_root, new
        {
            ExitCode = 0, TraceCapped = capped, TraceTimedOut = timedOut,
            TraceJson = "{\"type\":\"WordAnalysis\",\"inputShape\":\"motifa\",\"children\":[]}",
        });
        using var invoker = Invoker();
        var tracer = new PanGlossTracer(invoker);

        var outcome = await tracer.TraceAsync(grammar, "motifa", CancellationToken.None);

        var stopped = Assert.IsType<PanGlossTraceOutcome.Incomplete>(outcome);
        Assert.NotNull(stopped.Tree);
        Assert.Equal(capped, stopped.Details!.Capped);
        Assert.Equal(timedOut, stopped.Details.TimedOut);
    }

    [Fact]
    public async Task ATraceWhoseSearchCompletedIsRefusedWhenPanGlossExitsNonzero()
    {
        var grammar = Project("trace-complete-nonzero");
        FakeParser.Behave(_root, new { ExitCode = 1 });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(new PanGlossRequest.Trace(grammar, "motifa"),
            "test:trace-complete-nonzero", CancellationToken.None);

        Assert.Equal(1, Assert.IsType<PanGlossOutcome.Refused>(outcome).ExitCode);
    }

    [Fact]
    public async Task ATraceWithNoDocumentIsRefusedWhenPanGlossExitsNonzero()
    {
        var grammar = Project("trace-no-document");
        FakeParser.Behave(_root, new { Mode = "fail", ExitCode = 1, StandardError = "pangloss parse: load failed" });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(new PanGlossRequest.Trace(grammar, "motifa"),
            "test:trace-no-document", CancellationToken.None);

        var refused = Assert.IsType<PanGlossOutcome.Refused>(outcome);
        Assert.Contains("load failed", refused.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StatsChecksTheCallersForwardedFlagsBeforeLaunchingStats()
    {
        var grammar = Project("stats-capability");
        var executable = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "stats-capability-parser"));
        using var queue = NewQueue();
        using var invoker = new PanGlossInvoker(executable, queue);

        var outcome = await invoker.RunAsync(new PanGlossRequest.Stats(grammar, Path.Combine(_root, "stats.cache"),
            ["--custom-filter", "selected"]), "test:stats-capability", CancellationToken.None);

        var unavailable = Assert.IsType<PanGlossOutcome.Unavailable>(outcome);
        Assert.Contains("stats --custom-filter", unavailable.Message, StringComparison.Ordinal);
        Assert.Equal(["describe"], FakeParser.Invocations(executable));
    }

    [Fact]
    public async Task StatsAcceptsInlineValuesForAdvertisedFlagsAndPreservesArgv()
    {
        var grammar = Project("stats-inline-values");
        var cache = Path.Combine(_root, "stats-inline-values.cache");
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Stats(grammar, cache, ["--group=word", "--json"]),
            "test:stats-inline-values", CancellationToken.None);

        var completed = Assert.IsType<PanGlossOutcome.Completed>(outcome);
        Assert.Contains("\"orientation\":\"word\"", completed.Output, StringComparison.Ordinal);
        Assert.Equal(["stats", grammar, "--cache", cache, "--group=word", "--json"], Argv(grammar));
    }

    [Fact]
    public async Task StatsRefusesInlineValuesForAdvertisedSwitches()
    {
        var grammar = Project("stats-inline-switch");
        var executable = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "stats-inline-switch-parser"));
        FakeParser.AddStatsDescribeFlags(executable, ("--custom-switch", false));
        using var queue = NewQueue();
        using var invoker = new PanGlossInvoker(executable, queue);

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Stats(grammar, Path.Combine(_root, "stats-inline-switch.cache"),
                ["--custom-switch=value"]),
            "test:stats-inline-switch", CancellationToken.None);

        var unavailable = Assert.IsType<PanGlossOutcome.Unavailable>(outcome);
        Assert.Contains("stats --custom-switch", unavailable.Message, StringComparison.Ordinal);
        Assert.Equal(["describe"], FakeParser.Invocations(executable));
    }

    [Theory]
    [InlineData("--undeclared", false)]
    [InlineData("--custom-switch", true)]
    public async Task StatsDoesNotLetAValueTakeTheNextOption(string nextOption, bool advertised)
    {
        var grammar = Project("stats-missing-value");
        var executable = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "stats-missing-value-parser"));
        if (advertised) FakeParser.AddStatsDescribeFlags(executable, (nextOption, false));
        using var queue = NewQueue();
        using var invoker = new PanGlossInvoker(executable, queue);

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Stats(grammar, Path.Combine(_root, "stats-missing-value.cache"),
                ["--group", nextOption]),
            "test:stats-missing-value", CancellationToken.None);

        var unavailable = Assert.IsType<PanGlossOutcome.Unavailable>(outcome);
        Assert.Contains("does not accept a value for 'stats --group'", unavailable.Message,
            StringComparison.Ordinal);
        Assert.Equal(["describe"], FakeParser.Invocations(executable));
    }

    [Fact]
    public async Task GrammarHealthRequiresItsCommandBeforeLaunchingIt()
    {
        var grammar = Project("grammar-health-capability");
        var executable = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "grammar-health-capability-parser"));
        FakeParser.OmitDescribeEntries(executable, "grammar-health");
        using var queue = NewQueue();
        using var invoker = new PanGlossInvoker(executable, queue);

        var outcome = await invoker.RunAsync(new PanGlossRequest.GrammarHealth(grammar, "project"),
            "test:grammar-health-capability", CancellationToken.None);

        var unavailable = Assert.IsType<PanGlossOutcome.Unavailable>(outcome);
        Assert.Contains("grammar-health", unavailable.Message, StringComparison.Ordinal);
        Assert.Equal(["describe"], FakeParser.Invocations(executable));
    }

    [Fact]
    public async Task ImportRequiresItsCommandBeforeLaunchingIt()
    {
        var project = Project("import-capability");
        var executable = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "import-capability-parser"));
        FakeParser.OmitDescribeEntries(executable, "import");
        using var queue = NewQueue();
        using var invoker = new PanGlossInvoker(executable, queue);

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Import(project, Path.Combine(_root, "import-capability.json")),
            "test:import-capability", CancellationToken.None);

        var unavailable = Assert.IsType<PanGlossOutcome.Unavailable>(outcome);
        Assert.Contains("import", unavailable.Message, StringComparison.Ordinal);
        Assert.Equal(["describe"], FakeParser.Invocations(executable));
    }

    [Fact]
    public async Task FactsRequestEmitsDeclaredArguments()
    {
        var snapshot = Snapshot("facts arguments");
        var outputDirectory = Path.Combine(_root, "facts output # ñ's");
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(FactsRequest(snapshot, outputDirectory),
            "test:facts-arguments", CancellationToken.None);

        Assert.True(outcome is PanGlossOutcome.Completed, outcome.Message);
        var arguments = Argv(snapshot);
        Assert.Equal("facts", arguments[0]);
        Assert.Equal(snapshot, arguments[1]);
        Assert.Equal("--out", arguments[2]);
        Assert.Equal(Path.Combine(outputDirectory, "grammar-facts.sqlite"), arguments[3]);
        Assert.Equal("--context", arguments[4]);
        Assert.Equal(Path.Combine(outputDirectory, "facts-context.json"), arguments[5]);
        Assert.Equal("--json", arguments[6]);
        Assert.Equal(7, arguments.Length);
        Assert.Equal(FactsContextJson, File.ReadAllText(arguments[5]));
    }

    [Fact]
    public async Task FactsRequestWithoutArtifactDirectoryUsesAnOutputPathUnderTheWindowsLimit()
    {
        var snapshot = Snapshot("facts short scratch");
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(new PanGlossRequest.Facts(snapshot, FactsContextJson),
            "test:facts-short-scratch", CancellationToken.None);

        var completed = Assert.IsType<PanGlossOutcome.Completed>(outcome);
        using var lease = completed.FactsArtifactLease;
        Assert.NotNull(completed.Facts);
        Assert.InRange(completed.Facts!.Path.Length, 1, 259);
    }

    [Fact]
    public async Task FactsRequestImportsOnlyAnExplicitCacheAndManifestPair()
    {
        var snapshot = Snapshot("facts statistics");
        var cache = Path.Combine(_root, "statistics.sqlite");
        var manifest = Path.Combine(_root, "statistics-manifest.json");
        File.WriteAllText(cache, "cache");
        File.WriteAllText(manifest, "manifest");
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(new PanGlossRequest.Facts(snapshot, FactsContextJson,
                Path.Combine(_root, "facts statistics"), cache, manifest),
            "test:facts-statistics", CancellationToken.None);

        Assert.True(outcome is PanGlossOutcome.Completed, outcome.Message);
        Assert.Equal(["--stats", Path.GetFullPath(cache), "--stats-manifest", Path.GetFullPath(manifest)],
            Argv(snapshot)[6..10]);
        Assert.Equal("--json", Argv(snapshot)[10]);
    }

    [Fact]
    public async Task FactsRequestDoesNotRequireBatch()
    {
        var snapshot = Snapshot("facts-without-batch");
        var executable = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "facts-only-parser"));
        using var queue = NewQueue();
        using var invoker = new PanGlossInvoker(executable, queue);

        var outcome = await invoker.RunAsync(FactsRequest(snapshot, Path.Combine(_root, "facts-only")),
            "test:facts-without-batch", CancellationToken.None);

        Assert.IsType<PanGlossOutcome.Completed>(outcome);
        Assert.Equal(["describe", "facts"], FakeParser.Invocations(executable));
    }

    [Fact]
    public async Task MissingFactsCapabilityRefusesOnlyFacts()
    {
        var snapshot = Snapshot("facts-missing-capability");
        var project = Project("facts-missing-capability");
        var executable = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "facts-missing-parser"));
        FakeParser.OmitDescribeEntries(executable, "facts");
        using var queue = NewQueue();
        using var invoker = new PanGlossInvoker(executable, queue);

        var facts = await invoker.RunAsync(FactsRequest(snapshot, Path.Combine(_root, "facts-missing")),
            "test:facts-missing-capability", CancellationToken.None);
        var batch = await invoker.RunAsync(new PanGlossRequest.Batch(project, ["motifa"], TimeSpan.FromSeconds(1)),
            "test:facts-capability-keeps-batch", CancellationToken.None);

        var unavailable = Assert.IsType<PanGlossOutcome.Unavailable>(facts);
        Assert.Contains("facts", unavailable.Message, StringComparison.Ordinal);
        Assert.IsType<PanGlossOutcome.Completed>(batch);
        Assert.Equal(["describe", "batch"], FakeParser.Invocations(executable));
    }

    [Fact]
    public async Task FactsExitZeroWithoutOutputIsIncomplete()
    {
        var snapshot = Snapshot("facts-no-output");
        var outputDirectory = Path.Combine(_root, "facts-no-output-artifacts");
        FakeParser.Behave(_root, new { Mode = "noReport" });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(FactsRequest(snapshot, outputDirectory),
            "test:facts-no-output", CancellationToken.None);

        var incomplete = Assert.IsType<PanGlossOutcome.Incomplete>(outcome);
        Assert.Contains("no facts", incomplete.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(outputDirectory));
    }

    [Theory]
    [InlineData("wrongFactsSchema", "schema")]
    [InlineData("wrongFactsSource", "different grammar input")]
    public async Task FactsWrongSchemaOrSourceIsRefused(string mode, string expectedDetail)
    {
        var snapshot = Snapshot("facts-invalid-" + mode);
        var outputDirectory = Path.Combine(_root, "facts-invalid-artifacts-" + mode);
        FakeParser.Behave(_root, new { Mode = mode });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(FactsRequest(snapshot, outputDirectory),
            "test:facts-invalid-artifact", CancellationToken.None);

        var incomplete = Assert.IsType<PanGlossOutcome.Incomplete>(outcome);
        Assert.Contains(expectedDetail, incomplete.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(outputDirectory));
    }

    [Fact]
    public async Task FactsResponseMissingARequiredPropertyIsIncomplete()
    {
        var snapshot = Snapshot("facts-missing-application-id");
        var outputDirectory = Path.Combine(_root, "facts-missing-application-id-artifacts");
        FakeParser.Behave(_root, new { Mode = "missingApplicationId" });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(FactsRequest(snapshot, outputDirectory),
            "test:facts-missing-property", CancellationToken.None);

        var incomplete = Assert.IsType<PanGlossOutcome.Incomplete>(outcome);
        Assert.Contains("applicationId", incomplete.Detail, StringComparison.Ordinal);
        Assert.False(Directory.Exists(outputDirectory));
    }

    [Fact]
    public async Task FactsV7IsRefused()
    {
        var snapshot = Snapshot("facts-v7");
        var outputDirectory = Path.Combine(_root, "facts-v7-artifacts");
        FakeParser.Behave(_root, new { Mode = "v7Facts" });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(FactsRequest(snapshot, outputDirectory),
            "test:facts-v7", CancellationToken.None);

        var incomplete = Assert.IsType<PanGlossOutcome.Incomplete>(outcome);
        Assert.Contains($"use PanGloss {PanGlossInterfaceVersions.SourceTag}, the version Motif pins",
            incomplete.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("Snapshot", incomplete.Detail, StringComparison.Ordinal);
        Assert.False(Directory.Exists(outputDirectory));
    }

    [RequiresPanGlossFactsSchemaFact]
    public void FakeFactsSchemaEqualsTheRealV8Schema()
    {
        var realPath = Environment.GetEnvironmentVariable(RequiresPanGlossFactsSchemaFactAttribute.Variable)!;
        var fakePath = Path.Combine(FindRepositoryRoot(), "tests", "FakePanGloss", "facts-schema.sql");
        var fake = File.ReadAllText(fakePath).Replace("\r\n", "\n", StringComparison.Ordinal);
        var real = File.ReadAllText(realPath).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Equal(real, fake);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Motif.sln"))) return directory.FullName;
        }
        throw new DirectoryNotFoundException("Could not find Motif.sln above the test output directory.");
    }

    [Fact]
    public async Task FactsCompileRefusalPublishesItsStructuredArtifactWithANonzeroExit()
    {
        var snapshot = Snapshot("facts-compile-refused");
        var outputDirectory = Path.Combine(_root, "facts-compile-refused-artifacts");
        FakeParser.Behave(_root, new { Mode = "compileRefused" });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(FactsRequest(snapshot, outputDirectory),
            "test:facts-compile-refusal", CancellationToken.None);

        var completed = Assert.IsType<PanGlossOutcome.Completed>(outcome);
        Assert.Equal("refused", Assert.IsType<GrammarFactsArtifact>(completed.FactsArtifact).CompileStatus);
        Assert.Contains("compile_refused", completed.StandardError, StringComparison.Ordinal);
        Assert.True(File.Exists(completed.FactsArtifact.Path));
        completed.ArtifactLease?.Dispose();
    }

    [Fact]
    public async Task FactsOutputSurvivesUntilItsLeaseIsAdopted()
    {
        var snapshot = Snapshot("facts-retained");
        var outputDirectory = Path.Combine(_root, "facts-retained-artifacts");
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(FactsRequest(snapshot, outputDirectory),
            "test:facts-retained", CancellationToken.None);

        var completed = Assert.IsType<PanGlossOutcome.Completed>(outcome);
        var artifact = Assert.IsType<GrammarFactsArtifact>(completed.FactsArtifact);
        var lease = Assert.IsType<AssessmentArtifactLease>(completed.ArtifactLease);
        Assert.Equal(Path.Combine(outputDirectory, "grammar-facts.sqlite"), artifact.Path);
        Assert.True(File.Exists(artifact.Path));
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = artifact.Path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT subject_kind, subject_key, subject_guid FROM load_fact";
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal("featureDefinition", reader.GetString(0));
            Assert.True(reader.IsDBNull(2));
            using var key = JsonDocument.Parse(reader.GetString(1));
            Assert.Equal("featureDefinition", key.RootElement.GetProperty("kind").GetString());
            Assert.Equal("synthetic", key.RootElement.GetProperty("identity").GetProperty("kind").GetString());
            Assert.Equal("__pos__", key.RootElement.GetProperty("identity").GetProperty("key").GetString());
        }
        lease.Retain();
        lease.Dispose();
        Assert.True(File.Exists(artifact.Path));
    }

    [Fact]
    public async Task CancellingFactsRemovesUnpublishedArtifacts()
    {
        var snapshot = Snapshot("facts-cancel");
        var outputDirectory = Path.Combine(_root, "facts-cancel-artifacts");
        var heartbeat = Path.Combine(_root, "facts-cancel-heartbeat");
        FakeParser.Behave(_root, new { HeartbeatPath = heartbeat });
        using var invoker = Invoker();
        using var cancellation = new CancellationTokenSource();
        var run = invoker.RunAsync(FactsRequest(snapshot, outputDirectory), "test:facts-cancel", cancellation.Token);
        await Wait.UntilAsync(() => File.Exists(heartbeat), $"The fake parser did not create '{heartbeat}'.", TimeSpan.FromSeconds(10));

        await cancellation.CancelAsync();

        Assert.IsType<PanGlossOutcome.Cancelled>(await run);
        Assert.False(Directory.Exists(outputDirectory));
    }

    [Fact]
    public async Task TimingOutFactsRemovesUnpublishedArtifacts()
    {
        var snapshot = Snapshot("facts-timeout");
        var outputDirectory = Path.Combine(_root, "facts-timeout-artifacts");
        var heartbeat = Path.Combine(_root, "facts-timeout-heartbeat");
        FakeParser.Behave(_root, new { HeartbeatPath = heartbeat, StartupDelayMilliseconds = 1500 });
        using var invoker = Invoker();

        var readiness = await MeasureTimeToHeartbeatAsync(invoker, snapshot, heartbeat);
        File.Delete(heartbeat);

        var outcome = await invoker.RunAsync(FactsRequest(snapshot, outputDirectory), "test:facts-timeout",
            CancellationToken.None, wallClockCap: readiness * 3 + TimeSpan.FromSeconds(1));

        Assert.True(File.Exists(heartbeat));
        Assert.IsType<PanGlossOutcome.TimedOut>(outcome);
        Assert.False(Directory.Exists(outputDirectory));
    }

    // The cap must open after the fake is running, however slowly this host starts a process.
    private async Task<TimeSpan> MeasureTimeToHeartbeatAsync(PanGlossInvoker invoker, string snapshot, string heartbeat)
    {
        using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var started = System.Diagnostics.Stopwatch.StartNew();
        var run = invoker.RunAsync(FactsRequest(snapshot, Path.Combine(_root, "facts-timeout-probe")),
            "test:facts-timeout-probe", probe.Token);
        await Wait.ForAsync(() => File.Exists(heartbeat) || run.IsCompleted, TimeSpan.FromSeconds(60));
        var readiness = started.Elapsed;
        Assert.True(File.Exists(heartbeat), "the fake parser never reached its heartbeat");
        probe.Cancel();
        await run;
        return readiness;
    }

    [Fact]
    public async Task AMalformedDescriptionRefusesAnImportBeforeTheRequestedCommand()
    {
        var project = Project("import-malformed-description");
        var executable = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "import-malformed-parser"));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(executable)!, "_fake-pangloss-describe-malformed"), string.Empty);
        using var queue = NewQueue();
        using var invoker = new PanGlossInvoker(executable, queue);

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Import(project, Path.Combine(_root, "import-malformed.json")),
            "test:import-malformed-description", CancellationToken.None);

        var unavailable = Assert.IsType<PanGlossOutcome.Unavailable>(outcome);
        Assert.Contains("invalid JSON", unavailable.Message, StringComparison.Ordinal);
        Assert.Equal(["describe"], FakeParser.Invocations(executable));
    }

    [Fact]
    public async Task CancellationDuringDescriptionDoesNotLaunchTheRequestedCommand()
    {
        var project = Project("import-cancel-description");
        var executable = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "import-cancel-parser"));
        var parserDirectory = Path.GetDirectoryName(executable)!;
        File.WriteAllText(Path.Combine(parserDirectory, "_fake-pangloss-describe-hang"), string.Empty);
        using var queue = NewQueue();
        using var invoker = new PanGlossInvoker(executable, queue);
        using var cancellation = new CancellationTokenSource();

        var run = invoker.RunAsync(new PanGlossRequest.Import(project, Path.Combine(_root, "import-cancel.json")),
            "test:import-cancel-description", cancellation.Token);
        await Wait.UntilAsync(() => File.Exists(Path.Combine(parserDirectory, "_fake-pangloss-describe-started")), timeout: TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();

        Assert.IsType<PanGlossOutcome.Cancelled>(await run.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(["describe"], FakeParser.Invocations(executable));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-1073741510)]
    [InlineData(-1073741558)]
    public async Task AKilledParserHasATerminationDiagnostic(int exitCode)
    {
        if (OperatingSystem.IsWindows() && exitCode > 0) return;
        var project = Project("killed-health");
        using var containment = new MemoryKilledJob(null, exitCode);
        var outcome = await PanGlossInvoker.LaunchAsync(FakeParser.ExecutablePath,
            new PanGlossRequest.GrammarHealth(project, "test"), containment,
            TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.IsType<PanGlossOutcome.Refused>(outcome);
        Assert.StartsWith("PanGloss was killed", outcome.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(128)]
    [InlineData(129)]
    [InlineData(131)]
    [InlineData(143)]
    [InlineData(192)]
    [InlineData(193)]
    [InlineData(255)]
    public async Task ANormalNonzeroExitIsNotSignalTermination(int exitCode)
    {
        var project = Project("normal-exit");
        FakeParser.Behave(_root, new { mode = "fail", exitCode });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(new PanGlossRequest.GrammarHealth(project, "test"),
            "test:normal-exit", CancellationToken.None);

        var failure = Assert.IsType<PanGlossOutcome.Refused>(outcome);
        Assert.Equal(exitCode, failure.ExitCode);
        Assert.Equal(SIL.Motif.Contract.Jobs.JobFailureCategory.ParserRefusal, failure.FailureCategory);
    }

    [Fact]
    public async Task AValidGrammarHealthReportDoesNotTurnATerminationExitIntoSuccess()
    {
        var project = Project("killed-report");
        FakeParser.Behave(_root, new { killOnExit = true });
        using var invoker = Invoker();
        var outcome = await invoker.RunAsync(new PanGlossRequest.GrammarHealth(project, "test"),
            "test:killed-report", CancellationToken.None);

        Assert.IsType<PanGlossOutcome.Refused>(outcome);
    }

    [Fact]
    public async Task ARealTerminationWithACoreClrMemoryRecordIsOutOfMemory()
    {
        FakeParser.Behave(_root, new { mode = "fail", exitCode = 1, killOnExit = true, standardError = "Out of memory." });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(Project("coreclr-oom"), ["motifa"], null),
            "test:coreclr-oom", CancellationToken.None);

        var failure = Assert.IsType<PanGlossOutcome.Refused>(outcome);
        Assert.Equal(JobFailureCategory.OutOfMemory, failure.FailureCategory);
        if (!OperatingSystem.IsWindows()) Assert.Equal(9, failure.TerminationSignal);
        var refusal = SIL.Motif.Commands.Queries.ParserExecutionRefusal.From("assess.parser-unavailable", "probe", failure);
        Assert.Equal("assess.out-of-memory", refusal.Code);
    }

    [Fact]
    public async Task ABatchTerminatedBySigtermIsReportedAsKilled()
    {
        if (OperatingSystem.IsWindows()) return;
        var project = Project("signal-batch");
        var pidPath = Path.Combine(_root, "signal-pid");
        var heartbeat = Path.Combine(_root, "signal-heartbeat");
        FakeParser.Behave(_root, new { processIdPath = pidPath, heartbeatPath = heartbeat });
        using var invoker = Invoker();
        var run = invoker.RunAsync(new PanGlossRequest.Batch(project, ["motifa"], null),
            "test:signal", CancellationToken.None);
        await Wait.UntilAsync(() => File.Exists(heartbeat), timeout: TimeSpan.FromSeconds(30));
        var pid = int.Parse(File.ReadAllText(pidPath), CultureInfo.InvariantCulture);
        Assert.Equal(0, UnixNative.Kill(pid, 15));

        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(30));

        var failure = Assert.IsType<PanGlossOutcome.Refused>(outcome);
        Assert.Equal(143, failure.ExitCode);
        Assert.Contains("signal 15", failure.Message, StringComparison.OrdinalIgnoreCase);
        var refusal = SIL.Motif.Commands.Queries.ParserExecutionRefusal.From("assess.parser-unavailable", project, failure);
        Assert.Equal("15", refusal.Facts["signal"]);
    }

    [Fact]
    public async Task Stats_ANonZeroExitIsRefusedWithItsStandardError()
    {
        var grammar = Project("stats-fail");
        FakeParser.Behave(_root, new { mode = "fail", exitCode = 3, standardError = "stats query exploded" });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Stats(grammar, Path.Combine(_root, "c"), []), "test:stats", CancellationToken.None);

        var refused = Assert.IsType<PanGlossOutcome.Refused>(outcome);
        Assert.Equal(3, refused.ExitCode);
        Assert.Contains("stats query exploded", refused.StandardError, StringComparison.Ordinal);
        Assert.Contains("pangloss stats exited 3", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALargeStandardErrorDoesNotDeadlock_BecauseBothStreamsAreDrainedBeforeWaiting()
    {
        var grammar = Project("stats-large");
        FakeParser.Behave(_root, new { mode = "fail", exitCode = 1, standardError = new string('x', 1 << 20) });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Stats(grammar, Path.Combine(_root, "c"), []), "test:stats", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.IsType<PanGlossOutcome.Refused>(outcome);
    }

    [Fact]
    public async Task Import_ArgvIsImportThenTheTwoPaths_AndTheGrammarFileIsWritten()
    {
        var fwdata = Project("import");
        var grammarJson = Path.Combine(_root, "grammar.json");
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Import(fwdata, grammarJson), "test:import", CancellationToken.None);

        Assert.IsType<PanGlossOutcome.Completed>(outcome);
        Assert.True(File.Exists(grammarJson));
        Assert.Equal(["import", fwdata, "--out", grammarJson], Argv(fwdata));
    }

    [Fact]
    public async Task AdmissionWaitCallbackIsNotSerializedOrCalledForInvalidOrMissingParserRequests()
    {
        var events = new List<bool>();
        var valid = new PanGlossRequest.Import(Project("wait-callback"), Path.Combine(_root, "grammar.json"))
        {
            OnAdmissionWait = events.Add,
        };
        Assert.DoesNotContain("OnAdmissionWait", JsonSerializer.Serialize(valid), StringComparison.Ordinal);

        using var missingParser = new PanGlossInvoker(null);
        var unavailable = await missingParser.RunAsync(valid, "missing-parser", CancellationToken.None);
        Assert.IsType<PanGlossOutcome.Unavailable>(unavailable);
        Assert.Empty(events);

        var invalid = new PanGlossRequest.Import(Path.Combine(_root, "missing.fwdata"),
            Path.Combine(_root, "invalid-grammar.json")) { OnAdmissionWait = events.Add };
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            missingParser.RunAsync(invalid, "invalid-project", CancellationToken.None));
        Assert.Empty(events);
    }

    [Fact]
    public async Task Import_FatalSourceProblemsAreReturnedAsCompileErrorRefusal()
    {
        const string compileError = """
            {"schema":"pangloss.compile-error","schemaVersion":2,"status":"compile_error","path":"project.fwdata","message":"A source environment cannot be resolved.","issues":[{"code":"grammar.environment.unresolved","kind":"source","object_guid":"00000000-0000-4000-8000-000000000001","object_kind":"MoForm","field":"PhoneEnv","text":"The authored environment does not resolve.","advice":"Repair the environment in FieldWorks.","fatal":true}]}
            """;
        var fwdata = Project("import-compile-error");
        FakeParser.Behave(_root, new { mode = "fail", exitCode = 1, standardError = compileError });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Import(fwdata, Path.Combine(_root, "grammar.json")),
            "test:import-compile-error", CancellationToken.None);

        var refused = Assert.IsType<PanGlossOutcome.Refused>(outcome);
        Assert.Contains("could not load the grammar", refused.Detail, StringComparison.Ordinal);
        Assert.Contains("The authored environment does not resolve.", refused.Detail, StringComparison.Ordinal);
        Assert.Contains("Repair the environment in FieldWorks.", refused.Detail, StringComparison.Ordinal);
        Assert.Contains(compileError, refused.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Import_AZeroExitThatWroteNoGrammarIsIncomplete_NotCompleted()
    {
        var fwdata = Project("import-empty");
        FakeParser.Behave(_root, new { mode = "noReport", exitCode = 0 });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Import(fwdata, Path.Combine(_root, "g.json")), "test:import", CancellationToken.None);

        var incomplete = Assert.IsType<PanGlossOutcome.Incomplete>(outcome);
        Assert.Contains("wrote no grammar", incomplete.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batch_ArgvCarriesTheWordTimeoutAndCacheWhenAsked_AndCompletedCarriesTheRows()
    {
        var project = Project("batch");
        var cache = Path.Combine(_root, "batch.cache");
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Batch(project, ["motifa", "zzz"], TimeSpan.FromMilliseconds(1500), cache),
            "test:batch", CancellationToken.None);

        var completed = Assert.IsType<PanGlossOutcome.Completed>(outcome);
        var rows = completed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, rows.Length);
        Assert.StartsWith("0\tmotifa\t", rows[0], StringComparison.Ordinal);
        var argv = Argv(project);
        Assert.Equal("batch", argv[0]);
        Assert.Equal(project, argv[1]);
        Assert.EndsWith("words.txt", argv[2], StringComparison.Ordinal);
        Assert.Equal("--out", argv[3]);
        Assert.EndsWith("out.tsv", argv[4], StringComparison.Ordinal);
        Assert.Equal(["--word-timeout-ms", "1500", "--work-cap",
            ParserWorkLimit.DefaultWork.ToString(CultureInfo.InvariantCulture), "--work-columns", "--threads",
            PanGlossCpuBudget.DefaultBatchThreadCount.ToString(CultureInfo.InvariantCulture), "--stats", "--cache", cache], argv[5..]);
        Assert.True(File.Exists(cache));
    }

    [Fact]
    public async Task Batch_WithoutACacheSendsNoStatsFlags()
    {
        var project = Project("batch-plain");
        using var invoker = Invoker();

        await invoker.RunAsync(
            new PanGlossRequest.Batch(project, ["motifa"], TimeSpan.FromSeconds(1)), "test:batch", CancellationToken.None);

        Assert.Equal(["--word-timeout-ms", "1000", "--work-cap",
            ParserWorkLimit.DefaultWork.ToString(CultureInfo.InvariantCulture), "--work-columns", "--threads",
            PanGlossCpuBudget.DefaultBatchThreadCount.ToString(CultureInfo.InvariantCulture)], Argv(project)[5..]);
    }

    [Fact]
    public async Task Batch_PassesAnExplicitThreadCount()
    {
        var project = Project("batch-threads");
        using var invoker = Invoker();

        await invoker.RunAsync(
            new PanGlossRequest.Batch(project, ["motifa"], TimeSpan.FromSeconds(1)) { ThreadCount = 3 },
            "test:batch-threads", CancellationToken.None);

        Assert.Equal(["--word-timeout-ms", "1000", "--work-cap",
            ParserWorkLimit.DefaultWork.ToString(CultureInfo.InvariantCulture), "--work-columns", "--threads", "3"], Argv(project)[5..]);
    }

    [Fact]
    public void Batch_RejectsANonPositiveThreadCount()
    {
        var batch = new PanGlossRequest.Batch(Project("batch-invalid-threads"), ["motifa"], TimeSpan.FromSeconds(1))
        {
            ThreadCount = 0,
        };

        Assert.Throws<ArgumentOutOfRangeException>(batch.Validate);
    }

    [Fact]
    public async Task BatchDoesNotWriteInvocationDiagnosticsBesideAPublishedBaseline()
    {
        var publication = Path.Combine(_root, new string('a', 64));
        Directory.CreateDirectory(publication);
        var project = Path.Combine(publication, "MotifTestProj.fwdata");
        File.WriteAllText(project, "the fake parser never reads this.");
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Batch(project, ["motifa"], TimeSpan.FromSeconds(1)),
            "test:batch-baseline", CancellationToken.None);

        Assert.IsType<PanGlossOutcome.Completed>(outcome);
        Assert.False(File.Exists(Path.Combine(publication, "_pangloss-argv.json")));
        Assert.False(File.Exists(Path.Combine(publication, "_pangloss-environment.json")));
    }

    [Fact]
    public async Task Batch_AZeroExitThatWroteNoCacheIsIncomplete()
    {
        var project = Project("batch-nocache");
        FakeParser.Behave(_root, new { mode = "noReport", exitCode = 0 });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Batch(project, ["motifa"], TimeSpan.FromSeconds(1), Path.Combine(_root, "never.cache")),
            "test:batch", CancellationToken.None);

        Assert.IsType<PanGlossOutcome.Incomplete>(outcome);
    }

    [Fact]
    public async Task Batch_ExplicitParserWorkLimitIsIndependentOfTheTimeLimit()
    {
        var project = Project("batch-budget");
        using var invoker = Invoker();

        await invoker.RunAsync(
            new PanGlossRequest.Batch(project, ["motifa"], TimeSpan.FromMilliseconds(700), PerWordParserWorkLimit: 12_300),
            "test:batch-budget", CancellationToken.None);

        Assert.Equal(["--word-timeout-ms", "700", "--work-cap", "12300", "--work-columns", "--threads",
            PanGlossCpuBudget.DefaultBatchThreadCount.ToString(CultureInfo.InvariantCulture)], Argv(project)[5..]);
    }

    [Fact]
    public async Task TryAWordTraceSendsNeitherPerWordLimit()
    {
        var project = Project("trace-unbounded");
        using var invoker = Invoker();

        await invoker.RunAsync(new PanGlossRequest.Trace(project, "motifa"),
            "test:trace", CancellationToken.None, Timeout.InfiniteTimeSpan);

        Assert.Equal(["parse", project, "motifa", "--trace", "--json", "--trace-details"],
            Argv(project));
        Assert.DoesNotContain("--step-cap", Argv(project));
        Assert.DoesNotContain("--word-timeout-ms", Argv(project));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public async Task Batch_RejectsNegativeStepBudgetsBeforeInvocation(int parserWorkLimit)
    {
        var project = Project("batch-invalid-budget");
        using var invoker = Invoker();

        var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => invoker.RunAsync(
            new PanGlossRequest.Batch(project, ["motifa"], TimeSpan.FromSeconds(1), PerWordParserWorkLimit: parserWorkLimit),
            "test:batch-invalid-budget", CancellationToken.None));

        Assert.Equal("work", exception.ParamName);
        Assert.False(File.Exists(Path.Combine(_root, "_pangloss-argv.json")));
    }

    [Fact]
    public async Task AnAbsentExecutableIsUnavailable_NotAnException()
    {
        using var queue = NewQueue();
        using var invoker = new PanGlossInvoker(executablePath: null, queue);

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Import(Project("absent"), Path.Combine(_root, "g.json")), "test", CancellationToken.None);

        var unavailable = Assert.IsType<PanGlossOutcome.Unavailable>(outcome);
        Assert.Contains("MOTIF_PANGLOSS_EXE", unavailable.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExecutableThatWillNotStartIsUnavailable_NotAnException()
    {
        using var queue = NewQueue();
        using var invoker = new PanGlossInvoker(Path.Combine(_root, "no-such-" + FakeParser.ExecutableFileName), queue);

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Import(Project("nostart"), Path.Combine(_root, "g.json")), "test", CancellationToken.None);

        Assert.IsType<PanGlossOutcome.Unavailable>(outcome);
    }

    [Fact]
    public async Task TheWallClockCapStopsAHungParser_AndReportsTimedOut()
    {
        var project = Project("hang");
        var heartbeat = Path.Combine(_root, "heartbeat.txt");
        FakeParser.Behave(_root, new { heartbeatPath = heartbeat });
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Import(project, Path.Combine(_root, "g.json")), "test:hang", CancellationToken.None,
            wallClockCap: TimeSpan.FromSeconds(3));

        var timedOut = Assert.IsType<PanGlossOutcome.TimedOut>(outcome);
        Assert.Equal(TimeSpan.FromSeconds(3), timedOut.Cap);
        await AssertStoppedTicking(heartbeat);
    }

    [Fact]
    public async Task CancellationStopsTheParser_AndReportsCancelled()
    {
        var project = Project("cancel");
        var heartbeat = Path.Combine(_root, "heartbeat.txt");
        FakeParser.Behave(_root, new { heartbeatPath = heartbeat });
        using var invoker = Invoker();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var run = invoker.RunAsync(
            new PanGlossRequest.Import(project, Path.Combine(_root, "g.json")), "test:cancel", cts.Token);
        await Wait.ForAsync(() => File.Exists(heartbeat) || run.IsCompleted, TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        var outcome = await run;

        Assert.IsType<PanGlossOutcome.Cancelled>(outcome);
        await AssertStoppedTicking(heartbeat);
    }

    [Fact]
    public async Task CancellingBatchWaitsForArtifactHandlesToCloseBeforeCleanup()
    {
        var project = Project("cancel-batch");
        var heartbeat = Path.Combine(_root, "heartbeat.txt");
        FakeParser.Behave(_root, new { heartbeatPath = heartbeat });
        using var invoker = Invoker();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = invoker.RunAsync(new PanGlossRequest.Batch(project, ["motifa"], TimeSpan.FromSeconds(1)),
            "test:cancel-batch", cancellation.Token);
        await Wait.ForAsync(() => File.Exists(heartbeat) || run.IsCompleted, TimeSpan.FromSeconds(10));
        Assert.True(File.Exists(heartbeat));
        var wordsPath = Argv(project)[2];
        Assert.Throws<IOException>(() => File.Open(wordsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
        await cancellation.CancelAsync();
        Assert.IsType<PanGlossOutcome.Cancelled>(await run);
        Assert.False(Directory.Exists(Path.GetDirectoryName(wordsPath)));
    }

    [Fact]
    public void ABatchWithAWordTimeLimitHasADeadlineThatGrowsWithItsWords()
    {
        var project = Project("batch-deadline-scales");
        var words = Enumerable.Range(0, 60_000).Select(index => $"w{index}").ToArray();

        var cap = PanGlossInvoker.ResolveWallClockCap(new PanGlossRequest.Batch(project, words, TimeSpan.FromSeconds(5)), null);

        Assert.Equal(PanGlossInvoker.DefaultWallClockCap + TimeSpan.FromSeconds(5 * 60_000), cap);
        Assert.Equal(Timeout.InfiniteTimeSpan, PanGlossInvoker.ResolveWallClockCap(
            new PanGlossRequest.Batch(project, words, TimeSpan.FromMinutes(10)), null));
        Assert.Equal(TimeSpan.FromSeconds(3), PanGlossInvoker.ResolveWallClockCap(
            new PanGlossRequest.Batch(project, words, TimeSpan.FromSeconds(5)), TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task ABatchWithoutAWordTimeLimitHasNoWallClockDeadlineAndStillCancels()
    {
        var project = Project("batch-without-time-limit");
        var heartbeat = Path.Combine(_root, "unlimited-batch-heartbeat.txt");
        FakeParser.Behave(_root, new { heartbeatPath = heartbeat });
        var request = new PanGlossRequest.Batch(project, ["motifa"], PerWordLimit: null);
        using var invoker = Invoker();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        Assert.Equal(Timeout.InfiniteTimeSpan, PanGlossInvoker.ResolveWallClockCap(request, null));
        Assert.Equal(PanGlossInvoker.DefaultWallClockCap + TimeSpan.FromSeconds(1),
            PanGlossInvoker.ResolveWallClockCap(new PanGlossRequest.Batch(project, ["motifa"], TimeSpan.FromSeconds(1)), null));
        var run = invoker.RunAsync(request, "test:unlimited-batch", cancellation.Token);
        await Wait.ForAsync(() => File.Exists(heartbeat) || run.IsCompleted, TimeSpan.FromSeconds(10));
        Assert.True(File.Exists(heartbeat));

        await cancellation.CancelAsync();

        Assert.IsType<PanGlossOutcome.Cancelled>(await run);
        await AssertStoppedTicking(heartbeat);
    }

    [Fact]
    public async Task TwoSmallRequestsRunUnderOneAdmission()
    {
        var grammar = Project("one-admission");
        FakeParser.Behave(_root, new { });
        using var queue = NewQueue();
        var admissions = 0;
        queue.JobAdmitted = _ => Interlocked.Increment(ref admissions);
        using var invoker = new PanGlossInvoker(FakeParser.ExecutablePath, queue);

        var outcomes = await invoker.RunAllAsync(
            [(new PanGlossRequest.Trace(grammar, "motifa"), "test:a"), (new PanGlossRequest.Trace(grammar, "motifb"), "test:b")],
            CancellationToken.None);

        Assert.Equal(2, outcomes.Count);
        Assert.Equal(1, admissions);
    }

    [Fact]
    public async Task EveryLaunchRunsInsideTheAdmittedJobObject()
    {
        var project = Project("contained");
        var heartbeat = Path.Combine(_root, "heartbeat.txt");
        FakeParser.Behave(_root, new { heartbeatPath = heartbeat });
        using var queue = NewQueue();
        PanGlossContainmentJob? admitted = null;
        queue.JobAdmitted = job => admitted = job;
        using var invoker = new PanGlossInvoker(FakeParser.ExecutablePath, queue);
        using var cts = new CancellationTokenSource();

        var run = invoker.RunAsync(
            new PanGlossRequest.Import(project, Path.Combine(_root, "g.json")), "test:contained", cts.Token);
        await Wait.ForAsync(() => admitted is not null && File.Exists(heartbeat), TimeSpan.FromSeconds(10));

        Assert.NotNull(admitted);
        Assert.True(File.Exists(heartbeat), "The parser did not start under its admitted containment job.");
        Assert.NotNull(admitted!.Report);
        if (OperatingSystem.IsWindows())
            Assert.True(Assert.IsType<WindowsCpuJob>(admitted).QueryTotalProcessCount() >= 1,
                "No process was assigned to the admitted job.");
        else
            Assert.Contains("process group", admitted.Report.ProcessTree, StringComparison.OrdinalIgnoreCase);
        cts.Cancel();
        Assert.IsType<PanGlossOutcome.Cancelled>(await run);
    }

    [Fact]
    public async Task AParserStoppedForMemoryIsAMemoryLimitOutcomeNotAGenericRefusal()
    {
        var source = Project("memory-limit");
        var kill = new PanGlossMemoryKill(12UL * 1024 * 1024 * 1024, 13UL * 1024 * 1024 * 1024);
        using var containment = new MemoryKilledJob(kill);

        var outcome = await PanGlossInvoker.LaunchAsync(FakeParser.ExecutablePath,
            new PanGlossRequest.Batch(source, ["motifa"], TimeSpan.FromSeconds(1)),
            containment, TimeSpan.FromSeconds(10), CancellationToken.None);

        var limit = Assert.IsType<PanGlossOutcome.MemoryLimit>(outcome);
        Assert.Equal(kill, limit.Kill);
        Assert.Contains("MOTIF_PARSER_MEMORY_LIMIT", limit.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("describe")]
    [InlineData("version")]
    public async Task AProbePreservesAContainmentMemoryStop(string probe)
    {
        var kill = new PanGlossMemoryKill(12UL * 1024 * 1024 * 1024, 13UL * 1024 * 1024 * 1024);
        using var containment = new MemoryKilledJob(kill);

        var failure = probe == "describe"
            ? (await PanGlossSurface.CheckAsync(FakeParser.ExecutablePath, containment, CancellationToken.None)).Failure
            : (await ParserExecutableIdentity.ReadVersionAsync(FakeParser.ExecutablePath, containment,
                CancellationToken.None, fresh: true)).Failure;

        Assert.Equal(kill, Assert.IsType<PanGlossOutcome.MemoryLimit>(failure).Kill);
    }

    private sealed class MemoryKilledJob(PanGlossMemoryKill? kill, int exitCode = 137) : PanGlossContainmentJob(
        new PanGlossContainmentReport(null, kill?.LimitBytes, true, "none", "fake", "fake", []))
    {
        public override PanGlossChildProcess Start(System.Diagnostics.ProcessStartInfo startInfo) =>
            new(new KilledChild(kill, exitCode));

        public override void Terminate(PanGlossChildProcess process) { }
        public override void Dispose() { }
    }

    private sealed class KilledChild(PanGlossMemoryKill? kill, int exitCode) : IPanGlossChildProcess
    {
        public int Id => 1;
        public int ExitCode => exitCode;
        public PanGlossMemoryKill? MemoryKill => kill;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<string> ReadStandardOutputAsync() => Task.FromResult(string.Empty);
        public Task<string> ReadStandardErrorAsync() => Task.FromResult("killed");
        public void KillProcessTree() { }
        public void Dispose() { }
    }

    private PanGlossInvoker Invoker() => new(FakeParser.ExecutablePath, NewQueue());

    private static void AppendBytes(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        stream.Write(bytes);
    }

    [Theory]
    [InlineData(".fwdata", "source.fwdata")]
    [InlineData(".fwdata", "words.txt")]
    [InlineData(".json", "source.json")]
    [InlineData(".json", "words.txt")]
    public async Task CapturedBatchRefusesChangedStagedInputAndRemovesUnpublishedArtifacts(
        string extension, string changedFile)
    {
        var source = Path.ChangeExtension(Project("changed"), extension);
        File.WriteAllText(source, "the fake parser never reads this.");
        var artifacts = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        using var containment = PanGlossContainment.CreateJob();
        var outcome = await PanGlossInvoker.LaunchAsync(FakeParser.ExecutablePath,
            new PanGlossRequest.Batch(source, ["motifa"], TimeSpan.FromSeconds(1), ArtifactDirectory: artifacts),
            containment,
            Wait.Scaled(TimeSpan.FromMinutes(10)), CancellationToken.None,
            _ => File.WriteAllText(Path.Combine(artifacts, changedFile), "changed while parsing"));

        var refused = Assert.IsType<PanGlossOutcome.Incomplete>(outcome);
        Assert.Contains("changed during", refused.Detail, StringComparison.Ordinal);
        Assert.False(Directory.Exists(artifacts));
        Assert.Equal("the fake parser never reads this.", File.ReadAllText(source));
    }

    [Theory]
    [InlineData(".fwdata")]
    [InlineData(".json")]
    [InlineData(".xml")]
    [InlineData(".fwbackup")]
    public async Task CapturedBatchRetainsExactInputsAndArtifactsAfterTheInvokerReturns(string extension)
    {
        var source = Path.ChangeExtension(Project("captured"), extension);
        File.WriteAllText(source, "the fake parser never reads this.");
        var artifacts = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(
            source, ["motifa"], TimeSpan.FromMilliseconds(700), PerWordParserWorkLimit: 123,
            ArtifactDirectory: artifacts) { ThreadCount = 3 }, "test:capture", CancellationToken.None);

        var completed = Assert.IsType<PanGlossOutcome.Completed>(outcome);
        var evidence = Assert.IsType<BatchInvocationEvidence>(completed.BatchEvidence);
        Assert.NotEqual(source, evidence.SourcePath);
        Assert.Equal(Path.Combine(artifacts, "source" + extension), evidence.SourcePath);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(evidence.SourcePath));
        Assert.Equal(BatchInvocationEvidence.DigestSource(source), evidence.SourceBytesSha256);
        Assert.Equal(BatchInvocationEvidence.DigestFile(FakeParser.ExecutablePath), evidence.ExecutableBytesSha256);
        Assert.Equal(BatchInvocationEvidence.DigestFile(evidence.WordsPath), evidence.WordsSha256);
        Assert.Equal(BatchInvocationEvidence.DigestFile(evidence.TsvPath), evidence.TsvSha256);
        Assert.Equal(completed.Output, File.ReadAllText(evidence.TsvPath));
        Assert.Equal(completed.StandardError, File.ReadAllText(evidence.StandardErrorPath));
        Assert.Equal(700, evidence.PerWordTimeoutMs);
        Assert.Equal(new SIL.Motif.Contract.Assess.ParserWorkLimit(123), evidence.PerWordParserWorkLimit);
        Assert.Equal(3, evidence.Threads);
        Assert.False(evidence.CollectStatistics);
        File.WriteAllText(source, "changed after invocation");
        Assert.Equal(evidence.SourceBytesSha256, BatchInvocationEvidence.DigestSource(evidence.SourcePath));
    }

    [Fact]
    public async Task CapturedBatchesShareVerifiedSourceBytes()
    {
        var source = Project("shared-captured");
        File.WriteAllText(source, "shared source bytes");
        var snapshotPath = Path.Combine(_root, "shared-snapshot.json");
        File.WriteAllText(snapshotPath, "shared snapshot bytes");
        var snapshot = PanGlossImportedSnapshot.Capture(source, snapshotPath);
        var shared = Path.Combine(_root, "assessment-sources");
        using var invoker = Invoker();
        async Task<PanGlossOutcome.Completed> Run(string name) => Assert.IsType<PanGlossOutcome.Completed>(
            await invoker.RunAsync(new PanGlossRequest.Batch(source, ["motifa"], null,
                ArtifactDirectory: Path.Combine(_root, name))
                { SharedArtifactDirectory = shared, ImportedSnapshot = snapshot },
                "test:shared", CancellationToken.None));

        var first = await Run("shared-first");
        using var firstLease = first.ArtifactLease;
        var second = await Run("shared-second");
        using var secondLease = second.ArtifactLease;
        Assert.Equal(first.BatchEvidence!.SourcePath, second.BatchEvidence!.SourcePath);
        Assert.Equal(BatchInvocationEvidence.DigestSource(source), first.BatchEvidence.SourceBytesSha256);
        Assert.Single(Directory.GetFiles(shared, "*.fwdata", SearchOption.AllDirectories));
        Assert.Equal(first.BatchEvidence.ImportedSnapshotPath, second.BatchEvidence.ImportedSnapshotPath);
        Assert.Equal(snapshot.SnapshotSha256, first.BatchEvidence.ImportedSnapshotSha256);
        Assert.Equal(Path.Combine(shared, snapshot.SnapshotSha256["sha256:".Length..] + ".json"),
            first.BatchEvidence.ImportedSnapshotPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedSharedArtifactIsNeverReused(bool corruptSnapshot)
    {
        var source = Project("shared-corrupt");
        File.WriteAllText(source, "source bytes");
        var snapshotPath = Path.Combine(_root, "snapshot-corrupt.json");
        File.WriteAllText(snapshotPath, "snapshot bytes");
        var snapshot = PanGlossImportedSnapshot.Capture(source, snapshotPath);
        var shared = Path.Combine(_root, "assessment-sources");
        using var invoker = Invoker();
        PanGlossRequest.Batch Request(string name) => new(source, ["motifa"], null,
            ArtifactDirectory: Path.Combine(_root, name))
            { SharedArtifactDirectory = shared, ImportedSnapshot = snapshot };
        var first = Assert.IsType<PanGlossOutcome.Completed>(
            await invoker.RunAsync(Request("corrupt-first"), "test:shared", CancellationToken.None));
        using var lease = first.ArtifactLease;
        var path = corruptSnapshot ? first.BatchEvidence!.ImportedSnapshotPath! : first.BatchEvidence!.SourcePath;
        File.AppendAllText(path, "tampered");

        var second = Assert.IsType<PanGlossOutcome.Completed>(
            await invoker.RunAsync(Request("corrupt-second"), "test:shared", CancellationToken.None));
        using var secondLease = second.ArtifactLease;

        var retained = corruptSnapshot ? second.BatchEvidence!.ImportedSnapshotPath! : second.BatchEvidence!.SourcePath;
        Assert.NotEqual(path, retained);
        Assert.Equal(corruptSnapshot ? snapshot.SnapshotSha256 : BatchInvocationEvidence.DigestFile(source),
            BatchInvocationEvidence.DigestFile(retained));
    }

    [Fact]
    public async Task ATransferredSnapshotIsPublishedWithoutKeepingTheOriginalCopy()
    {
        var source = Project("shared-transfer");
        File.WriteAllText(source, "source bytes");
        var snapshotPath = Path.Combine(_root, "snapshot-transfer.json");
        File.WriteAllText(snapshotPath, "snapshot bytes");
        var snapshot = PanGlossImportedSnapshot.Capture(source, snapshotPath) with { TransferOwnership = true };
        using var invoker = Invoker();

        var completed = Assert.IsType<PanGlossOutcome.Completed>(await invoker.RunAsync(
            new PanGlossRequest.Batch(source, ["motifa"], null, ArtifactDirectory: Path.Combine(_root, "transfer-run"))
            { SharedArtifactDirectory = Path.Combine(_root, "assessment-sources"), ImportedSnapshot = snapshot },
            "test:shared", CancellationToken.None));
        using var lease = completed.ArtifactLease;

        Assert.False(File.Exists(snapshotPath));
        Assert.Equal(snapshot.SnapshotSha256, BatchInvocationEvidence.DigestFile(completed.BatchEvidence!.ImportedSnapshotPath!));
    }

    [Fact]
    public async Task CapturedBatchWritesTheRequestedStatisticsManifestBesideItsSnapshot()
    {
        var source = Path.ChangeExtension(Project("manifest"), ".json");
        File.WriteAllText(source, "the fake parser never reads this.");
        var artifacts = Path.Combine(_root, "batch-manifest");
        var manifest = Path.Combine(artifacts, "stats-manifest.json");
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(source, ["motifa"], null,
            Path.Combine(artifacts, "stats.sqlite"), ArtifactDirectory: artifacts) { StatsManifestPath = manifest },
            "test:batch-manifest", CancellationToken.None);

        var completed = Assert.IsType<PanGlossOutcome.Completed>(outcome);
        using var lease = completed.ArtifactLease;
        Assert.True(File.Exists(manifest));
        var arguments = Argv(completed.BatchEvidence!.SourcePath);
        Assert.Equal(manifest, arguments[Array.IndexOf(arguments, "--stats-manifest") + 1]);
    }

    [Fact]
    public async Task CapturedBatchWithoutItsRequestedStatisticsManifestIsIncomplete()
    {
        var source = Project("missing-manifest");
        var artifacts = Path.Combine(_root, "batch-missing-manifest");
        var parser = FakeParser.Copy(Path.Combine(_root, "missing-manifest-parser"));
        FakeParser.BehaveBesideExecutable(parser, new { Mode = "noStatsManifest" });
        using var invoker = new PanGlossInvoker(parser, NewQueue());

        var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(source, ["motifa"], null,
            Path.Combine(artifacts, "stats.sqlite"), ArtifactDirectory: artifacts)
            { StatsManifestPath = Path.Combine(artifacts, "stats-manifest.json") },
            "test:missing-batch-manifest", CancellationToken.None);

        Assert.Contains("statistics manifest", Assert.IsType<PanGlossOutcome.Incomplete>(outcome).Detail);
        Assert.False(Directory.Exists(artifacts));
    }

    [Theory]
    [InlineData(null, "manifest.json")]
    [InlineData("", "manifest.json")]
    [InlineData("stats.sqlite", "")]
    public void AStatisticsManifestRequiresAnOutputPathAndStatisticsCache(string? statistics, string manifest)
    {
        var request = new PanGlossRequest.Batch(Project("invalid-manifest"), ["motifa"], null, statistics)
            { StatsManifestPath = manifest };

        Assert.Throws<ArgumentException>(() => request.Validate());
    }

    [Theory]
    [InlineData("describe", false)]
    [InlineData("version", false)]
    [InlineData("describe", true)]
    [InlineData("version", true)]
    public async Task ATerminatedProbeRefusesAnOtherwiseSuccessfulBatch(string probe, bool memory)
    {
        var parser = FakeParser.CopyWithSentinel(Path.Combine(_root, "fatal-probe"),
            "_fake-pangloss-record-invocations");
        var failure = memory
            ? (object)new { mode = "fail", exitCode = 1, standardError = "Out of memory.\r\n" }
            : new { mode = "killed" };
        FakeParser.BehaveInPhasesBesideExecutable(parser, probe, failure);
        var artifacts = Path.Combine(_root, "probe-artifacts");
        using var invoker = new PanGlossInvoker(parser, NewQueue());

        var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(Project("probe"), ["motifa"],
            null, ArtifactDirectory: artifacts), "test:probe", CancellationToken.None);

        var refused = Assert.IsType<PanGlossOutcome.Refused>(outcome);
        Assert.Equal(memory ? JobFailureCategory.OutOfMemory : JobFailureCategory.ParserKilled, refused.FailureCategory);
        var refusal = SIL.Motif.Commands.Queries.ParserExecutionRefusal.From("assess.parser-unavailable", "probe", refused);
        Assert.Equal(memory ? "assess.out-of-memory" : "assess.parser-killed", refusal.Code);
        if (probe == "version") Assert.Contains("batch", FakeParser.Invocations(parser));
        Assert.False(Directory.Exists(artifacts));
    }

    [Fact]
    public void ASlowVersionProbeTimesOutVisibly_IsRememberedBriefly_AndIsNeverCachedAsAVersion()
    {
        var parser = FakeParser.Copy(Path.Combine(_root, "slow-version"));
        FakeParser.BehaveInPhasesBesideExecutable(parser, "version", new { DelayMilliseconds = 5000 });
        var clock = new MovableClock();

        var check = ParserExecutableIdentity.CheckVersion(parser, TimeSpan.FromMilliseconds(300), clock);

        Assert.Equal("unavailable", check.Version);
        Assert.Contains(Path.GetFileName(parser), check.Reason);
        Assert.Contains("0.3 s", check.Reason);
        Assert.Contains("Assessment reuse is off",
            ParserExecutableIdentity.ReuseOff(check.Reason!, "Assessment"));
        Assert.Null(ParserExecutableIdentity.CachedVersion(parser));

        // Inside the window the timeout is remembered, though the parser is now fast.
        FakeParser.BehaveInPhasesBesideExecutable(parser, "version", new { DelayMilliseconds = 0 });
        clock.Advance(TimeSpan.FromSeconds(59));
        var again = ParserExecutableIdentity.CheckVersion(parser, TimeSpan.FromMinutes(2), clock);
        Assert.Equal("unavailable", again.Version);
        Assert.Equal(check.Reason, again.Reason);
        Assert.Null(ParserExecutableIdentity.CachedVersion(parser));

        // After the window it probes again and the real version is cached.
        clock.Advance(TimeSpan.FromSeconds(2));
        var recovered = ParserExecutableIdentity.CheckVersion(parser, TimeSpan.FromMinutes(2), clock);
        Assert.NotEqual("unavailable", recovered.Version);
        Assert.Null(recovered.Reason);
        Assert.Equal(recovered.Version, ParserExecutableIdentity.CachedVersion(parser));
    }

    private sealed class MovableClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    [Fact]
    public void ACachedVersionSurvivesALaterSlowProbe_AndAChangedBinaryIsProbedAgain()
    {
        var parser = FakeParser.Copy(Path.Combine(_root, "cached-version"));
        var versionFile = Path.Combine(Path.GetDirectoryName(parser)!, "_fake-pangloss-version");
        File.WriteAllText(versionFile, "pangloss 1.2.3");
        Assert.Equal("1.2.3", Regex.Match(ParserExecutableIdentity.ReadVersion(parser, TimeSpan.FromMinutes(2)), @"\d+\.\d+\.\d+").Value);

        FakeParser.BehaveInPhasesBesideExecutable(parser, "version", new { DelayMilliseconds = 5000 });
        Assert.Equal("1.2.3", ParserExecutableIdentity.ReadVersion(parser, TimeSpan.FromMilliseconds(300)));

        File.WriteAllText(versionFile, "pangloss 4.5.6");
        File.SetLastWriteTimeUtc(parser, File.GetLastWriteTimeUtc(parser).AddMinutes(1));
        FakeParser.BehaveInPhasesBesideExecutable(parser, "version", new { DelayMilliseconds = 0 });
        Assert.Equal("4.5.6", Regex.Match(ParserExecutableIdentity.ReadVersion(parser, TimeSpan.FromMinutes(2)), @"\d+\.\d+\.\d+").Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFreshVersionProbePreservesFatalFailureForBaselineReuse(bool memory)
    {
        var parser = FakeParser.Copy(Path.Combine(_root, "fresh-version"));
        var failure = memory
            ? (object)new { mode = "fail", exitCode = 1, standardError = "Out of memory.\n" }
            : new { mode = "killed" };
        FakeParser.BehaveInPhasesBesideExecutable(parser, "version", failure);

        var exception = Assert.Throws<AssessorUnavailableException>(() => ParserExecutableIdentity.CheckVersion(parser));

        Assert.Equal(memory ? JobFailureCategory.OutOfMemory : JobFailureCategory.ParserKilled,
            exception.ParserRefusal!.FailureCategory);
        var refusal = SIL.Motif.Commands.Queries.ParserExecutionRefusal.From(
            "assess.parser-unavailable", "probe", exception.ParserRefusal);
        Assert.Equal(memory ? "assess.out-of-memory" : "assess.parser-killed", refusal.Code);
    }

    [Theory]
    [InlineData("describe")]
    [InlineData("version")]
    public async Task ANormalProbeExitOf143KeepsItsOrdinaryUnsupportedHandling(string probe)
    {
        var parser = FakeParser.Copy(Path.Combine(_root, "normal-probe"));
        FakeParser.BehaveInPhasesBesideExecutable(parser, probe,
            new { mode = "fail", exitCode = 143, standardError = "unsupported probe" });
        using var invoker = new PanGlossInvoker(parser, NewQueue());

        var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(Project("normal-probe"), ["motifa"],
            null, ArtifactDirectory: Path.Combine(_root, "normal-artifacts")), "test:normal-probe", CancellationToken.None);

        if (probe == "describe") Assert.IsType<PanGlossOutcome.Unavailable>(outcome);
        else Assert.Equal("unavailable", Assert.IsType<PanGlossOutcome.Completed>(outcome).BatchEvidence!.ExecutableVersion);
    }

    [Fact]
    public async Task CapturedBatchRecordsTheVersionAndPathOfTheParserThatRanIt()
    {
        var parser = FakeParser.CopyReportingVersion(Path.Combine(_root, "reporting"), "0.8.6");
        var source = Project("identity");
        var artifacts = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        using var invoker = new PanGlossInvoker(parser, NewQueue());

        var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(
            source, ["motifa"], TimeSpan.FromMilliseconds(700), ArtifactDirectory: artifacts),
            "test:identity", CancellationToken.None);

        var evidence = Assert.IsType<BatchInvocationEvidence>(
            Assert.IsType<PanGlossOutcome.Completed>(outcome).BatchEvidence);
        Assert.Equal("0.8.6", evidence.ExecutableVersion);
        Assert.Equal(Path.GetFullPath(parser), evidence.ExecutablePath);
        Assert.Equal(BatchInvocationEvidence.DigestFile(parser), evidence.ExecutableBytesSha256);
    }

    [Fact]
    public async Task CapturedBatchRefusesToOverwriteAnExistingArtifactDirectory()
    {
        var source = Project("existing");
        var artifacts = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(artifacts);
        var sentinel = Path.Combine(artifacts, "keep.txt");
        File.WriteAllText(sentinel, "existing evidence");
        using var invoker = Invoker();

        var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(
            source, ["motifa"], TimeSpan.FromSeconds(1), ArtifactDirectory: artifacts),
            "test:existing", CancellationToken.None);

        Assert.IsType<PanGlossOutcome.Unavailable>(outcome);
        Assert.Equal("existing evidence", File.ReadAllText(sentinel));
    }

    private static MachinePanGlossQueue NewQueue() => new(new[]
    {
        "Local\\MotifInvokerTests-" + Guid.NewGuid().ToString("N") + "-0",
        "Local\\MotifInvokerTests-" + Guid.NewGuid().ToString("N") + "-1",
    });

    private string Project(string name)
    {
        var path = Path.Combine(_root, name + ".fwdata");
        File.WriteAllText(path, "the fake parser never reads this.");
        return path;
    }

    private string Snapshot(string name)
    {
        var path = Path.Combine(_root, name + ".json");
        File.WriteAllText(path,
            "{\"format\":\"pangloss-project\",\"version\":1,\"project\":{\"name\":\"Fake project\"}}");
        return path;
    }

    private static PanGlossRequest.Facts FactsRequest(string snapshot, string artifactDirectory) =>
        new(snapshot, FactsContextJson, artifactDirectory);

    private static readonly string FactsContextJson =
        "{\"schema\":\"pangloss.facts-context\",\"schemaVersion\":1,\"baselineToken\":{\"token\":\"test\"}," +
        "\"inputKind\":\"baseline\",\"dryRunDigest\":null}";

    private static string[] Argv(string besidePath) =>
        JsonSerializer.Deserialize<string[]>(
            File.ReadAllText(Path.Combine(Path.GetDirectoryName(besidePath)!, "_pangloss-argv.json")))!;

    private static string[] EnvironmentNames(string besidePath) =>
        JsonSerializer.Deserialize<string[]>(
            File.ReadAllText(Path.Combine(Path.GetDirectoryName(besidePath)!, "_pangloss-environment.json")))!;

    private static async Task AssertStoppedTicking(string heartbeat)
    {
        Assert.True(File.Exists(heartbeat), "The fake parser never started ticking.");
        await Task.Delay(200);
        var before = File.ReadAllText(heartbeat);
        await Task.Delay(250);
        Assert.Equal(before, File.ReadAllText(heartbeat));
    }
}
