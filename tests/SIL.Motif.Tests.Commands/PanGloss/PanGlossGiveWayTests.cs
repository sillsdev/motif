using SIL.Motif.Host;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

/// <summary>A long whole-corpus batch gives its slot to a waiting run and parses its unfinished words later.</summary>
public sealed class PanGlossGiveWayTests : IDisposable
{
    private static readonly string[] FourWords = ["one", "two", "three", "four"];
    private readonly string _root = MachineScope.UniqueScratch("motif-give-way-");
    private readonly string[] _slots;
    private readonly string _words;
    private readonly string _project;
    private readonly string _parser;
    private readonly string _release;
    private readonly SteppedLane _lane = new(DateTimeOffset.UnixEpoch);
    private readonly IDisposable _installed;

    public PanGlossGiveWayTests()
    {
        Directory.CreateDirectory(_root);
        var name = "MotifGiveWayTest-" + Guid.NewGuid().ToString("N");
        _slots = [name + "-0", name + "-1"];
        _words = Path.Combine(_root, "words.log");
        _release = Path.Combine(_root, "release");
        _project = Path.Combine(_root, "grammar.json");
        File.WriteAllText(_project, "{}");
        _parser = FakeParser.Copy(Path.Combine(_root, "parser"));
        FakeParser.BehaveBesideExecutable(_parser,
            new { streamProgress = true, holdEachWordUntil = _release, batchWordsLogPath = _words });
        _installed = TimingLanes.Use(_lane);
    }

    public void Dispose()
    {
        _installed.Dispose();
        _lane.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task ARunGivesWayWithItsWordsSavedAndEndsWithTheSameResult()
    {
        Release(0, 1, 2, 3);
        using var alone = new Batch(this, "alone");
        var whole = await alone.FinishAsync();
        File.Delete(_words);
        File.Delete(_release + ".2");
        File.Delete(_release + ".3");

        // The caller's own limit is far shorter than the turn and the time away, and neither counts against it.
        Batch limited;
        using (PanGlossSlotWait.Begin("trial before-assess", _project, TimeSpan.FromMinutes(1)))
            limited = new Batch(this, "shared");
        using var batch = limited;
        await batch.TwoWordsFinished;
        using var other = new Other(_slots);
        await other.Waiting;
        var savedBeforeTheSlotWasFreed = Array.Empty<string>();
        batch.Invoker.GivingWay = () => savedBeforeTheSlotWasFreed = batch.Saved();

        PassOneTurn();
        await DriveAsync(other.Started, "the waiting run got the slot");
        Release(2, 3);
        Advance(TimeSpan.FromHours(2));
        other.Finish();
        var shared = await batch.FinishAsync();

        Assert.Equal(["one", "two"], savedBeforeTheSlotWasFreed.Order());
        Assert.Equal(["one,two,three,four", "three,four"], File.ReadAllLines(_words));
        Assert.Equal(Rows(whole), Rows(shared));
        Assert.Contains(batch.Notices, notice => notice.Contains("2 words finished and saved, 2 to parse"));
    }

    [Fact]
    public async Task WordsStoppedByALimitComeOutTheSameAsFromOneUninterruptedRun()
    {
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            streamProgress = true, holdEachWordUntil = _release, batchWordsLogPath = _words,
            words = new[]
            {
                new { word = "one", outcome = "capped" }, new { word = "two", outcome = "memory-capped" },
                new { word = "three", outcome = "timed-out" }, new { word = "four", outcome = "capped" },
            },
        });
        Release(0, 1, 2, 3);
        using var alone = new Batch(this, "alone");
        var whole = await alone.FinishAsync();
        File.Delete(_words);
        File.Delete(_release + ".3");

        using var batch = new Batch(this, "shared");
        await batch.ThreeWordsFinished;
        using var other = new Other(_slots);
        await other.Waiting;
        PassOneTurn();
        await DriveAsync(other.Started, "the waiting run got the slot");
        Release(3);
        other.Finish();
        var shared = await batch.FinishAsync();

