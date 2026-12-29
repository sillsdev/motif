using System.Globalization;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Jobs;

/// <summary>
/// The claim a command takes on the job it creates and then runs itself, so no runner ever finds it queued.
/// </summary>
/// <remarks>
/// The lease is far longer than any job, so a runner never takes the row back; what says the command is still
/// alive is the job's execution lock, which the operating system drops when the process ends.
/// </remarks>
internal sealed class InCommandClaim : IDisposable
{
    private const string OwnerPrefix = "command/";

    public static readonly TimeSpan Lease = TimeSpan.FromDays(3650);

    public InCommandClaim(string jobId)
    {
        JobId = jobId;
    }

    public string JobId { get; }

    public string OwnerId { get; } = OwnerPrefix + Environment.ProcessId.ToString(CultureInfo.InvariantCulture);

    public string Token { get; } = Guid.NewGuid().ToString("N");

    /// <summary>The claimed row, once it has been created.</summary>
    public JobRecord? Claimed { get; set; }

    /// <summary>The parse admission the job was queued under, held until its handler takes it over.</summary>
    public ProjectParseLease? ParseLease { get; set; }

    /// <summary>Hands the parse admission to the handler, which then releases it.</summary>
    public ProjectParseLease? TakeParseLease()
    {
        var lease = ParseLease;
        ParseLease = null;
        return lease;
    }

    public void Dispose() => TakeParseLease()?.Dispose();

    /// <summary>Whether a command claimed this job and stopped without finishing it. Reads only.</summary>
    public static bool IsAbandoned(MotifDatabase database, JobRecord job) =>
        job.OwnerId?.StartsWith(OwnerPrefix, StringComparison.Ordinal) == true &&
        !JobStateMachine.IsTerminal(job.Status) && IsExecutionFree(database.FullPath, job.JobId);

    /// <summary>Records every abandoned job of this store as interrupted.</summary>
    public static void RecordAbandoned(MotifDatabase database)
    {
        var jobs = new JobRepository(database);
        foreach (var jobId in jobs.ListUnfinishedOwnedBy(OwnerPrefix))
        {
            if (!IsExecutionFree(database.FullPath, jobId)) continue;
            // Read again: the command may have finished between the list and the lock.
            if (jobs.Get(jobId) is not { } job || JobStateMachine.IsTerminal(job.Status)) continue;
            try
            {
                // Cancellation, not infrastructure: a runner retries infrastructure interruptions by itself.
                jobs.Transition(jobId, JobStatus.Interrupted, job.Version, JobFailureCategory.Cancellation,
                    "{\"detail\":\"The command that ran this job stopped before it finished.\"}");
            }
            catch (InvalidOperationException) when (jobs.Get(jobId) is { } now && JobStateMachine.IsTerminal(now.Status))
            {
                // Another command recorded it first.
            }
        }
    }

    private static bool IsExecutionFree(string databasePath, string jobId)
    {
        using var probe = JobClaims.ExecutionLock(databasePath, jobId);
        return probe.TryAcquire();
    }
}
