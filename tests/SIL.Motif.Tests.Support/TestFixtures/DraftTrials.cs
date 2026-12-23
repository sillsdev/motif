using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host;
using Xunit;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>Runs the Trial of one Draft, for tests that need a measured Draft before they act on it.</summary>
internal static class DraftTrials
{
    /// <summary>Queues the Trial of <paramref name="draftId"/> over <paramref name="words"/> and waits for it.</summary>
    /// <returns>The completed job's id.</returns>
    public static async Task<string> RunAsync(string path, string draftId, IReadOnlyList<string> words,
        IJobRunnerLauncher runner)
    {
        var version = MotifProductVersion.CurrentText;
        var queued = await Task.Run(() => TrialWorkflow.Enqueue(
            new EnqueueTrialRequest(path, version, draftId, Words: words), runner.Options.Root,
            runner.Options.ParserPath, BaselineMode.BestEffort, CancellationToken.None));
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        var jobId = queued.Value!.Job.JobId;
        runner.Start(path);
        var waited = await JobWait.WaitAsync(path, jobId, null, CancellationToken.None, TimeSpan.FromMinutes(5),
            version, wakeRunner: () => runner.Start(path));
        Assert.True(waited.Succeeded, waited.Refusal?.Message);
        Assert.Equal(JobStatus.Completed, waited.Value!.Status);
        return jobId;
    }
}
