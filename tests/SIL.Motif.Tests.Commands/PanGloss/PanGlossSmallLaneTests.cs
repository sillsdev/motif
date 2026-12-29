using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

/// <summary>A normal-sized word list starts in the small lane and holds it for a bounded time.</summary>
public sealed class PanGlossSmallLaneTests : IDisposable
{
    private static readonly string[] FourWords = ["one", "two", "three", "four"];
    private readonly string _root = MachineScope.UniqueScratch("motif-small-lane-");
    private readonly string[] _slots;
    private readonly string _words;
    private readonly string _project;
    private readonly string _parser;

    public PanGlossSmallLaneTests()
    {
        Directory.CreateDirectory(_root);
        var name = "MotifSmallLaneTest-" + Guid.NewGuid().ToString("N");
        _slots = [name + "-0", name + "-1"];
        _words = Path.Combine(_root, "words.log");
        _project = Path.Combine(_root, "grammar.json");
        File.WriteAllText(_project, "{}");
        _parser = FakeParser.Copy(Path.Combine(_root, "parser"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // A read that does not share writing would fail the parser's next append on Windows.
    private static string[] LinesBesideTheWriter(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    [Fact]
    public async Task ANormalListAtAHighPerWordLimitRunsWhileTheWholeCorpusLaneIsHeld()
    {
        using var holder = new MachinePanGlossQueue(_slots);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = holder.RunAsync("corpus", (_, _) => release.Task, CancellationToken.None);
        using var queue = new MachinePanGlossQueue(_slots);
        using var invoker = new PanGlossInvoker(_parser, queue);
        var words = Enumerable.Range(0, 140).Select(index => "w" + index).ToArray();
        using var admissions = PanGlossSlotWait.CollectForWords(words.Length);

        var outcome = await Wait.Bound(invoker.RunAsync(
            new PanGlossRequest.Batch(_project, words, TimeSpan.FromSeconds(540)), "check", CancellationToken.None),
            "the small check ran beside the whole-corpus job");

        Assert.True(outcome is PanGlossOutcome.Completed, outcome.Message);
        Assert.Equal(PanGlossJobClass.Small, Assert.Single(admissions!.Entries).JobClass);
        Assert.False(held.IsCompleted);
        release.SetResult(0);
        await held;
    }

    [Fact]
    public async Task ADigestDoesNotWaitForARunningBatch()
    {
        using var holder = new MachinePanGlossQueue(_slots);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = holder.RunAsync("corpus", (_, _) => release.Task, CancellationToken.None);
        using var queue = new MachinePanGlossQueue(_slots);
        using var invoker = new PanGlossInvoker(_parser, queue);
        FakeParser.WriteGrammarDigest(_parser, new string('a', 64));

        var outcome = await Wait.Bound(
            invoker.RunAsync(new PanGlossRequest.ImportDigest(_project), "digest", CancellationToken.None),
            "the digest ran beside the whole-corpus job");

        Assert.True(outcome is PanGlossOutcome.Completed, outcome.Message);
        Assert.False(held.IsCompleted);
        release.SetResult(0);
        await held;
    }

    [Fact]
    public void OnlyReadsThatGrowWithTheCorpusAreWholeCorpusWork()
    {
        static IReadOnlyList<string> Lines(int count) => [.. Enumerable.Repeat("{}", count)];

        Assert.All(new PanGlossRequest[]
        {
            new PanGlossRequest.ImportDigest(_project),
            new PanGlossRequest.GrammarHealth(_project, "p"),
            new PanGlossRequest.GrammarHealth(_project, "p", StoredAnalysisComparison.Off),
            new PanGlossRequest.GenerateRequests(_project, Lines(PanGlossInvoker.SmallBatchWordLimit), "rows.jsonl"),
        }, request => Assert.Equal(PanGlossJobClass.Small, PanGlossInvoker.JobClassFor(request)));
        Assert.All(new PanGlossRequest[]
        {
            new PanGlossRequest.GrammarHealth(_project, "p", StoredAnalysisComparison.All),
            new PanGlossRequest.GenerateRequests(_project, Lines(PanGlossInvoker.SmallBatchWordLimit + 1), "rows.jsonl"),
        }, request => Assert.Equal(PanGlossJobClass.Batch, PanGlossInvoker.JobClassFor(request)));
    }

    [Fact]
    public async Task AGrammarCheckThatRunsOutOfMemoryInTheSmallLaneRunsAgainAsWholeCorpusWork()
    {
        FakeParser.BehaveInPhasesBesideExecutable(_parser, "grammar-health",
            new { mode = "fail", exitCode = 1, standardError = "Out of memory.\n" }, new { mode = "success" });
        using var queue = new MachinePanGlossQueue(_slots);
        using var invoker = new PanGlossInvoker(_parser, queue);
        using var output = InvocationOutput.Begin(null, NoticeMode.Collect);

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.GrammarHealth(_project, "p"), "check", CancellationToken.None);

        Assert.True(outcome is PanGlossOutcome.Completed, outcome.Message);
        Assert.Contains(output.Notices, notice => notice.Text.Contains("runs again in the whole-corpus lane"));
    }

    [Theory]
    [InlineData("output")]
    [InlineData("work-folder")]
    [InlineData("artifacts")]
    public async Task PastItsBoundOnlyUnfinishedWordsMove(string shape)
    {
        var release = Path.Combine(_root, "release");
        for (var index = 0; index < FourWords.Length; index++) File.WriteAllText(release + "." + index, "");
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            streamProgress = true, holdEachWordUntil = release, batchWordsLogPath = _words,
        });
        var whole = await RunFour(shape, "whole", _ => { });
        File.Delete(_words);
        File.Delete(release + ".2");
        File.Delete(release + ".3");

        var notices = new List<string>();
        var moved = await RunFour(shape, "moved", lane => lane.Advance(TimeSpan.FromMinutes(10)), notices);

        Assert.Equal(["one,two,three,four", "three,four"], File.ReadAllLines(_words));
        Assert.Equal(whole.Rows, moved.Rows);
        Assert.Equal(whole.Analyses, moved.Analyses);
        Assert.Equal(whole.WordsSha256, moved.WordsSha256);
        Assert.Equal([PanGlossJobClass.Small, PanGlossJobClass.Batch], moved.Lanes);
        Assert.Contains(notices, notice => notice.Contains("held the small parser lane for 10 minutes") &&
            notice.Contains("2 words finished, 2 to parse"));
    }

    [Fact]
    public async Task AStoppedBatchThatHadWrittenNoAnalysesParsesEveryWordAgain()
    {
        var release = Path.Combine(_root, "release");
        var started = Path.Combine(_root, "started");
        FakeParser.BehaveBesideExecutable(_parser, new { holdUntilPath = release, startedPath = started, batchWordsLogPath = _words });
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        using var queue = new MachinePanGlossQueue(_slots);
        using var invoker = new PanGlossInvoker(_parser, queue);
        using var admissions = PanGlossSlotWait.CollectForWords(FourWords.Length);
        var running = invoker.RunAsync(new PanGlossRequest.Batch(_project, FourWords, TimeSpan.FromSeconds(1))
        { CollectAnalyses = true }, "check", CancellationToken.None);
        await Wait.UntilAsync(() => File.Exists(started), "the parser started");

        lane.Advance(TimeSpan.FromMinutes(10));
        await Wait.UntilAsync(() => LinesBesideTheWriter(_words).Length == 2, "the words started again",
            detail: () => running.IsCompleted ? "the run ended: " + running.Result.Message : "the run goes on");
        File.WriteAllText(release, "");
        var outcome = await Wait.Bound(running, "the moved batch finished");

        var completed = Assert.IsType<PanGlossOutcome.Completed>(outcome);
        Assert.Equal(4, BatchTsvParser.Parse(completed.Output).Count);
        Assert.Equal(["one,two,three,four", "one,two,three,four"], File.ReadAllLines(_words));
    }

    [Fact]
    public async Task ABatchThatRunsOutOfMemoryInTheSmallLaneRunsAgainAsWholeCorpusWork()
    {
        FakeParser.BehaveBesideExecutable(_parser,
            new { mode = "fail", exitCode = 1, standardError = "Out of memory.", batchWordsLogPath = _words });
        using var queue = new MachinePanGlossQueue(_slots);
        using var invoker = new PanGlossInvoker(_parser, queue);
        using var admissions = PanGlossSlotWait.CollectForWords(FourWords.Length);

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Batch(_project, FourWords, TimeSpan.FromSeconds(1)), "check", CancellationToken.None);

        Assert.IsType<PanGlossOutcome.Refused>(outcome);
        Assert.Equal([PanGlossJobClass.Small, PanGlossJobClass.Batch],
            admissions!.Entries.Select(entry => entry.JobClass));
    }

