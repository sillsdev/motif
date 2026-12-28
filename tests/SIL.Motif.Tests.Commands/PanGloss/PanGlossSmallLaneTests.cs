using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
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

    [Theory]
    [InlineData("output")]
    [InlineData("work-folder")]
    [InlineData("artifacts")]
    public async Task PastItsBoundOnlyUnfinishedWordsMoveOnceAnalysesArriveWithRowsAsInPanGloss1823(string shape)
    {
        var release = Path.Combine(_root, "release");
        for (var index = 0; index < FourWords.Length; index++) File.WriteAllText(release + "." + index, "");
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            streamProgress = true, holdEachWordUntil = release, batchWordsLogPath = _words,
            analysesWithRowsAsInPanGloss1823 = true,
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

    // PanGloss with several threads writes analyses only when the whole batch is done.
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
        await Wait.UntilAsync(() => File.ReadAllLines(_words).Length == 2, "the words started again");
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
