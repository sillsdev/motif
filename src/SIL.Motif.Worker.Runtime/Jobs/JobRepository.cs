using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Jobs;

/// <summary>Persists job attempts with transactional optimistic concurrency.</summary>
public sealed class JobRepository
{
    private readonly MotifDatabase _database;
    private readonly JobStateMachine _stateMachine;
    private readonly TimeProvider _clock;

    public JobRepository(MotifDatabase database, TimeProvider? clock = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _clock = clock ?? TimeProvider.System;
        _stateMachine = new JobStateMachine(_clock);
    }

    /// <summary>Gets the owned database identity used to serialize recovery for its lifetime.</summary>
    internal MotifDatabase Database => _database;

    public JobRecord Create(JobRecord requested)
        => Create(requested, null);

    /// <summary>Queues a job atomically with the caller's project store changes.</summary>
    internal void CreateInTransaction(SqliteConnection connection, SqliteTransaction transaction, JobRecord requested) =>
        Insert(connection, transaction, Normalize(requested));

    internal JobRecord Create(JobRecord requested, IReadOnlyList<string>? requiredAssessments)
        => Create(requested, requiredAssessments, null, null, null, null, null, null);

    private JobRecord Create(JobRecord requested, IReadOnlyList<string>? requiredAssessments,
        CanonicalId? proposalId, string? draftName, ProjectParseLease? admission,
        string? expectedDraftJson, string? expectedIntentDigest, InCommandClaim? claim, Action? beforeInsert = null)
    {
        var record = Normalize(requested);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        try
        {
            if (requiredAssessments is { Count: > 0 })
            {
                using var check = connection.CreateCommand();
                check.Transaction = transaction;
                check.CommandText = "SELECT value FROM json_each($ids) WHERE NOT EXISTS " +
                    "(SELECT 1 FROM Assessments WHERE AssessmentId = value) LIMIT 1;";
                check.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(requiredAssessments));
                if (check.ExecuteScalar() is string missing) throw new AssessmentExpiredException(missing);
            }
            if (proposalId is { } id && !ProposalStillThere(connection, transaction, id, draftName,
                    expectedDraftJson, expectedIntentDigest))
                throw new TrialProposalGoneException(id.Value, draftName);
            beforeInsert?.Invoke();
            Insert(connection, transaction, record);
            if (claim is not null) record = ClaimInserted(connection, transaction, record, claim);
            transaction.Commit();
        }
        catch
        {
            try { transaction.Rollback(); } catch (SqliteException) { }
            throw;
        }
        if (claim is null)
        {
            // The job is visible now; a worker that claims it before this runs waits briefly for the lease.
            admission?.Release();
        }
        else
        {
            claim.ParseLease = admission?.Transfer();
            claim.Claimed = record;
            JobClaims.StartClaimTimer(record);
        }
        return record;
    }

    // The same transaction as the insert, so no other claimant ever sees this row queued.
    private static JobRecord ClaimInserted(SqliteConnection connection, SqliteTransaction transaction,
        JobRecord record, InCommandClaim claim)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE Jobs SET Status = 'running', OwnerId = $owner, ClaimToken = $token, " +
            "LeaseUntilUtc = $until, HeartbeatUtc = $now, Version = Version + 1 WHERE JobId = $id;";
        command.Parameters.AddWithValue("$owner", claim.OwnerId);
        command.Parameters.AddWithValue("$token", claim.Token);
        command.Parameters.AddWithValue("$until", JobTimestamp.FormatUtc(
            DateTimeOffset.Parse(record.CreatedUtc, System.Globalization.CultureInfo.InvariantCulture) +
            InCommandClaim.Lease));
        command.Parameters.AddWithValue("$now", record.CreatedUtc);
        command.Parameters.AddWithValue("$id", record.JobId);
        command.ExecuteNonQuery();
        return ReadRequired(connection, transaction, record.JobId);
    }

    /// <summary>The unfinished jobs whose owner starts with <paramref name="ownerPrefix"/>.</summary>
    internal IReadOnlyList<string> ListUnfinishedOwnedBy(string ownerPrefix)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT JobId FROM Jobs WHERE Status IN " +
            "('running', 'waiting-for-baseline', 'waiting-for-project-host') AND substr(OwnerId, 1, $length) = $prefix;";
        command.Parameters.AddWithValue("$length", ownerPrefix.Length);
        command.Parameters.AddWithValue("$prefix", ownerPrefix);
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>
    /// Queues a job unless one of the same kind and <c>$.note</c> is already waiting, running or done; the check and
    /// the insert share one transaction, so two callers cannot both queue it.
    /// </summary>
    /// <param name="requested">The job to queue.</param>
    /// <param name="note">The note that identifies the job.</param>
    /// <returns>The new job, or null when a live one with this note exists.</returns>
    internal JobRecord? CreateOncePerNote(JobRecord requested, string note)
    {
        var record = Normalize(requested);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        try
        {
            using (var find = connection.CreateCommand())
            {
                find.Transaction = transaction;
                find.CommandText = "SELECT 1 FROM Jobs WHERE ProjectKey = $project AND Kind = $kind AND " +
                    "json_extract(" + InputJsonOf("Jobs.JobId") + ", '$.note') = $note AND Status NOT IN ('failed', 'cancelled', 'interrupted') " +
                    "LIMIT 1;";
                find.Parameters.AddWithValue("$project", record.ProjectKey);
                find.Parameters.AddWithValue("$kind", record.Kind);
                find.Parameters.AddWithValue("$note", note);
                if (find.ExecuteScalar() is not null)
                {
                    transaction.Rollback();
                    return null;
                }
            }
            Insert(connection, transaction, record);
            transaction.Commit();
            return record;
        }
        catch
        {
            try { transaction.Rollback(); } catch (SqliteException) { }
            throw;
        }
    }

    public JobRecord Create(string jobId, string projectKey, string kind, string inputJson, string createdUtc,
        string? lineageId = null, Action? beforeInsert = null) => Create(new JobRecord(jobId, projectKey, kind,
            JobStatus.Queued, 1, inputJson, null, createdUtc, createdUtc, null, lineageId),
            null, null, null, null, null, null, null, beforeInsert);

    /// <summary>Creates a job already claimed by the command that will run it.</summary>
    internal JobRecord CreateClaimed(string projectKey, string kind, string inputJson, string createdUtc,
        InCommandClaim claim, Action? beforeInsert = null) => Create(new JobRecord(claim.JobId, projectKey, kind,
            JobStatus.Queued, 1, inputJson, null, createdUtc, createdUtc, null, null),
            null, null, null, null, null, null, claim, beforeInsert);

    internal JobRecord CreateWithAssessments(string jobId, string projectKey, string kind, string inputJson,
        string createdUtc, IReadOnlyList<string> requiredAssessments) =>
        Create(new JobRecord(jobId, projectKey, kind, JobStatus.Queued, 1, inputJson, null, createdUtc, createdUtc,
            null, null), requiredAssessments);

    /// <summary>
    /// Queues a Trial for a Proposal, or for the named Draft of one, after checking in the same write transaction
    /// that it still exists, so a discard or delete that committed after the caller read it cannot leave a job behind.
    /// </summary>
    /// <exception cref="TrialProposalGoneException">The Proposal or its Draft no longer exists.</exception>
    internal JobRecord CreateTrial(string jobId, string projectKey, string inputJson, string createdUtc,
        IReadOnlyList<string>? requiredAssessments, CanonicalId proposalId, string? draftName,
        ProjectParseLease? admission = null, string? expectedDraftJson = null, string? expectedIntentDigest = null,
        InCommandClaim? claim = null, Action? beforeInsert = null) => Create(
            new JobRecord(jobId, projectKey, TrialJobHandler.TrialKind, JobStatus.Queued, 1, inputJson, null,
                createdUtc, createdUtc, null, null), requiredAssessments, proposalId, draftName, admission,
            expectedDraftJson, expectedIntentDigest, claim, beforeInsert);

    private static bool ProposalStillThere(SqliteConnection connection, SqliteTransaction transaction,
        CanonicalId proposalId, string? draftName, string? expectedDraftJson, string? expectedIntentDigest)
    {
        using var find = connection.CreateCommand();
        find.Transaction = transaction;
        find.CommandText = "SELECT 1 FROM Proposals WHERE ProposalId = $id AND " +
            "(($draft IS NULL AND DraftName IS NULL AND ($intent IS NULL OR CurrentIntentDigest = $intent)) OR " +
            "(DraftName = $draft AND ($json IS NULL OR DraftJson = $json)));";
        find.Parameters.AddWithValue("$id", proposalId.Value);
        find.Parameters.AddWithValue("$draft", (object?)draftName ?? DBNull.Value);
        find.Parameters.AddWithValue("$json", (object?)expectedDraftJson ?? DBNull.Value);
        find.Parameters.AddWithValue("$intent", (object?)expectedIntentDigest ?? DBNull.Value);
        return find.ExecuteScalar() is not null;
    }

    /// <summary>Records an Assessment that stopped before it could publish evidence.</summary>
    public JobRecord RecordBudgetStop(string jobId, string projectKey, string kind, string inputJson,
        string resultJson, string createdUtc)
        => RecordInterrupted(jobId, projectKey, kind, inputJson, resultJson, createdUtc, JobStatus.StoppedByBudget);

    /// <summary>Records a Trial interrupted before its worker could be queued.</summary>
    public JobRecord RecordInterrupted(string jobId, string projectKey, string kind, string inputJson,
        string resultJson, string createdUtc, JobStatus status, CanonicalId? proposalId = null,
        string? draftName = null, string? expectedDraftJson = null, string? expectedIntentDigest = null,
        JobFailureCategory? failureCategory = null, Action? beforeInsert = null)
    {
        if (status is not (JobStatus.StoppedByBudget or JobStatus.Cancelled or JobStatus.Failed))
            throw new ArgumentOutOfRangeException(nameof(status));
        JobJson.ValidateStructured(inputJson, nameof(inputJson));
        JobJson.ValidateStructured(resultJson, nameof(resultJson));
        var timestamp = JobTimestamp.FormatUtc(ValidateUtc(createdUtc, nameof(createdUtc)));
        var record = new JobRecord(jobId, projectKey, kind, status, 1, inputJson,
            resultJson, timestamp, timestamp, LineageId: jobId, ArchivedUtc: timestamp,
            FailureCategory: status == JobStatus.Failed ? failureCategory ?? JobFailureCategory.ParserRefusal :
                status == JobStatus.Cancelled ? JobFailureCategory.Cancellation : JobFailureCategory.None);
        ValidateFailureCategory(record);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        if (proposalId is { } id && !ProposalStillThere(connection, transaction, id, draftName,
                expectedDraftJson, expectedIntentDigest))
            throw new TrialProposalGoneException(id.Value, draftName);
        beforeInsert?.Invoke();
        Insert(connection, transaction, record);
        transaction.Commit();
        return record;
    }

    public JobRecord? Get(string jobId)
    {
        RepositoryReadCounters.JobPayloadRead();
        if (string.IsNullOrWhiteSpace(jobId)) throw new ArgumentException("A job id is required.", nameof(jobId));
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSql + " WHERE JobId = $id;";
        command.Parameters.AddWithValue("$id", jobId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    /// <summary>
    /// Adds the phases that ran after a Trial committed to its committed result, without changing its status,
    /// version or time. A Trial that is not Completed, or that changed since it was read, is left as it is.
    /// </summary>
    /// <returns>Whether the phases were recorded.</returns>
    internal bool AppendCompletedTrialPhases(string jobId, string phasesJson)
    {
        var current = Get(jobId);
        if (current is not { Kind: TrialJobHandler.TrialKind, Status: JobStatus.Completed, ResultJson: { } result }) return false;
        var node = System.Text.Json.Nodes.JsonNode.Parse(result) as System.Text.Json.Nodes.JsonObject;
        if (node is null) return false;
        node["phases"] = System.Text.Json.Nodes.JsonNode.Parse(phasesJson);
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Jobs SET ResultJson = $result WHERE JobId = $id AND Version = $version AND Status = $status;";
        command.Parameters.AddWithValue("$result", node.ToJsonString());
        command.Parameters.AddWithValue("$id", jobId);
        command.Parameters.AddWithValue("$version", current.Version);
        command.Parameters.AddWithValue("$status", JobStatusJson.ToWire(JobStatus.Completed));
        return command.ExecuteNonQuery() == 1;
    }

    /// <summary>
    /// Stores the completed Affected Set audit onto a Completed Trial's result JSON without changing its status,
    /// version or time. A Trial that is not Completed, or that changed since it was read, is left as it is.
    /// </summary>
    internal bool AppendCompletedTrialAffectedAudit(string jobId, TrialAffectedAudit audit)
    {
        var current = Get(jobId);
        if (current is not { Kind: TrialJobHandler.TrialKind, Status: JobStatus.Completed, ResultJson: { } result }) return false;
        var node = System.Text.Json.Nodes.JsonNode.Parse(result) as System.Text.Json.Nodes.JsonObject;
        if (node is null) return false;
        node["affectedAudit"] = System.Text.Json.JsonSerializer.SerializeToNode(audit, MotifJson.CreateOptions());
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Jobs SET ResultJson = $result WHERE JobId = $id AND Version = $version AND Status = $status;";
        command.Parameters.AddWithValue("$result", node.ToJsonString());
        command.Parameters.AddWithValue("$id", jobId);
        command.Parameters.AddWithValue("$version", current.Version);
        command.Parameters.AddWithValue("$status", JobStatusJson.ToWire(JobStatus.Completed));
        return command.ExecuteNonQuery() == 1;
    }

    public IReadOnlyList<JobRecord> ListAttempts(string lineageId)
    {
        if (string.IsNullOrWhiteSpace(lineageId)) throw new ArgumentException("A lineage id is required.", nameof(lineageId));
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSql + " WHERE LineageId = $lineage ORDER BY Attempt;";
        command.Parameters.AddWithValue("$lineage", lineageId);
        using var reader = command.ExecuteReader();
        var records = new List<JobRecord>();
        while (reader.Read()) records.Add(Read(reader));
        return records;
    }

    public bool HasLaterAttempt(string lineageId, int attempt)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM Jobs WHERE LineageId = $lineage AND Attempt > $attempt LIMIT 1;";
        command.Parameters.AddWithValue("$lineage", lineageId);
        command.Parameters.AddWithValue("$attempt", attempt);
        return command.ExecuteScalar() is not null;
    }

    public bool IsAlreadyExhaustedInfrastructure(string jobId, int attempt)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM Jobs WHERE JobId = $id AND Attempt = $attempt AND Status = 'failed' " +
            "AND FailureCategory = 'infrastructure' AND ResultJson = '{\"failure\":\"infrastructure-retry-exhausted\"}';";
        command.Parameters.AddWithValue("$id", jobId);
        command.Parameters.AddWithValue("$attempt", attempt);
        return command.ExecuteScalar() is not null;
    }

    public IReadOnlyList<JobRecord> ListActive(string? projectKey = null)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSql + " WHERE Status NOT IN ('completed','completed-dry-run-only'," +
            "'completed-with-assessment-failure','failed','cancelled','interrupted','stopped-by-budget')" +
            (projectKey is null ? "" : " AND ProjectKey = $project") + " ORDER BY UpdatedUtc;";
        if (projectKey is not null) command.Parameters.AddWithValue("$project", projectKey);
        using var reader = command.ExecuteReader();
        var records = new List<JobRecord>();
        while (reader.Read()) records.Add(Read(reader));
        return records;
    }

    /// <summary>
    /// Lists this project's active jobs together with their <c>QueueOrder</c>, ordered the same way
    /// <see cref="JobClaims.Claim"/> takes them next: <c>QueueOrder, JobId</c>. This is what lets
    /// <c>jobs list --all</c> show the order work will actually run in rather than a different one.
    /// </summary>
    public IReadOnlyList<JobQueueEntry> ListActiveByQueueOrder(string? projectKey = null)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSqlWithQueueOrder + " WHERE Status NOT IN ('completed','completed-dry-run-only'," +
            "'completed-with-assessment-failure','failed','cancelled','interrupted','stopped-by-budget')" +
            (projectKey is null ? "" : " AND ProjectKey = $project") + " ORDER BY " + JobClaims.ClaimOrder + ";";
        if (projectKey is not null) command.Parameters.AddWithValue("$project", projectKey);
        using var reader = command.ExecuteReader();
        var records = new List<JobQueueEntry>();
        while (reader.Read()) records.Add(new JobQueueEntry(Read(reader), reader.GetDouble(QueueOrderOrdinal)));
        return records;
    }

    /// <summary>Reads one job together with its <c>QueueOrder</c>, or null if it does not exist.</summary>
    public JobQueueEntry? GetWithQueueOrder(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId)) throw new ArgumentException("A job id is required.", nameof(jobId));
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSqlWithQueueOrder + " WHERE JobId = $id;";
        command.Parameters.AddWithValue("$id", jobId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new JobQueueEntry(Read(reader), reader.GetDouble(QueueOrderOrdinal)) : null;
    }

    /// <summary>
    /// Writes one job's <c>QueueOrder</c> alone, guarded by its version. This is <c>jobs move</c>'s whole
    /// implementation: giving the moved row a value between its new neighbours writes exactly one row,
    /// rather than swapping positions with a neighbour that may live in a different project's database.
    /// </summary>
    public JobRecord SetQueueOrder(string jobId, double queueOrder, long expectedVersion, string nowUtc)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var current = ReadRequired(connection, transaction, jobId);
        EnsureVersion(current, expectedVersion);
        if (JobStateMachine.IsTerminal(current.Status))
            throw new InvalidOperationException("A terminal job's queue position cannot be changed.");
        var effectiveNow = ValidateUtc(nowUtc, nameof(nowUtc));
        var created = ValidateUtc(current.CreatedUtc, nameof(current.CreatedUtc));
        var updated = ValidateUtc(current.UpdatedUtc, nameof(current.UpdatedUtc));
        if (effectiveNow < created) effectiveNow = created;
        if (effectiveNow < updated) effectiveNow = updated;
        var updatedUtc = JobTimestamp.FormatUtc(effectiveNow);
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "UPDATE Jobs SET QueueOrder = $order, UpdatedUtc = $updated, " +
                "Version = $version WHERE JobId = $id AND Version = $expected;";
            command.Parameters.AddWithValue("$order", queueOrder);
            command.Parameters.AddWithValue("$updated", updatedUtc);
            command.Parameters.AddWithValue("$version", current.Version + 1);
            command.Parameters.AddWithValue("$id", jobId);
            command.Parameters.AddWithValue("$expected", current.Version);
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("The job changed concurrently; reload it before writing.");
        }
        transaction.Commit();
        return current with { UpdatedUtc = updatedUtc, Version = current.Version + 1 };
    }

    /// <summary>Lists every attempt of one kind recorded for one project, oldest first, any status.</summary>
    public IReadOnlyList<JobRecord> ListByProjectAndKind(string projectKey, string kind)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSql + " WHERE ProjectKey = $project AND Kind = $kind ORDER BY CreatedUtc;";
        command.Parameters.AddWithValue("$project", projectKey);
        command.Parameters.AddWithValue("$kind", kind);
        using var reader = command.ExecuteReader();
        var records = new List<JobRecord>();
        while (reader.Read()) records.Add(Read(reader));
        return records;
    }

    /// <summary>
    /// Lists every attempt of one kind recorded for one project, oldest first, as headers that carry no payload:
    /// no input, result, progress or Dry Run text is read, so listing a project's many large jobs holds none of
    /// them in memory. Read the one job you want with <see cref="Get"/>.
    /// </summary>
    public IReadOnlyList<JobHeader> ListHeadersByProjectAndKind(string projectKey, string kind)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT JobId, ProjectKey, Kind, Status, CreatedUtc, UpdatedUtc, DryRunPublished, " +
            "ResultJson IS NOT NULL, DryRunPublished FROM Jobs WHERE ProjectKey = $project AND Kind = $kind " +
            "ORDER BY CreatedUtc;";
        command.Parameters.AddWithValue("$project", projectKey);
        command.Parameters.AddWithValue("$kind", kind);
        using var reader = command.ExecuteReader();
        var headers = new List<JobHeader>();
        while (reader.Read()) headers.Add(ReadHeader(reader));
        return headers;
    }

    /// <summary>Reads one job's header without loading any payload columns (input, result, progress, or Dry Run).</summary>
    public JobHeader? GetHeader(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId)) throw new ArgumentException("A job id is required.", nameof(jobId));
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT JobId, ProjectKey, Kind, Status, CreatedUtc, UpdatedUtc, DryRunPublished, " +
            "ResultJson IS NOT NULL, DryRunPublished FROM Jobs WHERE JobId = $id;";
        command.Parameters.AddWithValue("$id", jobId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadHeader(reader) : null;
    }

    /// <summary>
    /// Lists completed, published Dry Run job ids newest-first that match the given Proposal revision
    /// (plus any row with unreadable or non-object InputJson so callers still record it as unreadable),
    /// filtering inside SQLite without transferring non-matching payloads.
    /// </summary>
    internal IReadOnlyList<string> ListDryRunCandidateJobIds(
        string projectKey, string proposalId, string intentDigest, string? contentSha256)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT j.JobId
            FROM Jobs j
            JOIN JobPayloads jp USING (JobId)
            WHERE j.ProjectKey = $project
              AND j.Kind = $kind
              AND j.Status = 'completed-dry-run-only'
              AND j.DryRunPublished = 1
              AND j.ResultJson IS NOT NULL
              AND (
                  NOT json_valid(jp.InputJson)
                  OR json_type(jp.InputJson) != 'object'
                  OR (
                      json_type(jp.InputJson, '$.schemaVersion') = 'integer'
                      AND json_extract(jp.InputJson, '$.schemaVersion') = $schemaVersion
                      AND json_extract(jp.InputJson, '$.proposal.proposalId') = $proposalId
                      AND json_extract(jp.InputJson, '$.proposal.intentDigest') = $intentDigest
                      AND ($contentSha256 IS NULL OR json_extract(jp.InputJson, '$.proposal.contentSha256') = $contentSha256)
                  )
              )
            ORDER BY j.CreatedUtc DESC, j.JobId DESC;
            """;
        command.Parameters.AddWithValue("$project", projectKey);
        command.Parameters.AddWithValue("$kind", ProjectJobHandlers.DryRunKind);
        command.Parameters.AddWithValue("$schemaVersion", DryRunJobInput.CurrentSchemaVersion);
        command.Parameters.AddWithValue("$proposalId", proposalId);
        command.Parameters.AddWithValue("$intentDigest", intentDigest);
        command.Parameters.AddWithValue("$contentSha256", (object?)contentSha256 ?? DBNull.Value);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>
    /// Lists every Trial job of one project, oldest first, with the two facts a Trial read selects by: the Proposal the
    /// Trial measured and its sample kind. Both are columns of the job row, so no input or Dry Run text, which for a
    /// large Proposal is hundreds of megabytes a row, is read.
    /// </summary>
    public IReadOnlyList<TrialJobListing> ListTrialListings(string projectKey)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = TrialListingSql;
        command.Parameters.AddWithValue("$project", projectKey);
        command.Parameters.AddWithValue("$kind", TrialJobHandler.TrialKind);
        using var reader = command.ExecuteReader();
        var listings = new List<TrialJobListing>();
        while (reader.Read())
            listings.Add(new TrialJobListing(ReadHeader(reader), reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10)));
        return listings;
    }

    /// <summary>The select of <see cref="ListTrialListings"/>; it names no payload and no JSON function.</summary>
    internal const string TrialListingSql =
        "SELECT JobId, ProjectKey, Kind, Status, CreatedUtc, UpdatedUtc, DryRunPublished, " +
        "ResultJson IS NOT NULL, DryRunPublished, TrialProposalId, TrialSample " +
        "FROM Jobs WHERE ProjectKey = $project AND Kind = $kind ORDER BY CreatedUtc;";

    private static JobHeader ReadHeader(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1),
        reader.GetString(2), JobStatusJson.Parse(reader.GetString(3)), reader.GetString(4), reader.GetString(5),
        ReadBoolean(reader, 6, "DryRunPublished"), reader.GetBoolean(7), reader.GetBoolean(8));

    /// <summary>How far back <see cref="ScreenRecordsNewestFirst"/> looks; an older screen counts as no record.</summary>
    internal const int ScreenRecordJobs = 50;

    /// <summary>
    /// The screens that say what one costs among the newest <see cref="ScreenRecordJobs"/> Trial jobs, newest first. A job's
    /// input is read only when the caller asks past the jobs before it.
    /// </summary>
    internal static IEnumerable<ScreenRecord> ScreenRecordsNewestFirst(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        var jobs = new List<string>();
        using (var newest = connection.CreateCommand())
        {
            newest.Transaction = transaction;
            newest.CommandText = "SELECT JobId FROM Jobs WHERE Kind = $kind ORDER BY CreatedUtc DESC, JobId LIMIT $most;";
            newest.Parameters.AddWithValue("$kind", TrialJobHandler.TrialKind);
            newest.Parameters.AddWithValue("$most", ScreenRecordJobs);
            using var ids = newest.ExecuteReader();
            while (ids.Read()) jobs.Add(ids.GetString(0));
        }
        var options = MotifJson.CreateOptions();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT json_extract(InputJson, '$.affected'), json_extract(InputJson, '$.build.panglossVersion') " +
            "FROM JobPayloads WHERE JobId = $id AND json_valid(InputJson);";
        var id = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var job in jobs)
        {
            id.Value = job;
            RepositoryReadCounters.JobPayloadRead();
            ScreenRecord? record = null;
            using (var reader = command.ExecuteReader())
                if (reader.Read() && !reader.IsDBNull(0) &&
                    JsonSerializer.Deserialize<TrialAffected>(reader.GetString(0), options) is { } affected &&
                    ScreenRecords.TellsCost(affected))
                    record = new ScreenRecord(job, affected, reader.IsDBNull(1) ? null : reader.GetString(1));
            if (record is not null) yield return record;
        }
    }

    /// <summary>Reads one job's result document only, or null when the job has none or is not stored.</summary>
    public string? GetResultJson(string jobId)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ResultJson FROM Jobs WHERE JobId = $id;";
        command.Parameters.AddWithValue("$id", jobId);
        using var reader = command.ExecuteReader();
        return reader.Read() && !reader.IsDBNull(0) ? reader.GetString(0) : null;
    }

    /// <summary>Reads one job's published Dry Run document only, or null when absent.</summary>
    public string? GetDryRunJson(string jobId)
    {
        RepositoryReadCounters.JobPayloadRead();
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DryRunJson FROM JobPayloads WHERE JobId = $id;";
        command.Parameters.AddWithValue("$id", jobId);
        using var reader = command.ExecuteReader();
        return reader.Read() && !reader.IsDBNull(0) ? reader.GetString(0) : null;
    }

    /// <summary>Reads one job without its Dry Run text, which a caller that reads only the input and result never needs.</summary>
    public JobRecord? GetWithoutDryRun(string jobId)
    {
        RepositoryReadCounters.JobPayloadRead();
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSql.Replace(" DryRunJson,", " NULL,") + " WHERE JobId = $id;";
        command.Parameters.AddWithValue("$id", jobId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader, dryRunOmitted: true) : null;
    }

    public IReadOnlyList<JobRecord> ListAttemptsReady(DateTimeOffset now)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSql + " WHERE Status = 'queued' ORDER BY Attempt;";
        using var reader = command.ExecuteReader();
        var records = new List<JobRecord>();
        while (reader.Read()) records.Add(Read(reader));
        var instant = now.ToUniversalTime();
        return records.Where(record => record.NotBeforeUtc is null ||
            ValidateUtc(record.NotBeforeUtc, nameof(record.NotBeforeUtc)) <= instant).ToArray();
    }

    public JobRecord Transition(string jobId, JobStatus next, long expectedVersion, string? resultJson = null)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var current = ReadRequired(connection, transaction, jobId);
        EnsureVersion(current, expectedVersion);
        var changed = PrepareTransition(current, _stateMachine.Transition(current, next, resultJson));
        ValidateFailureCategory(changed);
        UpdateTransition(connection, transaction, changed);
        transaction.Commit();
        return changed;
    }

    public JobRecord Transition(string jobId, JobStatus next, long expectedVersion,
        JobFailureCategory failureCategory, string? resultJson = null)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var current = ReadRequired(connection, transaction, jobId);
        EnsureVersion(current, expectedVersion);
        var changed = PrepareTransition(current, _stateMachine.Transition(current, next, resultJson)) with
        {
            FailureCategory = failureCategory
        };
        ValidateFailureCategory(changed);
        UpdateTransition(connection, transaction, changed);
        transaction.Commit();
        return changed;
    }

    public JobRecord Transition(JobRecord current, JobStatus next, string? resultJson = null) =>
        Transition(current.JobId, next, current.Version, resultJson);

    internal JobRecord CompleteTrialForClaim(SqliteConnection connection, SqliteTransaction transaction,
        string jobId, string claimToken, string completionJson)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        ArgumentNullException.ThrowIfNull(completionJson);

        var current = ReadOptional(connection, transaction, jobId);
        if (current is null || current.Kind != TrialJobHandler.TrialKind ||
            !string.Equals(current.ClaimToken, claimToken, StringComparison.Ordinal) ||
            current.Status != JobStatus.Running || current.CancellationRequested)
            throw new OperationCanceledException("The Trial claim no longer authorises completion.");

        var completed = PrepareTransition(current,
            _stateMachine.Transition(current, JobStatus.Completed, completionJson));
        ValidateFailureCategory(completed);
        UpdateTransition(connection, transaction, completed);
        return completed;
    }

    public JobRecord Transition(string jobId, JobStatus next, string? resultJson = null)
    {
        var current = GetRequired(jobId);
        return Transition(jobId, next, current.Version, resultJson);
    }

    public JobRecord RequestCancellation(string jobId, long expectedVersion)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var current = ReadRequired(connection, transaction, jobId);
        EnsureVersion(current, expectedVersion);
        var changed = _stateMachine.RequestCancellation(current);
        if (changed == current) return current;
        UpdateCancellation(connection, transaction, changed);
        transaction.Commit();
        return changed;
    }

    public JobRecord RequestCancellation(string jobId)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var current = ReadRequired(connection, transaction, jobId);
        var changed = _stateMachine.RequestCancellation(current);
        if (changed == current) return current;
        UpdateCancellation(connection, transaction, changed);
        transaction.Commit();
        return changed;
    }

    public JobRecord CancelActive(string jobId, CancellationToken deadline = default)
    {
        using var connection = _database.OpenConnection();
        if (deadline.CanBeCanceled)
        {
            connection.DefaultTimeout = 1;
            SqliteConnections.SetBusyTimeout(connection, SqliteConnections.ShortBusyTimeoutMilliseconds);
        }
        deadline.ThrowIfCancellationRequested();
        using var transaction = connection.BeginTransaction();
        var current = ReadRequired(connection, transaction, jobId);
        if (JobStateMachine.IsTerminal(current.Status)) return current;
        var requiresAcknowledgement = current.ClaimToken is not null
            ? current.IsHeldAt(JobTimestamp.FormatUtc(_clock.GetUtcNow()))
            : current.Status == JobStatus.Running;
        var changed = requiresAcknowledgement
            ? _stateMachine.RequestCancellation(current)
            : PrepareTransition(current, _stateMachine.Transition(current, JobStatus.Cancelled)) with
            {
                FailureCategory = JobFailureCategory.Cancellation,
            };
        if (changed == current) return current;
        if (requiresAcknowledgement)
            UpdateCancellation(connection, transaction, changed);
        else
            UpdateTransition(connection, transaction, changed);
        deadline.ThrowIfCancellationRequested();
        transaction.Commit();
        if (!deadline.CanBeCanceled && JobStateMachine.IsTerminal(changed.Status)) TrialScratchRetention.TrySweepReviewInputs(_database);
        return changed;
    }

    internal void MarkCleanupUnconfirmed(string jobId)
    {
        using var connection = _database.OpenConnection();
        connection.DefaultTimeout = 1;
        using var transaction = connection.BeginTransaction();
        var job = ReadRequired(connection, transaction, jobId);
        if (JobCleanupProgress.Unconfirmed(job.ProgressJson)) return;
        UpdateProgressRow(connection, transaction, job with
        {
            Version = checked(job.Version + 1),
            ProgressJson = JobCleanupProgress.WithUnconfirmedCleanup(job.ProgressJson),
        });
        transaction.Commit();
    }

    public JobRecord UpdateProgress(string jobId, string progressJson, long expectedVersion)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var current = ReadRequired(connection, transaction, jobId);
        EnsureVersion(current, expectedVersion);
        var changed = _stateMachine.UpdateProgress(current, progressJson);
        UpdateProgressRow(connection, transaction, changed);
        transaction.Commit();
        return changed;
    }

    /// <summary>
    /// Updates progress only when the row still matches the captured claim, version and displaced payload.
    /// Null means a concurrent change, cancellation, or inactive row rejected this advisory write.
    /// </summary>
    /// <param name="jobId">The durable job row to update.</param>
    /// <param name="capturedClaimToken">The nullable claim token captured when the handle was created.</param>
    /// <param name="expectedVersion">The exact row Version the caller read.</param>
    /// <param name="expectedProgressJson">The exact payload being displaced, including SQL null.</param>
    /// <param name="nextProgressJson">The replacement payload, or SQL null when restoring absence.</param>
    /// <returns>The row changed in this transaction, or null when any compare-and-swap guard failed.</returns>
    internal JobRecord? TryUpdateClaimProgress(string jobId, string? capturedClaimToken,
        long expectedVersion, string? expectedProgressJson, string? nextProgressJson)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var current = ReadOptional(connection, transaction, jobId);
        if (current is null || current.ClaimToken != capturedClaimToken || current.Version != expectedVersion ||
            current.ProgressJson != expectedProgressJson || current.CancellationRequested ||
            current.Status is not (JobStatus.Running or JobStatus.WaitingForBaseline or
                JobStatus.WaitingForProjectHost))
        {
            transaction.Rollback();
            return null;
        }

        var changed = _stateMachine.UpdateClaimProgress(current, nextProgressJson);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE Jobs SET ProgressJson = $progress, UpdatedUtc = $updated, Version = $version " +
            "WHERE JobId = $id AND ClaimToken IS $claimToken AND Version = $expected " +
            "AND ProgressJson IS $expectedProgress " +
            "AND Status IN ('running','waiting-for-baseline','waiting-for-project-host') " +
            "AND CancellationRequested = 0;";
        command.Parameters.AddWithValue("$progress", (object?)changed.ProgressJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated", changed.UpdatedUtc);
        command.Parameters.AddWithValue("$version", changed.Version);
        command.Parameters.AddWithValue("$id", changed.JobId);
        command.Parameters.AddWithValue("$claimToken", (object?)capturedClaimToken ?? DBNull.Value);
        command.Parameters.AddWithValue("$expected", expectedVersion);
        command.Parameters.AddWithValue("$expectedProgress", (object?)expectedProgressJson ?? DBNull.Value);
        if (command.ExecuteNonQuery() != 1)
        {
            transaction.Rollback();
            return null;
        }

        transaction.Commit();
        return changed;
    }

    public JobRecord PublishDryRun(string jobId, string dryRunJson, long expectedVersion)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var current = ReadRequired(connection, transaction, jobId);
        EnsureVersion(current, expectedVersion);
        var changed = _stateMachine.PublishDryRun(current, dryRunJson);
        UpdateDryRunRow(connection, transaction, changed);
        transaction.Commit();
        return changed;
    }

    public JobRecord Retry(string terminalJobId, long expectedVersion, string? newJobId = null)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var terminal = ReadRequired(connection, transaction, terminalJobId);
        EnsureVersion(terminal, expectedVersion);
        var retry = _stateMachine.Retry(terminal, newJobId ?? Guid.NewGuid().ToString("N"));
        Insert(connection, transaction, Normalize(retry));
        transaction.Commit();
        return retry;
    }

    public JobRecord RetryInfrastructure(string terminalJobId, long expectedVersion, DateTimeOffset now,
        string? newJobId = null)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var terminal = ReadRequired(connection, transaction, terminalJobId);
        EnsureVersion(terminal, expectedVersion);
        if (terminal.FailureCategory != JobFailureCategory.Infrastructure)
            throw new InvalidOperationException("Only infrastructure interruptions may be retried automatically.");
        if (terminal.CancellationRequested || terminal.Attempt >= 3)
            throw new InvalidOperationException("This job lineage is not eligible for automatic retry.");
        var retry = _stateMachine.Retry(terminal, newJobId ?? Guid.NewGuid().ToString("N"));
        var delay = TimeSpan.FromMinutes(terminal.Attempt);
        var terminalUpdated = ValidateUtc(terminal.UpdatedUtc, nameof(terminal.UpdatedUtc));
        var baseNow = now.ToUniversalTime() < terminalUpdated ? terminalUpdated : now.ToUniversalTime();
        var retryCreated = ValidateUtc(retry.CreatedUtc, nameof(retry.CreatedUtc));
        if (baseNow < retryCreated) baseNow = retryCreated;
        retry = retry with
        {
            FailureCategory = JobFailureCategory.None,
            NotBeforeUtc = JobTimestamp.FormatUtc(baseNow.Add(delay))
        };
        Insert(connection, transaction, Normalize(retry));
        transaction.Commit();
        return retry;
    }

    internal void CancelExpiredCancellationRequests(DateTimeOffset now)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = SelectSql + " WHERE Status IN ('running','waiting-for-baseline','waiting-for-project-host') " +
            "AND CancellationRequested = 1 " +
            "AND ArchivedUtc IS NULL AND (LeaseUntilUtc IS NULL OR LeaseUntilUtc <= $now) ORDER BY JobId;";
        command.Parameters.AddWithValue("$now", JobTimestamp.FormatUtc(now.ToUniversalTime()));
        using var reader = command.ExecuteReader();
        var current = new List<JobRecord>();
        while (reader.Read()) current.Add(Read(reader));
        reader.Close();

        foreach (var job in current)
        {
            var changed = PrepareTransition(job, _stateMachine.Transition(job, JobStatus.Cancelled));
            var effectiveNow = now.ToUniversalTime();
            var durableUpdated = ValidateUtc(job.UpdatedUtc, nameof(job.UpdatedUtc));
            if (effectiveNow < durableUpdated) effectiveNow = durableUpdated;
            var transitionUpdated = ValidateUtc(changed.UpdatedUtc, nameof(changed.UpdatedUtc));
            if (effectiveNow < transitionUpdated) effectiveNow = transitionUpdated;
            changed = changed with
            {
                UpdatedUtc = JobTimestamp.FormatUtc(effectiveNow),
                ArchivedUtc = JobTimestamp.FormatUtc(effectiveNow),
                FailureCategory = JobFailureCategory.Cancellation
            };
            ValidateFailureCategory(changed);
            UpdateTransition(connection, transaction, changed);
        }

        transaction.Commit();
    }

    /// <summary>Marks running jobs interrupted at startup, optionally only this runner's own.</summary>
    /// <remarks>
    /// Sweeping every running row was right while one process could have left one. With several runners
    /// it is not: a row held by a live runner is none of a starting process's business, and a row held by
    /// a dead one is reclaimed by lease expiry, which does not need a second mechanism racing it. Passing
    /// an owner narrows the sweep to what this process itself abandoned; passing none keeps the whole
    /// sweep for a caller that is the only owner, which is what recovery still is until a runner claims.
    /// </remarks>
    public IReadOnlyList<JobRecord> MarkRunningInterrupted(DateTimeOffset now, string? ownerId = null)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = SelectSql + " WHERE Status = 'running'" +
            (ownerId is null ? string.Empty : " AND OwnerId = $owner") + " ORDER BY JobId;";
        if (ownerId is not null) command.Parameters.AddWithValue("$owner", ownerId);
        using var reader = command.ExecuteReader();
        var current = new List<JobRecord>();
        while (reader.Read()) current.Add(Read(reader));
        reader.Close();
        var changed = new List<JobRecord>(current.Count);
        foreach (var job in current)
        {
            var effectiveNow = now.ToUniversalTime();
            var durableUpdated = ValidateUtc(job.UpdatedUtc, nameof(job.UpdatedUtc));
            if (effectiveNow < durableUpdated) effectiveNow = durableUpdated;
            var interrupted = PrepareTransition(job, _stateMachine.Transition(job, JobStatus.Interrupted));
            interrupted = interrupted with
            {
                UpdatedUtc = JobTimestamp.FormatUtc(effectiveNow),
                ArchivedUtc = JobTimestamp.FormatUtc(effectiveNow),
                FailureCategory = job.CancellationRequested ? JobFailureCategory.Cancellation : JobFailureCategory.Infrastructure
            };
            ValidateFailureCategory(interrupted);
            UpdateTransition(connection, transaction, interrupted);
            changed.Add(interrupted);
        }
        transaction.Commit();
        return changed;
    }

    public IReadOnlyList<JobRecord> ListInterruptedInfrastructure()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSql + " WHERE Status = 'interrupted' AND FailureCategory = 'infrastructure' " +
            "ORDER BY Attempt, JobId;";
        using var reader = command.ExecuteReader();
        var records = new List<JobRecord>();
        while (reader.Read()) records.Add(Read(reader));
        return records;
    }

    public JobRecord ExhaustInterruptedInfrastructure(string jobId, long expectedVersion, DateTimeOffset now)
        => ExhaustInterruptedInfrastructure(jobId, expectedVersion, now, out _);

    public JobRecord ExhaustInterruptedInfrastructure(string jobId, long expectedVersion, DateTimeOffset now,
        out bool finalized)
    {
        finalized = false;
        try
        {
            return ExhaustInterruptedInfrastructureCore(jobId, expectedVersion, now, out finalized);
        }
        catch (SqliteException exception) when (SqliteConnections.IsBusy(exception))
        {
            var observed = ReadAfterBusy(jobId);
            if (observed is not null && IsExhaustedInfrastructure(observed)) return observed;
            throw;
        }
    }

    private JobRecord? ReadAfterBusy(string jobId)
    {
        const int maxObservations = 40;
        for (var attempt = 0; attempt < maxObservations; attempt++)
        {
            JobRecord? observed;
            try
            {
                observed = Get(jobId);
            }
            catch (SqliteException exception) when (SqliteConnections.IsBusy(exception))
            {
                if (attempt == maxObservations - 1) throw;
                Thread.Sleep(25);
                continue;
            }

            if (observed is null || IsExhaustedInfrastructure(observed) ||
                observed.Status != JobStatus.Interrupted)
                return observed;

            Thread.Sleep(25);
        }

        return Get(jobId);
    }

    private JobRecord ExhaustInterruptedInfrastructureCore(string jobId, long expectedVersion, DateTimeOffset now,
        out bool finalized)
    {
        finalized = false;
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var current = ReadRequired(connection, transaction, jobId);
        if (IsExhaustedInfrastructure(current)) return current;
        EnsureVersion(current, expectedVersion);
        if (current.Status != JobStatus.Interrupted || current.FailureCategory != JobFailureCategory.Infrastructure ||
            current.Attempt < 3)
            throw new InvalidOperationException("Only an exhausted infrastructure interruption may be finalized.");
        var effectiveNow = now.ToUniversalTime();
        var durableUpdated = ValidateUtc(current.UpdatedUtc, nameof(current.UpdatedUtc));
        if (effectiveNow < durableUpdated) effectiveNow = durableUpdated;
        var changed = current with
        {
            Status = JobStatus.Failed,
            ResultJson = current.ResultJson ?? "{\"failure\":\"infrastructure-retry-exhausted\"}",
            FailureCategory = JobFailureCategory.Infrastructure,
            UpdatedUtc = JobTimestamp.FormatUtc(effectiveNow),
            ArchivedUtc = JobTimestamp.FormatUtc(effectiveNow),
            Version = current.Version + 1
        };
        ValidateFailureCategory(changed);
        UpdateTransition(connection, transaction, changed);
        transaction.Commit();
        finalized = true;
        return changed;
    }

    private static bool IsExhaustedInfrastructure(JobRecord job) =>
        job.Status == JobStatus.Failed && job.FailureCategory == JobFailureCategory.Infrastructure &&
        job.ResultJson == "{\"failure\":\"infrastructure-retry-exhausted\"}";

    public IReadOnlyList<JobRecord> ListArchived(DateTimeOffset? before = null)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSql + " WHERE ArchivedUtc IS NOT NULL ORDER BY ArchivedUtc;";
        using var reader = command.ExecuteReader();
        var records = new List<JobRecord>();
        while (reader.Read()) records.Add(Read(reader));
        if (before is null) return records;
        var cutoff = before.Value.ToUniversalTime();
        return records.Where(record => ValidateUtc(record.ArchivedUtc!, nameof(record.ArchivedUtc)) <= cutoff).ToArray();
    }

    public IReadOnlyList<JobRecord> ListEligibleArchived(ArchivePolicy policy)
    {
        var all = ListAll();
        var beyondCap = BeyondRetainedCount(all, policy);
        return all.Where(record => IsEligibleArchive(record, all, beyondCap)).ToArray();
    }

    public int PurgeArchived(ArchivePolicy policy)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var all = ReadAll(connection, transaction);
        var beyondCap = BeyondRetainedCount(all, policy);
        var candidates = all.Where(record => IsEligibleArchive(record, all, beyondCap)).ToArray();
        var count = 0;
        foreach (var candidate in candidates)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM Jobs WHERE JobId = $id AND Version = $version;";
            command.Parameters.AddWithValue("$id", candidate.JobId);
            command.Parameters.AddWithValue("$version", candidate.Version);
            count += command.ExecuteNonQuery();
        }
        BeforeAssessmentBindingRepository.Prune(connection, transaction);
        transaction.Commit();
        foreach (var candidate in candidates)
            SIL.Motif.Host.PanGloss.PanGlossInvocationStore.Remove(candidate.JobId, candidate.ProjectKey);
        // Under the write lock, so no job can be stored between reading which files are named and deleting the rest.
        using (var sweep = connection.BeginTransaction())
        {
            JobWordLists.RemoveUnreferenced(_database, ReadAll(connection, sweep).Select(record => record.InputJson),
                _clock.GetUtcNow().UtcDateTime);
            sweep.Commit();
        }
        return count;
    }

    private IReadOnlyList<JobRecord> ListAll()
    {
        using var connection = _database.OpenConnection();
        return ReadAll(connection, null);
    }

    private static IReadOnlyList<JobRecord> ReadAll(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = SelectSql + ";";
        using var reader = command.ExecuteReader();
        var records = new List<JobRecord>();
        while (reader.Read()) records.Add(Read(reader));
        return records;
    }

    // A live later attempt keeps its earlier one; pinned by JobArchiveCapTests.LiveLaterAttemptKeepsEarlier
    private static bool IsEligibleArchive(JobRecord record, IReadOnlyList<JobRecord> all, ISet<string> beyondCap)
    {
        if (!JobStateMachine.IsTerminal(record.Status) || !beyondCap.Contains(record.JobId)) return false;
        return !all.Any(later => later.LogicalJobId == record.LogicalJobId && later.Attempt > record.Attempt &&
            (!JobStateMachine.IsTerminal(later.Status) || !beyondCap.Contains(later.JobId)));
    }

    /// <summary>The job ids ranked past the retained count, most recently archived first.</summary>
    private static ISet<string> BeyondRetainedCount(IReadOnlyList<JobRecord> all, ArchivePolicy policy) =>
        all.Where(record => JobStateMachine.IsTerminal(record.Status))
            .OrderByDescending(record => ValidateUtc(record.ArchivedUtc!, nameof(record.ArchivedUtc)))
            .ThenBy(record => record.JobId, StringComparer.Ordinal)
            .Skip(policy.RetainedCount)
            .Select(record => record.JobId)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Deletes one terminal job from the archive and releases any pin it owns.</summary>
    /// <param name="jobId">The id of the terminal job to delete.</param>
    public void DeleteArchived(string jobId)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        DeleteArchived(connection, transaction, jobId);
        transaction.Commit();
        TrialScratchRetention.TrySweepReviewInputs(_database);
    }

    /// <summary>Deletes one terminal job and releases its pin inside the caller's transaction.</summary>
    /// <param name="connection">The open connection that owns <paramref name="transaction"/>.</param>
    /// <param name="transaction">The transaction that includes this job deletion.</param>
    /// <param name="jobId">The id of the terminal job to delete.</param>
    internal void DeleteArchived(SqliteConnection connection, SqliteTransaction transaction, string jobId)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        var current = ReadRequired(connection, transaction, jobId);
        if (!JobStateMachine.IsTerminal(current.Status))
            throw new InvalidOperationException("Only terminal jobs may be deleted from the archive.");
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM Jobs WHERE JobId = $id AND Version = $version;";
        command.Parameters.AddWithValue("$id", jobId);
        command.Parameters.AddWithValue("$version", current.Version);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("The job changed concurrently; reload it before deleting.");
        BeforeAssessmentBindingRepository.Prune(connection, transaction);
        SIL.Motif.Host.PanGloss.PanGlossInvocationStore.Remove(jobId, current.ProjectKey);
    }

    public JobRecord Retry(string terminalJobId, string? newJobId = null)
    {
        var current = GetRequired(terminalJobId);
        return Retry(terminalJobId, current.Version, newJobId);
    }

    private const string ApplyJobKind = "apply";

    private JobRecord Normalize(JobRecord requested)
    {
        if (string.IsNullOrWhiteSpace(requested.JobId)) throw new ArgumentException("A job id is required.");
        if (string.IsNullOrWhiteSpace(requested.ProjectKey)) throw new ArgumentException("A project key is required.");
        var kind = requested.Kind.Trim();
        if (kind.Length == 0) throw new ArgumentException("A job kind is required.");
        if (string.Equals(kind, ApplyJobKind, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Apply is synchronous and cannot be represented as a queued job.");
        if (requested.Status != JobStatus.Queued) throw new ArgumentException("New jobs must start queued.");
        if (requested.Attempt < 1) throw new ArgumentOutOfRangeException(nameof(requested.Attempt));
        if (requested.Version != 0) throw new ArgumentException("New jobs must start at version zero.");
        if (requested.ResultJson is not null || requested.ProgressJson is not null || requested.CancellationRequested ||
            requested.DryRunPublished || requested.DryRunJson is not null)
            throw new ArgumentException("A new queued job cannot contain execution state.");
        if (requested.FailureCategory != JobFailureCategory.None || requested.ArchivedUtc is not null)
            throw new ArgumentException("A new queued job cannot contain terminal state.");
        if (requested.NotBeforeUtc is not null && requested.Attempt == 1)
            throw new ArgumentException("An ordinary queued job cannot contain a retry not-before timestamp.");
        JobJson.ValidateStructured(requested.InputJson, nameof(requested.InputJson));
        var created = ValidateUtc(requested.CreatedUtc, nameof(requested.CreatedUtc));
        var updated = ValidateUtc(requested.UpdatedUtc, nameof(requested.UpdatedUtc));
        if (created > updated) throw new ArgumentException("CreatedUtc must not be later than UpdatedUtc.");
        var lineage = string.IsNullOrWhiteSpace(requested.LineageId) ? requested.JobId : requested.LineageId;
        return requested with
        {
            Kind = kind,
            LineageId = lineage,
            CreatedUtc = JobTimestamp.FormatUtc(created),
            UpdatedUtc = JobTimestamp.FormatUtc(updated),
            NotBeforeUtc = requested.NotBeforeUtc is null
                ? null : JobTimestamp.FormatUtc(ValidateUtc(requested.NotBeforeUtc, nameof(requested.NotBeforeUtc)))
        };
    }

    private static void Insert(SqliteConnection connection, SqliteTransaction transaction, JobRecord record)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO Jobs
                (JobId, ProjectKey, Kind, Status, Attempt, LineageId, ResultJson, ProgressJson,
                 CancellationRequested, CreatedUtc, UpdatedUtc, Version, DryRunPublished, FailureCategory,
                 NotBeforeUtc, ArchivedUtc, TrialProposalId, TrialSample)
            VALUES ($id, $project, $kind, $status, $attempt, $lineage, $result, $progress,
                    $cancel, $created, $updated, $version, $published, $failure, $notBefore, $archived,
                    $trialProposal, $trialSample);
            INSERT INTO JobPayloads (JobId, InputJson, DryRunJson) VALUES ($id, $input, $dryrun);
            """;
        AddParameters(command, record);
        var (trialProposal, trialSample) = TrialFacts(record);
        command.Parameters.AddWithValue("$trialProposal", (object?)trialProposal ?? DBNull.Value);
        command.Parameters.AddWithValue("$trialSample", (object?)trialSample ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// The two facts a Trial read selects by, taken from the input once when the job is stored so that listing or
    /// evicting Trial jobs never has to look inside their inputs: the Proposal the Trial measures and its sample kind.
    /// Both are null for any other kind of job and for an input that does not carry them.
    /// </summary>
    internal static (string? ProposalId, string? Sample) TrialFacts(JobRecord record)
    {
        if (record.Kind != TrialJobHandler.TrialKind) return (null, null);
        try
        {
            using var input = JsonDocument.Parse(record.InputJson);
            if (input.RootElement.ValueKind != JsonValueKind.Object) return (null, null);
            var sample = input.RootElement.TryGetProperty("sample", out var kind) && kind.ValueKind == JsonValueKind.String
                ? kind.GetString() : null;
            return (ProposalRevisionReference.ProposalIdOf(record.InputJson), sample);
        }
        catch (JsonException) { return (null, null); }
    }

    private static void UpdateTransition(SqliteConnection connection, SqliteTransaction transaction, JobRecord record)
    {
        ExecuteConcurrencyUpdate(connection, transaction, record,
            "Status = $status, ResultJson = $result, FailureCategory = $failure, ArchivedUtc = $archived, " +
            "NotBeforeUtc = $notBefore, UpdatedUtc = $updated, Version = $version");
    }

    private static void UpdateCancellation(SqliteConnection connection, SqliteTransaction transaction, JobRecord record) =>
        ExecuteConcurrencyUpdate(connection, transaction, record,
            "CancellationRequested = $cancel, ProgressJson = $progress, UpdatedUtc = $updated, Version = $version");

    private static void UpdateProgressRow(SqliteConnection connection, SqliteTransaction transaction, JobRecord record) =>
        ExecuteConcurrencyUpdate(connection, transaction, record,
            "ProgressJson = $progress, UpdatedUtc = $updated, Version = $version");

    private static void UpdateDryRunRow(SqliteConnection connection, SqliteTransaction transaction, JobRecord record)
    {
        ExecuteConcurrencyUpdate(connection, transaction, record,
            "DryRunPublished = $published, UpdatedUtc = $updated, Version = $version");
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE JobPayloads SET DryRunJson = $dryrun WHERE JobId = $id;";
        command.Parameters.AddWithValue("$id", record.JobId);
        command.Parameters.AddWithValue("$dryrun", (object?)record.DryRunJson ?? DBNull.Value);
        if (command.ExecuteNonQuery() != 1) throw new InvalidDataException("The job's payload row is missing.");
    }

    /// <summary>
    /// The SQL expression for one job's input document, read from its payload row. Use it only where a statement
    /// must look inside the input; a statement that reads whole jobs joins <c>JobPayloads</c> instead.
    /// </summary>
    /// <param name="jobIdExpression">The job's id as the statement names it, such as <c>Jobs.JobId</c> or <c>j.JobId</c>.</param>
    internal static string InputJsonOf(string jobIdExpression) =>
        "(SELECT JobPayloads.InputJson FROM JobPayloads WHERE JobPayloads.JobId = " + jobIdExpression + ")";

    /// <summary><see cref="InputJsonOf"/> for a statement whose job table is named <c>Jobs</c>.</summary>
    internal const string InputOfJobsRow = "(SELECT JobPayloads.InputJson FROM JobPayloads WHERE JobPayloads.JobId = Jobs.JobId)";

    private static void ExecuteConcurrencyUpdate(SqliteConnection connection, SqliteTransaction transaction,
        JobRecord record, string assignments)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"UPDATE Jobs SET {assignments} WHERE JobId = $id AND Version = $expected;";
        AddParameters(command, record);
        command.Parameters.AddWithValue("$expected", record.Version - 1);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("The job changed concurrently; reload it before writing.");
    }

    internal static readonly string SelectSql = "SELECT JobId, ProjectKey, Kind, Status, Attempt, LineageId, InputJson, ResultJson, ProgressJson, DryRunJson, " +
        "CancellationRequested, CreatedUtc, UpdatedUtc, Version, DryRunPublished, FailureCategory, NotBeforeUtc, ArchivedUtc, " +
        "OwnerId, ClaimToken, LeaseUntilUtc, HeartbeatUtc FROM Jobs JOIN JobPayloads USING (JobId)";

    // One column appended to SelectSql; QueueOrderOrdinal below is where Read()'s own columns end.
    private static readonly string SelectSqlWithQueueOrder = SelectSql.Replace(" FROM Jobs ", ", QueueOrder FROM Jobs ");
    private const int QueueOrderOrdinal = 22;

    private static JobRecord ReadRequired(SqliteConnection connection, SqliteTransaction transaction, string jobId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = SelectSql + " WHERE JobId = $id;";
        command.Parameters.AddWithValue("$id", jobId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new KeyNotFoundException($"Job '{jobId}' was not found.");
        return Read(reader);
    }

    private static JobRecord? ReadOptional(SqliteConnection connection, SqliteTransaction transaction, string jobId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = SelectSql + " WHERE JobId = $id;";
        command.Parameters.AddWithValue("$id", jobId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    private JobRecord GetRequired(string jobId) => Get(jobId) ?? throw new KeyNotFoundException($"Job '{jobId}' was not found.");

    // dryRunOmitted: the select left the Dry Run text out, so a published job reads with none and still validates.
    internal static JobRecord Read(SqliteDataReader reader, bool dryRunOmitted = false)
    {
        try
        {
            var jobId = reader.GetString(0);
            var projectKey = reader.GetString(1);
            var kind = reader.GetString(2);
            var status = JobStatusJson.Parse(reader.GetString(3));
            var attempt = reader.GetInt32(4);
            var lineage = reader.GetString(5);
            var input = reader.GetString(6);
            var result = reader.IsDBNull(7) ? null : reader.GetString(7);
            var progress = reader.IsDBNull(8) ? null : reader.GetString(8);
            var dryRun = reader.IsDBNull(9) ? null : reader.GetString(9);
            var cancellation = ReadBoolean(reader, 10, "CancellationRequested");
            var created = reader.GetString(11);
            var updated = reader.GetString(12);
            var version = reader.GetInt64(13);
            var published = ReadBoolean(reader, 14, "DryRunPublished");
            var failure = JobFailureCategoryJson.Parse(reader.GetString(15));
            var notBefore = reader.IsDBNull(16) ? null : reader.GetString(16);
            var archived = reader.IsDBNull(17) ? null : reader.GetString(17);
            var owner = reader.IsDBNull(18) ? null : reader.GetString(18);
            var claimToken = reader.IsDBNull(19) ? null : reader.GetString(19);
            var leaseUntil = reader.IsDBNull(20) ? null : reader.GetString(20);
            var heartbeat = reader.IsDBNull(21) ? null : reader.GetString(21);
            ValidatePersisted(jobId, projectKey, kind, status, attempt, lineage, input, result, progress,
                dryRunOmitted && published ? "{}" : dryRun, cancellation, created, updated, version, published, failure, notBefore, archived);
            return new JobRecord(jobId, projectKey, kind, status, attempt, input, result, created, updated,
                progress, lineage, cancellation, version, published, dryRun, failure, notBefore, archived,
                owner, claimToken, leaseUntil, heartbeat);
        }
        catch (InvalidDataException) { throw; }
        catch (Exception exception) when (exception is FormatException or ArgumentException or InvalidOperationException or
            InvalidCastException or OverflowException or JsonException)
        {
            throw new InvalidDataException("The persisted job row is malformed.", exception);
        }
    }

    private static bool ReadBoolean(SqliteDataReader reader, int ordinal, string name)
    {
        var value = reader.GetInt64(ordinal);
        if (value is not 0 and not 1) throw new InvalidDataException($"Job {name} must be 0 or 1.");
        return value == 1;
    }

    private static void ValidatePersisted(string jobId, string projectKey, string kind, JobStatus status, int attempt,
        string lineage, string input, string? result, string? progress, string? dryRun, bool cancellation,
        string created, string updated, long version, bool published, JobFailureCategory failure,
        string? notBefore, string? archived)
    {
        if (string.IsNullOrWhiteSpace(jobId) || string.IsNullOrWhiteSpace(projectKey) || string.IsNullOrWhiteSpace(lineage) ||
            string.IsNullOrWhiteSpace(kind) || !string.Equals(kind, kind.Trim(), StringComparison.Ordinal) ||
            string.Equals(kind, ApplyJobKind, StringComparison.OrdinalIgnoreCase) || attempt < 1 || version < 0)
            throw new InvalidDataException("The persisted job identity or lifecycle fields are malformed.");
        JobJson.ValidateStructured(input, nameof(input));
        if (result is not null) JobJson.ValidateStructured(result, nameof(result));
        if (progress is not null) JobJson.ValidateStructured(progress, nameof(progress));
        if (dryRun is not null) JobJson.ValidateStructured(dryRun, nameof(dryRun));
        var createdUtc = ValidateUtc(created, nameof(created));
        var updatedUtc = ValidateUtc(updated, nameof(updated));
        if (createdUtc > updatedUtc) throw new InvalidDataException("CreatedUtc must not be later than UpdatedUtc.");
        var notBeforeUtc = notBefore is null ? (DateTimeOffset?)null : ValidateUtc(notBefore, nameof(notBefore));
        if (notBeforeUtc is not null && notBeforeUtc < createdUtc)
            throw new InvalidDataException("Not-before cannot precede retry creation.");
        var archivedUtc = archived is null ? (DateTimeOffset?)null : ValidateUtc(archived, nameof(archived));
        if (JobStateMachine.IsTerminal(status) != (archived is not null))
            throw new InvalidDataException("Terminal job archive timestamp is inconsistent with status.");
        if (published != (dryRun is not null)) throw new InvalidDataException("Dry Run publication fields disagree.");
        if ((status is JobStatus.CompletedDryRunOnly or JobStatus.CompletedWithAssessmentFailure) && !published)
            throw new InvalidDataException("Assessment outcome lacks a published Dry Run.");
        if (!JobStateMachine.IsTerminal(status) && result is not null)
            throw new InvalidDataException("A nonterminal job cannot contain a result.");
        if (cancellation && status is JobStatus.Completed or JobStatus.CompletedDryRunOnly or
            JobStatus.CompletedWithAssessmentFailure or JobStatus.Failed)
            throw new InvalidDataException("A cancellation-requested job cannot have a successful or failed terminal status.");
        if (status == JobStatus.Cancelled && published && result != "{\"assessmentDisposition\":\"cancelled\"}")
            throw new InvalidDataException("Cancelled published Dry Run lacks its canonical Assessment disposition.");
        if (status == JobStatus.Queued && (result is not null || progress is not null || published))
            throw new InvalidDataException("Queued job contains execution state.");
        if (!JobStateMachine.IsTerminal(status) && failure != JobFailureCategory.None)
            throw new InvalidDataException("A nonterminal job cannot contain a failure category.");
        if (status is JobStatus.Completed or JobStatus.CompletedDryRunOnly or JobStatus.CompletedWithAssessmentFailure &&
            failure != JobFailureCategory.None)
            throw new InvalidDataException("Successful terminal jobs cannot contain a failure category.");
        if (status == JobStatus.Cancelled && failure != JobFailureCategory.Cancellation)
            throw new InvalidDataException("Cancelled jobs must contain a cancellation category.");
        if (status == JobStatus.Failed && failure == JobFailureCategory.None)
            throw new InvalidDataException("Failed jobs must contain a failure category.");
        if (status == JobStatus.Interrupted && failure is not (JobFailureCategory.Infrastructure or JobFailureCategory.Cancellation))
            throw new InvalidDataException("Interrupted jobs must contain an interruption category.");
        if (notBefore is not null && (status != JobStatus.Queued || attempt <= 1 || failure != JobFailureCategory.None))
            throw new InvalidDataException("Not-before is reserved for queued retry attempts.");
        if (archivedUtc is not null && archivedUtc < updatedUtc)
            throw new InvalidDataException("Archive time must not precede the durable update time.");
    }

    private static void AddParameters(SqliteCommand command, JobRecord record)
    {
        command.Parameters.AddWithValue("$id", record.JobId);
        command.Parameters.AddWithValue("$project", record.ProjectKey);
        command.Parameters.AddWithValue("$kind", record.Kind);
        command.Parameters.AddWithValue("$status", JobStatusJson.ToWire(record.Status));
        command.Parameters.AddWithValue("$attempt", record.Attempt);
        command.Parameters.AddWithValue("$lineage", record.LogicalJobId);
        command.Parameters.AddWithValue("$input", record.InputJson);
        command.Parameters.AddWithValue("$result", (object?)record.ResultJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$progress", (object?)record.ProgressJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$dryrun", (object?)record.DryRunJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$cancel", record.CancellationRequested ? 1 : 0);
        command.Parameters.AddWithValue("$created", record.CreatedUtc);
        command.Parameters.AddWithValue("$updated", record.UpdatedUtc);
        command.Parameters.AddWithValue("$version", record.Version);
        command.Parameters.AddWithValue("$published", record.DryRunPublished ? 1 : 0);
        command.Parameters.AddWithValue("$failure", JobFailureCategoryJson.ToWire(record.FailureCategory));
        command.Parameters.AddWithValue("$notBefore", (object?)record.NotBeforeUtc ?? DBNull.Value);
        command.Parameters.AddWithValue("$archived", (object?)record.ArchivedUtc ?? DBNull.Value);
    }

    private static void EnsureVersion(JobRecord current, long expectedVersion)
    {
        if (current.Version != expectedVersion)
            throw new InvalidOperationException("The job changed concurrently; reload it before writing.");
    }

    private static DateTimeOffset ValidateUtc(string value, string name)
    {
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ||
            parsed.Offset != TimeSpan.Zero || !(value.EndsWith("Z", StringComparison.Ordinal) || value.EndsWith("+00:00", StringComparison.Ordinal)))
            throw new ArgumentException("Job timestamps must be valid UTC timestamps.", name);
        return parsed;
    }

    private static JobRecord PrepareTransition(JobRecord current, JobRecord changed)
    {
        if (!JobStateMachine.IsTerminal(changed.Status))
            return changed with { NotBeforeUtc = changed.Status == JobStatus.Queued ? changed.NotBeforeUtc : null };
        var category = changed.Status == JobStatus.Cancelled ? JobFailureCategory.Cancellation :
            changed.Status == JobStatus.Failed && changed.FailureCategory == JobFailureCategory.None
                ? JobFailureCategory.Unknown : changed.FailureCategory;
        return changed with { FailureCategory = category, NotBeforeUtc = null, ArchivedUtc = changed.ArchivedUtc ?? changed.UpdatedUtc };
    }

    private static void ValidateFailureCategory(JobRecord record)
    {
        if (!JobStateMachine.IsTerminal(record.Status) && record.FailureCategory != JobFailureCategory.None)
            throw new ArgumentException("Only terminal jobs may record a failure category.");
        if (record.Status is JobStatus.Completed or JobStatus.CompletedDryRunOnly or JobStatus.CompletedWithAssessmentFailure &&
            record.FailureCategory != JobFailureCategory.None)
            throw new ArgumentException("Successful terminal jobs cannot record a failure category.");
        if (record.Status == JobStatus.Cancelled && record.FailureCategory != JobFailureCategory.Cancellation)
            throw new ArgumentException("Cancelled jobs must record cancellation.");
        if (record.Status == JobStatus.Interrupted && record.FailureCategory is not
            (JobFailureCategory.Infrastructure or JobFailureCategory.Cancellation))
            throw new ArgumentException("Interrupted jobs must record infrastructure or cancellation.");
        if (record.Status == JobStatus.Failed && record.FailureCategory == JobFailureCategory.None)
            throw new ArgumentException("Failed jobs must record a failure category.");
        if (record.NotBeforeUtc is not null &&
            (record.Status != JobStatus.Queued || record.Attempt <= 1 || record.FailureCategory != JobFailureCategory.None))
            throw new ArgumentException("Not-before is reserved for queued retry attempts.");
    }
}

/// <summary>One job together with the <c>QueueOrder</c> it was read under.</summary>
public readonly record struct JobQueueEntry(JobRecord Job, double QueueOrder);

/// <summary>A Trial was to be queued for a Proposal or Draft that no longer exists.</summary>
public sealed class TrialProposalGoneException(string proposalId, string? draftName)
    : Exception(draftName is null
        ? $"Proposal '{proposalId}' no longer exists."
        : $"Draft '{draftName}' of Proposal '{proposalId}' no longer exists.");
