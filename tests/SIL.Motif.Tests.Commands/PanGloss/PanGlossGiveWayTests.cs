using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

/// <summary>A long whole-corpus batch gives its slot to a waiting run and parses its unfinished words later.</summary>
/// <remarks>Only turns are stepped: the queues and the parser processes keep real time.</remarks>
public sealed class PanGlossGiveWayTests : IDisposable
{
    private static readonly string[] FourWords = ["one", "two", "three", "four"];
    private readonly string _root = MachineScope.UniqueScratch("motif-give-way-");
    private readonly string[] _slots;
    private readonly string _words;
    private readonly string _project;
    private readonly string _parser;
    private readonly string _release;
    private readonly SteppedLane _turns = new(DateTimeOffset.UnixEpoch);
    private TimeSpan _perWord = TimeSpan.FromSeconds(1);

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
    }

    public void Dispose()
    {
        _turns.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task ARunGivesWayWithItsWordsSavedAndEndsWithTheSameResult()
    {
        // Past what the small lane takes, so a run whose admissions are collected still queues as whole-corpus work.
        _perWord = TimeSpan.FromHours(1);
        Release(0, 1, 2, 3);
        using var alone = new Batch(this, "alone");
        var whole = await alone.FinishAsync();
        File.Delete(_words);
        File.Delete(_release + ".2");
        File.Delete(_release + ".3");

        // The caller allows no waiting at all, which the free slot needs none of and the wait after giving way ignores.
        Batch limited;
        using var admissions = PanGlossSlotWait.Collect();
        using (PanGlossSlotWait.Begin("trial before-assess", _project, TimeSpan.Zero))
            limited = new Batch(this, "shared");
        using var batch = limited;
        await batch.TwoWordsFinished;
        using var other = new Other(_slots);
        await other.Waiting;
        var savedBeforeTheSlotWasFreed = Array.Empty<string>();
        batch.Invoker.GivingWay = () => savedBeforeTheSlotWasFreed = batch.Saved();

        PassOneTurn();
        await Wait.Bound(other.Started, "the waiting run got the slot");
        Release(2, 3);
        other.Finish();
        var shared = await batch.FinishAsync();

        Assert.Equal(["one", "two"], savedBeforeTheSlotWasFreed.Order());
        Assert.Equal(["one,two,three,four", "three,four"], File.ReadAllLines(_words));
        Assert.Equal(Rows(whole), Rows(shared));
        Assert.Contains(batch.Notices, notice => notice.Contains("2 words finished and saved, 2 to parse"));
        // The wait to get the slot back is time stood aside, not a wait for a parser slot.
        var own = admissions.Entries.Where(entry => entry.JobId == "shared").ToArray();
        Assert.Equal(2, own.Length);
        Assert.All(own, entry => Assert.Equal(TimeSpan.Zero, entry.Waited));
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
        await Wait.Bound(other.Started, "the waiting run got the slot");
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
        await Wait.Bound(first.Started, "the waiting run got the slot");
        first.Finish();
        await Wait.Bound(batch.ThreeWordsFinished, "the run parsed again");

        using var second = new Other(_slots);
        await second.Waiting;
        _turns.Advance(TimeSpan.FromSeconds(1));
        _turns.Advance(PanGlossInvoker.MinimumTurn - TimeSpan.FromMinutes(1));
        Release(1);
        await batch.FinishAsync();

        Assert.Equal(["one,two,three,four", "three,four"], File.ReadAllLines(_words));
        await Wait.Bound(second.Started, "the second waiter got the slot once the run ended");
        second.Finish();
    }

    [Fact]
    public async Task ARunWithEveryRowWrittenFinishesInsteadOfGivingWay()
    {
        var exit = Path.Combine(_root, "exit");
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            streamProgress = true, holdEachWordUntil = _release, batchWordsLogPath = _words,
            // Every tick of the long turn passed below is worked through before the run is let go.
            holdAfterLastWordUntil = exit, holdTimeoutMs = 600_000,
        });
        Release(0, 1, 2, 3);
        using var batch = new Batch(this, "ending");
        await batch.FourWordsFinished;
        using var other = new Other(_slots);
        await other.Waiting;

        PassOneTurn();
        File.WriteAllText(exit, "");
        await batch.FinishAsync();

        Assert.Equal(["one,two,three,four"], File.ReadAllLines(_words));
        await Wait.Bound(other.Started, "the waiting run got the slot once the run ended");
        other.Finish();
    }

    [Fact]
    public async Task LastRowsArrivingWhileItStopsCostOneWordNotTheWholeList()
    {
        Release(0, 1, 2, 3);
        using var alone = new Batch(this, "alone");
        var whole = await alone.FinishAsync();
        File.Delete(_words);
        File.Delete(_release + ".3");
        var exit = Path.Combine(_root, "exit");
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            streamProgress = true, holdEachWordUntil = _release, batchWordsLogPath = _words,
            holdAfterLastWordUntil = exit,
        });

        using var batch = new Batch(this, "raced");
        await batch.ThreeWordsFinished;
        using var other = new Other(_slots);
        await other.Waiting;
        batch.Invoker.StoppingForAWaiter = () =>
        {
            Release(3);
            batch.FourWordsFinished.GetAwaiter().GetResult();
        };
        PassOneTurn();
        // Freed only once the second run started, so the first cannot end by itself before the stop reaches it.
        await Wait.UntilAsync(() => ParserRuns() == 2, "the parser ran again for one word", TimeSpan.FromSeconds(30));
        File.WriteAllText(exit, "");
        var raced = await batch.FinishAsync();

        Assert.Equal(["one,two,three,four", "four"], File.ReadAllLines(_words));
        Assert.Equal(Rows(whole), Rows(raced));
        await Wait.Bound(other.Started, "the waiting run got the slot once the run ended");
        other.Finish();
    }

    [Fact]
    public async Task AStoppedLastWordThatIsParsedAgainIsListedOnce()
    {
        var exit = Path.Combine(_root, "exit");
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            streamProgress = true, holdEachWordUntil = _release, batchWordsLogPath = _words,
            holdAfterLastWordUntil = exit,
            words = new[]
            {
                new { word = "one", outcome = "complete" }, new { word = "two", outcome = "complete" },
                new { word = "three", outcome = "complete" }, new { word = "four", outcome = "capped" },
            },
        });
        Release(0, 1, 2);
        using var batch = new Batch(this, "raced-capped");
        await batch.ThreeWordsFinished;
        using var other = new Other(_slots);
        await other.Waiting;
        batch.Invoker.StoppingForAWaiter = () =>
        {
            Release(3);
            batch.FourWordsFinished.GetAwaiter().GetResult();
        };
        PassOneTurn();
        await Wait.UntilAsync(() => ParserRuns() == 2, "the parser ran again for one word", TimeSpan.FromSeconds(30));
        File.WriteAllText(exit, "");
        await batch.FinishAsync();

        Assert.Equal(["four"], batch.LastStopped);
        Assert.All(batch.StoppedListings, listed => Assert.Equal(listed.Distinct(), listed));
        other.Finish();
    }

    [Fact]
    public async Task ATrialInsideAnMcpCallGivesWayAsAJobDoes()
    {
        Release(0, 1);
        Batch trial;
        using (PanGlossSlotWait.WaitAsMcpCall())
        using (PanGlossSlotWait.WaitAsJob())
            trial = new Batch(this, "mcp-trial");
        using var batch = trial;
        await batch.TwoWordsFinished;
        using var other = new Other(_slots);
        await other.Waiting;

        PassOneTurn();
        await Wait.Bound(other.Started, "the waiting run got the slot");
        Release(2, 3);
        other.Finish();
        await batch.FinishAsync();

        Assert.Equal(["one,two,three,four", "three,four"], File.ReadAllLines(_words));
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
        await Wait.Bound(other.Started, "the waiting run got the slot");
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
        await Wait.Bound(other.Started, "the waiting run got the slot once the first ended");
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
        await Wait.Bound(second.TwoWordsFinished, "the second run parsed while the first stood aside");
        PassOneTurn();
        await Wait.Bound(first.Running, "the first run parsed again and ended");
        Release(2, 3);
        await second.FinishAsync();

        await first.FinishAsync();
        Assert.Equal(["one,two,three,four", "one,two,three,four", "three,four", "three,four"],
            File.ReadAllLines(_words));
    }

    [Fact]
    public async Task WithTwoSlotsNoSlotStaysEmptyAfterRunsGiveWayToOneWaiter()
    {
        using var two = MotifSettings.Push((MotifSettings.ParserBatches, "2"));
        Release(0, 1);
        using var first = new Batch(this, "first");
        using var second = new Batch(this, "second");
        await first.TwoWordsFinished;
        await second.TwoWordsFinished;
        using var other = new Other(_slots);
        await other.Waiting;

        PassOneTurn();
        await Wait.Bound(other.Started, "the waiting run got a slot");
        Release(2, 3);

        // The other run keeps its slot, so both runs end only if the second slot is taken up in turn.
        await first.FinishAsync();
        await second.FinishAsync();
        other.Finish();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASlotHeldAcrossParserRunsIsGivenUpBeforeTheNextRunOnceItsTurnIsOver(bool smallNext)
    {
        HoldWordsUntilReleased();
        using var batch = HeldSlotRun();
        await RunFor(2 * PanGlossInvoker.MinimumTurn, batch.ThreeWordsFinished, batch.Running);
        using var polls = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var other = SteppedOther(polls);
        await other.Waiting;

        var next = batch.RunAgain("second", smallNext);
        await UntilStarted(other, polls);
        Assert.Single(File.ReadAllLines(_words));
        other.Finish();

        Assert.IsType<PanGlossOutcome.Completed>(await Wait.Bound(next.Running, "the next run finished"));
        Assert.Contains(batch.Notices, notice => notice.Contains("before its next parser run"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShortRunsOnAKeptSlotAddUpToATurn(bool smallLater)
    {
        HoldWordsUntilReleased();
        using var batch = HeldSlotRun();
        var most = PanGlossInvoker.MinimumTurn * 0.6;
        await RunFor(most, batch.ThreeWordsFinished, batch.Running);
        File.Delete(_release + ".3");
        var second = batch.RunAgain("second", smallLater);
        await RunFor(most, second.ThreeWordsFinished, second.Running);
        using var polls = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var other = SteppedOther(polls);
        await other.Waiting;

        var third = batch.RunAgain("third", smallLater);
        await UntilStarted(other, polls);
        Assert.Equal(2, File.ReadAllLines(_words).Length);
        other.Finish();

        Assert.IsType<PanGlossOutcome.Completed>(await Wait.Bound(third.Running, "the third run finished"));
    }

    [Fact]
    public async Task AKeptSlotWhoseTurnIsNotUsedUpStaysForTheNextRun()
    {
        HoldWordsUntilReleased();
        using var batch = HeldSlotRun();
        await RunFor(PanGlossInvoker.MinimumTurn * 0.6, batch.ThreeWordsFinished, batch.Running);
        using var polls = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var other = SteppedOther(polls);
        await other.Waiting;

        // A run that gave its slot up could not finish here, as the other run takes it only when its polls advance.
        var next = batch.RunAgain("second");

        Assert.IsType<PanGlossOutcome.Completed>(await Wait.Bound(next.Running, "the next run kept the slot"));
        Assert.DoesNotContain(batch.Notices, notice => notice.Contains("gives way"));
    }

    [Fact]
    public async Task TheTurnAlreadyCountedOnAKeptSlotShortensTheNextRunsOwnTurn()
    {
        HoldWordsUntilReleased();
        using var batch = HeldSlotRun();
        var most = PanGlossInvoker.MinimumTurn * 0.6;
        await RunFor(most, batch.ThreeWordsFinished, batch.Running);
        File.Delete(_release + ".3");
        using var polls = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var other = SteppedOther(polls);
        await other.Waiting;

        var next = batch.RunAgain("second");
        await next.ThreeWordsFinished;
        _turns.Advance(TimeSpan.FromSeconds(1));
        _turns.Advance(most);
        // Released either way, so a run that kept its slot ends and the test fails instead of hanging.
        try { await UntilStarted(other, polls); }
        finally { Release(3); }
        other.Finish();

        Assert.IsType<PanGlossOutcome.Completed>(await Wait.Bound(next.Running, "the next run finished"));
        Assert.Equal(["one,two,three,four", "one,two,three,four", "four"], File.ReadAllLines(_words));
    }

    [Fact]
    public async Task ABusySlotLineIsLookedAtAgainBeforeTheNextRun()
    {
        HoldWordsUntilReleased();
        using var batch = HeldSlotRun();
        await RunFor(2 * PanGlossInvoker.MinimumTurn, batch.ThreeWordsFinished, batch.Running);
        using var polls = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var other = SteppedOther(polls);
        await other.Waiting;
        using var line = new WorkerMutexOwner(_slots[0] + ".line", machineWide: true, deleteLockFile: true);
        await Wait.UntilAsync(line.TryAcquire, "the slot line was free to take");
        batch.Queue.LineFoundBusy = line.Release;

        var next = batch.RunAgain("second");
        await UntilStarted(other, polls);
        other.Finish();

        Assert.IsType<PanGlossOutcome.Completed>(await Wait.Bound(next.Running, "the next run finished"));
    }

    // The fake's own hold limit is far past every wait here, so only those waits decide that a run is stuck.
    private void HoldWordsUntilReleased()
    {
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            streamProgress = true, holdEachWordUntil = _release, batchWordsLogPath = _words, holdTimeoutMs = 600_000,
        });
        _perWord = TimeSpan.FromHours(1);
        Release(0, 1, 2);
    }

    private Batch HeldSlotRun() => new(this, "first", holdSlot: true);

    // Holds the last word while the run's turn clock passes, then lets the run end.
    private async Task RunFor(TimeSpan parsing, Task threeWordsFinished, Task<PanGlossOutcome> running)
    {
        await threeWordsFinished;
        // The first look measures the grammar's load, so it must be the short one.
        _turns.Advance(TimeSpan.FromSeconds(1));
        _turns.Advance(parsing);
        Release(3);
        Assert.IsType<PanGlossOutcome.Completed>(await Wait.Bound(running, "the run finished"));
    }

    // It polls the slot line only when its lane advances, so no poll holds the line while a run looks.
    private Other SteppedOther(SteppedLane polls)
    {
        using (TimingLanes.Use(polls)) return new Other(_slots);
    }

    private static Task UntilStarted(Other other, SteppedLane polls) => Wait.UntilAsync(() => other.Started.IsCompleted,
        "the waiting run got the slot", between: () => polls.Advance(TimeSpan.FromMilliseconds(10)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASecondPassGivesWayToAWaitingRunAndGoesOnWithItsFinishedWordsKept(bool smallSecondPass)
    {
        var candidate = Path.Combine(_root, "candidate");
        Directory.CreateDirectory(candidate);
        File.WriteAllText(Path.Combine(candidate, "project.fwdata"), "fake grammar bytes");
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            streamProgress = true, holdEachWordUntil = _release, batchWordsLogPath = _words,
            words = FourWords.Select(word => new { word, outcome = "capped", recoversAtWorkCap = 5000L }).ToArray(),
        });
        Release(0, 1, 2, 3);
        using var queue = new MachinePanGlossQueue(_slots);
        using var invoker = new PanGlossInvoker(_parser, queue) { TurnLane = _turns };
        // The store path gives the run somewhere to keep finished words, which giving way needs.
        var store = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker")),
            Path.Combine(_root, "project.motif.db"));
        var assessor = new PanGlossAssessor(store, invoker);
        // Long enough that the run queues as whole-corpus work.
        var scope = new AssessmentScope.Words(FourWords, [AssessmentKind.Coverage], TimeSpan.FromHours(1), 500)
        { SecondPass = new TrialLimits(TimeSpan.FromMinutes(smallSecondPass ? 10 : 60), new ParserWorkLimit(5000)) };
        // A Trial records admissions, which lets a second pass this short queue as small work.
        using var admissions = PanGlossSlotWait.Collect();
        var twoDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = assessor.ProduceAsync(scope, candidate, progress =>
        {
            if (!progress.SecondPass) return;
            // Told before the second pass starts its parser, so its last two words can still be held.
            if (progress.Completed == 0)
            {
                File.Delete(_release + ".2");
                File.Delete(_release + ".3");
            }
            if (progress.Completed == 2) twoDone.TrySetResult();
        }, CancellationToken.None);
        await Wait.Bound(twoDone.Task, "two words of the second pass finished");
        using var other = new Other(_slots);
        await other.Waiting;
        PassOneTurn();
        await Wait.Bound(other.Started, "the waiting run got the slot");
        Release(2, 3);
        other.Finish();
        var produced = await Wait.Bound(run, "the assessment finished");

        Assert.Equal(["one,two,three,four", "one,two,three,four", "three,four"], File.ReadAllLines(_words));
        var evidence = Assert.IsType<BatchInvocationEvidence>(produced[0].Invocation);
        Assert.Equal(4, evidence.StoppedWordRetry!.Recovered);
    }

    [Fact]
    public async Task RepeatedGiveWayReusesTheLastAttemptDirectoryWhenItWasDeletedAndTheFirstStayedStuck()
    {
        _perWord = TimeSpan.FromHours(1);
        Release(0);
        var allocations = new List<string>();
        using var batch = new Batch(this, "sticky-first", freshArtifactDirectory: () =>
        {
            var next = Path.Combine(_root, "sticky-first-fresh-" + allocations.Count);
            allocations.Add(next);
            return next;
        });
        var firstDirectory = batch.ArtifactDirectory;
        using var lockFirst = new DirectoryLock(firstDirectory);
        try
        {
            await batch.OneWordFinished;
            lockFirst.Hold();
            using var firstWaiter = new Other(_slots);
            await firstWaiter.Waiting;
            PassOneTurn();
            await Wait.Bound(firstWaiter.Started, "the first waiting run got the slot");
            Release(1);
            firstWaiter.Finish();
            await Wait.Bound(batch.TwoWordsFinished, "two words finished after the first give-way");

            Assert.Single(allocations);
            Assert.True(Directory.Exists(firstDirectory));

            using var secondWaiter = new Other(_slots);
            await secondWaiter.Waiting;
            PassOneTurn();
            await Wait.Bound(secondWaiter.Started, "the second waiting run got the slot");
            Release(2, 3);
            secondWaiter.Finish();
            var completed = await batch.FinishAsync();

            Assert.Single(allocations);
            Assert.Equal(allocations[0], Path.GetDirectoryName(completed.BatchEvidence!.TsvPath));
        }
        finally
        {
            lockFirst.Dispose();
        }
    }

    [Fact]
    public async Task RepeatedGiveWayAllocatesAFreshDirectoryWhenTheLastAttemptStayedStuckAfterTheFirstWasRemoved()
    {
        _perWord = TimeSpan.FromHours(1);
        Release(0);
        var allocations = new List<string>();
        using var batch = new Batch(this, "removed-first", freshArtifactDirectory: () =>
        {
            var next = Path.Combine(_root, "removed-first-fresh-" + allocations.Count);
            allocations.Add(next);
            return next;
        });
        var firstDirectory = batch.ArtifactDirectory;
        using var lockFirst = new DirectoryLock(firstDirectory);
        DirectoryLock? lockSecond = null;
        try
        {
            await batch.OneWordFinished;
            lockFirst.Hold();
            using var firstWaiter = new Other(_slots);
            await firstWaiter.Waiting;
            PassOneTurn();
            await Wait.Bound(firstWaiter.Started, "the first waiting run got the slot");
            Release(1);
            firstWaiter.Finish();
            await Wait.Bound(batch.TwoWordsFinished, "two words finished after the first give-way");

            Assert.Single(allocations);
            var secondDirectory = allocations[0];
            lockFirst.Dispose();
            if (Directory.Exists(firstDirectory)) Directory.Delete(firstDirectory, recursive: true);
            lockSecond = new DirectoryLock(secondDirectory);
            lockSecond.Hold();

            using var secondWaiter = new Other(_slots);
            await secondWaiter.Waiting;
            PassOneTurn();
            await Wait.Bound(secondWaiter.Started, "the second waiting run got the slot");
            Release(2, 3);
            secondWaiter.Finish();
            var completed = await batch.FinishAsync();

            Assert.Equal(2, allocations.Count);
            Assert.False(Directory.Exists(firstDirectory));
            Assert.Equal(allocations[1], Path.GetDirectoryName(completed.BatchEvidence!.TsvPath));
        }
        finally
        {
            lockSecond?.Dispose();
            lockFirst.Dispose();
        }
    }

    private int ParserRuns()
    {
        using var stream = new FileStream(_words, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private void Release(params int[] indices)
    {
        foreach (var index in indices) File.WriteAllText(_release + "." + index, "");
    }

    // The first look after the first words measures the grammar's load; the second is past the turn.
    private void PassOneTurn()
    {
        _turns.Advance(TimeSpan.FromSeconds(1));
        _turns.Advance(2 * PanGlossInvoker.MinimumTurn);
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
        private readonly TaskCompletionSource _oneFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _twoFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _threeFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _fourFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Batch(PanGlossGiveWayTests test, string name, CancellationToken cancel = default,
            Func<string>? freshArtifactDirectory = null, bool holdSlot = false)
        {
            _test = test;
            _resume = Path.Combine(test._root, name + "-resume");
            ArtifactDirectory = Path.Combine(test._root, name);
            _queue = new MachinePanGlossQueue(test._slots);
            Invoker = new PanGlossInvoker(test._parser, _queue) { TurnLane = test._turns };
            _request = new PanGlossRequest.Batch(test._project, FourWords, test._perWord,
                ArtifactDirectory: ArtifactDirectory)
            {
                CollectAnalyses = true,
                StreamOutputs = true,
                KeepStoppedRowsIn = _resume,
                FreshArtifactDirectory = freshArtifactDirectory,
                OnPartial = rows => Partial.AddRange(rows.Select(row => row.Word)),
                OnAdmissionWait = waiting => { if (waiting) _waiting.TrySetResult(); },
                OnProgress = progress =>
                {
                    if (progress.Completed >= 1) _oneFinished.TrySetResult();
                    if (progress.Completed >= 2) _twoFinished.TrySetResult();
                    if (progress.Completed >= 3) _threeFinished.TrySetResult();
                    if (progress.Completed >= 4) _fourFinished.TrySetResult();
                    var stopped = progress.StoppedWords.Select(word => word.Word).ToArray();
                    lock (_listings) _listings.Add(stopped);
                },
            };
            // As a Trial does, so that the slot stays held from one parser run to the next.
            if (holdSlot) _held = Invoker.BeginBatchLeaseScope();
            Running = Invoker.RunAsync(_request, name, cancel);
        }

        private readonly IAsyncDisposable? _held;

        internal MachinePanGlossQueue Queue => _queue;

        // A small run is one a Trial's second pass would queue in the small lane.
        internal (Task<PanGlossOutcome> Running, Task ThreeWordsFinished) RunAgain(string name, bool small = false)
        {
            using var admissions = small ? PanGlossSlotWait.Collect() : null;
            var three = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var running = Invoker.RunAsync(_request with
            {
                ArtifactDirectory = Path.Combine(_test._root, name),
                PerWordLimit = small ? TimeSpan.FromMinutes(1) : _request.PerWordLimit,
                OnProgress = progress => { if (progress.Completed >= 3) three.TrySetResult(); },
            }, name, CancellationToken.None);
            return (running, Wait.Bound(three.Task, "three words of the next run finished"));
        }

        internal string ArtifactDirectory { get; }
        internal PanGlossInvoker Invoker { get; }
        private readonly List<string[]> _listings = [];
        internal IReadOnlyList<string[]> StoppedListings { get { lock (_listings) return [.. _listings]; } }
        internal string[] LastStopped => StoppedListings[^1];
        internal Task<PanGlossOutcome> Running { get; }
        internal List<string> Partial { get; } = [];
        internal IEnumerable<string> Notices => _output.Notices.Select(notice => notice.Text);
        internal Task OneWordFinished => Wait.Bound(_oneFinished.Task, "one word finished");
        internal Task TwoWordsFinished => Wait.Bound(_twoFinished.Task, "two words finished");
        internal Task ThreeWordsFinished => Wait.Bound(_threeFinished.Task, "three words finished");
        internal Task FourWordsFinished => Wait.Bound(_fourFinished.Task, "four words finished");
        internal Task Waiting => Wait.Bound(_waiting.Task, "the run waits for the slot");

        internal string[] Saved()
        {
            var key = ParseResumeStore.Key(BatchInvocationEvidence.DigestFile(_test._project),
                BatchInvocationEvidence.DigestFile(_test._parser), _request);
            return [.. ParseResumeStore.Read(_resume, key).Select(row => row.Word)];
        }

        internal async Task<PanGlossOutcome.Completed> FinishAsync()
        {
            await Wait.Bound(Running, "the batch finished");
            var outcome = await Running;
            Assert.True(outcome is PanGlossOutcome.Completed, outcome.Message);
            return (PanGlossOutcome.Completed)outcome;
        }

        public void Dispose()
        {
            _held?.DisposeAsync().AsTask().GetAwaiter().GetResult();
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

    // Prevents Directory.Delete(directory, recursive: true) from succeeding until disposed.
    private sealed class DirectoryLock(string directory) : IDisposable
    {
        private string? _lockedChild;
        private FileStream? _windowsLock;

        internal void Hold()
        {
            if (HostPlatform.IsWindows)
            {
                _windowsLock = new FileStream(Path.Combine(directory, "held"),
                    FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            }
            else
            {
                _lockedChild = Path.Combine(directory, "locked");
                Directory.CreateDirectory(_lockedChild);
                File.WriteAllText(Path.Combine(_lockedChild, "held"), "x");
                File.SetUnixFileMode(_lockedChild, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
        }

        public void Dispose()
        {
            _windowsLock?.Dispose();
            _windowsLock = null;
            if (!HostPlatform.IsWindows && _lockedChild is { } locked && Directory.Exists(locked))
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _lockedChild = null;
        }
    }
}
