using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using System.Diagnostics;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Processes;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

/// <summary>
/// The resident parser pool against the fake <c>pangloss serve</c>: warm answers equal cold ones, prewarm is idempotent,
/// idle sessions are evicted, a cancel kills and the next word restarts, the ceiling kills, an unsupported parser
/// falls back to cold, a changed project token replaces the session, and a failed load falls back, then retries.
/// </summary>
public sealed class WarmPanGlossPoolTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-warm-");
    private readonly List<IDisposable> _disposables = [];

    public WarmPanGlossPoolTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var disposable in _disposables) disposable.Dispose();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private WarmPanGlossPool Pool(WarmPanGlossOptions? options = null, string? executable = null)
    {
        var pool = new WarmPanGlossPool(executable ?? FakeParser.ExecutablePath, options);
        _disposables.Add(pool);
        return pool;
    }

    private (string Grammar, string StartLog, string RequestLog) Project(string name, object? extra = null)
    {
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        var grammar = Path.Combine(directory, "p.fwdata");
        File.WriteAllText(grammar, "the fake parser never reads this.");
        var startLog = Path.Combine(directory, "starts.log");
        var requestLog = Path.Combine(directory, "requests.log");
        WriteBehaviour(grammar, startLog, requestLog, extra);
        return (grammar, startLog, requestLog);
    }

    private static void WriteBehaviour(string grammar, string startLog, string requestLog, object? extra)
    {
        var values = new Dictionary<string, object?> { ["ServeStartLog"] = startLog, ["ServeRequestLog"] = requestLog };
        if (extra is not null)
            foreach (var property in extra.GetType().GetProperties()) values[property.Name] = property.GetValue(extra);
        FakeParser.Behave(Path.GetDirectoryName(grammar)!, values);
    }

    private static string[] Lines(string path) => SharedLog.ReadLines(path);

    private static bool Alive(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }

    [Fact]
    public async Task OptionalServeCountsSurviveTheEnvelopeAndTracePath()
    {
        var (grammar, _, _) = Project("counts", new { ServeParserWork = 401L });
        using var pool = Pool();
        var answer = Assert.IsType<WarmParseResult.Completed>(
            await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None));
        Assert.Equal(401, answer.ParserWork);
        using var cold = new PanGlossInvoker(FakeParser.ExecutablePath);
        using var tracer = new WarmFirstTracer(pool, new PanGlossTracer(cold));
        var trace = await tracer.TraceAsync(grammar, "t1", grammar, "motifa", CancellationToken.None);
        Assert.Equal(401, trace.ParserWork);
    }

    [Fact]
    public async Task MemoryLimitStatusSurvivesTheResidentTrace()
    {
        var (grammar, _, _) = Project("memory", new { ServeStatus = "MEMCAP", TraceCapped = true });
        using var pool = Pool();
        var answer = Assert.IsType<WarmParseResult.Completed>(
            await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None));
        Assert.Equal("MEMCAP", answer.Status);
        using var cold = new PanGlossInvoker(FakeParser.ExecutablePath);
        using var tracer = new WarmFirstTracer(pool, new PanGlossTracer(cold));
        var trace = Assert.IsType<PanGlossTraceOutcome.Incomplete>(
            await tracer.TraceAsync(grammar, "t1", grammar, "motifa", CancellationToken.None));
        Assert.Contains("parser reached its memory limit for the word", trace.Reason);
        Assert.True(trace.Details!.Capped);
    }

    [Fact]
    public async Task AWarmAnswerIsByteForByteTheColdAnswer()
    {
        var (grammar, _, _) = Project("equal");
        using var pool = Pool();
        using var invoker = new PanGlossInvoker(FakeParser.ExecutablePath,
            new MachinePanGlossQueue(["Local\\MotifWarmCold-" + Guid.NewGuid().ToString("N")]));

        var warm = Assert.IsType<WarmParseResult.Completed>(
            await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None));
        var cold = Assert.IsType<PanGlossOutcome.Completed>(
            await invoker.RunAsync(new PanGlossRequest.Trace(grammar, "motifa"), "cold", CancellationToken.None));

        Assert.Equal(cold.Output.Trim(), warm.Json);
        Assert.Null(warm.ParserWork);
    }

    [Fact]
    public async Task PrewarmReturnsAtOnceLoadsOnceAndIsIdempotent()
    {
        var (grammar, startLog, _) = Project("prewarm", new { ServeLoadDelayMs = 600 });
        using var pool = Pool();
        var changes = new List<WarmSessionPhase>();
        pool.StateChanged += (_, args) => { lock (changes) changes.Add(args.State.Phase); };

        var first = pool.Prewarm(grammar, "t1", grammar);
        var second = pool.Prewarm(grammar, "t1", grammar);
        Assert.False(first.IsCompleted, "Prewarm must not wait for the load.");
        Assert.Equal(WarmSessionPhase.Loading, pool.GetState(grammar).Phase);

        Assert.Equal(WarmSessionState.Ready, await first);
        Assert.Equal(WarmSessionState.Ready, await second);
        Assert.Equal(WarmSessionState.Ready, await pool.Prewarm(grammar, "t1", grammar));
        await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None);

        Assert.Single(Lines(startLog));
        await Wait.UntilAsync(() => { lock (changes) return changes.Contains(WarmSessionPhase.Ready); }, "Timed out waiting for the Ready event");
        lock (changes) Assert.Equal([WarmSessionPhase.Loading, WarmSessionPhase.Ready], changes.Distinct());
    }

    [Fact]
    public async Task AWordSubmittedBeforeReadyWaitsForTheLoadAndACancelOnlyAbandonsTheWait()
    {
        var (grammar, startLog, _) = Project("waits", new { ServeLoadDelayMs = 700 });
        using var pool = Pool();
        _ = pool.Prewarm(grammar, "t1", grammar);

        using var cancel = new CancellationTokenSource(100);
        var abandoned = await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, cancel.Token);
        Assert.IsType<WarmParseResult.Cancelled>(abandoned);

        var waited = await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None);
        Assert.IsType<WarmParseResult.Completed>(waited);
        Assert.Single(Lines(startLog));
    }

    [Fact]
    public async Task ConcurrentWordsOnOneSessionAllAnswerInOrderOfTheirOwnWord()
    {
        var (grammar, startLog, requestLog) = Project("concurrent", new { ServeRequestDelayMs = 20 });
        using var pool = Pool();

        var words = Enumerable.Range(0, 6).Select(index => "w" + index).ToArray();
        var results = await Task.WhenAll(words.Select(word =>
            pool.TryWordAsync(grammar, "t1", grammar, word, true, CancellationToken.None)));

        for (var index = 0; index < words.Length; index++)
            JsonAssert.HasMember(Assert.IsType<WarmParseResult.Completed>(results[index]).Json, "word", words[index]);
        Assert.Single(Lines(startLog));
        Assert.Equal(words.Length, Lines(requestLog).Length);
    }

    [Fact]
    public async Task ASecondCallerWaitsForTheFirstAndThenRuns()
    {
        var (grammar, startLog, requestLog) = Project("waits-turn");
        using var pool = Pool();
        var first = pool.TryWordAsync(grammar, "t1", grammar, "hold", true, CancellationToken.None);
        await Wait.UntilAsync(() => Lines(requestLog).Contains("hold"), "Timed out waiting for the first word to reach the parser");
        var second = pool.TryWordAsync(grammar, "t1", grammar, "two", true, CancellationToken.None);
        var third = pool.TryWordAsync(grammar, "t1", grammar, "three", true, CancellationToken.None);

        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(grammar)!, "release"), "");
        Assert.IsType<WarmParseResult.Completed>(await first);
        Assert.IsType<WarmParseResult.Completed>(await second);
        Assert.IsType<WarmParseResult.Completed>(await third);
        Assert.Equal(["hold", "two", "three"], Lines(requestLog));
        Assert.Single(Lines(startLog));
    }

    [Fact]
    public async Task AWaiterThatCancelsLeavesTheSessionAndTheCurrentCallerUntouched()
    {
        var (grammar, startLog, requestLog) = Project("waiter-cancels");
        using var pool = Pool();
        var first = pool.TryWordAsync(grammar, "t1", grammar, "hold", true, CancellationToken.None);
        await Wait.UntilAsync(() => Lines(requestLog).Contains("hold"), "Timed out waiting for the first word to reach the parser");
        using var cancel = new CancellationTokenSource();
        var waiter = pool.TryWordAsync(grammar, "t1", grammar, "waiter", true, cancel.Token);
        cancel.Cancel();
        Assert.IsType<WarmParseResult.Cancelled>(await Wait.Bound(waiter, "the cancelled waiter to finish", TimeSpan.FromSeconds(60)));

        Assert.False(first.IsCompleted);
        Assert.Equal(WarmSessionPhase.Ready, pool.GetState(grammar).Phase);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(grammar)!, "release"), "");
        Assert.IsType<WarmParseResult.Completed>(await first);
        Assert.IsType<WarmParseResult.Completed>(
            await pool.TryWordAsync(grammar, "t1", grammar, "next", true, CancellationToken.None));
        Assert.Equal(["hold", "next"], Lines(requestLog));
        Assert.Single(Lines(startLog));
    }

    [Fact]
    public async Task EvictWaitsForAnIdleCloseAlreadyUnderWay()
    {
        using var stepped = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var lane = new DeferredBlockLane(stepped);
        using var installed = TimingLanes.Use(lane);
        var (grammar, startLog, _) = Project("evict-closing");
        using var pool = Pool();
        await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None);
        var pid = int.Parse(Assert.Single(Lines(startLog)));

        try
        {
            stepped.Advance(WarmPanGlossPool.IdleClose);
            Assert.Equal(WarmSessionPhase.Idle, pool.GetState(grammar).Phase);
            var evicting = pool.EvictAsync(grammar);
            Assert.False(evicting.IsCompleted);
            Assert.True(Alive(pid));

            lane.ReleaseBlocks();
            await Wait.Bound(evicting, "the evict wait to finish after release", TimeSpan.FromSeconds(60));
            Assert.False(Alive(pid), "Evict completed while the closing parser was still running.");
        }
        finally
        {
            lane.ReleaseBlocks();
        }
    }

    // Runs a blocking call only once released, as the real lane does on its own thread.
    private sealed class DeferredBlockLane(SteppedLane inner) : ITimingLane, IDisposable
    {
        private readonly ManualResetEventSlim _released = new(false);
        public TimeProvider Clock => ((ITimingLane)inner).Clock;
        public void ReleaseBlocks() => _released.Set();
        public void Dispose() => _released.Dispose();
        public Task Watch(string name, TimeSpan interval, Func<bool> tick, CancellationToken stop, bool tickFirst = true,
            Action? last = null) => inner.Watch(name, interval, tick, stop, tickFirst, last);
        public Task<T> Block<T>(string name, Func<T> call) => Task.Run(() => { _released.Wait(); return call(); });
        public IDisposable After(TimeSpan delay, Action fire) => inner.After(delay, fire);
    }

    [Fact]
    public async Task ASessionClosesAfterTenIdleMinutesAndTheNextWordStartsANewOne()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        var (grammar, startLog, _) = Project("idle");
        using var pool = Pool();
        var first = await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None);
        Assert.True(first is WarmParseResult.Completed, first.ToString());
        var pid = int.Parse(Assert.Single(Lines(startLog)));

        lane.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(WarmSessionPhase.Ready, pool.GetState(grammar).Phase);
        lane.Advance(TimeSpan.FromMinutes(1));
        await Wait.UntilAsync(() => pool.GetState(grammar).Phase == WarmSessionPhase.Idle, "Timed out waiting for the idle close");
        await Wait.UntilAsync(() => !Alive(pid), "Timed out waiting for the closed process to exit");

        var restarted = await pool.TryWordAsync(grammar, "t1", grammar, "second", true, CancellationToken.None);
        Assert.True(restarted is WarmParseResult.Completed, restarted.ToString());
        Assert.Equal(2, Lines(startLog).Length);
    }

    [Fact]
    public async Task AWordInFlightKeepsTheSessionOpenPastTheIdleTime()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        var (grammar, startLog, requestLog) = Project("idle-busy");
        using var pool = Pool();
        Assert.IsType<WarmParseResult.Completed>(
            await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None));
        lane.Advance(TimeSpan.FromMinutes(9));

        var pending = pool.TryWordAsync(grammar, "t1", grammar, "hang", true, CancellationToken.None);
        await Wait.UntilAsync(() => Lines(requestLog).Contains("hang") || pending.IsCompleted,
            "the hung word to reach the parser",
            detail: () => $"phase={pool.GetState(grammar).Phase}, requests=[{string.Join(", ", Lines(requestLog))}], starts={Lines(startLog).Length}");
        if (!Lines(requestLog).Contains("hang"))
            Assert.Fail($"The hung word completed ({await pending}) before reaching the parser; phase={pool.GetState(grammar).Phase}.");
        lane.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(WarmSessionPhase.Ready, pool.GetState(grammar).Phase);
        Assert.False(pending.IsCompleted);

        lane.Advance(WarmPanGlossPool.HangStop);
        Assert.IsType<WarmParseResult.Fallback>(await Wait.Bound(pending, "the hung word to fall back after HangStop", TimeSpan.FromSeconds(60)));
        Assert.Single(Lines(startLog));
    }

    [Fact]
    public async Task EvictReturnsOnlyAfterTheParserProcessIsGone()
    {
        var (grammar, startLog, _) = Project("evict-waits");
        using var pool = Pool();
        await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None);
        var pid = int.Parse(Lines(startLog)[0]);
        Assert.True(Alive(pid));

        pool.Evict(grammar);

        Assert.False(Alive(pid), "Evict returned while the parser process was still running.");
    }

    [Fact]
    public async Task ACancelKillsTheProcessAndTheNextWordRestartsIt()
    {
        var (grammar, startLog, requestLog) = Project("cancel");
        using var pool = Pool();
        await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None);
        var pid = int.Parse(Lines(startLog)[0]);

        using var cancel = new CancellationTokenSource();
        var hung = pool.TryWordAsync(grammar, "t1", grammar, "hang", true, cancel.Token);
        // A cancel kills only once the word is with the parser, so wait until the fake parser logs "hang".
        await Wait.UntilAsync(() => Lines(requestLog).Contains("hang"), "Timed out waiting for the hung word to reach the parser");
        cancel.Cancel();
        Assert.IsType<WarmParseResult.Cancelled>(await hung);
        await Wait.UntilAsync(() => !Alive(pid), "Timed out waiting for the cancelled process to be killed");
        Assert.Equal(WarmSessionPhase.Idle, pool.GetState(grammar).Phase);

        Assert.IsType<WarmParseResult.Completed>(
            await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None));
        Assert.Equal(2, Lines(startLog).Length);
    }

    [Fact]
    public async Task AHangKillsTheSessionAtTheFixedStopAndTheNextWordGetsAFreshOne()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        var (grammar, startLog, requestLog) = Project("stepped-parse");
        using var pool = Pool(new WarmPanGlossOptions { RetryCooldown = TimeSpan.Zero });
        await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None);
        var pid = int.Parse(Lines(startLog)[0]);

        var pending = pool.TryWordAsync(grammar, "t1", grammar, "hang", true, CancellationToken.None);
        await Wait.UntilAsync(() => Lines(requestLog).Length == 2, "Timed out waiting for the hanging word to reach the parser");
        lane.Advance(WarmPanGlossPool.HangStop - TimeSpan.FromSeconds(1));
        Assert.False(pending.IsCompleted);
        lane.Advance(TimeSpan.FromSeconds(1));
        var stuck = Assert.IsType<WarmParseResult.Fallback>(await Wait.Bound(pending, "the hung word to fall back after HangStop", TimeSpan.FromSeconds(60)));

        Assert.Equal("parse-timeout", stuck.Code);
        Assert.False(Alive(pid));
        Assert.Equal(WarmSessionPhase.Failed, pool.GetState(grammar).Phase);

        Assert.IsType<WarmParseResult.Completed>(
            await pool.TryWordAsync(grammar, "t1", grammar, "motifb", true, CancellationToken.None));
        Assert.Equal(2, Lines(startLog).Length);
        Assert.NotEqual(pid, int.Parse(Lines(startLog)[1]));
    }

    [Fact]
    public async Task ALoadLimitStepsOnTheInstalledLaneAndKillsTheLoader()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        var (slow, slowLog, _) = Project("stepped-load", new { ServeLoadHangCount = 5 });
        using var pool = Pool();

        var loading = pool.Prewarm(slow, "t1", slow);
        await Wait.UntilAsync(() => Lines(slowLog).Length == 1, "Timed out waiting for the loader to start");
        var firstPid = int.Parse(Lines(slowLog)[0]);
        Assert.False(loading.IsCompleted);
        lane.Advance(WarmPanGlossPool.HangStop);

        await Wait.UntilAsync(() => Lines(slowLog).Length == 2, "Timed out waiting for the replacement loader to start");
        var secondPid = int.Parse(Lines(slowLog)[1]);
        Assert.NotEqual(firstPid, secondPid);
        Assert.False(Alive(firstPid));
        Assert.False(loading.IsCompleted);
        lane.Advance(WarmPanGlossPool.HangStop);

        var timedOut = await Wait.Bound(loading, "the replacement prewarm load to time out after HangStop", TimeSpan.FromSeconds(60));

        Assert.Equal("load-timeout", timedOut.FailureCode);
        Assert.Contains($"pid={firstPid}", timedOut.FailureMessage);
        Assert.Contains($"pid={secondPid}", timedOut.FailureMessage);
        Assert.False(Alive(firstPid));
        Assert.False(Alive(secondPid));
    }

    [Fact]
    public async Task AFirstLoadTimeoutLogsDiagnosticsKillsReplacesOnceAndSucceedsOnReplacement()
    {
        using var relocated = PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "records-retry"));
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        var (grammar, startLog, _) = Project("load-retry-once", new
        {
            ServeLoadHangCount = 1,
            ServeLoadStderr = "loading lexicon\ncompiling rule 42\twith\u0007control\n   \n",
        });
        using var pool = Pool();
        var warnings = new CapturingListener();
        Trace.Listeners.Add(warnings);
        try
        {
            using (PanGlossInvocationStore.BeginScope("job-load-retry"))
            {
                var loading = pool.Prewarm(grammar, "t1", grammar);
                await Wait.UntilAsync(() => Lines(startLog).Length == 1, "Timed out waiting for the first loader to start");
                var firstPid = int.Parse(Lines(startLog)[0]);
                Assert.False(loading.IsCompleted);

                lane.Advance(WarmPanGlossPool.HangStop);

                var state = await Wait.Bound(loading, "the replacement loader to become ready", TimeSpan.FromSeconds(60));
                Assert.Equal(WarmSessionState.Ready, state);

                var pids = Lines(startLog).Select(int.Parse).ToArray();
                Assert.Equal(2, pids.Length);
                var secondPid = pids[1];
                Assert.NotEqual(firstPid, secondPid);
                await Wait.UntilAsync(() => !Alive(firstPid), "Timed out waiting for the stuck first loader to exit");
                Assert.True(Alive(secondPid));

                var answer = await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None);
                Assert.IsType<WarmParseResult.Completed>(answer);
                Assert.Equal(2, Lines(startLog).Length);

                var serveRecords = PanGlossInvocationStore.Read("job-load-retry", 0, null)!.Items
                    .Where(record => record.Subcommand == "serve")
                    .OrderBy(record => record.Sequence)
                    .ToList();
                Assert.Equal(2, serveRecords.Count);

                var timedOutRecord = serveRecords[0];
                Assert.Equal("timed-out", timedOutRecord.Status);
                Assert.Equal("deadline", timedOutRecord.StopReason);
                Assert.Equal(firstPid, timedOutRecord.ServeProcessId);
                Assert.Contains($"pid={firstPid}", timedOutRecord.Detail);
                Assert.Contains("age=300s", timedOutRecord.Detail);
                Assert.Contains("stderr=compiling rule 42 with control", timedOutRecord.Detail);
                Assert.DoesNotContain("loading lexicon", timedOutRecord.Detail);
                Assert.Contains("killed and replacing once", timedOutRecord.Detail);

                var replacementRecord = serveRecords[1];
                Assert.Equal("completed", replacementRecord.Status);
                Assert.Null(replacementRecord.StopReason);
                Assert.Equal(secondPid, replacementRecord.ServeProcessId);
                Assert.Contains($"replacing timed-out pid {firstPid}", replacementRecord.Detail);
                Assert.Contains("loaded in", replacementRecord.Detail);

                var warning = Assert.Single(warnings.Messages,
                    message => message.Contains($"pid={firstPid}", StringComparison.Ordinal));
                Assert.Contains("age=300s", warning);
                Assert.Contains("stderr=compiling rule 42 with control", warning);
            }
        }
        finally { Trace.Listeners.Remove(warnings); }
    }

    [Fact]
    public async Task TwoConsecutiveLoadTimeoutsKillBothRecordDiagnosticsAndStopRetrying()
    {
        using var relocated = PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "records-double-timeout"));
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        var (grammar, startLog, _) = Project("load-double-timeout", new
        {
            ServeLoadHangCount = 5,
            ServeLoadStderr = "stage 1\nstage 2 stuck",
        });
        using var pool = Pool();
        var warnings = new CapturingListener();
        Trace.Listeners.Add(warnings);
        try
        {
            using (PanGlossInvocationStore.BeginScope("job-load-double-timeout"))
            {
                var loading = pool.Prewarm(grammar, "t1", grammar);
                await Wait.UntilAsync(() => Lines(startLog).Length == 1, "Timed out waiting for attempt 1 to start");
                var firstPid = int.Parse(Lines(startLog)[0]);
                lane.Advance(WarmPanGlossPool.HangStop);

                await Wait.UntilAsync(() => Lines(startLog).Length == 2, "Timed out waiting for attempt 2 to start");
                var secondPid = int.Parse(Lines(startLog)[1]);
                Assert.NotEqual(firstPid, secondPid);
                Assert.False(Alive(firstPid));
                lane.Advance(WarmPanGlossPool.HangStop);

                var failed = await Wait.Bound(loading, "the second load attempt to time out", TimeSpan.FromSeconds(60));
                Assert.Equal(WarmSessionPhase.Failed, failed.Phase);
                Assert.Equal("load-timeout", failed.FailureCode);
                Assert.Contains("2 attempts", failed.FailureMessage);
                Assert.Contains($"pid={firstPid}", failed.FailureMessage);
                Assert.Contains($"pid={secondPid}", failed.FailureMessage);
                Assert.Contains("age=300s", failed.FailureMessage);
                Assert.Contains("stderr=stage 2 stuck", failed.FailureMessage);

                Assert.Equal(2, Lines(startLog).Length);
                Assert.False(Alive(firstPid));
                Assert.False(Alive(secondPid));

                var fallback = Assert.IsType<WarmParseResult.Fallback>(
                    await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None));
                Assert.Equal("load-timeout", fallback.Code);
                Assert.Equal(2, Lines(startLog).Length);

                var serveRecords = PanGlossInvocationStore.Read("job-load-double-timeout", 0, null)!.Items
                    .Where(record => record.Subcommand == "serve")
                    .OrderBy(record => record.Sequence)
                    .ToList();
                Assert.Equal(2, serveRecords.Count);
                Assert.All(serveRecords, record =>
                {
                    Assert.Equal("timed-out", record.Status);
                    Assert.Equal("deadline", record.StopReason);
                    Assert.Contains("age=300s", record.Detail);
                    Assert.Contains("stderr=stage 2 stuck", record.Detail);
                });
                Assert.Equal(firstPid, serveRecords[0].ServeProcessId);
                Assert.Equal(secondPid, serveRecords[1].ServeProcessId);
                Assert.Contains("killed and replacing once", serveRecords[0].Detail);
                Assert.Contains("replacement also timed out", serveRecords[1].Detail);

                Assert.Contains(warnings.Messages, message => message.Contains($"pid={firstPid}", StringComparison.Ordinal));
                Assert.Contains(warnings.Messages, message => message.Contains($"pid={secondPid}", StringComparison.Ordinal));
            }
        }
        finally { Trace.Listeners.Remove(warnings); }
    }

    [Fact]
    public async Task ANormalFastLoadRecordsDurationWithoutRetrying()
    {
        using var relocated = PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "records-fast-load"));
        var (grammar, startLog, _) = Project("load-fast");
        using var pool = Pool();
        using (PanGlossInvocationStore.BeginScope("job-load-fast"))
        {
            Assert.Equal(WarmSessionState.Ready, await pool.Prewarm(grammar, "t1", grammar));
        }

        var pid = int.Parse(Assert.Single(Lines(startLog)));
        var serveRecord = Assert.Single(PanGlossInvocationStore.Read("job-load-fast", 0, null)!.Items
            .Where(record => record.Subcommand == "serve"));
        Assert.Equal("completed", serveRecord.Status);
        Assert.Null(serveRecord.StopReason);
        Assert.Equal(pid, serveRecord.ServeProcessId);
        Assert.True(serveRecord.WallSeconds >= 0);
        Assert.Contains("loaded in", serveRecord.Detail);
        Assert.DoesNotContain("replacing", serveRecord.Detail);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("   \r\n\t  ", null)]
    [InlineData("first\nsecond\t\u0007line\r\n", "second line")]
    [InlineData("line1\n\u0007\n", "line1")]
    public void SanitizeDiagnosticSnippetNormalizesAndBounds(string? input, string? expected) =>
        Assert.Equal(expected, WarmPanGlossPool.SanitizeDiagnosticSnippet(input));

    [Fact]
    public void SanitizeDiagnosticSnippetKeepsTailWithinLimit()
    {
        var longLine = new string('a', 150) + "-TAIL-MARKER";
        var result = WarmPanGlossPool.SanitizeDiagnosticSnippet(longLine, maxLength: 30);
        Assert.NotNull(result);
        Assert.Equal(30, result.Length);
        Assert.StartsWith("...", result);
        Assert.EndsWith("-TAIL-MARKER", result);
    }

    [Fact]
    public async Task ALoadLimitThatPassesAsTheSessionTurnsReadyLeavesTheParserRunning()
    {
        using var stepped = new SteppedLane(DateTimeOffset.UnixEpoch);
        var lane = new LoadLimitAtReadyLane(stepped);
        using var installed = TimingLanes.Use(lane);
        var (grammar, startLog, _) = Project("ready-at-limit");
        using var pool = Pool();

        Assert.Equal(WarmSessionState.Ready, await pool.Prewarm(grammar, "t1", grammar));
        Assert.True(lane.LimitPassed);

        Assert.True(Alive(int.Parse(Assert.Single(Lines(startLog)))), "The load limit killed a parser that was already ready.");
        Assert.IsType<WarmParseResult.Completed>(
            await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None));
        Assert.Single(Lines(startLog));
    }

    // The idle timer is armed after Ready and before the load returns; the load limit passes there.
    private sealed class LoadLimitAtReadyLane(SteppedLane inner) : ITimingLane
    {
        public bool LimitPassed { get; private set; }
        public TimeProvider Clock => ((ITimingLane)inner).Clock;
        public Task Watch(string name, TimeSpan interval, Func<bool> tick, CancellationToken stop, bool tickFirst = true,
            Action? last = null) => inner.Watch(name, interval, tick, stop, tickFirst, last);
        public Task<T> Block<T>(string name, Func<T> call) => inner.Block(name, call);
        public IDisposable After(TimeSpan delay, Action fire)
        {
            if (delay == WarmPanGlossPool.IdleClose && !LimitPassed)
            {
                LimitPassed = true;
                inner.Advance(WarmPanGlossPool.HangStop);
            }
            return inner.After(delay, fire);
        }
    }

    [Trait("Quarantine", "#513")]
    [Fact]
    public async Task AParserPastTheMemoryCeilingIsKilledAndTheWordFallsBackToCold()
    {
        var (grammar, startLog, _) = Project("ceiling", new { ServeAllocateBytes = 900 * 1024 * 1024 });
        using var pool = Pool(new WarmPanGlossOptions { MemoryCeilingBytes = 300UL * 1024 * 1024 });

        await pool.Prewarm(grammar, "t1", grammar);
        await Wait.UntilAsync(() => pool.GetState(grammar).Phase == WarmSessionPhase.Failed, "Timed out waiting for the ceiling kill");

        var state = pool.GetState(grammar);
        Assert.NotNull(state.FailureCode);
        Assert.NotNull(state.FailureMessage);
        if (!HostPlatform.IsWindows)
            Assert.True(state.FailureCode == "memory-ceiling", $"Expected memory-ceiling but got {state.FailureCode}: {state.FailureMessage}");
        var fallback = Assert.IsType<WarmParseResult.Fallback>(
            await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None));
        Assert.Equal(state.FailureCode, fallback.Code);
        await Wait.UntilAsync(() => !Alive(int.Parse(Lines(startLog)[0])), "Timed out waiting for the killed process to be gone");
    }

    [Fact]
    public async Task AParserWithoutServeIsFailedWithACodeAndEveryWordFallsBackToCold()
    {
        var executable = FakeParser.Copy(Path.Combine(_root, "no-serve-parser"));
        FakeParser.OmitDescribeEntries(executable, "serve");
        var (grammar, startLog, _) = Project("no-serve");
        using var pool = Pool(executable: executable);

        var state = await pool.Prewarm(grammar, "t1", grammar);

        Assert.Equal(WarmSessionPhase.Failed, state.Phase);
        Assert.Equal("serve-unsupported", state.FailureCode);
        var fallback = Assert.IsType<WarmParseResult.Fallback>(
            await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None));
        Assert.Equal("serve-unsupported", fallback.Code);
        Assert.Empty(Lines(startLog));
    }

    [Fact]
    public async Task AChangedProjectTokenInvalidatesTheSessionAndStartsAnother()
    {
        var (grammar, startLog, _) = Project("token");
        using var pool = Pool();
        await pool.TryWordAsync(grammar, "baseline-1", grammar, "motifa", true, CancellationToken.None);
        var first = int.Parse(Lines(startLog)[0]);

        Assert.IsType<WarmParseResult.Completed>(
            await pool.TryWordAsync(grammar, "baseline-2", grammar, "motifa", true, CancellationToken.None));

        Assert.Equal(2, Lines(startLog).Length);
        await Wait.UntilAsync(() => !Alive(first), "Timed out waiting for the invalidated session's process to exit");
    }

    [Fact]
    public async Task AFatalLoadIsFailedWithItsCodeFallsBackThenRetriesAfterTheCooldownAndOnPrewarm()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        var (grammar, startLog, requestLog) = Project("fatal", new { ServeFatalCode = "bad-grammar" });
        using var pool = Pool(new WarmPanGlossOptions { RetryCooldown = TimeSpan.FromMilliseconds(700) });

        var state = await pool.Prewarm(grammar, "t1", grammar);
        Assert.Equal(WarmSessionPhase.Failed, state.Phase);
        Assert.Equal("bad-grammar", state.FailureCode);
        Assert.Contains("fake serve", state.FailureMessage);
        var fallback = Assert.IsType<WarmParseResult.Fallback>(
            await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None));
        Assert.Equal("bad-grammar", fallback.Code);
        Assert.Single(Lines(startLog));

        WriteBehaviour(grammar, startLog, requestLog, null);
        lane.Advance(TimeSpan.FromMilliseconds(800));
        Assert.IsType<WarmParseResult.Completed>(
            await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None));
        Assert.Equal(2, Lines(startLog).Length);

        WriteBehaviour(grammar, startLog, requestLog, new { ServeFatalCode = "again" });
        using var second = Pool();
        Assert.Equal(WarmSessionPhase.Failed, (await second.Prewarm(grammar, "t1", grammar)).Phase);
        WriteBehaviour(grammar, startLog, requestLog, null);
        Assert.Equal(WarmSessionState.Ready, await second.Prewarm(grammar, "t1", grammar));
    }

    [Fact]
    public async Task ACrashOnLoadEndsFailedNotLoading()
    {
        var (crash, _, _) = Project("crash", new { ServeCrashOnLoad = true });
        using var pool = Pool();
        var crashed = await pool.Prewarm(crash, "t1", crash);
        Assert.Equal(WarmSessionPhase.Failed, crashed.Phase);
        Assert.Equal("process-exited", crashed.FailureCode);
    }

    [Fact]
    public async Task ARejectedWordFallsBackToColdAndLeavesTheSessionReady()
    {
        var (grammar, _, _) = Project("error");
        using var pool = Pool();

        var fallback = Assert.IsType<WarmParseResult.Fallback>(
            await pool.TryWordAsync(grammar, "t1", grammar, "boom", true, CancellationToken.None));

        Assert.Equal("parse-failed", fallback.Code);
        Assert.Equal(WarmSessionPhase.Ready, pool.GetState(grammar).Phase);
        Assert.IsType<WarmParseResult.Completed>(
            await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None));
    }

    [Fact]
    public async Task TheServeExitCodeIsPassedThroughAndReadLikeTheColdProcessesExitCode()
    {
        var (stopped, _, _) = Project("exit-capped", new { ServeExitCode = 1, TraceCapped = true });
        var (refused, _, _) = Project("exit-refused", new { ServeExitCode = 3 });
        using var pool = Pool();
        using var invoker = new PanGlossInvoker(FakeParser.ExecutablePath,
            new MachinePanGlossQueue(["Local\\MotifWarmExit-" + Guid.NewGuid().ToString("N")]));
        var tracer = new WarmFirstTracer(pool, new PanGlossTracer(invoker));

        var raw = Assert.IsType<WarmParseResult.Completed>(
            await pool.TryWordAsync(stopped, "t1", stopped, "motifa", true, CancellationToken.None));
        Assert.Equal(1, raw.ExitCode);

        // A nonzero exit whose document reports a stop is an incomplete trace, as it is from the cold process.
        Assert.IsType<PanGlossTraceOutcome.Incomplete>(
            await tracer.TraceAsync(stopped, "t1", stopped, "motifa", CancellationToken.None));
        // Any other nonzero exit is not an answer: the cold path decides (here it exits 0 and completes).
        Assert.Equal(3, Assert.IsType<WarmParseResult.Completed>(
            await pool.TryWordAsync(refused, "t1", refused, "motifa", true, CancellationToken.None)).ExitCode);
        Assert.IsType<PanGlossTraceOutcome.Completed>(
            await tracer.TraceAsync(refused, "t1", refused, "motifa", CancellationToken.None));
    }

    [Fact]
    public async Task TheParserWorkLimitTravelsWithEachRequestAndNeverSplitsTheSession()
    {
        var parseLog = Path.Combine(_root, "limits", "parse.log");
        var (grammar, startLog, _) = Project("limits",
            new { ServeArgvLog = Path.Combine(_root, "limits", "argv.log"), ServeParseLog = parseLog });
        using var pool = Pool();

        await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None);
        await pool.TryWordAsync(grammar, "t1", grammar, "motifb", true, CancellationToken.None, new ParserWorkLimit(100_000));
        await pool.TryWordAsync(grammar, "t1", grammar, "motifc", true, CancellationToken.None, ParserWorkLimit.Unbounded);
        await pool.TryWordAsync(grammar, "t1", grammar, "motifd", true, CancellationToken.None, ParserWorkLimit.Default);

        Assert.Single(Lines(startLog));
        Assert.Contains("\"--work-cap\",\"unbounded\"", Assert.Single(Lines(Path.Combine(_root, "limits", "argv.log"))));
        var requests = Lines(parseLog).Select(line => System.Text.Json.JsonDocument.Parse(line).RootElement).ToArray();
        Assert.Equal(5_000_000_000, requests[0].GetProperty("maxWork").GetInt64());
        Assert.Equal(100_000, requests[1].GetProperty("maxWork").GetInt64());
        Assert.False(requests[2].TryGetProperty("maxWork", out _));
        Assert.Equal(ParserWorkLimit.DefaultWork, requests[3].GetProperty("maxWork").GetInt64());
        Assert.Equal(WarmSessionPhase.Ready, pool.GetState(grammar).Phase);
    }

    [Fact]
    public async Task AnUnterminatedFinalLineIsDiscardedAndTheWordFallsBackToCold()
    {
        var (grammar, _, _) = Project("partial");
        using var pool = Pool();
        using var invoker = new PanGlossInvoker(FakeParser.ExecutablePath,
            new MachinePanGlossQueue(["Local\\MotifWarmPartial-" + Guid.NewGuid().ToString("N")]));
        var tracer = new WarmFirstTracer(pool, new PanGlossTracer(invoker));

        var fallback = Assert.IsType<WarmParseResult.Fallback>(
            await pool.TryWordAsync(grammar, "t1", grammar, "partial", true, CancellationToken.None));
        Assert.Equal("process-exited", fallback.Code);

        // The cold path answers the word, and the next call after the cooldown-free retry still works.
        var outcome = Assert.IsType<PanGlossTraceOutcome.Completed>(
            await tracer.TraceAsync(grammar, "t1", grammar, "partial", CancellationToken.None));
        Assert.Equal("partial", outcome.Word);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFatalDescriptionProbeDoesNotBecomeASuccessfulColdFallback(bool memory)
    {
        var parser = FakeParser.CopyWithSentinel(Path.Combine(_root, "probe-parser"),
            "_fake-pangloss-record-invocations");
        var failure = memory
            ? (object)new { mode = "fail", exitCode = 1, standardError = "Out of memory.\n" }
            : new { mode = "killed" };
        FakeParser.BehaveInPhasesBesideExecutable(parser, "describe", failure, new { mode = "success" });
        var (grammar, _, _) = Project("probe");
        using var pool = Pool(executable: parser);
        using var invoker = new PanGlossInvoker(parser,
            new MachinePanGlossQueue(["Local\\MotifWarmProbe-" + Guid.NewGuid().ToString("N")]));
        var tracer = new WarmFirstTracer(pool, new PanGlossTracer(invoker));

        var outcome = await tracer.TraceAsync(grammar, "t1", grammar, "motifa", CancellationToken.None);

        var declined = Assert.IsType<PanGlossTraceOutcome.Declined>(outcome);
        Assert.Equal(memory ? SIL.Motif.Contract.Jobs.JobFailureCategory.OutOfMemory
            : SIL.Motif.Contract.Jobs.JobFailureCategory.ParserKilled, declined.ParserRefusal!.FailureCategory);
        Assert.Equal(["describe"], FakeParser.Invocations(parser));
    }

    [Fact]
    public async Task TheWarmFirstTracerAnswersLikeTheColdOneAndFallsBackToItWhenTheSessionFailed()
    {
        var (grammar, _, _) = Project("tracer");
        var (broken, _, _) = Project("tracer-broken", new { ServeFatalCode = "bad-grammar" });
        using var pool = Pool();
        using var invoker = new PanGlossInvoker(FakeParser.ExecutablePath,
            new MachinePanGlossQueue(["Local\\MotifWarmTracer-" + Guid.NewGuid().ToString("N")]));
        var cold = new PanGlossTracer(invoker);
        var tracer = new WarmFirstTracer(pool, cold);

        var viaCold = Assert.IsType<PanGlossTraceOutcome.Completed>(
            await cold.TraceAsync(grammar, "motifa", CancellationToken.None));
        var viaWarm = Assert.IsType<PanGlossTraceOutcome.Completed>(
            await tracer.TraceAsync(grammar, "t1", grammar, "motifa", CancellationToken.None));
        var viaFallback = Assert.IsType<PanGlossTraceOutcome.Completed>(
            await tracer.TraceAsync(broken, "t1", broken, "motifa", CancellationToken.None));

        Assert.Equal(viaCold.Summary, viaWarm.Summary);
        Assert.Equal(viaCold.Document!.Signature, viaWarm.Document!.Signature);
        Assert.Equal("motifa", viaFallback.Word);
    }

    [Fact]
    public async Task AnUnmovingParserWarnsWithProjectAndSession()
    {
        var wait = Wait.Scaled(TimeSpan.FromSeconds(2));
        var stuck = new StuckProcess();
        var warnings = new CapturingListener();
        Trace.Listeners.Add(warnings);
        try
        {
            var killed = await Task.Run(() => WarmPanGlossPool.StopAndWait(new ResidentChild(new StubJob(), new PanGlossChildProcess(stuck)), wait,
                "/projects/ceb.fwdata", "ceb|cap"));
            Assert.False(killed);
            var warning = Assert.Single(warnings.Messages, message => message.Contains("ceb|cap", StringComparison.Ordinal));
            Assert.Contains("/projects/ceb.fwdata", warning);
            Assert.Contains("1234", warning);

            stuck.Exit();
            Assert.True(WarmPanGlossPool.StopAndWait(new ResidentChild(new StubJob(), new PanGlossChildProcess(stuck)), wait, "p", "s"));
        }
        finally { Trace.Listeners.Remove(warnings); }
    }

    private sealed class CapturingListener : TraceListener
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new();
        public override void Write(string? message) { if (message is not null) Messages.Enqueue(message); }
        public override void WriteLine(string? message) => Write(message);
    }

    private sealed class StubJob() : PanGlossContainmentJob(new PanGlossContainmentReport(null, null, false, "", "", "", []))
    {
        public override PanGlossChildProcess Start(ProcessStartInfo startInfo) => throw new NotSupportedException();
        public override void Terminate(PanGlossChildProcess process) { }
        public override void Dispose() { }
    }

    private sealed class StuckProcess : IPanGlossChildProcess
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Id => 1234;
        public bool HasExited => _exited.Task.IsCompleted;
        public int ExitCode => 0;
        public PanGlossMemoryKill? MemoryKill => null;
        public void Exit() => _exited.TrySetResult();
        public Task WaitForExitAsync(CancellationToken cancellationToken) => _exited.Task;
        public Task<string> ReadStandardOutputAsync() => Task.FromResult("");
        public Task<string> ReadStandardErrorAsync() => Task.FromResult("");
        public void KillProcessTree() { }
        public void Dispose() { }
    }

    private static ServeGenerateRequest GenerateRequest() =>
        new(new GenerateMorpheme("11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222", "MoStemMsa"), []);

    [Fact]
    public async Task AGenerateAnswerFromADeclaringParserIsReturnedWithTheRequestOnTheWire()
    {
        var copy = FakeParser.CopyDeclaringServeGenerate(Path.Combine(_root, "declares"));
        var (grammar, _, _) = Project("gen");
        var log = Path.Combine(Path.GetDirectoryName(grammar)!, "generate.log");
        FakeParser.Behave(Path.GetDirectoryName(grammar)!, new Dictionary<string, object?>
        {
            ["ServeGenerateLog"] = log,
            ["ServeGenerate"] = System.Text.Json.JsonDocument.Parse(RecordedGenerate.RootAffix).RootElement,
        });
        using var pool = Pool(executable: copy);

        var answer = Assert.IsType<WarmGenerateResult.Completed>(
            await pool.TryGenerateAsync(grammar, "t1", grammar, GenerateRequest(), CancellationToken.None));

        JsonAssert.HasMember(answer.Json, "op", "generate");
        JsonAssert.HasMember(answer.Json, "complete", true);
        JsonAssert.HasMember(answer.Json, "surface", "rannas");
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(answer.Json, "\"op\":").Cast<System.Text.RegularExpressions.Match>());
        var sent = System.Text.Json.JsonDocument.Parse(Assert.Single(File.ReadAllLines(log))).RootElement;
        Assert.Equal("generate", sent.GetProperty("op").GetString());
        Assert.True(sent.GetProperty("trace").GetBoolean());
        Assert.Equal("MoStemMsa", sent.GetProperty("request").GetProperty("root").GetProperty("msaClass").GetString());
    }

    [Fact]
    public async Task AParserThatDeclaresNoServeGenerateIsNeverSentTheOp()
    {
        var (grammar, _, requestLog) = Project("nogen");
        var log = Path.Combine(Path.GetDirectoryName(grammar)!, "generate.log");
        FakeParser.Behave(Path.GetDirectoryName(grammar)!, new Dictionary<string, object?> { ["ServeGenerateLog"] = log });
        using var pool = Pool();

        var answer = Assert.IsType<WarmGenerateResult.Unsupported>(
            await pool.TryGenerateAsync(grammar, "t1", grammar, GenerateRequest(), CancellationToken.None));

        Assert.Contains("interfaces.serveOps.generate", answer.Detail);
        Assert.False(File.Exists(log));
    }

    [Fact]
    public async Task APanGlossErrorToAGenerateRequestIsRejectedWithItsCode()
    {
        var copy = FakeParser.CopyDeclaringServeGenerate(Path.Combine(_root, "declares2"));
        var (grammar, _, _) = Project("generr");
        FakeParser.Behave(Path.GetDirectoryName(grammar)!, new Dictionary<string, object?>
        {
            ["ServeGenerate"] = System.Text.Json.JsonDocument.Parse("{\"error\":{\"code\":\"unknown_entry\",\"message\":\"nope\"}}").RootElement,
        });
        using var pool = Pool(executable: copy);

        var answer = Assert.IsType<WarmGenerateResult.Rejected>(
            await pool.TryGenerateAsync(grammar, "t1", grammar, GenerateRequest(), CancellationToken.None));

        Assert.Equal("unknown_entry", answer.Code);
    }

    [Fact]
    public async Task TogglingRefuseListedStemGuessesReplacesTheResidentSession()
    {
        var argvLog = Path.Combine(_root, "toggle", "argv.log");
        var (grammar, startLog, requestLog) = Project("toggle", new { ServeArgvLog = argvLog });
        using var pool = Pool();

        Assert.IsType<WarmParseResult.Completed>(
            await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None));
        Assert.Single(Lines(startLog));
        Assert.DoesNotContain("--refuse-listed-stem-guesses", Lines(argvLog).Single());

        File.WriteAllText(Path.ChangeExtension(grammar, ".motif.toml"), "[parser]\nrefuse-listed-stem-guesses = true\n");
        Assert.IsType<WarmParseResult.Completed>(
            await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None));
        var argvs = Lines(argvLog);
        Assert.Equal(2, Lines(startLog).Length);
        Assert.Equal(2, argvs.Length);
        Assert.Contains("--refuse-listed-stem-guesses", argvs[1]);
        Assert.Equal(2, Lines(requestLog).Length);
    }
}
