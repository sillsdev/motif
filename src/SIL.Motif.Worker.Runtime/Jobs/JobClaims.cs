using SIL.Motif.Host;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Worker.Jobs;

/// <summary>
/// One runner's hold on a project's queue: take a job, keep it, and let it go.
/// </summary>
/// <remarks>
/// <para>
/// The three belong together because one token authorises all of them. A claim mints it, a renewal proves
/// with it that the row is still this runner's, and finishing has to prove the same thing again — because
/// between the two the row may have been reclaimed, and the reclaim minted a different token. A caller
/// holding the three separately has to know that, and getting it wrong either reports an outcome for
/// somebody else's work or leaves a row running under a lease nobody will renew, which is unclaimable
/// until it expires and which a user experiences as the product losing their work.
/// </para>
/// <para>
/// Claiming is safe against other processes without any lock of ours. SQLite admits a single writer at a
/// time, and that global write lock is the serialisation, so the claim is one conditional statement: the
/// subquery picks a candidate and the outer predicate makes the write a no-op if anybody took it in
/// between. Affecting zero rows is an ordinary outcome, not an error.
/// </para>
/// </remarks>
public sealed class JobClaims : IJobClaimProtocol
{
    private const string QueuedAndDue = "(Status = 'queued' AND (NotBeforeUtc IS NULL OR NotBeforeUtc <= $now))";
    private const string RunningAndExpired = "(Status = 'running' AND (LeaseUntilUtc IS NULL OR LeaseUntilUtc <= $now))";

    // Pinned: only a Worker with that parser key. Unpinned (parserless kinds): any.
    private const string ParserMatches =
        "(CASE WHEN json_valid(" + Input + ") THEN json_extract(" + Input + ", '" + JobParserPin.KeyPath + "') END IS NULL " +
        "OR json_extract(" + Input + ", '" + JobParserPin.KeyPath + "') = $parser)";

    private const string Input = JobRepository.InputOfJobsRow;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JobRecord, System.Diagnostics.Stopwatch> ClaimTimers = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JobRecord, Func<TimeSpan>> ClaimElapsedSources = new();

    internal static System.Diagnostics.Stopwatch TimerFor(JobRecord job) =>
        ClaimTimers.TryGetValue(job, out var timer) ? timer
            : throw new InvalidOperationException("The job record has no tracked claim time.");

    internal static TimeSpan ElapsedFor(JobRecord job) =>
        ClaimElapsedSources.TryGetValue(job, out var elapsed) ? elapsed() : TimerFor(job).Elapsed;

    private readonly MotifDatabase _database;
    private readonly JobRepository _jobs;
    private readonly TimeProvider? _clock;
    private readonly string? _parserKey;

    /// <summary>Creates a claim protocol over one project's paired database.</summary>
    /// <param name="parserKey">
    /// The <see cref="SIL.Motif.Host.PanGloss.ParserIdentity.Key"/> of this runner's parser, or null when it has
    /// none; a job pinned to any other parser is left queued for the runner that has it.
    /// </param>
    public JobClaims(MotifDatabase database, TimeProvider? clock = null, string? parserKey = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _jobs = new JobRepository(database, clock);
        _clock = clock;
        _parserKey = parserKey;
    }

    /// <summary>
    /// Trials and every other kind come first, then the candidate Parsimony job, and the Baseline's summary last: it
    /// is queued as soon as Capture completes, so it must never start ahead of queued work someone waits for.
    /// </summary>
    internal const string ClaimOrder =
        "(CASE Kind WHEN 'parsimony-candidate' THEN 1 " +
        "WHEN '" + SIL.Motif.Worker.Parsimony.BaselineSummaryJob.JobKind + "' THEN 2 ELSE 0 END), QueueOrder, JobId";

