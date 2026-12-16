using System.Globalization;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Commands;

/// <summary>What stands between a queued job and a runner: the jobs ahead of it and the runner that serves them.</summary>
/// <remarks>
/// A runner works on several projects at once but runs one job at a time within a project, so only a job in the
/// same project holds this one back for certain. Jobs of other projects are named too, because they delay it
/// when every runner slot is taken.
/// </remarks>
/// <param name="Ahead">How many active jobs, in any Known project, are ahead of the job.</param>
/// <param name="First">The job at the front of the job's own project queue, or <see langword="null"/> when none is.</param>
/// <param name="RunnerPid">The live runner the worker root records, or <see langword="null"/> when there is none.</param>
/// <param name="AheadInProject">How many of those jobs belong to the job's own project.</param>
/// <param name="FirstElsewhere">The job at the front of another project's queue, or <see langword="null"/>.</param>
/// <param name="RunnerStarted">When the live runner started, or <see langword="null"/> when none is recorded.</param>
internal sealed record QueueBlocker(int Ahead, JobQueueEntryResponse? First, int? RunnerPid,
    int AheadInProject = 0, JobQueueEntryResponse? FirstElsewhere = null, DateTimeOffset? RunnerStarted = null)
{
    /// <summary>Reads the global queue for <paramref name="jobId"/>; <see langword="null"/> when it cannot be read.</summary>
    public static QueueBlocker? Find(string jobId, string productVersion)
    {
        try
        {
            var queue = JobCommands.ReadWholeQueue(productVersion);
            if (!queue.Succeeded) return null;
            var runner = RunnerIdentity.ReadLive(RunnerOptions.ResolveRoot());
            var started = DateTimeOffset.TryParse(runner?.StartedUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var parsed) ? parsed : (DateTimeOffset?)null;
            return For(queue.Value!.Jobs, jobId, runner?.Pid) with { RunnerStarted = started };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            Microsoft.Data.Sqlite.SqliteException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>The blocker of <paramref name="jobId"/> in a queue already listed in claim order.</summary>
    internal static QueueBlocker For(IReadOnlyList<JobQueueEntryResponse> jobs, string jobId, int? runnerPid)
    {
        var index = -1;
        for (var position = 0; position < jobs.Count && index < 0; position++)
            if (string.Equals(jobs[position].JobId, jobId, StringComparison.Ordinal)) index = position;
        if (index <= 0) return new QueueBlocker(0, null, runnerPid);
        var project = jobs[index].ProjectKey;
        var own = new List<JobQueueEntryResponse>();
        var elsewhere = new List<JobQueueEntryResponse>();
        for (var position = 0; position < index; position++)
            (string.Equals(jobs[position].ProjectKey, project, StringComparison.Ordinal) ? own : elsewhere)
                .Add(jobs[position]);
        return new QueueBlocker(index, own.FirstOrDefault(), runnerPid, own.Count, elsewhere.FirstOrDefault());
    }

    /// <summary>Sentences naming the job in front and the runner, for a wait that has stalled.</summary>
    public string Describe() => Describe(DateTimeOffset.UtcNow);

    /// <summary>As <see cref="Describe()"/>, measuring the runner's age against <paramref name="now"/>.</summary>
    internal string Describe(DateTimeOffset now)
    {
        var text = string.Empty;
        if (First is { } first)
            text += " " + AheadInProject.ToString(CultureInfo.InvariantCulture) +
                (AheadInProject == 1 ? " job is" : " jobs are") + " ahead of it in this project's queue, which runs " +
                "one job at a time; first: " + Name(first) + ".";
        if (FirstElsewhere is { } other)
        {
            var count = Ahead - AheadInProject;
            text += " " + count.ToString(CultureInfo.InvariantCulture) + (count == 1 ? " job" : " jobs") +
                " of other projects " + (count == 1 ? "is" : "are") + " also ahead; the runner works on up to " +
                RunnerOptions.ResolveMaxConcurrentJobs().ToString(CultureInfo.InvariantCulture) +
                " projects at once, so they delay this job only while every slot is taken; first: " + Name(other) + ".";
        }
        text += RunnerPid is { } pid
            ? " The runner is pid " + pid.ToString(CultureInfo.InvariantCulture) +
                (RunnerStarted is { } started
                    ? ", started " + Math.Max(0, (int)(now - started).TotalSeconds).ToString(CultureInfo.InvariantCulture) +
                        " seconds ago (a runner opening a large store can take minutes before it claims a job)"
                    : "") + "; `motif worker stop` ends it."
            : " No live runner is recorded for this worker root." +
                (RunnerStartLog.DescribeLatestLaunch(RunnerOptions.ResolveRoot()) is { } log ? " Start log of the runner last launched for this root: " + log : "");
        return text;
    }

    private static string Name(JobQueueEntryResponse job) =>
        job.JobId + " " + job.Kind + " (" + JobStatusJson.ToWire(job.Status) + ") on '" + job.ProjectPath + "'";

    /// <summary>Adds the blocker's values to a refusal's facts.</summary>
    public void AddFacts(IDictionary<string, string> facts)
    {
        facts["queueAhead"] = Ahead.ToString(CultureInfo.InvariantCulture);
        facts["queueAheadInProject"] = AheadInProject.ToString(CultureInfo.InvariantCulture);
        if (First is { } first)
        {
            facts["blockingJobId"] = first.JobId;
            facts["blockingJobKind"] = first.Kind;
            facts["blockingProjectPath"] = first.ProjectPath;
        }
        if (FirstElsewhere is { } other)
        {
            facts["otherProjectJobId"] = other.JobId;
            facts["otherProjectPath"] = other.ProjectPath;
        }
        if (RunnerStarted is { } startedAt)
            facts["runnerStartedUtc"] = startedAt.ToString("O", CultureInfo.InvariantCulture);
        if (RunnerPid is { } pid) facts["runnerPid"] = pid.ToString(CultureInfo.InvariantCulture);
    }
}