        Assert.Equal(["one,two,three,four", "four"], File.ReadAllLines(_words));
        Assert.Equal(4, Rows(shared).Length);
        Assert.Equal(Rows(whole), Rows(shared));
        Assert.Equal(File.ReadAllLines(whole.BatchEvidence!.AnalysesPath!),
            File.ReadAllLines(shared.BatchEvidence!.AnalysesPath!));
    }

    [Fact]
    public async Task ARunGivesWayOnlyToAWaitingRunAndOnlyAfterItsLeastTurn()
    {
        Release(0, 1);
        using var batch = new Batch(this, "kept");
        await batch.TwoWordsFinished;
        PassOneTurn();
        Assert.Single(File.ReadAllLines(_words));
        using var first = new Other(_slots);
        await first.Waiting;
        File.Delete(_release + ".1");
        PassOneTurn();
        await DriveAsync(first.Started, "the waiting run got the slot");
        first.Finish();
        await DriveAsync(batch.ThreeWordsFinished, "the run parsed again");

        using var second = new Other(_slots);
        await second.Waiting;
        Advance(TimeSpan.FromSeconds(1));
        Advance(PanGlossInvoker.MinimumTurn - TimeSpan.FromMinutes(1));
        Release(1);
        await batch.FinishAsync();

        Assert.Equal(["one,two,three,four", "three,four"], File.ReadAllLines(_words));
        await DriveAsync(second.Started, "the second waiter got the slot once the run ended");
        second.Finish();
    }

    [Fact]
    public void ARowAKilledParserHadHalfWrittenIsNotKept()
    {
        var run = Directory.CreateDirectory(Path.Combine(_root, "killed")).FullName;
        var key = new string('a', 64);
        static string Analysis(int index, string word) =>
            "{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":" + index + ",\"word\":\"" + word +
            "\",\"elapsedMs\":3,\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"analyses\":[],\"unavailable\":[]}";
        // The third row has no newline: the parser was killed while writing it.
        File.WriteAllText(Path.Combine(run, "out.tsv"), "0\tone\t3\tok\t-\n1\ttwo\t3\tok\t-\n2\tthree\t3\tok\t-");
        File.WriteAllText(Path.Combine(run, "analyses.jsonl"),
            Analysis(0, "one") + "\n" + Analysis(1, "two") + "\n" + Analysis(2, "three") + "\n");

        ParseResumeStore.Keep(Path.Combine(_root, "kept-rows"), key, run, FourWords);

        Assert.Equal(["one", "two"], ParseResumeStore.Read(Path.Combine(_root, "kept-rows"), key).Select(row => row.Word));
    }

    [Fact]
    public async Task ACancelWhileARunWaitsAfterGivingWayKeepsItsFinishedWords()
    {
        Release(0, 1);
        using var cancel = new CancellationTokenSource();
        using var batch = new Batch(this, "cancelled", cancel.Token);
        await batch.TwoWordsFinished;
        using var other = new Other(_slots);
        await other.Waiting;

        PassOneTurn();
        await DriveAsync(other.Started, "the waiting run got the slot");
        cancel.Cancel();

        Assert.IsType<PanGlossOutcome.Cancelled>(await Wait.Bound(batch.Running, "the cancelled run ended"));
        Assert.Equal(["one", "two"], batch.Saved().Order());
        Assert.Equal(["one", "two"], batch.Partial.Distinct().Order());
        other.Finish();
    }

    [Fact]
    public async Task ARunInsideAnMcpCallKeepsItsSlot()
    {
        Release(0, 1);
        Batch call;
        using (PanGlossSlotWait.WaitAsMcpCall())
            call = new Batch(this, "mcp");
        using var batch = call;
        await batch.TwoWordsFinished;
        using var other = new Other(_slots);
        await other.Waiting;

        PassOneTurn();
        Release(2, 3);
        await batch.FinishAsync();

        Assert.Single(File.ReadAllLines(_words));
        await DriveAsync(other.Started, "the waiting run got the slot once the first ended");
        other.Finish();
    }

    [Fact]
    public async Task TwoLongRunsTakeTurnsAndBothEnd()
    {
        Release(0, 1);
        using var first = new Batch(this, "first");
        await first.TwoWordsFinished;
        using var second = new Batch(this, "second");
        await second.Waiting;

        PassOneTurn();
        await DriveAsync(second.TwoWordsFinished, "the second run parsed while the first stood aside");
        PassOneTurn();
        await DriveAsync(first.Running, "the first run parsed again and ended");
        Release(2, 3);
        await second.FinishAsync();

        await first.FinishAsync();
        Assert.Equal(["one,two,three,four", "one,two,three,four", "three,four", "three,four"],
            File.ReadAllLines(_words));
    }

    private void Release(params int[] indices)
    {
        foreach (var index in indices) File.WriteAllText(_release + "." + index, "");
    }

    // A waiting run looks every few milliseconds: run inline, its looks would take the whole advance in real time.
    private void Advance(TimeSpan elapsed)
    {
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new QueuesContinuations());
        try { _lane.Advance(elapsed); }
        finally { SynchronizationContext.SetSynchronizationContext(before); }
    }

    // A context of its own type keeps a continuation from running on the thread that advances the clock.
    private sealed class QueuesContinuations : SynchronizationContext;

    // The first look after the first words measures the grammar's load; the second is past the turn.
    private void PassOneTurn()
    {
        Advance(TimeSpan.FromSeconds(1));
        Advance(2 * PanGlossInvoker.MinimumTurn);
    }

    // Waiting runs look for a slot on the test's clock.
    private async Task DriveAsync(Task done, string why)
    {
        await Wait.UntilAsync(() => done.IsCompleted, why, between: () => Advance(TimeSpan.FromMilliseconds(100)));
        await done;
    }

    private static string[] Rows(PanGlossOutcome.Completed completed) =>
        [.. File.ReadAllLines(completed.BatchEvidence!.TsvPath!).Where(row => row.Split('\t').Length >= 5)];

    // One whole-corpus batch of its own queue and invoker, keeping its finished words as an Assessment does.
    private sealed class Batch : IDisposable
    {
        private readonly PanGlossGiveWayTests _test;
        private readonly string _resume;
        private readonly IInvocationOutputScope _output = InvocationOutput.Begin(null, NoticeMode.Collect);
        private readonly MachinePanGlossQueue _queue;
        private readonly PanGlossRequest.Batch _request;
        private readonly TaskCompletionSource _twoFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _threeFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Batch(PanGlossGiveWayTests test, string name, CancellationToken cancel = default)
        {
            _test = test;
            _resume = Path.Combine(test._root, name + "-resume");
            _queue = new MachinePanGlossQueue(test._slots);
            Invoker = new PanGlossInvoker(test._parser, _queue);
            _request = new PanGlossRequest.Batch(test._project, FourWords, TimeSpan.FromSeconds(1),
                ArtifactDirectory: Path.Combine(test._root, name))
            {
                CollectAnalyses = true,
                StreamOutputs = true,
                KeepStoppedRowsIn = _resume,
                OnPartial = rows => Partial.AddRange(rows.Select(row => row.Word)),
                OnAdmissionWait = waiting => { if (waiting) _waiting.TrySetResult(); },
                OnProgress = progress =>
                {
                    if (progress.Completed >= 2) _twoFinished.TrySetResult();
                    if (progress.Completed >= 3) _threeFinished.TrySetResult();
                },
            };
            Running = Invoker.RunAsync(_request, name, cancel);
        }

        internal PanGlossInvoker Invoker { get; }
        internal Task<PanGlossOutcome> Running { get; }
        internal List<string> Partial { get; } = [];
        internal IEnumerable<string> Notices => _output.Notices.Select(notice => notice.Text);
        internal Task TwoWordsFinished => Wait.Bound(_twoFinished.Task, "two words finished");
        internal Task ThreeWordsFinished => Wait.Bound(_threeFinished.Task, "three words finished");
        internal Task Waiting => Wait.Bound(_waiting.Task, "the run waits for the slot");

        internal string[] Saved()
        {
            var key = ParseResumeStore.Key(BatchInvocationEvidence.DigestFile(_test._project),
                BatchInvocationEvidence.DigestFile(_test._parser), _request);
            return [.. ParseResumeStore.Read(_resume, key).Select(row => row.Word)];
        }

        internal async Task<PanGlossOutcome.Completed> FinishAsync()
        {
            await _test.DriveAsync(Running, "the batch finished");
            var outcome = await Running;
            Assert.True(outcome is PanGlossOutcome.Completed, outcome.Message);
            return (PanGlossOutcome.Completed)outcome;
        }

        public void Dispose()
        {
            Invoker.Dispose();
            _queue.Dispose();
            _output.Dispose();
        }
    }

    // Another process's whole-corpus run, holding the slot from when it gets it until told to finish.
    private sealed class Other : IDisposable
    {
        private readonly MachinePanGlossQueue _queue;
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _running;

        internal Other(string[] slots)
        {
            _queue = new MachinePanGlossQueue(slots);
            _running = _queue.RunAsync("corpus", (_, _) =>
            {
                _started.TrySetResult();
                return _release.Task;
            }, CancellationToken.None, waiting => { if (waiting) _waiting.TrySetResult(); });
        }

        internal Task Started => _started.Task;
        internal Task Waiting => Wait.Bound(_waiting.Task, "the other run waits for the slot");

        internal void Finish() => _release.TrySetResult(0);

        public void Dispose()
        {
            _release.TrySetResult(0);
            _queue.Dispose();
        }
    }
}