    [Fact]
    public async Task AProbeThatRunsOutOfMemoryBeforeTheBatchStartsIsNotRunAgain()
    {
        FakeParser.BehaveInPhasesBesideExecutable(_parser, "describe",
            new { mode = "fail", exitCode = 1, standardError = "Out of memory.\n" }, new { mode = "success" });
        using var queue = new MachinePanGlossQueue(_slots);
        using var invoker = new PanGlossInvoker(_parser, queue);
        using var admissions = PanGlossSlotWait.CollectForWords(FourWords.Length);

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Batch(_project, FourWords, TimeSpan.FromSeconds(1)), "check", CancellationToken.None);

        var refused = Assert.IsType<PanGlossOutcome.Refused>(outcome);
        Assert.Equal(JobFailureCategory.OutOfMemory, refused.FailureCategory);
        Assert.Equal(PanGlossJobClass.Small, Assert.Single(admissions!.Entries).JobClass);
    }

    [Theory]
    [InlineData("parser", "output")]
    [InlineData("project", "output")]
    [InlineData("parser", "artifacts")]
    [InlineData("project", "artifacts")]
    public async Task AChangeWhileTheRestWaitsParsesEveryWordAgain(string changed, string shape)
    {
        using var moved = new WaitingRest(_slots);
        await StopAfterTwoWords(moved, shape);
        File.AppendAllText(changed == "parser" ? _parser : _project, " ");

        var completed = await moved.FinishAsync();

        Assert.Equal(["one,two,three,four", "one,two,three,four"], File.ReadAllLines(_words));
        Assert.Equal(4, Rows(completed, shape).Length);
        Assert.Contains(moved.Notices, notice => notice.Contains("all 4 words are parsed again"));
    }

    [Fact]
    public async Task AChangeWhileTheRestIsParsedParsesEveryWordAgain()
    {
        var started = Path.Combine(_root, "rest-started");
        var release = Path.Combine(_root, "rest-release");
        using var moved = new WaitingRest(_slots);
        await StopAfterTwoWords(moved, "output",
            new { holdUntilPath = release, startedPath = started, batchWordsLogPath = _words });
        var finishing = moved.FinishAsync();
        await Wait.UntilAsync(() => File.Exists(started), "the rest started");
        File.AppendAllText(_project, " ");
        File.WriteAllText(release, "");

        var completed = await finishing;

        Assert.Equal(["one,two,three,four", "three,four", "one,two,three,four"], File.ReadAllLines(_words));
        Assert.Equal(4, Rows(completed, "output").Length);
        Assert.Contains(moved.Notices, notice => notice.Contains("all 4 words are parsed again"));
    }

    [Fact]
    public async Task AMovedBatchReportsItsPartialRowsAndKeepsTheFinishedWordsForAResume()
    {
        var resume = Path.Combine(_root, "resume");
        var partial = new List<string>();
        using var moved = new WaitingRest(_slots);
        await StopAfterTwoWords(moved, "artifacts", resume: resume,
            onPartial: rows => partial.AddRange(rows.Select(row => row.Word)));

        var completed = await moved.FinishAsync();

        Assert.Equal(["one,two,three,four", "three,four"], File.ReadAllLines(_words));
        Assert.Equal(4, Rows(completed, "artifacts").Length);
        Assert.Equal(["one", "two"], partial);
        var key = ParseResumeStore.Key(BatchInvocationEvidence.DigestFile(_project),
            BatchInvocationEvidence.DigestFile(_parser), moved.Request);
        Assert.Equal(FourWords.Order(), ParseResumeStore.Read(resume, key).Select(row => row.Word).Order());
    }

    [Fact]
    public async Task ABatchJoinsTheWordsItFinishedBeforeItRanOutOfMemory()
    {
        FakeParser.BehaveInPhasesBesideExecutable(_parser, "batch",
            new
            {
                streamProgress = true, failAfterWords = 2, exitCode = 1,
                standardError = "Out of memory.", batchWordsLogPath = _words,
            },
            new { streamProgress = true, batchWordsLogPath = _words });
        using var queue = new MachinePanGlossQueue(_slots);
        using var invoker = new PanGlossInvoker(_parser, queue);
        using var admissions = PanGlossSlotWait.CollectForWords(FourWords.Length);
        var folder = Path.Combine(_root, "memory");
        Directory.CreateDirectory(folder);

        var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(_project, FourWords, TimeSpan.FromSeconds(1))
        { CollectAnalyses = true, WorkDirectory = folder }, "check", CancellationToken.None);

        Assert.True(outcome is PanGlossOutcome.Completed, outcome.Message);
        Assert.Equal(["one,two,three,four", "three,four"], File.ReadAllLines(_words));
        Assert.Equal(4, BatchTsvParser.ReadFile(Path.Combine(folder, "out.tsv")).Count());
        Assert.Equal([PanGlossJobClass.Small, PanGlossJobClass.Batch],
            admissions!.Entries.Select(entry => entry.JobClass));
    }

    [Fact]
    public async Task ACancelArrivingWithTheTimeBoundMovesNothing()
    {
        var release = Path.Combine(_root, "release");
        var started = Path.Combine(_root, "started");
        FakeParser.BehaveBesideExecutable(_parser, new { holdUntilPath = release, startedPath = started, batchWordsLogPath = _words });
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        using var output = InvocationOutput.Begin(null, NoticeMode.Collect);
        using var queue = new MachinePanGlossQueue(_slots);
        using var invoker = new PanGlossInvoker(_parser, queue);
        using var admissions = PanGlossSlotWait.CollectForWords(FourWords.Length);
        using var cancel = new CancellationTokenSource();
        var running = invoker.RunAsync(new PanGlossRequest.Batch(_project, FourWords, TimeSpan.FromSeconds(1)),
            "check", cancel.Token);
        await Wait.UntilAsync(() => File.Exists(started), "the parser started");

        // A millisecond short of the bound, so the cancel and the bound arrive together.
        lane.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromMilliseconds(1));
        cancel.Cancel();
        lane.Advance(TimeSpan.FromMilliseconds(1));

        Assert.IsType<PanGlossOutcome.Cancelled>(await Wait.Bound(running, "the batch was cancelled"));
        Assert.Single(File.ReadAllLines(_words));
        Assert.Equal(PanGlossJobClass.Small, Assert.Single(admissions!.Entries).JobClass);
        Assert.Empty(output.Notices);
    }

    [Theory]
    [InlineData(500, 100)]
    [InlineData(100, 900)]
    public async Task AMovedBatchMergesStoppedAndSlowestWordsFromBothParts(double firstElapsedMs, double secondElapsedMs)
    {
        var release = Path.Combine(_root, "release");
        File.WriteAllText(release + ".0", "");
        File.WriteAllText(release + ".1", "");
        var words = new object[]
        {
            new { word = "one", outcome = "timed-out", elapsedMs = firstElapsedMs },
            new { word = "two", outcome = "complete", elapsedMs = 20.0 },
            new { word = "three", outcome = "memory-capped", elapsedMs = secondElapsedMs },
            new { word = "four", outcome = "complete", elapsedMs = 10.0 },
        };
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            streamProgress = true, holdEachWordUntil = release, batchWordsLogPath = _words, words,
        });
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        using var queue = new MachinePanGlossQueue(_slots);
        using var invoker = new PanGlossInvoker(_parser, queue);
        using var admissions = PanGlossSlotWait.CollectForWords(FourWords.Length);
        var twoFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progressEvents = new List<TrialWordProgress>();
        var request = new PanGlossRequest.Batch(_project, FourWords, TimeSpan.FromSeconds(1))
        {
            CollectAnalyses = true,
            OnProgress = progress =>
            {
                lock (progressEvents) progressEvents.Add(progress);
                if (progress.Completed >= 2) twoFinished.TrySetResult();
            },
        };

        var running = invoker.RunAsync(request, "check", CancellationToken.None);
        await Wait.Bound(twoFinished.Task, "two words finished");
        lane.Advance(TimeSpan.FromMinutes(10));
        var completed = Assert.IsType<PanGlossOutcome.Completed>(await Wait.Bound(running, "the moved batch finished"));

        Assert.Equal(["one,two,three,four", "three,four"], File.ReadAllLines(_words));
        Assert.Equal(4, Rows(completed, "output").Length);
        TrialWordProgress last;
        lock (progressEvents) last = progressEvents[^1];
        Assert.Equal(4, last.Completed);
        Assert.Equal(4, last.Total);
        Assert.Equal(["one:TIMEOUT", "three:MEMCAP"],
            last.StoppedWords.Select(item => item.Word + ":" + item.Reason));
        Assert.Equal(firstElapsedMs > secondElapsedMs ? "one" : "three", last.SlowestWord?.Word);
    }

    [Fact]
    public async Task AMovedBatchDropsPartOneStoppedAndSlowestWhenInputsChange()
    {
        var release = Path.Combine(_root, "release");
        File.WriteAllText(release + ".0", "");
        File.WriteAllText(release + ".1", "");
        var initialWords = new object[]
        {
            new { word = "one", outcome = "timed-out", elapsedMs = 900.0 },
            new { word = "two", outcome = "complete", elapsedMs = 20.0 },
        };
        var replacementWords = new object[]
        {
            new { word = "one", outcome = "complete", elapsedMs = 10.0 },
            new { word = "four", outcome = "timed-out", elapsedMs = 200.0 },
        };
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            streamProgress = true, holdEachWordUntil = release, batchWordsLogPath = _words, words = initialWords,
        });
        using var moved = new WaitingRest(_slots);
        var invoker = moved.Own(new PanGlossInvoker(_parser, moved.Queue));
        var twoFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progressEvents = new List<TrialWordProgress>();
        var request = new PanGlossRequest.Batch(_project, FourWords, TimeSpan.FromSeconds(1))
        {
            CollectAnalyses = true,
            OnAdmissionWait = isWaiting => { if (isWaiting) waiting.TrySetResult(); },
            OnProgress = progress =>
            {
                lock (progressEvents) progressEvents.Add(progress);
                if (progress.Completed >= 2) twoFinished.TrySetResult();
            },
        };
        moved.Running = invoker.RunAsync(request, "check", CancellationToken.None);
        await Wait.Bound(twoFinished.Task, "two words finished");
        moved.Lane.Advance(TimeSpan.FromMinutes(10));
        await Wait.Bound(waiting.Task, "the rest waits for the whole-corpus lane");
        File.WriteAllText(release + ".2", "");
        File.WriteAllText(release + ".3", "");
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            streamProgress = true, holdEachWordUntil = release, batchWordsLogPath = _words, words = replacementWords,
        });
        File.AppendAllText(_project, " ");

        var completed = await moved.FinishAsync();

        Assert.Equal(["one,two,three,four", "one,two,three,four"], File.ReadAllLines(_words));
        Assert.Equal(4, Rows(completed, "output").Length);
        TrialWordProgress last;
        lock (progressEvents) last = progressEvents[^1];
        Assert.Equal(4, last.Completed);
        Assert.Equal(4, last.Total);
        Assert.Equal(["four:TIMEOUT"], last.StoppedWords.Select(item => item.Word + ":" + item.Reason));
        Assert.Equal("four", last.SlowestWord?.Word);
    }

    [Fact]
    public async Task AMovedBatchUsesAFreshArtifactDirectoryWhenTheFirstCannotBeDeleted()
    {
        var release = Path.Combine(_root, "release");
        File.WriteAllText(release + ".0", "");
        File.WriteAllText(release + ".1", "");
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            streamProgress = true, holdEachWordUntil = release, batchWordsLogPath = _words,
        });
        var firstDirectory = Path.Combine(_root, "moved-stuck");
        string? lockedChild = null;
        FileStream? windowsLock = null;
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        using var queue = new MachinePanGlossQueue(_slots);
        using var invoker = new PanGlossInvoker(_parser, queue);
        using var admissions = PanGlossSlotWait.CollectForWords(FourWords.Length);
        var twoFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new PanGlossRequest.Batch(_project, FourWords, TimeSpan.FromSeconds(1),
            ArtifactDirectory: firstDirectory)
        {
            CollectAnalyses = true,
            StreamOutputs = true,
            OnProgress = progress =>
            {
                if (progress.Completed >= 2) twoFinished.TrySetResult();
            },
        };
        try
        {
            var running = invoker.RunAsync(request, "check", CancellationToken.None);
            await Wait.Bound(twoFinished.Task, "two words finished");
            if (HostPlatform.IsWindows)
            {
                windowsLock = new FileStream(Path.Combine(firstDirectory, "held"),
                    FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            }
            else
            {
                lockedChild = Path.Combine(firstDirectory, "locked");
                Directory.CreateDirectory(lockedChild);
                File.WriteAllText(Path.Combine(lockedChild, "held"), "x");
                File.SetUnixFileMode(lockedChild, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            lane.Advance(TimeSpan.FromMinutes(10));
            var completed = Assert.IsType<PanGlossOutcome.Completed>(await Wait.Bound(running, "the moved batch finished"));

            Assert.Equal(["one,two,three,four", "three,four"], File.ReadAllLines(_words));
            Assert.Equal(4, Rows(completed, "artifacts").Length);
            Assert.True(Directory.Exists(firstDirectory));
            Assert.NotEqual(MachineScope.FullPath(firstDirectory),
                MachineScope.FullPath(Path.GetDirectoryName(completed.BatchEvidence!.TsvPath!)!));
        }
        finally
        {
            windowsLock?.Dispose();
            if (!HostPlatform.IsWindows && lockedChild is not null && Directory.Exists(lockedChild))
                File.SetUnixFileMode(lockedChild, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task AMovedBatchDoesNotSpendItsWaitLimitParsingInTheSmallLane()
    {
        var release = Path.Combine(_root, "release");
        File.WriteAllText(release + ".0", "");
        File.WriteAllText(release + ".1", "");
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            streamProgress = true, holdEachWordUntil = release, batchWordsLogPath = _words,
        });
        using var moved = new WaitingRest(_slots);
        var invoker = moved.Own(new PanGlossInvoker(_parser, moved.Queue));
        var twoFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new PanGlossRequest.Batch(_project, FourWords, TimeSpan.FromSeconds(1))
        {
            CollectAnalyses = true,
            OnAdmissionWait = isWaiting => { if (isWaiting) waiting.TrySetResult(); },
            OnProgress = progress => { if (progress.Completed >= 2) twoFinished.TrySetResult(); },
        };
        using (PanGlossSlotWait.Begin("trial before-assess", _project, TimeSpan.FromSeconds(30)))
            moved.Running = invoker.RunAsync(request, "check", CancellationToken.None);
        await Wait.Bound(twoFinished.Task, "two words finished");
        // Ten minutes in the small lane far exceeds the 30-second slot wait limit.
        moved.Lane.Advance(TimeSpan.FromMinutes(10));
        await Wait.Bound(waiting.Task, "the rest waits for the whole-corpus lane");
        moved.Lane.Advance(TimeSpan.FromSeconds(5));
        File.WriteAllText(release + ".2", "");
        File.WriteAllText(release + ".3", "");

        var completed = await moved.FinishAsync();

        Assert.Equal(["one,two,three,four", "three,four"], File.ReadAllLines(_words));
        Assert.Equal(4, Rows(completed, "output").Length);
    }

    // Stops a four-word batch in the small lane after two words, with the whole-corpus lane held so the rest waits.
    private async Task StopAfterTwoWords(WaitingRest rest, string shape, object? restBehaviour = null, string? resume = null,
        Action<IReadOnlyList<SIL.Motif.Contract.Responses.ParseWordEvidence>>? onPartial = null)
    {
        var release = Path.Combine(_root, "release");
        File.WriteAllText(release + ".0", "");
        File.WriteAllText(release + ".1", "");
        object Streaming() => new
        {
            streamProgress = true, holdEachWordUntil = release,
            batchWordsLogPath = _words,
        };
        FakeParser.BehaveBesideExecutable(_parser, Streaming());
        var invoker = rest.Own(new PanGlossInvoker(_parser, rest.Queue));
        var twoFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rest.Request = new PanGlossRequest.Batch(_project, FourWords, TimeSpan.FromSeconds(1),
            ArtifactDirectory: shape == "artifacts" ? Path.Combine(_root, "moved") : null)
        {
            CollectAnalyses = true,
            StreamOutputs = shape == "artifacts",
            KeepStoppedRowsIn = resume,
            OnPartial = onPartial,
            OnAdmissionWait = isWaiting => { if (isWaiting) waiting.TrySetResult(); },
            OnProgress = progress => { if (progress.Completed >= 2) twoFinished.TrySetResult(); },
        };
        rest.Running = invoker.RunAsync(rest.Request, "check", CancellationToken.None);
        await Wait.Bound(twoFinished.Task, "two words finished");
        rest.Lane.Advance(TimeSpan.FromMinutes(10));
        await Wait.Bound(waiting.Task, "the rest waits for the whole-corpus lane");
        // The first run is over, so every word of the next one is released.
        File.WriteAllText(release + ".2", "");
        File.WriteAllText(release + ".3", "");
        FakeParser.BehaveBesideExecutable(_parser, restBehaviour ?? Streaming());
    }

    private static string[] Rows(PanGlossOutcome.Completed completed, string shape) =>
        [.. (shape == "artifacts" ? File.ReadAllText(completed.BatchEvidence!.TsvPath!) : completed.Output)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(row => row.Split('\t').Length >= 5)];

    // What a stopped batch's rest waits behind, and what the test reads once it has run.
    private sealed class WaitingRest : IDisposable
    {
        private readonly SteppedLane _lane = new(DateTimeOffset.UnixEpoch);
        private readonly IDisposable _installed;
        private readonly IInvocationOutputScope _output = InvocationOutput.Begin(null, NoticeMode.Collect);
        private readonly IDisposable? _admissions = PanGlossSlotWait.CollectForWords(FourWords.Length);
        private readonly MachinePanGlossQueue _holderQueue;
        private readonly TaskCompletionSource<int> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _holder;
        private PanGlossInvoker? _invoker;

        internal WaitingRest(string[] slots)
        {
            _installed = TimingLanes.Use(_lane);
            _holderQueue = new MachinePanGlossQueue(slots);
            _holder = _holderQueue.RunAsync("corpus", (_, _) => _release.Task, CancellationToken.None);
            Queue = new MachinePanGlossQueue(slots);
        }

        internal MachinePanGlossQueue Queue { get; }
        internal SteppedLane Lane => _lane;
        internal PanGlossRequest.Batch Request { get; set; } = null!;
        internal Task<PanGlossOutcome> Running { get; set; } = null!;
        internal IEnumerable<string> Notices => _output.Notices.Select(notice => notice.Text);

        internal PanGlossInvoker Own(PanGlossInvoker invoker) => _invoker = invoker;

        internal async Task<PanGlossOutcome.Completed> FinishAsync()
        {
            _release.TrySetResult(0);
            // A queued job looks for a free slot on the test's clock.
            await Wait.UntilAsync(() => Running.IsCompleted, "the moved batch finished",
                between: () => _lane.Advance(TimeSpan.FromMilliseconds(100)));
            var outcome = await Running;
            await Wait.Bound(_holder, "the whole-corpus lane was released");
            Assert.True(outcome is PanGlossOutcome.Completed, outcome.Message);
            return (PanGlossOutcome.Completed)outcome;
        }

        public void Dispose()
        {
            _release.TrySetResult(0);
            _invoker?.Dispose();
            Queue.Dispose();
            _holderQueue.Dispose();
            _admissions?.Dispose();
            _output.Dispose();
            _installed.Dispose();
            _lane.Dispose();
        }
    }

    private sealed record FourWordRun(string[] Rows, string[] Analyses, string? WordsSha256,
        PanGlossJobClass[] Lanes);

    private async Task<FourWordRun> RunFour(string shape, string name, Action<SteppedLane> afterTwoWords,
        List<string>? notices = null)
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        using var output = InvocationOutput.Begin(null, NoticeMode.Collect);
        using var queue = new MachinePanGlossQueue(_slots);
        using var invoker = new PanGlossInvoker(_parser, queue);
        using var admissions = PanGlossSlotWait.CollectForWords(FourWords.Length);
        var folder = Path.Combine(_root, shape + "-" + name);
        var twoFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new PanGlossRequest.Batch(_project, FourWords, TimeSpan.FromSeconds(1),
            ArtifactDirectory: shape == "artifacts" ? folder : null)
        {
            CollectAnalyses = true,
            StreamOutputs = shape == "artifacts",
            WorkDirectory = shape == "work-folder" ? folder : null,
            OnProgress = progress =>
            {
                if (progress.Completed >= 2) twoFinished.TrySetResult();
            },
        };
        var running = invoker.RunAsync(request, "check", CancellationToken.None);
        await Wait.Bound(twoFinished.Task, "two words finished");
        afterTwoWords(lane);
        // The fake holds the third word only in the interrupted run, and the rest of the words start at its index 0.
        var completed = Assert.IsType<PanGlossOutcome.Completed>(await Wait.Bound(running, "the batch finished"));
        notices?.AddRange(output.Notices.Select(notice => notice.Text));

        var evidence = completed.BatchEvidence;
        var tsv = shape switch
        {
            "work-folder" => File.ReadAllText(Path.Combine(folder, "out.tsv")),
            "artifacts" => File.ReadAllText(evidence!.TsvPath!),
            _ => completed.Output,
        };
        var analyses = shape switch
        {
            "work-folder" => File.ReadAllText(Path.Combine(folder, "analyses.jsonl")),
            "artifacts" => File.ReadAllText(evidence!.AnalysesPath!),
            _ => completed.MorphologyOutput!,
        };
        if (shape == "artifacts")
        {
            Assert.Equal(BatchInvocationEvidence.DigestFile(evidence!.TsvPath!), evidence.TsvSha256);
            Assert.Equal(BatchInvocationEvidence.DigestFile(evidence.AnalysesPath!), evidence.AnalysesSha256);
        }
        return new FourWordRun(
            [.. tsv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(row => row.Split('\t').Length >= 5)],
            analyses.Split('\n', StringSplitOptions.RemoveEmptyEntries), evidence?.WordsSha256,
            [.. admissions!.Entries.Select(entry => entry.JobClass)]);
    }
}