    /// <summary>Reads the identity and position of one project's next claimable row, without claiming it.</summary>
    /// <remarks>
    /// This is what lets a sweep across many projects' databases pick the globally first job before it
    /// commits to any one of them: peek every project's head, then <see cref="Claim"/> only the winner.
    /// </remarks>
    public JobQueueHead? PeekHead(string projectKey, string nowUtc)
    {
        if (string.IsNullOrWhiteSpace(projectKey))
            throw new ArgumentException("A project key is required.", nameof(projectKey));
        if (string.IsNullOrWhiteSpace(nowUtc))
            throw new ArgumentException("A timestamp is required.", nameof(nowUtc));
        var now = Normalize(nowUtc);

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT JobId, QueueOrder FROM Jobs WHERE ProjectKey = $project AND " +
            "ArchivedUtc IS NULL AND (" + QueuedAndDue + " OR " + RunningAndExpired + ") AND " + ParserMatches + " " +
            "ORDER BY " + ClaimOrder + " LIMIT 1;";
        command.Parameters.AddWithValue("$parser", (object?)_parserKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$project", projectKey);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new JobQueueHead(reader.GetString(0), reader.GetDouble(1)) : null;
    }

    /// <summary>Takes the oldest due job for one project, or returns null when another claimant won.</summary>
    /// <remarks>
    /// A running job whose lease has run out is claimable too, which is how work left by a runner that
    /// stopped breathing is taken back. That path increments the attempt, so a job that wedges repeatedly
    /// exhausts its attempts instead of cycling forever.
    /// </remarks>
    public JobRecord? Claim(string projectKey, string ownerId, string nowUtc, TimeSpan lease)
    {
        if (string.IsNullOrWhiteSpace(projectKey))
            throw new ArgumentException("A project key is required.", nameof(projectKey));
        if (string.IsNullOrWhiteSpace(ownerId))
            throw new ArgumentException("An owner identity is required.", nameof(ownerId));
        if (string.IsNullOrWhiteSpace(nowUtc))
            throw new ArgumentException("A timestamp is required.", nameof(nowUtc));
        if (lease <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lease), "A lease must be positive.");
        var now = Normalize(nowUtc);

        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var token = Guid.NewGuid().ToString("N");
        using (var claim = connection.CreateCommand())
        {
            claim.Transaction = transaction;
            claim.CommandText =
                "UPDATE Jobs SET Status = 'running', OwnerId = $owner, ClaimToken = $token, " +
                "LeaseUntilUtc = $until, HeartbeatUtc = $now, NotBeforeUtc = NULL, " +
                "UpdatedUtc = MAX(CreatedUtc, UpdatedUtc, $now), Version = Version + 1, " +
                "Attempt = Attempt + CASE WHEN Status = 'running' THEN 1 ELSE 0 END, " +
                "ProgressJson = CASE WHEN Status = 'running' THEN " +
                "CASE WHEN ProgressJson IS NOT NULL AND json_valid(ProgressJson) " +
                "AND (json_type(ProgressJson, '$.TerminalCleanupDeadline') IS NOT NULL " +
                "OR json_type(ProgressJson, '$.TerminalCleanupUnconfirmed') IS NOT NULL) " +
                "THEN json_set(ProgressJson, '$.StatusProgress', json('null')) ELSE NULL END " +
                "ELSE ProgressJson END " +
                "WHERE JobId = (SELECT JobId FROM Jobs WHERE ProjectKey = $project AND ArchivedUtc IS NULL " +
                "AND (" + QueuedAndDue + " OR " + RunningAndExpired + ") AND " + ParserMatches +
                " ORDER BY " + ClaimOrder + " LIMIT 1) " +
                "AND (" + QueuedAndDue + " OR " + RunningAndExpired + ");";
            claim.Parameters.AddWithValue("$parser", (object?)_parserKey ?? DBNull.Value);
            claim.Parameters.AddWithValue("$owner", ownerId);
            claim.Parameters.AddWithValue("$token", token);
            claim.Parameters.AddWithValue("$until", Stamp(now, lease));
            claim.Parameters.AddWithValue("$now", now);
            claim.Parameters.AddWithValue("$project", projectKey);
            if (claim.ExecuteNonQuery() == 0)
            {
                transaction.Rollback();
                return null;
            }
        }

        using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = JobRepository.SelectSql + " WHERE ClaimToken = $token;";
        read.Parameters.AddWithValue("$token", token);
        JobRecord claimed;
        using (var reader = read.ExecuteReader())
        {
            if (!reader.Read()) throw new InvalidDataException("The claimed job could not be read back.");
            claimed = JobRepository.Read(reader);
        }
        transaction.Commit();
        ClaimTimers.Add(claimed, System.Diagnostics.Stopwatch.StartNew());
        if (_clock is { } clock)
        {
            var started = clock.GetTimestamp();
            ClaimElapsedSources.Add(claimed, () => clock.GetElapsedTime(started));
        }
        return claimed;
    }

