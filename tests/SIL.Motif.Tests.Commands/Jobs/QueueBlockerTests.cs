using SIL.Motif.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class QueueBlockerTests
{
    private static JobQueueEntryResponse Entry(string id, string kind, string project, JobStatus status = JobStatus.Queued) =>
        new(id, "key-" + project, "/projects/" + project + ".fwdata", kind, status, 1, "2026-11-20T10:00:00Z", 1.0);

    [Fact]
    public void AJobBehindAnotherProjectsJobsNamesItsOwnerAndSaysItOnlyWaitsForASlot()
    {
        var queue = new[]
        {
            Entry("job-live", "source-index", "live", JobStatus.Running),
            Entry("job-other", "parsimony", "live"),
            Entry("job-scratch", "dry-run", "scratch"),
        };

        var blocker = QueueBlocker.For(queue, "job-scratch", 4242);
        var text = blocker.Describe();

        Assert.Equal(2, blocker.Ahead);
        Assert.Equal(0, blocker.AheadInProject);
        Assert.Null(blocker.First);
        Assert.DoesNotContain("in this project's queue", text, StringComparison.Ordinal);
        Assert.Contains("2 jobs of other projects are also ahead", text, StringComparison.Ordinal);
        Assert.Contains("only while every slot is taken", text, StringComparison.Ordinal);
        Assert.Contains("first: job-live source-index (running) on '/projects/live.fwdata'", text, StringComparison.Ordinal);
        Assert.Contains("The runner is pid 4242", text, StringComparison.Ordinal);
        var facts = new Dictionary<string, string>();
        blocker.AddFacts(facts);
        Assert.Equal("job-live", facts["otherProjectJobId"]);
        Assert.Equal("/projects/live.fwdata", facts["otherProjectPath"]);
        Assert.Equal("2", facts["queueAhead"]);
        Assert.Equal("0", facts["queueAheadInProject"]);
        Assert.Equal("4242", facts["runnerPid"]);
        Assert.False(facts.ContainsKey("blockingJobId"));
    }

    [Fact]
    public void AJobBehindItsOwnProjectsJobNamesThatJobAndItsProject()
    {
        var queue = new[]
        {
            Entry("job-trial", "trial", "scratch", JobStatus.Running),
            Entry("job-live", "source-index", "live", JobStatus.Running),
            Entry("job-dry", "dry-run", "scratch"),
        };

        var blocker = QueueBlocker.For(queue, "job-dry", 7);
        var text = blocker.Describe();

        Assert.Equal(1, blocker.AheadInProject);
        Assert.Contains("1 job is ahead of it in this project's queue", text, StringComparison.Ordinal);
        Assert.Contains("first: job-trial trial (running) on '/projects/scratch.fwdata'", text, StringComparison.Ordinal);
        var facts = new Dictionary<string, string>();
        blocker.AddFacts(facts);
        Assert.Equal("job-trial", facts["blockingJobId"]);
        Assert.Equal("/projects/scratch.fwdata", facts["blockingProjectPath"]);
    }

    [Fact]
    public void AJobAtTheFrontNamesNoBlockerAndSaysWhenNoRunnerIsRecorded()
    {
        var blocker = QueueBlocker.For([Entry("job-a", "dry-run", "a")], "job-a", null);

        var text = blocker.Describe();

        Assert.Null(blocker.First);
        Assert.DoesNotContain("ahead of it", text, StringComparison.Ordinal);
        Assert.Contains("No live runner is recorded", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AStalledJobWithNoLiveRunnerNamesTheLastRunnerStartLogAndItsLastLines()
    {
        using var root = TestTempDirectory.Create("queue-blocker-");
        using var ambient = AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.WorkerRoot] = root.FullName });
        RunnerStartLog.Open(root.FullName)!.Append("error: the runner died at start-up");

        var text = QueueBlocker.For([Entry("job-1", "source-index", "live")], "job-1", null).Describe();

        Assert.Contains("Last runner start log", text, StringComparison.Ordinal);
        Assert.Contains("error: the runner died at start-up", text, StringComparison.Ordinal);
    }
}