    /// <summary>Reads whether a cancellation has been requested for one job, by id rather than by token.</summary>
    /// <remarks>This is what the loop's heartbeat polls to cancel a running handler's token.</remarks>
    public bool IsCancellationRequested(string jobId) => ReadCancellation(jobId).Requested;

    public (bool Requested, long? CleanupDeadline) ReadCancellation(string jobId) =>
        _jobs.Get(jobId) is { CancellationRequested: true } job
            ? (true, JobCleanupProgress.Deadline(job.ProgressJson))
            : (false, null);

    /// <summary>Wraps an already-claimed row so a handler can drive it without ever seeing its version.</summary>
    internal ClaimedJob Wrap(JobRecord claimed) => new(_jobs, claimed);

    ClaimedJob IJobClaimProtocol.Wrap(JobRecord claimed) => Wrap(claimed);

    /// <summary>Pushes one held job lease forward, refusing a token that no longer owns the row.</summary>
    /// <remarks>
    /// The token, not the owner identity, is what authorises this. A runner can stall past its lease, lose
    /// the row, and wake up still carrying the same owner identity — only a token minted by the claim that
    /// actually holds the row now tells those two apart.
    /// </remarks>
    public bool Renew(string jobId, string claimToken, string nowUtc, TimeSpan lease)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            throw new ArgumentException("A job id is required.", nameof(jobId));
        if (string.IsNullOrWhiteSpace(claimToken))
            throw new ArgumentException("A claim token is required.", nameof(claimToken));
        if (lease <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lease), "A lease must be positive.");
        var now = Normalize(nowUtc);

        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "UPDATE Jobs SET LeaseUntilUtc = $until, HeartbeatUtc = $now " +
            "WHERE JobId = $id AND ClaimToken = $token " +
            "AND Status IN ('running','waiting-for-baseline','waiting-for-project-host');";
        command.Parameters.AddWithValue("$until", Stamp(now, lease));
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$id", jobId);
        command.Parameters.AddWithValue("$token", claimToken);
        var extended = command.ExecuteNonQuery() == 1;
        transaction.Commit();
        return extended;
    }

    /// <summary>True when this claim already committed its job as completed.</summary>
    public bool IsCompletedByClaim(string jobId, string claimToken)
    {
        var current = _jobs.Get(jobId);
        return current is { Status: JobStatus.Completed } &&
            string.Equals(current.ClaimToken, claimToken, StringComparison.Ordinal);
    }

    /// <summary>
    /// Drops this runner's claim on a row its handler parked and walked away from, leaving its status alone.
    /// </summary>
    /// <remarks>
    /// A parked row nobody is working on must not look held, or a sweep that would put it back in the queue has
    /// to wait out a lease that no heartbeat renews, and another runner cannot tell it from one in flight.
    /// </remarks>
    public bool ReleaseParked(string jobId, string claimToken)
    {
        if (string.IsNullOrWhiteSpace(claimToken))
            throw new ArgumentException("A claim token is required.", nameof(claimToken));

        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "UPDATE Jobs SET OwnerId = NULL, ClaimToken = NULL, LeaseUntilUtc = NULL, HeartbeatUtc = NULL " +
            "WHERE JobId = $id AND ClaimToken = $token " +
            "AND Status IN ('waiting-for-baseline', 'waiting-for-project-host') AND CancellationRequested = 0;";
        command.Parameters.AddWithValue("$id", jobId);
        command.Parameters.AddWithValue("$token", claimToken);
        var released = command.ExecuteNonQuery() == 1;
        transaction.Commit();
        return released;
    }

    /// <summary>Moves a held job to its terminal state, or reports it was no longer this runner's to move.</summary>
    /// <remarks>
    /// The token authorises this for the same reason it authorises a renewal, and the danger is larger
    /// here. A runner that stalled past its lease still holds a record saying <c>running</c>; the row it
    /// names is running too, because somebody else reclaimed it. Finishing on the status alone would let
    /// the runner that lost the row report an outcome for work another runner is still doing.
    /// A row its handler parked behind the project lane — <c>waiting-for-baseline</c> or
    /// <c>waiting-for-project-host</c> — is still this claim's to finish: refusing it would leave an active row
    /// that neither a claim nor lease expiry ever takes back, pinned by
    /// `AHandlerStoppedWhileItsRowWaitsBehindTheLaneLandsItCancelled`.
    /// </remarks>
    public bool Finish(string jobId, string claimToken, JobStatus status, JobFailureCategory category,
        string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(claimToken))
            throw new ArgumentException("A claim token is required.", nameof(claimToken));

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var current = _jobs.Get(jobId);
            if (current is null || current.Status is not (JobStatus.Running or JobStatus.WaitingForBaseline or
                    JobStatus.WaitingForProjectHost)) return false;
            if (!string.Equals(current.ClaimToken, claimToken, StringComparison.Ordinal)) return false;
            var cancelled = current.CancellationRequested;
            try
            {
                _jobs.Transition(jobId, cancelled ? JobStatus.Cancelled : status, current.Version,
                    cancelled ? JobFailureCategory.Cancellation : category, cancelled ? null : resultJson);
                return true;
            }
            catch (InvalidOperationException) when (attempt < 2 &&
                _jobs.Get(jobId) is { CancellationRequested: true } changed && changed.Version != current.Version)
            {
            }
        }
        return false;
    }

    internal static bool TracksExecution(string? kind) => kind is ProjectJobHandlers.DryRunKind or TrialJobHandler.TrialKind;

    internal static WorkerMutexOwner ExecutionLock(string databasePath, string jobId)
    {
        return MachineScope.Lock(LockKind.JobExecution, databasePath, jobId);
    }

    private static string Normalize(string value) => JobTimestamp.FormatUtc(DateTimeOffset.Parse(value,
        CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal));

    private static string Stamp(string nowUtc, TimeSpan lease) =>
        JobTimestamp.FormatUtc(DateTimeOffset.Parse(nowUtc, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal) + lease);
}

internal interface IJobClaimProtocol
{
    JobQueueHead? PeekHead(string projectKey, string nowUtc);

    JobRecord? Claim(string projectKey, string ownerId, string nowUtc, TimeSpan lease);

    bool IsCancellationRequested(string jobId);

    (bool Requested, long? CleanupDeadline) ReadCancellation(string jobId) =>
        (IsCancellationRequested(jobId), null);

    ClaimedJob Wrap(JobRecord claimed);

    bool Renew(string jobId, string claimToken, string nowUtc, TimeSpan lease);

    bool IsCompletedByClaim(string jobId, string claimToken) => false;

    bool Finish(string jobId, string claimToken, JobStatus status, JobFailureCategory category, string? resultJson);

    bool ReleaseParked(string jobId, string claimToken);
}

/// <summary>
/// The identity and position of one project's next claimable row, as read by <see cref="JobClaims.PeekHead"/>.
/// </summary>
/// <param name="JobId">Never claimed by this alone; a sweep must still call <see cref="JobClaims.Claim"/>.</param>
/// <param name="QueueOrder">Compared before <paramref name="JobId"/>, which only breaks a tie.</param>
public readonly record struct JobQueueHead(string JobId, double QueueOrder);
