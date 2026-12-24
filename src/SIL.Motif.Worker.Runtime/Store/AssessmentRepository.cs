using System.Globalization;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Host.Output;

namespace SIL.Motif.Worker.Store;

/// <summary>Previously selected Assessment evidence is no longer in the store.</summary>
public sealed class AssessmentExpiredException(string id)
    : Exception($"Assessment '{id}' is no longer available. Refresh the evidence and try again.");

/// <summary>
/// Durable Assessment storage: one immutable measurement per row, plus the project's single pointer to
/// its current Assessment. Callers use this seam without depending on the normalized detail tables.
/// </summary>
public interface IAssessmentRepository
{
    /// <summary>
    /// Records one Assessment together with its words and analyses, in one transaction — a half-written
    /// Assessment must never be observable. Assessments are immutable (ADR 0020 decision 2): recording
    /// under an id that already exists is a genuine primary-key collision, not an upsert.
    /// </summary>
    void Record(NewAssessmentRecord assessment);

    /// <summary>Records every kind from one invocation atomically, including its shared evidence.</summary>
    void RecordBatch(IReadOnlyList<NewAssessmentRecord> assessments);

    /// <summary>
    /// Records every kind from a claimed Trial and completes its job in one transaction while the claim remains active.
    /// </summary>
    /// <param name="assessments">The complete Assessment batch produced by the Trial.</param>
    /// <param name="jobId">The Trial job row whose claim authorises publication.</param>
    /// <param name="claimToken">The token captured when this runner claimed the job.</param>
    /// <param name="completionJson">The Trial result that names the recorded Assessment ids.</param>
    /// <exception cref="OperationCanceledException">
    /// The job is cancelled, terminal, or no longer held by this claim.
    /// </exception>
    void RecordBatchForClaim(IReadOnlyList<NewAssessmentRecord> assessments, string jobId, string claimToken,
        string completionJson);

    /// <summary>Gets one Assessment, with its full word and analysis detail, by id.</summary>
    /// <exception cref="KeyNotFoundException">No Assessment is recorded under this id.</exception>
    AssessmentRecord Get(string assessmentId);

    /// <summary>
    /// Lists Assessment headers recorded against one Proposal, oldest first. Word and analysis detail is
    /// omitted — call <see cref="Get"/> for one Assessment's full content.
    /// </summary>
    IReadOnlyList<AssessmentRecord> ListByProposal(CanonicalId proposalId);

    /// <summary>Lists Assessment headers for one Proposal revision, oldest first.</summary>
    IReadOnlyList<AssessmentRecord> ListByProposalAndDigest(CanonicalId proposalId, string intentDigest);

    /// <summary>
    /// Lists Assessment headers of one kind, oldest first. Word and analysis detail is omitted — call
    /// <see cref="Get"/> for one Assessment's full content.
    /// </summary>
    IReadOnlyList<AssessmentRecord> ListByKind(string kind);

    /// <summary>
    /// Lists Baseline Assessments of one kind — rows whose <see cref="AssessmentRecord.ProposalId"/> is
    /// <c>null</c>, meaning they measured the project itself rather than a candidate Proposal — oldest
    /// first, so the newest is last. Unlike <see cref="ListByKind"/>, word and analysis detail is already
    /// populated: this is the stored evidence a Selection composer reads to find what a previous run
    /// failed or timed out on. It returns that evidence exactly as recorded and derives nothing from it —
    /// deciding what to retry is the composer's job, never this repository's.
    /// </summary>
    IReadOnlyList<AssessmentRecord> ListBaselineAssessments(string kind);

    /// <summary>Gets the newest complete Baseline Assessment matching a token and exact Selection content.</summary>
    AssessmentRecord? FindLatestBaselineAssessment(
        string kind, string baselineToken, string selectionSha256, IReadOnlyList<string> selectionWords);

    /// <summary>Reads one current Baseline Assessment, or the named Assessments, for selected word forms only.</summary>
    IReadOnlyList<AssessmentRecord> ReadBaselineAssessmentWords(
        string kind, string baselineToken, IReadOnlyList<string>? assessmentIds, IReadOnlyCollection<string> wordForms);

    /// <summary>
    /// Promotes one Assessment to be the project's current Assessment (ADR 0020 decision 2): a pointer
    /// the project holds, not a state the Assessment carries.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No Assessment is recorded under this id.</exception>
    void PromoteToCurrent(string assessmentId);

    /// <summary>Gets the project's current Assessment, or <c>null</c> when none has been promoted yet.</summary>
    /// <exception cref="InvalidDataException">The pointer names an Assessment that is no longer recorded.</exception>
    AssessmentRecord? GetCurrent();

    /// <summary>
    /// Deletes the Assessments recorded against one Proposal that nothing else still needs, except
    /// <paramref name="exceptAssessmentId"/> (ADR 0020's Trial amendment). A
    /// promoted candidate must always be named here by its exact id: this call, not the order it runs in relative
    /// to promotion, is what keeps it out of the sweep. An Assessment a Report cites, a pin or retained invocation
    /// holds, that is current, or that a surviving Assessment replaces is kept, and no surviving row is rewritten.
    /// </summary>
    void DeleteByProposal(CanonicalId proposalId, string? exceptAssessmentId);
}

internal sealed class TrialPublicationOutcomeUnknownException : IOException
{
    public TrialPublicationOutcomeUnknownException(string jobId, Exception commitException,
        IReadOnlyList<Exception> cleanupExceptions, Exception readBackException)
        : base($"The Trial publication commit for job '{jobId}' could not be confirmed. " +
            $"Commit error: {commitException.Message} Cleanup errors: {string.Join(" | ", cleanupExceptions.Select(error => error.Message))} " +
            $"Read-back error: {readBackException.Message}",
            new AggregateException([commitException, .. cleanupExceptions, readBackException]))
    {
    }
}

internal interface ITrialPublicationStorageBoundary
{
    /// <summary>Commits the transaction that completes a Trial and inserts its Assessments.</summary>
    void Commit(SqliteTransaction transaction);

    /// <summary>Releases the transaction after a publication attempt.</summary>
    void DisposeTransaction(SqliteTransaction transaction);

    /// <summary>Closes the connection before the independent outcome read-back.</summary>
    void CloseConnection(SqliteConnection connection);

    /// <summary>Releases the publication connection.</summary>
    void DisposeConnection(SqliteConnection connection);

    /// <summary>Reads the job outcome after the publication connection has been released.</summary>
    JobRecord? ReadBack(Func<JobRecord?> readBack);
}

internal sealed class SqliteTrialPublicationStorageBoundary : ITrialPublicationStorageBoundary
{
    /// <summary>The production boundary over the pinned SQLite provider.</summary>
    internal static SqliteTrialPublicationStorageBoundary Instance { get; } = new();

    /// <summary>Commits the SQLite transaction.</summary>
    public void Commit(SqliteTransaction transaction) => transaction.Commit();

    /// <summary>Disposes the SQLite transaction.</summary>
    public void DisposeTransaction(SqliteTransaction transaction) => transaction.Dispose();

    /// <summary>Closes the SQLite connection.</summary>
    public void CloseConnection(SqliteConnection connection) => connection.Close();

    /// <summary>Disposes the SQLite connection.</summary>
    public void DisposeConnection(SqliteConnection connection) => connection.Dispose();

    /// <summary>Reads the saved job through a separate repository connection.</summary>
    public JobRecord? ReadBack(Func<JobRecord?> readBack) => readBack();
}

/// <summary>
/// One Assessment ready to record: its identity, Assessor, kind, scope and digests, and the words and
/// analyses it produced. Word measurements use null <see cref="ProposalId"/> and <see cref="ProposalIntentDigest"/>
/// for a Baseline run. Phonology material names its Baseline source explicitly and may retain the authored
/// revision's supporting Proposal association, with no candidate intent digest.
/// An unfinalized Draft uses its normalized content digest in <see cref="ProposalIntentDigest"/>;
/// Finalize of unchanged content has the same evidence identity.
/// </summary>
public sealed record NewAssessmentRecord(
    string AssessmentId,
    CanonicalId? ProposalId,
    string? ProposalIntentDigest,
    string Assessor,
    string Kind,
    string ScopeJson,
    string ScopeDigest,
    AssessmentSubject Subject,
    string BaselineToken,
    string? OutcomeDigest,
    string? SemanticDigest,
    string GrammarSourceSha256,
    string? ModelFingerprint,
    string? Pipeline,
    int? DiagnosticCount,
    AssessmentRecordMaterial Material,
    string? SavedUtc = null)
{
    public string? ReplacesAssessmentId { get; init; }
    public string? BaseAssessmentId { get; init; }

    /// <summary>Stored in full instead when more than a quarter of its rows differ from the base.</summary>
    public bool FullWhenMostlyChanged { get; init; }

    /// <summary>Stored in full instead when the base has a word these rows do not.</summary>
    public bool FullUnlessBaseCovered { get; init; }

    public IReadOnlyList<AssessedWord> Words => RequireWordMaterial().Rows;
    public BatchInvocationEvidence? Invocation => RequireWordMaterial().Invocation;
    public Selection Selection => ((AssessmentSubject.Words)Subject).Selection;

    public AssessmentRecordMaterial.Words RequireWordMaterial() => Material as AssessmentRecordMaterial.Words
        ?? throw new InvalidOperationException("This operation requires Words material.");
}

/// <summary>The immutable subject and identity, with explicitly unloaded or subject-specific detail.</summary>
public sealed record AssessmentRecord(
    string AssessmentId,
    CanonicalId? ProposalId,
    string? ProposalIntentDigest,
    string Assessor,
    string Kind,
    string ScopeJson,
    string ScopeDigest,
    AssessmentSubject Subject,
    string BaselineToken,
    string? OutcomeDigest,
    string? SemanticDigest,
    string GrammarSourceSha256,
    string? ModelFingerprint,
    string? Pipeline,
    int? DiagnosticCount,
    string SavedUtc,
    AssessmentRecordDetails Details)
{
    public string? ReplacesAssessmentId { get; init; }
    public string? BaseAssessmentId { get; init; }

    public AssessmentSubject.Words RequireWords() => Subject as AssessmentSubject.Words
        ?? throw new InvalidOperationException("This projection requires a Words Assessment.");

    private AssessmentRecordDetails.Words? WordDetails()
    {
        RequireWords();
        return Details as AssessmentRecordDetails.Words;
    }

    public Selection Selection => RequireWords().Selection;
    public string TokeniserName => RequireWords().TokeniserName;
    public string TokeniserVersion => RequireWords().TokeniserVersion;
    public IReadOnlyList<AssessedWord>? Words => WordDetails()?.Rows;
    public BatchInvocationEvidence? Invocation => Details switch { AssessmentRecordDetails.Words w => w.Invocation,
        AssessmentRecordDetails.Unloaded u => u.Invocation, _ => null };
}

/// <summary>
/// Where a caller turns one recorded Assessment into the narrower view it actually needs — a Report's, a
/// comparison's, or a regression check's (ADR 0020's projections). Kept beside <see cref="AssessmentRecord"/>
/// itself rather than beside each narrower type: those live in <c>SIL.Motif.Host</c>, which this module
/// depends on and never the reverse, so this is the one place able to see both the row and every view of it.
/// </summary>
public static class AssessmentRecordProjections
{
    /// <summary>The material a Report is computed from — see <see cref="ReportableAssessment"/>.</summary>
    public static ReportableAssessment ToReportable(this AssessmentRecord record)
    {
        record.RequireWords();
        return new(
        record.AssessmentId, record.Assessor, record.Kind, record.ScopeJson,
        record.Selection.Name, record.Selection.Words, record.Selection.Sha256, record.GrammarSourceSha256,
        record.Words ?? Array.Empty<AssessedWord>());
    }

    /// <summary>The fields a join between two Assessments needs — see <see cref="ComparableAssessment"/>.</summary>
    public static ComparableAssessment ToComparable(this AssessmentRecord record)
    {
        record.RequireWords();
        return new(
        record.AssessmentId, record.Assessor, record.Kind, record.TokeniserName, record.TokeniserVersion,
        record.Words ?? Array.Empty<AssessedWord>(),
        record.Invocation?.ExecutableVersion, record.Invocation?.ExecutableBytesSha256,
        record.Invocation?.StoppedWordRetry is { Failure: null });
    }

    /// <summary>The <c>Correctness</c>-kind fields a regression check needs — see <see cref="CorrectnessAssessment"/>.</summary>
    public static CorrectnessAssessment ToCorrectness(this AssessmentRecord record)
    {
        record.RequireWords();
        return new(
        record.AssessmentId, record.Assessor, record.TokeniserName, record.TokeniserVersion,
        ScopeCodec.ReadTrial(record.ScopeJson, RegressionChecker.RequiredKind),
        record.Selection, record.GrammarSourceSha256, record.Words ?? Array.Empty<AssessedWord>());
    }

    /// <summary>The parsed report and Selection of an Assessment — see <see cref="StoredAssessment"/>.</summary>
    public static StoredAssessment ToStored(this AssessmentRecord record)
    {
        record.RequireWords();
        if (record.OutcomeDigest is null || record.SemanticDigest is null || record.ModelFingerprint is null ||
            record.Pipeline is null || record.DiagnosticCount is null)
            throw new InvalidOperationException(
                "This Assessment contains word evidence without an authoritative analysis report.");
        return new StoredAssessment(new AssessReport(
            record.Words ?? Array.Empty<AssessedWord>(), record.OutcomeDigest, record.SemanticDigest,
            record.GrammarSourceSha256, record.ModelFingerprint, record.Pipeline, record.DiagnosticCount.Value),
            record.Selection);
    }
}

/// <summary>Reads and writes normalized Assessment tables and the project's current-Assessment pointer.</summary>
public sealed class AssessmentRepository : IAssessmentRepository
{
    /// <summary>Maximum delta hops from a depth-0 snapshot before <see cref="PromoteToCurrent"/> compacts.</summary>
    public const int MaxDeltaDepth = 8;

    private sealed record WorkDeltaEntry(
        string Word,
        long? ParserWork,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        int? Attempts = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool AttemptsChanged = false,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        int? ElapsedMs = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool ElapsedChanged = false);

    private sealed record DeltaManifest(
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<WorkDeltaEntry>? WorkUpdates,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<string>? RemovedWords,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<string>? WordOrder,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool RestrictToSelection = false,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<string>? KeptExtras = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool ClearsEnrichment = false);

    internal readonly record struct DeltaRow(int OrdinalIndex, AssessedWord Word);

    internal sealed record AssessmentChainHop(
        string OwnerAssessmentId,
        string? BaseAssessmentId,
        byte[]? WorkDeltaBytes,
        IReadOnlyList<string> SelectionWords);

    private static readonly JsonSerializerOptions InvocationJsonOptions = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    private readonly MotifDatabase _database;
    private readonly ITrialPublicationStorageBoundary _trialPublicationStorage;

    /// <summary>Creates a repository over an already worker-owned database.</summary>
    public AssessmentRepository(MotifDatabase database)
        : this(database, SqliteTrialPublicationStorageBoundary.Instance)
    {
    }

    internal AssessmentRepository(MotifDatabase database, ITrialPublicationStorageBoundary trialPublicationStorage)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _trialPublicationStorage = trialPublicationStorage ?? throw new ArgumentNullException(nameof(trialPublicationStorage));
    }

    /// <inheritdoc />
    public void Record(NewAssessmentRecord assessment) => RecordBatch([assessment]);

    /// <inheritdoc />
    public void RecordBatch(IReadOnlyList<NewAssessmentRecord> assessments)
    {
        var headers = PrepareBatchHeaders(assessments);
        var plans = PlanDeltas(assessments);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        InsertPrepared(connection, transaction, headers, plans);
        transaction.Commit();
    }

    /// <inheritdoc />
    public void RecordBatchForClaim(IReadOnlyList<NewAssessmentRecord> assessments, string jobId, string claimToken,
        string completionJson)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            throw new ArgumentException("A job id is required.", nameof(jobId));
        if (string.IsNullOrWhiteSpace(claimToken))
            throw new ArgumentException("A claim token is required.", nameof(claimToken));
        ArgumentNullException.ThrowIfNull(completionJson);
        var headers = PrepareBatchHeaders(assessments);
        var preparedItems = PrepareBatchItemsOffLock(headers);
        using var resources = new TrialPublicationResources(_database.OpenConnection(), _trialPublicationStorage, jobId);
        var connection = resources.Connection;
        var transaction = resources.BeginTransaction(deferred: false);
        try
        {
            new JobRepository(_database).CompleteTrialForClaim(connection, transaction, jobId, claimToken,
                completionJson);
            InsertPrecomputedItems(connection, transaction, preparedItems);
        }
        catch (Exception)
        {
            try { transaction.Rollback(); }
            catch (Exception rollbackException)
            {
                resources.Report("rollback unpublished Trial transaction", rollbackException);
            }
            throw;
        }

        try
        {
            _trialPublicationStorage.Commit(transaction);
        }
        catch (Exception commitException)
        {
            var cleanupExceptions = resources.Release();
            JobRecord? observed;
            try
            {
                observed = _trialPublicationStorage.ReadBack(() => new JobRepository(_database).Get(jobId));
            }
            catch (Exception readBackException)
            {
                throw new TrialPublicationOutcomeUnknownException(jobId, commitException, cleanupExceptions,
                    readBackException);
            }

            if (observed is { Status: JobStatus.Completed, ResultJson: var result } &&
                observed.Kind == TrialJobHandler.TrialKind &&
                string.Equals(observed.ClaimToken, claimToken, StringComparison.Ordinal) &&
                string.Equals(result, completionJson, StringComparison.Ordinal))
            {
                resources.ReportConfirmedCommit(commitException, cleanupExceptions);
                return;
            }

            resources.ReportCleanup(commitException, cleanupExceptions);
            ExceptionDispatchInfo.Capture(commitException).Throw();
            throw;
        }
    }

    private sealed class TrialPublicationResources(SqliteConnection connection,
        ITrialPublicationStorageBoundary storage, string jobId) : IDisposable
    {
        private readonly List<Exception> _cleanupExceptions = [];
        private SqliteTransaction? _transaction;
        private bool _released;

        public SqliteConnection Connection { get; } = connection;

        public SqliteTransaction BeginTransaction(bool deferred)
        {
            _transaction = Connection.BeginTransaction(deferred);
            return _transaction;
        }

        public IReadOnlyList<Exception> Release()
        {
            if (_released) return _cleanupExceptions;
            _released = true;
            if (_transaction is not null)
                TryCleanup(() => storage.DisposeTransaction(_transaction));
            TryCleanup(() => storage.CloseConnection(Connection));
            TryCleanup(() => storage.DisposeConnection(Connection));
            return _cleanupExceptions;
        }

        public void Dispose()
        {
            if (_released) return;
            ReportCleanup(null, Release());
        }

        public void Report(string action, Exception exception) =>
            WriteDiagnostic($"could not {action}: {exception}");

        public void ReportConfirmedCommit(Exception commitException, IReadOnlyList<Exception> cleanupExceptions)
        {
            var cleanupDetails = cleanupExceptions.Count == 0
                ? "none"
                : string.Join(" | ", cleanupExceptions.Select(error => error.Message));
            WriteDiagnostic($"commit error '{commitException.Message}' was resolved by exact read-back; " +
                $"cleanup errors: {cleanupDetails}; details: " +
                new AggregateException([commitException, .. cleanupExceptions]));
        }

        public void ReportCleanup(Exception? commitException, IReadOnlyList<Exception> cleanupExceptions)
        {
            if (cleanupExceptions.Count == 0) return;
            var failures = commitException is null
                ? cleanupExceptions
                : new[] { commitException }.Concat(cleanupExceptions).ToArray();
            Report("release Trial publication resources; " + string.Join(" | ", failures.Select(error => error.Message)),
                new AggregateException(failures));
        }

        private void TryCleanup(Action cleanup)
        {
            try { cleanup(); }
            catch (Exception exception) { _cleanupExceptions.Add(exception); }
        }

        private void WriteDiagnostic(string message)
        {
            try { InvocationOutput.Notice(NoticeKinds.Warning, $"warning: Trial '{jobId}' {message}"); }
            catch (Exception) { }
        }
    }

    private static PreparedAssessmentHeader[] PrepareBatchHeaders(IReadOnlyList<NewAssessmentRecord> assessments)
    {
        ArgumentNullException.ThrowIfNull(assessments);
        foreach (var assessment in assessments) ValidateRecord(assessment);
        return assessments.Select(PrepareHeader).ToArray();
    }

    internal static void ValidateRecords(IReadOnlyList<NewAssessmentRecord> assessments)
    {
        ArgumentNullException.ThrowIfNull(assessments);
        foreach (var assessment in assessments) ValidateRecord(assessment);
    }

    internal static void InsertRecords(
        SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<NewAssessmentRecord> assessments, IReadOnlyDictionary<string, PlannedDelta> plans,
        CancellationToken cancellationToken = default)
    {
        ValidateRecords(assessments);
        InsertPrepared(connection, transaction, assessments.Select(PrepareHeader).ToArray(), plans, cancellationToken);
    }

    private static void InsertPrepared(
        SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<PreparedAssessmentHeader> assessments,
        IReadOnlyDictionary<string, PlannedDelta> plans, CancellationToken cancellationToken = default)
    {
        var wordOwners = new List<(string AssessmentId, IReadOnlyList<AssessedWord> Rows, string? EffectiveBaseId, StoredPayload? WorkDeltaPayload)>();
        foreach (var prepared in assessments)
        {
            var assessment = prepared.Record;
            if (assessment.Material is AssessmentRecordMaterial.Words { Invocation: { } invocation })
                InsertInvocation(connection, transaction, invocation, prepared.InvocationJson!);
            if (assessment.ReplacesAssessmentId is { } replaces)
            {
                var root = ReadHeader(connection, transaction, replaces)
                    ?? throw new KeyNotFoundException("The replaced Assessment does not exist.");
                root.RequireWords();
            }
            switch (assessment.Material)
            {
                case AssessmentRecordMaterial.Words material:
                    string? ownerId = null;
                    string? matchedBaseId = null;
                    StoredPayload? matchedWorkDelta = null;
                    if (material.Rows.Count > 0)
                    {
                        foreach (var candidate in wordOwners)
                        {
                            if (SameWordMaterial(candidate.Rows, material.Rows))
                            {
                                ownerId = candidate.AssessmentId;
                                matchedBaseId = candidate.EffectiveBaseId;
                                matchedWorkDelta = candidate.WorkDeltaPayload;
                                break;
                            }
                        }
                    }
                    if (ownerId is not null)
                    {
                        var boundHeader = prepared with { EffectiveBaseId = matchedBaseId, WorkDeltaPayload = matchedWorkDelta };
                        InsertHeaderPayloads(connection, transaction, boundHeader);
                        InsertHeader(connection, transaction, boundHeader);
                        InsertRows(connection, transaction,
                            [new AssessmentWordSetBindingRow { AssessmentId = assessment.AssessmentId, OwnerAssessmentId = ownerId }]);
                    }
                    else if (assessment.BaseAssessmentId is not null)
                    {
                        var delta = plans.TryGetValue(assessment.AssessmentId, out var planned) &&
                            BaseUnchanged(connection, transaction, planned)
                                ? planned.Plan : new DeltaWritePlan(null, null, null, material.Rows);
                        var deltaHeader = prepared with { EffectiveBaseId = delta.EffectiveBaseId, WorkDeltaPayload = delta.WorkDeltaPayload };
                        InsertHeaderPayloads(connection, transaction, deltaHeader);
                        InsertHeader(connection, transaction, deltaHeader);
                        if (delta.SnapshotRows is { } fullRows)
                            InsertWordsChunked(connection, transaction, assessment.AssessmentId, fullRows,
                                (row, _) => (row, -1), cancellationToken);
                        else
                            InsertWordsChunked(connection, transaction, assessment.AssessmentId, delta.DeltaRows!,
                                (row, _) => (row.Word, row.OrdinalIndex), cancellationToken);
                        if (material.Rows.Count != 0)
                            wordOwners.Add((assessment.AssessmentId, material.Rows, delta.EffectiveBaseId, delta.WorkDeltaPayload));
                    }
                    else
                    {
                        InsertHeaderPayloads(connection, transaction, prepared);
                        InsertHeader(connection, transaction, prepared);
                        InsertWordsChunked(connection, transaction, assessment.AssessmentId,
                            material.Rows, static (row, idx) => (row, idx), cancellationToken);
                        if (material.Rows.Count != 0) wordOwners.Add((assessment.AssessmentId, material.Rows, null, null));
                    }
                    break;
                case AssessmentRecordMaterial.PhonologyExamples examples:
                    InsertHeaderPayloads(connection, transaction, prepared);
                    InsertHeader(connection, transaction, prepared);
                    PhonologyAssessmentRepository.Insert(connection, transaction, assessment, examples);
                    break;
                default: throw new ArgumentException("Unknown Assessment material.");
            }
        }
    }

    private sealed record PreparedWordChunk(
        AssessedWordRow[] WordRows,
        AnalysisRow[] Analyses,
        StoredPayload[] Payloads);

    private sealed record PreparedBatchItem(
        PreparedAssessmentHeader Header,
        string? OwnerAssessmentId,
        int TotalWordRows,
        PreparedWordChunk[] Chunks,
        AssessmentRecordMaterial.PhonologyExamples? PhonologyExamples = null);

    private PreparedBatchItem[] PrepareBatchItemsOffLock(IReadOnlyList<PreparedAssessmentHeader> assessments)
    {
        var items = new PreparedBatchItem[assessments.Count];
        var wordOwners = new List<(string AssessmentId, IReadOnlyList<AssessedWord> Rows, string? EffectiveBaseId, StoredPayload? WorkDeltaPayload)>();
        using var readConnection = _database.OpenConnection();
        using var readTransaction = readConnection.BeginTransaction(deferred: true);
        for (var idx = 0; idx < assessments.Count; idx++)
        {
            var prepared = assessments[idx];
            var assessment = prepared.Record;
            switch (assessment.Material)
            {
                case AssessmentRecordMaterial.Words material:
                    string? ownerId = null;
                    string? matchedBaseId = null;
                    StoredPayload? matchedWorkDelta = null;
                    if (material.Rows.Count > 0)
                    {
                        foreach (var candidate in wordOwners)
                        {
                            if (SameWordMaterial(candidate.Rows, material.Rows))
                            {
                                ownerId = candidate.AssessmentId;
                                matchedBaseId = candidate.EffectiveBaseId;
                                matchedWorkDelta = candidate.WorkDeltaPayload;
                                break;
                            }
                        }
                    }
                    if (ownerId is not null)
                    {
                        var boundHeader = prepared with { EffectiveBaseId = matchedBaseId, WorkDeltaPayload = matchedWorkDelta };
                        items[idx] = new PreparedBatchItem(boundHeader, ownerId, 0, []);
                    }
                    else if (assessment.BaseAssessmentId is { } requestedBaseId)
                    {
                        var delta = TryPlanDelta(readConnection, readTransaction, assessment, material.Rows, requestedBaseId)?.Plan
                            ?? new DeltaWritePlan(null, null, null, material.Rows);
                        var deltaHeader = prepared with { EffectiveBaseId = delta.EffectiveBaseId, WorkDeltaPayload = delta.WorkDeltaPayload };
                        var (total, chunks) = delta.SnapshotRows is { } fullRows
                            ? PrepareChunksOffLock(assessment.AssessmentId, fullRows, static (row, _) => (row, -1))
                            : PrepareChunksOffLock(assessment.AssessmentId, delta.DeltaRows!, static (row, _) => (row.Word, row.OrdinalIndex));
                        items[idx] = new PreparedBatchItem(deltaHeader, null, total, chunks);
                        if (material.Rows.Count != 0)
                            wordOwners.Add((assessment.AssessmentId, material.Rows, delta.EffectiveBaseId, delta.WorkDeltaPayload));
                    }
                    else
                    {
                        var (total, chunks) = PrepareChunksOffLock(assessment.AssessmentId, material.Rows, static (row, i) => (row, i));
                        items[idx] = new PreparedBatchItem(prepared, null, total, chunks);
                        if (material.Rows.Count != 0)
                            wordOwners.Add((assessment.AssessmentId, material.Rows, null, null));
                    }
                    break;
                case AssessmentRecordMaterial.PhonologyExamples examples:
                    items[idx] = new PreparedBatchItem(prepared, null, 0, [], examples);
                    break;
                default:
                    throw new ArgumentException("Unknown Assessment material.");
            }
        }
        return items;
    }

    private static (int Total, PreparedWordChunk[] Chunks) PrepareChunksOffLock<TRow>(
        string assessmentId, IReadOnlyList<TRow> rows, Func<TRow, int, (AssessedWord Word, int Ordinal)> select)
    {
        if (rows.Count == 0) return (0, []);
        var chunkCount = (rows.Count + WordInsertChunkSize - 1) / WordInsertChunkSize;
        var chunks = new PreparedWordChunk[chunkCount];
        for (var chunkIndex = 0; chunkIndex < chunkCount; chunkIndex++)
        {
            var start = chunkIndex * WordInsertChunkSize;
            var count = Math.Min(WordInsertChunkSize, rows.Count - start);
            var (wordRows, analyses) = PrepareChunk(assessmentId, rows, start, count, 0, (row, idx) =>
            {
                var selected = select(row, idx);
                return (selected.Word, selected.Ordinal >= 0 ? selected.Ordinal : idx);
            });
            var collector = new PayloadCollector();
            for (var i = 0; i < wordRows.Length; i++) wordRows[i].Write(collector);
            chunks[chunkIndex] = new PreparedWordChunk(wordRows, analyses, collector.Payloads.ToArray());
        }
        return (rows.Count, chunks);
    }

    private static void InsertPrecomputedItems(
        SqliteConnection connection, SqliteTransaction transaction, PreparedBatchItem[] items)
    {
        for (var itemIndex = 0; itemIndex < items.Length; itemIndex++)
        {
            var item = items[itemIndex];
            var prepared = item.Header;
            var assessment = prepared.Record;
            if (assessment.Material is AssessmentRecordMaterial.Words { Invocation: { } invocation })
                InsertInvocation(connection, transaction, invocation, prepared.InvocationJson!);
            if (assessment.ReplacesAssessmentId is { } replaces)
            {
                var root = ReadHeader(connection, transaction, replaces)
                    ?? throw new KeyNotFoundException("The replaced Assessment does not exist.");
                root.RequireWords();
            }
            if (item.PhonologyExamples is { } examples)
            {
                InsertHeaderPayloads(connection, transaction, prepared);
                InsertHeader(connection, transaction, prepared);
                PhonologyAssessmentRepository.Insert(connection, transaction, assessment, examples);
            }
            else if (item.OwnerAssessmentId is { } ownerId)
            {
                InsertHeaderPayloads(connection, transaction, prepared);
                InsertHeader(connection, transaction, prepared);
                InsertRows(connection, transaction,
                    [new AssessmentWordSetBindingRow { AssessmentId = assessment.AssessmentId, OwnerAssessmentId = ownerId }]);
            }
            else
            {
                InsertHeaderPayloads(connection, transaction, prepared);
                InsertHeader(connection, transaction, prepared);
                if (item.TotalWordRows > 0)
                {
                    var firstId = AllocateAssessedWordIds(connection, transaction, item.TotalWordRows);
                    for (var c = 0; c < item.Chunks.Length; c++)
                    {
                        var chunk = item.Chunks[c];
                        if (chunk.Payloads.Length > 0)
                            InsertRows(connection, transaction,
                                chunk.Payloads.Select(payload => new PayloadRow { Payload = payload }).ToArray(),
                                " ON CONFLICT(Hash) DO UPDATE SET Payload = CASE WHEN Payload = excluded.Payload THEN Payload ELSE NULL END");
                        for (var i = 0; i < chunk.WordRows.Length; i++)
                            chunk.WordRows[i] = chunk.WordRows[i] with { AssessedWordId = checked(firstId + chunk.WordRows[i].AssessedWordId) };
                        for (var i = 0; i < chunk.Analyses.Length; i++)
                            chunk.Analyses[i] = chunk.Analyses[i] with { AssessedWordId = checked(firstId + chunk.Analyses[i].AssessedWordId) };
                        InsertRows(connection, transaction, chunk.WordRows);
                        if (chunk.Analyses.Length > 0) InsertRows(connection, transaction, chunk.Analyses);
                        item.Chunks[c] = null!;
                    }
                }
            }
            items[itemIndex] = null!;
        }
    }

    internal sealed record DeltaWritePlan(
        string? EffectiveBaseId,
        StoredPayload? WorkDeltaPayload,
        IReadOnlyList<DeltaRow>? DeltaRows,
        IReadOnlyList<AssessedWord>? SnapshotRows);

    /// <summary>A plan made outside the write transaction, with its base's headers as they were then.</summary>
    internal sealed record PlannedDelta(DeltaWritePlan Plan, IReadOnlyList<AssessmentChainHop> Base);

    /// <summary>Compares each delta candidate with its base, before any write lock is taken.</summary>
    internal IReadOnlyDictionary<string, PlannedDelta> PlanDeltas(IReadOnlyList<NewAssessmentRecord> assessments)
    {
        var plans = new Dictionary<string, PlannedDelta>(StringComparer.Ordinal);
        if (assessments.All(item => item.BaseAssessmentId is null)) return plans;
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        foreach (var assessment in assessments)
        {
            if (assessment is { BaseAssessmentId: { } baseId, Material: AssessmentRecordMaterial.Words material } &&
                TryPlanDelta(connection, transaction, assessment, material.Rows, baseId) is { } planned)
                plans[assessment.AssessmentId] = planned;
        }
        return plans;
    }

    // Null when the base cannot be read: the measurement is then stored in full rather than lost.
    private static PlannedDelta? TryPlanDelta(
        SqliteConnection connection, SqliteTransaction transaction, NewAssessmentRecord assessment,
        IReadOnlyList<AssessedWord> rows, string requestedBaseId)
    {
        try
        {
            var plan = BuildDeltaPlan(connection, transaction, assessment, rows, requestedBaseId);
            return new PlannedDelta(plan, plan.EffectiveBaseId is { } id ? ResolveChain(connection, transaction, id) : []);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            return null;
        }
    }

    private static bool BaseUnchanged(SqliteConnection connection, SqliteTransaction transaction, PlannedDelta planned)
    {
        if (planned.Plan.EffectiveBaseId is not { } id) return true;
        try
        {
            var now = ResolveChain(connection, transaction, id);
            return now.Count == planned.Base.Count && now.Zip(planned.Base).All(pair =>
                pair.First.OwnerAssessmentId == pair.Second.OwnerAssessmentId &&
                pair.First.BaseAssessmentId == pair.Second.BaseAssessmentId &&
                pair.First.WorkDeltaBytes.AsSpan().SequenceEqual(pair.Second.WorkDeltaBytes));
        }
        catch (Exception exception) when (exception is AssessmentExpiredException or InvalidDataException or KeyNotFoundException)
        {
            return false;
        }
    }

    // A full copy streams one word at a time. Only a chain, which no writer here names as a base, is merged whole.
    private static IEnumerable<(int OrdinalIndex, AssessedWord Word)> EnumerateBaseWords(
        SqliteConnection connection, SqliteTransaction transaction, string baseId)
    {
        var chain = ResolveChain(connection, transaction, baseId);
        return chain.Count == 1
            ? StreamWordsDirect(connection, chain[0].OwnerAssessmentId, null, transaction, WordProjection.Full)
            : ReadWords(connection, baseId, null, transaction).Select(static (word, index) => (index, word));
    }

    // Holds the base's words by name only, so its payloads never accumulate however large it is.
    private static DeltaWritePlan BuildDeltaPlan(
        SqliteConnection connection, SqliteTransaction transaction, NewAssessmentRecord assessment,
        IReadOnlyList<AssessedWord> rows, string requestedBaseId)
    {
        var baseHeader = ReadHeader(connection, transaction, requestedBaseId)
            ?? throw new KeyNotFoundException($"Base Assessment '{requestedBaseId}' was not found.");
        baseHeader.RequireWords();
        var effectiveBaseId = ResolveWordSetOwner(connection, transaction, requestedBaseId);
        var full = new DeltaWritePlan(null, null, null, rows);

        var indexByWord = new Dictionary<string, int>(rows.Count, StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
            if (!indexByWord.TryAdd(rows[i].Word, i)) return full;

        var compareEnrichment = assessment.ProposalId is null;
        var unchanged = new bool[rows.Count];
        var updates = new WorkDeltaEntry?[rows.Count];
        var baseNames = new List<(int OrdinalIndex, string Word)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var baseEnriched = false;
        foreach (var (ordinal, baseWord) in EnumerateBaseWords(connection, transaction, effectiveBaseId))
        {
            if (!seen.Add(baseWord.Word)) return full;
            baseNames.Add((ordinal, baseWord.Word));
            baseEnriched |= HasEnrichment(baseWord);
            if (!indexByWord.TryGetValue(baseWord.Word, out var i) ||
                !SameNonWorkColumns(rows[i], baseWord, compareEnrichment))
                continue;
            unchanged[i] = true;
            updates[i] = WorkUpdate(rows[i], baseWord);
        }
        baseNames.Sort(static (left, right) => left.OrdinalIndex.CompareTo(right.OrdinalIndex));
        // A full copy with a gap in its ordinals cannot be read back.
        if (baseNames.Where((name, index) => name.OrdinalIndex != index).Any()) return full;

        var deltaRows = new List<DeltaRow>();
        var workUpdates = new List<WorkDeltaEntry>();
        var deltaOrdinals = new List<(int OrdinalIndex, string Word)>();
        for (var i = 0; i < rows.Count; i++)
        {
            if (!unchanged[i])
            {
                deltaRows.Add(new DeltaRow(i, rows[i]));
                deltaOrdinals.Add((i, rows[i].Word));
            }
            else if (updates[i] is { } update) workUpdates.Add(update);
        }

        // A measurement this unlike its base is stored in full, and the next one is compared with it.
        if (assessment.FullWhenMostlyChanged && deltaRows.Count * 4L > rows.Count) return full;
        // A Trial row carries no enrichment, so words read through the base must not gain the base's.
        var clearsEnrichment = !compareEnrichment && baseEnriched && !rows.Any(HasEnrichment);

        var baseWordOrder = baseNames.Select(static name => name.Word).ToArray();
        var removedWords = baseWordOrder.Where(word => !indexByWord.ContainsKey(word)).ToList();
        if (assessment.FullUnlessBaseCovered && removedWords.Count > 0) return full;

        var removedSet = removedWords.Count == 0 ? null : removedWords.ToHashSet(StringComparer.Ordinal);
        var selectionWords = ((AssessmentSubject.Words)assessment.Subject).Selection.Words;
        var defaultOrder = ComputeMergedOrder(selectionWords, baseWordOrder, deltaOrdinals, removedSet);
        string[]? explicitOrder = null;
        if (defaultOrder.Count != rows.Count)
        {
            explicitOrder = rows.Select(r => r.Word).ToArray();
        }
        else
        {
            for (var i = 0; i < rows.Count; i++)
            {
                if (!string.Equals(defaultOrder[i], rows[i].Word, StringComparison.Ordinal))
                {
                    explicitOrder = rows.Select(r => r.Word).ToArray();
                    break;
                }
            }
        }

        var selectionSet = selectionWords.ToHashSet(StringComparer.Ordinal);
        List<string>? removedWithinSelection = null;
        foreach (var w in removedWords)
        {
            if (selectionSet.Contains(w))
                (removedWithinSelection ??= []).Add(w);
        }
        List<string>? keptExtras = null;
        foreach (var word in rows)
        {
            if (!selectionSet.Contains(word.Word))
                (keptExtras ??= []).Add(word.Word);
        }
        var restrictToSelection = removedWords.Count > rows.Count &&
            ((removedWithinSelection?.Count ?? 0) + (keptExtras?.Count ?? 0)) < removedWords.Count;

        StoredPayload? workDeltaPayload = null;
        if (workUpdates.Count > 0 || removedWords.Count > 0 || explicitOrder is not null || clearsEnrichment)
        {
            var manifest = new DeltaManifest(
                workUpdates.Count > 0 ? workUpdates : null,
                restrictToSelection
                    ? (removedWithinSelection is { Count: > 0 } ? removedWithinSelection : null)
                    : (removedWords.Count > 0 ? removedWords : null),
                explicitOrder,
                restrictToSelection,
                restrictToSelection ? keptExtras : null,
                clearsEnrichment);
            workDeltaPayload = new StoredPayload(CompressJson(manifest));
        }
        return new DeltaWritePlan(effectiveBaseId, workDeltaPayload, deltaRows, null);
    }

    private static List<string> ComputeMergedOrder(
        IReadOnlyList<string> selectionWords,
        IReadOnlyList<string> baseOrder,
        IReadOnlyList<(int OrdinalIndex, string Word)> deltaRows,
        IReadOnlySet<string>? removedSet)
    {
        var available = new HashSet<string>(baseOrder.Count + deltaRows.Count, StringComparer.Ordinal);
        foreach (var w in baseOrder)
        {
            if (removedSet is null || !removedSet.Contains(w)) available.Add(w);
        }
        foreach (var (_, w) in deltaRows) available.Add(w);

        var result = new List<string>(available.Count);
        var emitted = new HashSet<string>(available.Count, StringComparer.Ordinal);
        foreach (var w in selectionWords)
        {
            if (available.Contains(w) && emitted.Add(w)) result.Add(w);
        }
        foreach (var w in baseOrder)
        {
            if ((removedSet is null || !removedSet.Contains(w)) && available.Contains(w) && emitted.Add(w))
                result.Add(w);
        }
        foreach (var (_, w) in deltaRows.OrderBy(item => item.OrdinalIndex))
        {
            if (emitted.Add(w)) result.Add(w);
        }
        return result;
    }

    private static WorkDeltaEntry? WorkUpdate(AssessedWord word, AssessedWord baseWord)
    {
        var attemptsChanged = word.Attempts != baseWord.Attempts;
        var elapsedChanged = word.ElapsedMs != baseWord.ElapsedMs;
        return word.ParserWork == baseWord.ParserWork && !attemptsChanged && !elapsedChanged
            ? null
            : new WorkDeltaEntry(word.Word, word.ParserWork, attemptsChanged ? word.Attempts : null,
                attemptsChanged && word.Attempts is null, elapsedChanged ? word.ElapsedMs : null, elapsedChanged);
    }

    private static bool HasEnrichment(AssessedWord word) =>
        word.OccurrenceCount is not null || word.MissedApprovedCount is not null || word.ReadingGrades is not null ||
        word.MissedApproved is not null || word.AnalysisComparison is not null;

    // Trial rows omit AssessCommand-only enrichments, so overlays compare parser-produced columns only.
    private static bool SameNonWorkColumns(AssessedWord a, AssessedWord b, bool compareEnrichment)
    {
        var attemptsMatchMorphology = (a.Morphology is null || a.Attempts == a.Morphology.Attempts) &&
            (b.Morphology is null || b.Attempts == b.Morphology.Attempts);
        return string.Equals(a.Word, b.Word, StringComparison.Ordinal) &&
            string.Equals(a.Outcome, b.Outcome, StringComparison.Ordinal) &&
            string.Equals(a.RawSignature, b.RawSignature, StringComparison.Ordinal) &&
            string.Equals(a.ProjectStanding, b.ProjectStanding, StringComparison.Ordinal) &&
            (!compareEnrichment || (a.OccurrenceCount == b.OccurrenceCount && a.MissedApprovedCount == b.MissedApprovedCount)) &&
            a.IsIncomplete == b.IsIncomplete &&
            (attemptsMatchMorphology || a.Attempts == b.Attempts) &&
            string.Equals(a.LowercaseOf, b.LowercaseOf, StringComparison.Ordinal) &&
            SameAnalyses(a.Analyses, b.Analyses) &&
            SameJson(
                attemptsMatchMorphology ? CanonicalizeMorphologyForComparison(a.Morphology) : CanonicalizeMorphology(a.Morphology),
                attemptsMatchMorphology ? CanonicalizeMorphologyForComparison(b.Morphology) : CanonicalizeMorphology(b.Morphology),
                ParseMorphEvidence.StoredJsonOptions) &&
            SameJson(a.Correctness, b.Correctness, ParseMorphEvidence.JsonOptions) &&
            (!compareEnrichment || (
                SameJson(a.ReadingGrades, b.ReadingGrades, null) &&
                SameJson(a.MissedApproved, b.MissedApproved, ParseMorphEvidence.JsonOptions) &&
                SameJson(a.AnalysisComparison, b.AnalysisComparison, ParseMorphEvidence.JsonOptions)));
    }

    private static void InsertHeaderPayloads(
        SqliteConnection connection, SqliteTransaction transaction, PreparedAssessmentHeader prepared)
    {
        var payloads = new List<StoredPayload>(3);
        if (prepared.SelectionWordsPayload is { } swp) payloads.Add(swp);
        if (prepared.ScopePayload is { } sp) payloads.Add(sp);
        if (prepared.WorkDeltaPayload is { } wdp) payloads.Add(wdp);
        if (payloads.Count == 0) return;
        InsertRows(connection, transaction,
            payloads.DistinctBy(p => p.Key, StringComparer.Ordinal).Select(p => new PayloadRow { Payload = p }).ToArray(),
            " ON CONFLICT(Hash) DO UPDATE SET Payload = CASE WHEN Payload = excluded.Payload THEN Payload ELSE NULL END");
    }

    private static bool SameWordMaterial(IReadOnlyList<AssessedWord> left, IReadOnlyList<AssessedWord> right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (ReferenceEquals(a, b)) continue;
            if (!string.Equals(a.Word, b.Word, StringComparison.Ordinal) ||
                !string.Equals(a.Outcome, b.Outcome, StringComparison.Ordinal) ||
                a.ElapsedMs != b.ElapsedMs ||
                !string.Equals(a.RawSignature, b.RawSignature, StringComparison.Ordinal) ||
                !string.Equals(a.ProjectStanding, b.ProjectStanding, StringComparison.Ordinal) ||
                a.OccurrenceCount != b.OccurrenceCount ||
                a.MissedApprovedCount != b.MissedApprovedCount ||
                a.IsIncomplete != b.IsIncomplete ||
                a.Attempts != b.Attempts ||
                a.ParserWork != b.ParserWork ||
                !string.Equals(a.LowercaseOf, b.LowercaseOf, StringComparison.Ordinal) ||
                !SameAnalyses(a.Analyses, b.Analyses) ||
                !SameJson(a.Morphology, b.Morphology, ParseMorphEvidence.StoredJsonOptions) ||
                !SameJson(a.Correctness, b.Correctness, ParseMorphEvidence.JsonOptions) ||
                !SameJson(a.ReadingGrades, b.ReadingGrades, null) ||
                !SameJson(a.MissedApproved, b.MissedApproved, ParseMorphEvidence.JsonOptions) ||
                !SameJson(a.AnalysisComparison, b.AnalysisComparison, ParseMorphEvidence.JsonOptions))
                return false;
        }
        return true;
    }

    private static bool SameAnalyses(IReadOnlyList<ParsedAnalysis> left, IReadOnlyList<ParsedAnalysis> right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (!string.Equals(a.CategoryGuid, b.CategoryGuid, StringComparison.Ordinal) ||
                a.RootIndex != b.RootIndex ||
                !string.Equals(a.IdentityDigest, b.IdentityDigest, StringComparison.Ordinal) ||
                !a.MorphemeGuids.SequenceEqual(b.MorphemeGuids, StringComparer.Ordinal))
                return false;
        }
        return true;
    }

    private static bool SameJson<T>(T? left, T? right, JsonSerializerOptions? options) where T : class
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return false;
        if (Equals(left, right)) return true;
        return JsonSerializer.SerializeToUtf8Bytes(left, options).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right, options));
    }

    // Header metadata serialized once per Assessment; word rows are prepared and inserted in bounded chunks.
    private sealed record PreparedAssessmentHeader(
        NewAssessmentRecord Record,
        string? InvocationJson,
        string? SelectionWordsJson,
        StoredPayload? SelectionWordsPayload,
        string ScopeJson,
        StoredPayload? ScopePayload,
        string? SelectionProvenanceJson,
        string? EffectiveBaseId = null,
        StoredPayload? WorkDeltaPayload = null);

    private static PreparedAssessmentHeader PrepareHeader(NewAssessmentRecord assessment)
    {
        var wordsMaterial = assessment.Material as AssessmentRecordMaterial.Words;
        var selection = (assessment.Subject as AssessmentSubject.Words)?.Selection;
        string? selectionWordsJson = null;
        StoredPayload? selectionWordsPayload = null;
        if (selection is not null)
        {
            var rawWordsJson = JsonSerializer.Serialize(selection.Words);
            if (selection.Words.Count >= 16 || assessment.BaseAssessmentId is not null)
                selectionWordsPayload = new StoredPayload(Compress(rawWordsJson));
            else
                selectionWordsJson = rawWordsJson;
        }
        var scopeJson = assessment.ScopeJson;
        StoredPayload? scopePayload = null;
        if (selection is not null && (assessment.BaseAssessmentId is not null || scopeJson.Length > 512))
        {
            try
            {
                var trial = ScopeCodec.ReadTrial(scopeJson, "prepare");
                if (trial.Words.Count > 0)
                {
                    scopePayload = new StoredPayload(Compress(scopeJson));
                    scopeJson = ScopeCodec.Write(trial with { Words = [] });
                }
            }
            catch (ReportRefusalException) { }
        }
        return new PreparedAssessmentHeader(assessment,
            wordsMaterial?.Invocation is null ? null : JsonSerializer.Serialize(wordsMaterial.Invocation, InvocationJsonOptions),
            selectionWordsJson,
            selectionWordsPayload,
            scopeJson,
            scopePayload,
            selection?.Provenance is null ? null : JsonSerializer.Serialize(selection.Provenance),
            assessment.BaseAssessmentId);
    }

    private const int WordInsertChunkSize = 4000;

    private static ParseWordEvidence? CanonicalizeMorphology(ParseWordEvidence? morphology) =>
        morphology is null ? null
        : morphology.ElapsedMs >= 0 ? morphology with { ElapsedMs = 0, Index = 0 }
        : morphology with { Index = 0 };

    private static ParseWordEvidence? CanonicalizeMorphologyForComparison(ParseWordEvidence? morphology) =>
        morphology is null ? null
        : morphology.ElapsedMs >= 0 ? morphology with { ElapsedMs = 0, Index = 0, Attempts = null }
        : morphology with { Index = 0, Attempts = null };

    private static (AssessedWordRow[] WordRows, AnalysisRow[] Analyses) PrepareChunk<TRow>(
        string assessmentId, IReadOnlyList<TRow> rows, int start, int count, long firstWordId,
        Func<TRow, int, (AssessedWord Word, int Ordinal)> select)
    {
        var wordRows = new AssessedWordRow[count];
        var wordAnalyses = new AnalysisRow[count][];
        // Word payloads are independent, so chunk rows build in parallel while staying ordered.
        try
        {
            Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = PrepareParallelism }, localIndex =>
            {
                var wordIndex = start + localIndex;
                var wordId = checked(firstWordId + wordIndex);
                var (word, ordinal) = select(rows[wordIndex], wordIndex);
                BuildWordAndAnalysisRow(assessmentId, word, ordinal, wordId, out wordRows[localIndex], out wordAnalyses[localIndex]);
            });
        }
        catch (AggregateException failure) when (failure.InnerExceptions.Count > 0)
        {
            ExceptionDispatchInfo.Capture(failure.InnerExceptions[0]).Throw();
        }
        return (wordRows, FlattenAnalyses(wordAnalyses));
    }

    private static void BuildWordAndAnalysisRow(
        string assessmentId, AssessedWord word, int ordinalIndex, long wordId,
        out AssessedWordRow wordRow, out AnalysisRow[] analyses)
    {
        wordRow = new AssessedWordRow
        {
            AssessedWordId = wordId,
            AssessmentId = assessmentId,
            OrdinalIndex = ordinalIndex,
            Word = word.Word,
            Outcome = word.Outcome,
            ElapsedMs = word.ElapsedMs,
            RawSignature = word.RawSignature,
            Morphology = Payload(CanonicalizeMorphology(word.Morphology), ParseMorphEvidence.StoredJsonOptions),
            Correctness = Payload(word.Correctness, ParseMorphEvidence.JsonOptions),
            ProjectStanding = word.ProjectStanding,
            OccurrenceCount = word.OccurrenceCount,
            ReadingGrades = Payload(word.ReadingGrades, null),
            MissedApprovedCount = word.MissedApprovedCount,
            MissedApproved = Payload(word.MissedApproved, ParseMorphEvidence.JsonOptions),
            IsIncomplete = word.IsIncomplete,
            Attempts = word.Attempts,
            AnalysisComparison = Payload(word.AnalysisComparison, ParseMorphEvidence.JsonOptions),
            ParserWork = word.ParserWork,
            LowercaseOf = word.LowercaseOf,
        };
        var own = new AnalysisRow[word.Analyses.Count];
        for (var analysisIndex = 0; analysisIndex < own.Length; analysisIndex++)
        {
            var analysis = word.Analyses[analysisIndex];
            own[analysisIndex] = new AnalysisRow
            {
                WordIndex = ordinalIndex,
                AssessedWordId = wordId,
                OrdinalIndex = analysisIndex,
                CategoryGuid = analysis.CategoryGuid,
                MorphemeGuidsJson = JsonSerializer.Serialize(analysis.MorphemeGuids),
                RootIndex = analysis.RootIndex,
                IdentityDigest = analysis.IdentityDigest,
            };
        }
        analyses = own;
    }

    private static AnalysisRow[] FlattenAnalyses(AnalysisRow[][] wordAnalyses)
    {
        var totalAnalyses = 0;
        for (var i = 0; i < wordAnalyses.Length; i++) totalAnalyses += wordAnalyses[i].Length;
        var analyses = totalAnalyses == 0 ? [] : new AnalysisRow[totalAnalyses];
        var offset = 0;
        for (var i = 0; i < wordAnalyses.Length; i++)
        {
            var own = wordAnalyses[i];
            if (own.Length == 0) continue;
            own.CopyTo(analyses, offset);
            offset += own.Length;
        }
        return analyses;
    }

    private static StoredPayload? Payload<T>(T? value, JsonSerializerOptions? options) where T : class =>
        value is null ? null : new StoredPayload(Compress(JsonSerializer.Serialize(value, options)));

    private static void ValidateRecord(NewAssessmentRecord assessment)
    {
        ArgumentNullException.ThrowIfNull(assessment);
        if (string.IsNullOrWhiteSpace(assessment.AssessmentId) || string.IsNullOrWhiteSpace(assessment.Assessor) ||
            string.IsNullOrWhiteSpace(assessment.Kind) || string.IsNullOrWhiteSpace(assessment.ScopeJson) ||
            string.IsNullOrWhiteSpace(assessment.ScopeDigest) || string.IsNullOrWhiteSpace(assessment.BaselineToken))
            throw new ArgumentException("Assessment id, Assessor, Kind, scope and Baseline token are required.");
        switch (assessment.Subject, assessment.Material)
        {
            case (AssessmentSubject.Words words, AssessmentRecordMaterial.Words material)
                when !assessment.Kind.IsStoredKind(AssessmentKind.PhonologyExamples):
                ArgumentNullException.ThrowIfNull(words.Selection);
                ArgumentNullException.ThrowIfNull(material.Rows);
                ArgumentException.ThrowIfNullOrWhiteSpace(words.TokeniserName);
                ArgumentException.ThrowIfNullOrWhiteSpace(words.TokeniserVersion);
                break;
            case (AssessmentSubject.PhonologyExamples examples, AssessmentRecordMaterial.PhonologyExamples material)
                when assessment.Kind.IsStoredKind(AssessmentKind.PhonologyExamples) &&
                    assessment.ReplacesAssessmentId is null &&
                    assessment.BaseAssessmentId is null &&
                    assessment.ProposalIntentDigest is null && assessment.OutcomeDigest is null &&
                    assessment.SemanticDigest is null && assessment.ModelFingerprint is null &&
                    assessment.Pipeline is null && assessment.DiagnosticCount is null:
                ArgumentNullException.ThrowIfNull(examples.Revision);
                ArgumentNullException.ThrowIfNull(material.Source);
                ArgumentNullException.ThrowIfNull(material.RequestedLimits);
                ArgumentNullException.ThrowIfNull(material.Outcome);
                break;
            default: throw new ArgumentException("Assessment subject, kind and material do not match.");
        }
    }

    /// <inheritdoc />
    public AssessmentRecord Get(string assessmentId)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return Get(connection, transaction, assessmentId);
    }

    internal AssessmentRecord GetSelected(string assessmentId)
    {
        try { return Get(assessmentId); }
        catch (KeyNotFoundException) { throw new AssessmentExpiredException(assessmentId); }
    }

    internal AssessmentRecord Get(SqliteConnection connection, SqliteTransaction transaction, string assessmentId,
        WordProjection projection = WordProjection.Full)
    {
        var header = ReadHeader(connection, transaction, assessmentId) ??
            throw new KeyNotFoundException($"Assessment '{assessmentId}' was not found.");
        return header.Subject is AssessmentSubject.PhonologyExamples
            ? header with { Details = PhonologyAssessmentRepository.ReadDetails(connection, header.AssessmentId, transaction) }
            : header with { Details = LoadWordDetails(connection, header,
                ReadWords(connection, assessmentId, null, transaction, projection), transaction) };
    }

    public AssessmentRecord? GetHeader(string assessmentId)
    {
        using var connection = _database.OpenConnection();
        return GetHeader(connection, assessmentId);
    }

    internal AssessmentRecord? GetHeader(SqliteConnection connection, SqliteTransaction transaction,
        string assessmentId) => ReadHeader(connection, transaction, assessmentId);

    /// <inheritdoc />
    public IReadOnlyList<AssessmentRecord> ListByProposal(CanonicalId proposalId)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = HeaderSelectSql + " WHERE ProposalId = $proposalId ORDER BY SavedUtc, AssessmentId;";
        command.Parameters.AddWithValue("$proposalId", proposalId.Value);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        var records = new List<AssessmentRecord>();
        for (var columns = new NamedColumns(reader); reader.Read();) records.Add(ReadHeader(columns));
        return records;
    }

    /// <inheritdoc />
    public IReadOnlyList<AssessmentRecord> ListByProposalAndDigest(CanonicalId proposalId, string intentDigest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(intentDigest);
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = HeaderSelectSql +
            " WHERE ProposalId = $proposalId AND ProposalIntentDigest = $digest ORDER BY SavedUtc, AssessmentId;";
        command.Parameters.AddWithValue("$proposalId", proposalId.Value);
        command.Parameters.AddWithValue("$digest", intentDigest);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        var records = new List<AssessmentRecord>();
        for (var columns = new NamedColumns(reader); reader.Read();) records.Add(ReadHeader(columns));
        return records;
    }

    /// <inheritdoc />
    public IReadOnlyList<AssessmentRecord> ListByKind(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind)) throw new ArgumentException("A kind is required.", nameof(kind));
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = HeaderSelectSql + " WHERE Kind = $kind ORDER BY SavedUtc, AssessmentId;";
        command.Parameters.AddWithValue("$kind", kind);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        var records = new List<AssessmentRecord>();
        for (var columns = new NamedColumns(reader); reader.Read();) records.Add(ReadHeader(columns));
        return records;
    }

    /// <summary>
    /// The parser work and elapsed milliseconds summed over the words of the newest Assessment of one kind that have both,
    /// without loading any word or payload. Both are zero when there is no such Assessment or word.
    /// </summary>
    internal (decimal ParserWork, decimal ElapsedMs) ReadNewestParserTotals(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind)) throw new ArgumentException("A kind is required.", nameof(kind));
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Parser work is summed in two 32-bit halves, because SQLite's SUM fails beyond 64 bits.
        command.CommandText = """
            WITH latest(Id) AS (
                SELECT AssessmentId FROM Assessments WHERE Kind = $kind ORDER BY SavedUtc DESC, AssessmentId DESC LIMIT 1),
            owner(Id) AS (
                SELECT COALESCE((SELECT OwnerAssessmentId FROM AssessmentWordSetBindings WHERE AssessmentId = latest.Id), latest.Id)
                FROM latest)
            SELECT a.AssessmentId, a.BaseAssessmentId IS NOT NULL,
                   SUM(aw.ParserWork >> 32), SUM(aw.ParserWork & 4294967295), SUM(aw.ElapsedMs)
            FROM owner
            JOIN Assessments a ON a.AssessmentId = owner.Id
            LEFT JOIN AssessedWords aw ON aw.AssessmentId = a.AssessmentId AND aw.ElapsedMs > 0 AND aw.ParserWork > 0
            GROUP BY a.AssessmentId;
            """;
        command.Parameters.AddWithValue("$kind", kind);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return default;
        if (reader.GetInt64(1) != 0) return SumMergedParserTotals(connection, transaction, reader.GetString(0));
        return reader.IsDBNull(4) ? default
            : (reader.GetInt64(2) * 4294967296m + reader.GetInt64(3), reader.GetInt64(4));
    }

    // A delta stores only its changed rows, so its totals follow from the same merge that reads its words.
    private static (decimal ParserWork, decimal ElapsedMs) SumMergedParserTotals(
        SqliteConnection connection, SqliteTransaction transaction, string assessmentId)
    {
        var words = MergeChain(
            ResolveChain(connection, transaction, assessmentId), null, ordered: true,
            hop => ReadWordTimingHop(connection, transaction, hop.OwnerAssessmentId),
            static item => item.Word,
            static (item, entry) => (item.Word, entry.ElapsedChanged ? entry.ElapsedMs : item.ElapsedMs, entry.ParserWork));
        decimal parserWork = 0;
        decimal elapsedMs = 0;
        foreach (var (_, elapsed, work) in words)
        {
            if (elapsed is not > 0 || work is not > 0) continue;
            parserWork += work.Value;
            elapsedMs += elapsed.Value;
        }
        return (parserWork, elapsedMs);
    }

    private static List<(int OrdinalIndex, (string Word, int? ElapsedMs, long? ParserWork) Item)> ReadWordTimingHop(
        SqliteConnection connection, SqliteTransaction transaction, string ownerAssessmentId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT OrdinalIndex, Word, ElapsedMs, ParserWork FROM AssessedWords WHERE AssessmentId = $id ORDER BY OrdinalIndex;";
        command.Parameters.AddWithValue("$id", ownerAssessmentId);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        var list = new List<(int OrdinalIndex, (string Word, int? ElapsedMs, long? ParserWork) Item)>();
        while (reader.Read())
            list.Add((reader.GetInt32(0), (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3))));
        return list;
    }

    /// <summary>Reads Assessment headers of one kind from a particular retained invocation.</summary>
    public IReadOnlyList<AssessmentRecord> ListByInvocationAndKind(string invocationId, string kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(invocationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = HeaderSelectSql + " WHERE InvocationId = $invocation AND Kind = $kind ORDER BY SavedUtc DESC, AssessmentId DESC;";
        command.Parameters.AddWithValue("$invocation", invocationId);
        command.Parameters.AddWithValue("$kind", kind);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        var records = new List<AssessmentRecord>();
        for (var columns = new NamedColumns(reader); reader.Read();) records.Add(ReadHeader(columns));
        return records;
    }

    /// <summary>Reads a bounded set of recent standalone Assessment headers for evidence reuse.</summary>
    public IReadOnlyList<AssessmentRecord> ListRecentBaselineHeaders(string kind, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = HeaderSelectSql + " WHERE Kind = $kind AND ProposalId IS NULL " +
            "ORDER BY SavedUtc DESC, AssessmentId DESC LIMIT $count;";
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$count", count);
        using var reader = command.ExecuteReader();
        var records = new List<AssessmentRecord>();
        for (var columns = new NamedColumns(reader); reader.Read();) records.Add(ReadHeader(columns));
        return records;
    }

    /// <inheritdoc />
    public IReadOnlyList<AssessmentRecord> ListBaselineAssessments(string kind)
    {
        if (kind.IsStoredKind(AssessmentKind.PhonologyExamples))
            throw new ArgumentException("This read requires a Words Assessment kind.");
        if (string.IsNullOrWhiteSpace(kind)) throw new ArgumentException("A kind is required.", nameof(kind));
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ListBaselineAssessments(connection, transaction, kind);
    }

    internal IReadOnlyList<AssessmentRecord> ListBaselineAssessments(SqliteConnection connection,
        SqliteTransaction transaction, string kind)
    {
        var headers = new List<AssessmentRecord>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                HeaderSelectSql + " WHERE Kind = $kind AND ProposalId IS NULL ORDER BY SavedUtc, AssessmentId;";
            command.Parameters.AddWithValue("$kind", kind);
            RepositoryReadCounters.QueryExecuted();
            using var reader = command.ExecuteReader();
            for (var columns = new NamedColumns(reader); reader.Read();) headers.Add(ReadHeader(columns));
        }

        return headers.Select(header => header with
        {
            Details = LoadWordDetails(connection, header, ReadWords(connection, header.AssessmentId, null, transaction), transaction)
        }).ToList();
    }

    /// <inheritdoc />
    public AssessmentRecord? FindLatestBaselineAssessment(
        string kind, string baselineToken, string selectionSha256, IReadOnlyList<string> selectionWords)
    {
        if (kind.IsStoredKind(AssessmentKind.PhonologyExamples))
            throw new ArgumentException("This read requires a Words Assessment kind.");
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(baselineToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(selectionSha256);
        ArgumentNullException.ThrowIfNull(selectionWords);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return FindLatestBaselineAssessment(connection, transaction, kind, baselineToken, selectionSha256, selectionWords);
    }

    internal AssessmentRecord? FindLatestBaselineAssessment(SqliteConnection connection, SqliteTransaction transaction,
        string kind, string baselineToken, string selectionSha256, IReadOnlyList<string> selectionWords,
        WordProjection projection = WordProjection.Full)
    {
        var header = FindLatestBaselineAssessmentHeader(connection, transaction, kind, baselineToken,
            selectionSha256, selectionWords);
        if (header is null) return null;
        return header with
        {
            Details = LoadWordDetails(connection, header, ReadWords(connection, header.AssessmentId, null, transaction, projection), transaction)
        };
    }

    internal AssessmentRecord? FindLatestBaselineAssessmentHeader(SqliteConnection connection, SqliteTransaction transaction,
        string kind, string baselineToken, string selectionSha256, IReadOnlyList<string> selectionWords)
    {
        var selectionWordsJson = JsonSerializer.Serialize(selectionWords);
        var selectionWordsHash = new StoredPayload(Compress(selectionWordsJson)).Hash;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = HeaderSelectSql + """
             WHERE Kind = $kind AND ProposalId IS NULL AND BaselineToken = $baseline
               AND SelectionSha256 = $selectionSha
               AND (SelectionWordsJson = $selectionWords OR SelectionWordsPayload = $selectionWordsHash)
               AND ReplacesAssessmentId IS NULL
             ORDER BY SavedUtc DESC, AssessmentId DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$baseline", baselineToken);
        command.Parameters.AddWithValue("$selectionSha", selectionSha256);
        command.Parameters.AddWithValue("$selectionWords", selectionWordsJson);
        command.Parameters.AddWithValue("$selectionWordsHash", selectionWordsHash);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadHeader(new NamedColumns(reader)) : null;
    }

    internal AssessmentRecord? FindLatestBaselineAssessment(
        SqliteConnection connection, SqliteTransaction transaction, string kind, string baselineToken,
        string selectionSha256, IReadOnlyList<string> selectionWords, string selectionName)
    {
        var selectionWordsJson = JsonSerializer.Serialize(selectionWords);
        var selectionWordsHash = new StoredPayload(Compress(selectionWordsJson)).Hash;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = HeaderSelectSql + """
             WHERE Kind = $kind AND ProposalId IS NULL AND BaselineToken = $baseline
               AND SelectionSha256 = $selectionSha
               AND (SelectionWordsJson = $selectionWords OR SelectionWordsPayload = $selectionWordsHash)
               AND SelectionName = $selectionName AND ReplacesAssessmentId IS NULL
             ORDER BY SavedUtc DESC, AssessmentId DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$baseline", baselineToken);
        command.Parameters.AddWithValue("$selectionSha", selectionSha256);
        command.Parameters.AddWithValue("$selectionWords", selectionWordsJson);
        command.Parameters.AddWithValue("$selectionWordsHash", selectionWordsHash);
        command.Parameters.AddWithValue("$selectionName", selectionName);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var header = ReadHeader(new NamedColumns(reader));
        return header with
        {
            Details = LoadWordDetails(connection, header, ReadWords(connection, header.AssessmentId,
                selectionWords.ToHashSet(StringComparer.Ordinal), transaction), transaction),
        };
    }

    internal AssessmentRecord? FindLatestBaselineAssessmentHeader(
        SqliteConnection connection, SqliteTransaction transaction, string kind, string baselineToken,
        string selectionSha256, string selectionName)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = HeaderSelectSql + """
             WHERE Kind = $kind AND ProposalId IS NULL AND BaselineToken = $baseline
               AND SelectionSha256 = $selectionSha AND SelectionName = $selectionName
               AND ReplacesAssessmentId IS NULL
             ORDER BY SavedUtc DESC, AssessmentId DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$baseline", baselineToken);
        command.Parameters.AddWithValue("$selectionSha", selectionSha256);
        command.Parameters.AddWithValue("$selectionName", selectionName);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadHeader(new NamedColumns(reader)) : null;
    }

    internal IReadOnlyList<AssessmentRecord> ReadReplacementHeaders(
        SqliteConnection connection, SqliteTransaction transaction, string kind, string baselineToken,
        string rootAssessmentId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = HeaderSelectSql + """
             WHERE Kind = $kind AND ProposalId IS NULL AND BaselineToken = $baseline
               AND ReplacesAssessmentId = $root
             ORDER BY SavedUtc, AssessmentId;
            """;
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$baseline", baselineToken);
        command.Parameters.AddWithValue("$root", rootAssessmentId);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        var rows = new List<AssessmentRecord>();
        for (var columns = new NamedColumns(reader); reader.Read();) rows.Add(ReadHeader(columns));
        return rows;
    }

    internal string? FindSameInvocationId(SqliteConnection connection, SqliteTransaction transaction,
        string kind, string baselineToken, string invocationId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT AssessmentId FROM Assessments WHERE Kind = $kind AND ProposalId IS NULL
                AND BaselineToken = $baseline AND InvocationId = $invocation
            ORDER BY SavedUtc DESC, AssessmentId DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$baseline", baselineToken);
        command.Parameters.AddWithValue("$invocation", invocationId);
        return command.ExecuteScalar() as string;
    }

    internal IReadOnlyList<AssessmentRecord> ReadSelectedWords(
        SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<AssessmentRecord> headers, IReadOnlyCollection<string> wordForms)
    {
        ArgumentNullException.ThrowIfNull(headers);
        foreach (var header in headers) header.RequireWords();
        var selected = wordForms.ToHashSet(StringComparer.Ordinal);
        return headers.Select(header => header with
        {
            Details = LoadWordDetails(connection, header, ReadWords(connection, header.AssessmentId, selected, transaction), transaction),
        }).ToArray();
    }

    /// <inheritdoc />
    public IReadOnlyList<AssessmentRecord> ReadBaselineAssessmentWords(
        string kind, string baselineToken, IReadOnlyList<string>? assessmentIds, IReadOnlyCollection<string> wordForms)
    {
        if (kind.IsStoredKind(AssessmentKind.PhonologyExamples))
            throw new ArgumentException("This read requires a Words Assessment kind.");
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(baselineToken);
        ArgumentNullException.ThrowIfNull(wordForms);
        if (wordForms.Count == 0 || assessmentIds is { Count: 0 }) return [];

        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var headers = new List<AssessmentRecord>();
        if (assessmentIds is not null)
        {
            using var check = connection.CreateCommand();
            check.Transaction = transaction;
            check.CommandText = "SELECT value FROM json_each($ids) WHERE NOT EXISTS " +
                "(SELECT 1 FROM Assessments WHERE AssessmentId = value) LIMIT 1;";
            check.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(assessmentIds));
            if (check.ExecuteScalar() is string missing) throw new AssessmentExpiredException(missing);
        }
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = assessmentIds is null
                ? HeaderSelectSql + " WHERE Kind = $kind AND ProposalId IS NULL AND BaselineToken = $baseline " +
                  "ORDER BY SavedUtc DESC, AssessmentId DESC LIMIT 1;"
                : HeaderSelectSql + " WHERE Kind = $kind AND ProposalId IS NULL AND BaselineToken = $baseline " +
                  "AND AssessmentId IN (SELECT value FROM json_each($ids)) ORDER BY SavedUtc, AssessmentId;";
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$baseline", baselineToken);
            if (assessmentIds is not null)
                command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(assessmentIds));
            RepositoryReadCounters.QueryExecuted();
            using var reader = command.ExecuteReader();
            for (var columns = new NamedColumns(reader); reader.Read();) headers.Add(ReadHeader(columns));
        }

        var selectedForms = wordForms.ToHashSet(StringComparer.Ordinal);
        return headers.Select(header => header with
        {
            Details = LoadWordDetails(connection, header, ReadWords(connection, header.AssessmentId, selectedForms, transaction), transaction),
        }).ToArray();
    }

    /// <summary>The newest Baseline Assessment of this kind that measured the Baseline named by <paramref name="baselineToken"/>, with every word; null when none.</summary>
    public AssessmentRecord? ReadLatestBaselineAssessment(string kind, string baselineToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(baselineToken);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        AssessmentRecord? header = null;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = HeaderSelectSql + " WHERE Kind = $kind AND ProposalId IS NULL AND BaselineToken = $baseline " +
                "ORDER BY SavedUtc DESC, AssessmentId DESC LIMIT 1;";
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$baseline", baselineToken);
            RepositoryReadCounters.QueryExecuted();
            using var reader = command.ExecuteReader();
            if (reader.Read()) header = ReadHeader(new NamedColumns(reader));
        }
        return header is null ? null : header with
        {
            Details = LoadWordDetails(connection, header, ReadWords(connection, header.AssessmentId, null, transaction), transaction),
        };
    }

    /// <inheritdoc />
    public void PromoteToCurrent(string assessmentId)
    {
        if (string.IsNullOrWhiteSpace(assessmentId))
            throw new ArgumentException("An Assessment id is required.", nameof(assessmentId));
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SELECT SubjectKind FROM Assessments WHERE AssessmentId = $id;";
            check.Parameters.AddWithValue("$id", assessmentId);
            var subjectKind = check.ExecuteScalar() as string
                ?? throw new KeyNotFoundException($"Assessment '{assessmentId}' was not found.");
            if (subjectKind != "words") throw new InvalidOperationException("Only Words Assessments can be current.");
        }
        var chain = ResolveChain(connection, transaction, assessmentId);
        if (chain.Count > 1)
        {
            var depth = chain.Count - 1;
            var ownerId = chain[^1].OwnerAssessmentId;
            var ownDeltaRows = CountAssessedWords(connection, transaction, ownerId);
            var baseRows = CountAssessedWords(connection, transaction, chain[0].OwnerAssessmentId);
            var exceedsRatio = baseRows > 0 ? ownDeltaRows * 4 > baseRows : ownDeltaRows > 0;
            if (depth >= MaxDeltaDepth || exceedsRatio)
                CompactChainToSnapshot(connection, transaction, chain, ownerId);
        }
        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE MotifMetadata SET CurrentAssessmentId = $id WHERE Id = 1;";
        update.Parameters.AddWithValue("$id", assessmentId);
        update.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>
    /// The stored words the next Baseline measurement of <paramref name="kind"/> over the same words can be kept as a
    /// delta against: the newest such Assessment, or the full copy it is itself a delta of. Null when there is none.
    /// </summary>
    internal string? FindDeltaBase(string kind, IReadOnlyList<string> words)
    {
        var wanted = words.ToHashSet(StringComparer.Ordinal);
        var latest = ListRecentBaselineHeaders(kind, DeltaBaseCandidates).FirstOrDefault(header =>
            header.Subject is AssessmentSubject.Words subject && wanted.SetEquals(subject.Selection.Words));
        return latest is null ? null : ReadSnapshotOwner(latest.AssessmentId);
    }

    /// <summary>The full copy an Assessment reads through; null when it cannot be read.</summary>
    internal string? ReadSnapshotOwner(string assessmentId)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        try { return ResolveChain(connection, transaction, assessmentId)[0].OwnerAssessmentId; }
        catch (Exception exception) when (exception is AssessmentExpiredException or InvalidDataException or KeyNotFoundException)
        {
            return null;
        }
    }

    private const int DeltaBaseCandidates = 20;

    /// <summary>The words an Assessment left incomplete, including those it reads through its base.</summary>
    internal IReadOnlyList<string> ReadIncompleteWords(string assessmentId)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return MergeChain(
            ResolveChain(connection, transaction, assessmentId), null, ordered: true,
            hop => ReadWordWorkHop(connection, transaction, hop.OwnerAssessmentId),
            static item => item.Word)
            .Where(static item => item.Incomplete).Select(static item => item.Word).ToArray();
    }

    /// <summary>How many words an Assessment reads, which for a delta is more than the rows it stores.</summary>
    internal static long CountMergedWords(SqliteConnection connection, SqliteTransaction transaction, string assessmentId) =>
        MergeChain(
            ResolveChain(connection, transaction, assessmentId), null, ordered: false,
            hop => ReadWordNamesDirect(connection, transaction, hop.OwnerAssessmentId),
            static word => word).Count;

    private static long CountAssessedWords(SqliteConnection connection, SqliteTransaction transaction, string assessmentId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM AssessedWords WHERE AssessmentId = $id;";
        command.Parameters.AddWithValue("$id", assessmentId);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private sealed record CompactWordData(
        string Word, string Outcome, int? ElapsedMs, string? RawSignature,
        byte[]? MorphologyHash, byte[]? CorrectnessHash, string? ProjectStanding, int? OccurrenceCount,
        byte[]? ReadingGradesHash, int? MissedApprovedCount, byte[]? MissedApprovedHash,
        bool IsIncomplete, int? Attempts, byte[]? AnalysisComparisonHash, long? ParserWork, string? LowercaseOf,
        List<(string? CategoryGuid, string MorphemeGuidsJson, int RootIndex, string IdentityDigest)> Analyses,
        bool AttemptsPatched = false);

    private static void CompactChainToSnapshot(
        SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<AssessmentChainHop> chain, string ownerId)
    {
        var merged = MergeChain(
            chain, null, ordered: true,
            hop => ReadCompactHopWords(connection, transaction, hop.OwnerAssessmentId),
            static data => data.Word,
            static (data, entry) =>
            {
                var updated = data with { ParserWork = entry.ParserWork };
                if (entry.ElapsedChanged) updated = updated with { ElapsedMs = entry.ElapsedMs };
                return entry.AttemptsChanged || entry.Attempts is not null
                    ? updated with { Attempts = entry.Attempts, AttemptsPatched = true }
                    : updated;
            },
            static data => data with
            {
                OccurrenceCount = null, MissedApprovedCount = null, ReadingGradesHash = null, MissedApprovedHash = null,
                AnalysisComparisonHash = null,
            });

        using (var deleteAnalyses = connection.CreateCommand())
        {
            deleteAnalyses.Transaction = transaction;
            deleteAnalyses.CommandText = """
                DELETE FROM ParsedAnalyses WHERE AssessedWordId IN (
                    SELECT AssessedWordId FROM AssessedWords WHERE AssessmentId = $id);
                """;
            deleteAnalyses.Parameters.AddWithValue("$id", ownerId);
            deleteAnalyses.ExecuteNonQuery();
        }
        using (var deleteWords = connection.CreateCommand())
        {
            deleteWords.Transaction = transaction;
            deleteWords.CommandText = "DELETE FROM AssessedWords WHERE AssessmentId = $id;";
            deleteWords.Parameters.AddWithValue("$id", ownerId);
            deleteWords.ExecuteNonQuery();
        }
        using (var clearBase = connection.CreateCommand())
        {
            clearBase.Transaction = transaction;
            clearBase.CommandText = """
                UPDATE Assessments SET BaseAssessmentId = NULL, WorkDeltaPayload = NULL
                WHERE AssessmentId = $id OR AssessmentId IN (
                    SELECT AssessmentId FROM AssessmentWordSetBindings WHERE OwnerAssessmentId = $id);
                """;
            clearBase.Parameters.AddWithValue("$id", ownerId);
            clearBase.ExecuteNonQuery();
        }

        if (merged.Count == 0) return;

        var firstId = AllocateAssessedWordIds(connection, transaction, merged.Count);
        using var payloadCmd = connection.CreateCommand();
        payloadCmd.Transaction = transaction;
        payloadCmd.CommandText = "SELECT Payload FROM AssessmentWordPayloads WHERE Hash = $hash;";
        var hashParam = payloadCmd.Parameters.Add("$hash", SqliteType.Blob);
        payloadCmd.Prepare();
        var rawPayloadCache = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var patchedPayloadCache = new Dictionary<(string HashHex, int? Attempts), StoredPayload>();
        for (var start = 0; start < merged.Count; start += WordInsertChunkSize)
        {
            var count = Math.Min(WordInsertChunkSize, merged.Count - start);
            var wordRows = new AssessedWordRow[count];
            var analysisList = new List<AnalysisRow>();
            List<StoredPayload>? patchedPayloads = null;
            for (var localIndex = 0; localIndex < count; localIndex++)
            {
                var ordinal = start + localIndex;
                var wordId = checked(firstId + ordinal);
                var data = merged[ordinal];
                StoredPayload? morphologyPayload = null;
                if (data.MorphologyHash is not null)
                {
                    if (data.AttemptsPatched)
                    {
                        var hashHex = Convert.ToHexStringLower(data.MorphologyHash);
                        var cacheKey = (hashHex, data.Attempts);
                        if (!patchedPayloadCache.TryGetValue(cacheKey, out morphologyPayload))
                        {
                            if (!rawPayloadCache.TryGetValue(hashHex, out var rawPayload))
                            {
                                hashParam.Value = data.MorphologyHash;
                                rawPayload = payloadCmd.ExecuteScalar() as byte[]
                                    ?? throw new InvalidDataException("An Assessment word payload is missing.");
                                rawPayloadCache[hashHex] = rawPayload;
                            }
                            var parsed = JsonSerializer.Deserialize<ParseWordEvidence>(
                                DecompressBytes(rawPayload), ParseMorphEvidence.StoredJsonOptions)
                                ?? throw new InvalidDataException("Invalid Assessment word morphology payload.");
                            if (parsed.Attempts == data.Attempts)
                            {
                                morphologyPayload = StoredPayload.FromExistingHash(data.MorphologyHash);
                            }
                            else
                            {
                                morphologyPayload = Payload(parsed with { Attempts = data.Attempts }, ParseMorphEvidence.StoredJsonOptions)!;
                                (patchedPayloads ??= []).Add(morphologyPayload);
                            }
                            patchedPayloadCache[cacheKey] = morphologyPayload;
                        }
                    }
                    else
                    {
                        morphologyPayload = StoredPayload.FromExistingHash(data.MorphologyHash);
                    }
                }
                wordRows[localIndex] = new AssessedWordRow
                {
                    AssessedWordId = wordId,
                    AssessmentId = ownerId,
                    OrdinalIndex = ordinal,
                    Word = data.Word,
                    Outcome = data.Outcome,
                    ElapsedMs = data.ElapsedMs,
                    RawSignature = data.RawSignature,
                    Morphology = morphologyPayload,
                    Correctness = data.CorrectnessHash is null ? null : StoredPayload.FromExistingHash(data.CorrectnessHash),
                    ProjectStanding = data.ProjectStanding,
                    OccurrenceCount = data.OccurrenceCount,
                    ReadingGrades = data.ReadingGradesHash is null ? null : StoredPayload.FromExistingHash(data.ReadingGradesHash),
                    MissedApprovedCount = data.MissedApprovedCount,
                    MissedApproved = data.MissedApprovedHash is null ? null : StoredPayload.FromExistingHash(data.MissedApprovedHash),
                    IsIncomplete = data.IsIncomplete,
                    Attempts = data.Attempts,
                    AnalysisComparison = data.AnalysisComparisonHash is null ? null : StoredPayload.FromExistingHash(data.AnalysisComparisonHash),
                    ParserWork = data.ParserWork,
                    LowercaseOf = data.LowercaseOf,
                };
                for (var a = 0; a < data.Analyses.Count; a++)
                {
                    var analysis = data.Analyses[a];
                    analysisList.Add(new AnalysisRow
                    {
                        WordIndex = ordinal,
                        AssessedWordId = wordId,
                        OrdinalIndex = a,
                        CategoryGuid = analysis.CategoryGuid,
                        MorphemeGuidsJson = analysis.MorphemeGuidsJson,
                        RootIndex = analysis.RootIndex,
                        IdentityDigest = analysis.IdentityDigest,
                    });
                }
            }
            if (patchedPayloads is { Count: > 0 })
                InsertRows(connection, transaction,
                    patchedPayloads.DistinctBy(p => p.Key, StringComparer.Ordinal).Select(p => new PayloadRow { Payload = p }).ToArray(),
                    " ON CONFLICT(Hash) DO UPDATE SET Payload = CASE WHEN Payload = excluded.Payload THEN Payload ELSE NULL END");
            InsertRows(connection, transaction, wordRows);
            if (analysisList.Count > 0) InsertRows(connection, transaction, analysisList);
        }
    }

    internal const string CompactHopSql = """
        SELECT aw.AssessedWordId, aw.OrdinalIndex, aw.Word, aw.Outcome, aw.ElapsedMs, aw.RawSignature,
               aw.MorphologyJson, aw.CorrectnessJson, aw.ProjectStanding, aw.OccurrenceCount,
               aw.ReadingGradesJson, aw.MissedApprovedCount, aw.MissedApprovedJson,
               aw.IsIncomplete, aw.Attempts, aw.AnalysisComparisonJson, aw.ParserWork, aw.LowercaseOf,
               pa.CategoryGuid, pa.MorphemeGuidsJson, pa.RootIndex, pa.IdentityDigest
        FROM AssessedWords aw
        LEFT JOIN ParsedAnalyses pa ON pa.AssessedWordId = aw.AssessedWordId
        WHERE aw.AssessmentId = $id
        ORDER BY aw.AssessedWordId, pa.OrdinalIndex;
        """;

    private static List<(int Ordinal, CompactWordData Data)> ReadCompactHopWords(
        SqliteConnection connection, SqliteTransaction transaction, string ownerAssessmentId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = CompactHopSql;

        command.Parameters.AddWithValue("$id", ownerAssessmentId);
        using var reader = command.ExecuteReader();
        var row = new NamedColumns(reader);
        var result = new List<(int, CompactWordData)>();
        long? currentWordId = null;
        int currentOrdinal = 0;
        CompactWordData? current = null;
        while (reader.Read())
        {
            var wordId = row.Long("AssessedWordId");
            if (wordId != currentWordId)
            {
                if (current is not null) result.Add((currentOrdinal, current));
                currentWordId = wordId;
                currentOrdinal = row.Int("OrdinalIndex");
                current = new CompactWordData(
                    row.String("Word"), row.String("Outcome"), row.OptionalInt("ElapsedMs"), row.OptionalString("RawSignature"),
                    OptionalBlob(row, "MorphologyJson"), OptionalBlob(row, "CorrectnessJson"), row.OptionalString("ProjectStanding"),
                    row.OptionalInt("OccurrenceCount"), OptionalBlob(row, "ReadingGradesJson"), row.OptionalInt("MissedApprovedCount"),
                    OptionalBlob(row, "MissedApprovedJson"), row.Int("IsIncomplete") != 0, row.OptionalInt("Attempts"),
                    OptionalBlob(row, "AnalysisComparisonJson"), row.OptionalLong("ParserWork"), row.OptionalString("LowercaseOf"), []);
            }
            if (!row.IsNull("IdentityDigest"))
            {
                current!.Analyses.Add((row.OptionalString("CategoryGuid"), row.String("MorphemeGuidsJson"),
                    row.Int("RootIndex"), row.String("IdentityDigest")));
            }
        }
        if (current is not null) result.Add((currentOrdinal, current));
        return InOrdinalOrder(result);
    }

    private static byte[]? OptionalBlob(NamedColumns row, string column) =>
        row.IsNull(column) ? null : (byte[])row.Value(column);

    /// <inheritdoc />
    public AssessmentRecord? GetCurrent()
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        string? currentId;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT CurrentAssessmentId FROM MotifMetadata WHERE Id = 1;";
            RepositoryReadCounters.QueryExecuted();
            currentId = command.ExecuteScalar() as string;
        }
        if (currentId is null) return null;

        var header = ReadHeader(connection, transaction, currentId) ?? throw new InvalidDataException(
            $"MotifMetadata points at current Assessment '{currentId}', which is not recorded " +
            "(store inconsistency).");
        header.RequireWords();
        return header with
        {
            Details = LoadWordDetails(connection, header, ReadWords(connection, currentId, null, transaction), transaction)
        };
    }

    /// <inheritdoc />
    public void DeleteByProposal(CanonicalId proposalId, string? exceptAssessmentId)
    {
        using var connection = _database.OpenConnection();
        using var onDisk = AssessmentRetention.TemporaryFilesForRemoval(connection);
        using var transaction = connection.BeginTransaction();
        AssessmentRetention.SweepProposal(connection, transaction, proposalId.Value, exceptAssessmentId);
        transaction.Commit();
    }

    private static void InsertInvocation(
        SqliteConnection connection, SqliteTransaction transaction, BatchInvocationEvidence invocation,
        string invocationJson)
    {
        if (string.IsNullOrWhiteSpace(invocation.InvocationId))
            throw new ArgumentException("An invocation id is required.", nameof(invocation));
        using var find = connection.CreateCommand();
        find.Transaction = transaction;
        find.CommandText = "SELECT EvidenceJson, InputProfileJson FROM AssessmentInvocations WHERE InvocationId = $id;";
        find.Parameters.AddWithValue("$id", invocation.InvocationId);
        using (var existing = find.ExecuteReader())
        {
            if (existing.Read())
            {
                var found = new NamedColumns(existing);
                if (ReadInvocation(found.String("EvidenceJson"), found.OptionalString("InputProfileJson")) != invocation)
                    throw new InvalidOperationException($"Invocation '{invocation.InvocationId}' already records different evidence.");
                return;
            }
        }
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO AssessmentInvocations (InvocationId, EvidenceJson, InputProfileJson)
            VALUES ($id, $evidence, $profile);
            """;
        insert.Parameters.AddWithValue("$id", invocation.InvocationId);
        insert.Parameters.AddWithValue("$evidence", invocationJson);
        insert.Parameters.AddWithValue("$profile", invocation.InputProfile is { } profile
            ? JsonSerializer.Serialize(profile, InvocationJsonOptions) : (object)DBNull.Value);
        insert.ExecuteNonQuery();
    }

    private static void InsertHeader(
        SqliteConnection connection, SqliteTransaction transaction, PreparedAssessmentHeader prepared)
    {
        var assessment = prepared.Record;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO Assessments
                (AssessmentId, SubjectKind, SubjectJson, SelectionName, SelectionWordsJson, SelectionSha256, SelectionProvenanceJson,
                 OutcomeDigest, SemanticDigest, GrammarSourceSha256, ModelFingerprint, Pipeline,
                 DiagnosticCount, SavedUtc, ProposalId, ProposalIntentDigest, Assessor, Kind,
                 ScopeJson, ScopeDigest, TokeniserName, TokeniserVersion, BaselineToken, InvocationId, ReplacesAssessmentId,
                 BaseAssessmentId, SelectionWordsPayload, ScopePayload, WorkDeltaPayload)
            VALUES
                ($id, $subjectKind, $subjectJson, $selectionName, $selectionWords, $selectionSha, $selectionProvenance,
                 $outcomeDigest, $semanticDigest, $grammarSha, $modelFingerprint, $pipeline,
                 $diagnosticCount, $savedUtc, $proposalId, $proposalIntentDigest, $assessor, $kind,
                 $scopeJson, $scopeDigest, $tokeniserName, $tokeniserVersion, $baselineToken, $invocationId, $replacesAssessmentId,
                 $baseAssessmentId, $selectionWordsPayload, $scopePayload, $workDeltaPayload);
            """;
        var words = assessment.Subject as AssessmentSubject.Words;
        var material = assessment.Material as AssessmentRecordMaterial.Words;
        command.Parameters.AddWithValue("$id", assessment.AssessmentId);
        command.Parameters.AddWithValue("$subjectKind", words is null ? "phonologyExamples" : "words");
        command.Parameters.AddWithValue("$subjectJson", words is null
            ? JsonSerializer.Serialize(((AssessmentSubject.PhonologyExamples)assessment.Subject).Revision,
                SIL.Motif.Contract.Phonology.PhonologyJson.CreateOptions()) : DBNull.Value);
        command.Parameters.AddWithValue("$selectionName", (object?)words?.Selection.Name ?? DBNull.Value);
        command.Parameters.AddWithValue("$selectionWords", (object?)prepared.SelectionWordsJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$selectionSha", (object?)words?.Selection.Sha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("$selectionProvenance",
            (object?)prepared.SelectionProvenanceJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$outcomeDigest", (object?)assessment.OutcomeDigest ?? DBNull.Value);
        command.Parameters.AddWithValue("$semanticDigest", (object?)assessment.SemanticDigest ?? DBNull.Value);
        command.Parameters.AddWithValue("$grammarSha", assessment.GrammarSourceSha256);
        command.Parameters.AddWithValue("$modelFingerprint", (object?)assessment.ModelFingerprint ?? DBNull.Value);
        command.Parameters.AddWithValue("$pipeline", (object?)assessment.Pipeline ?? DBNull.Value);
        command.Parameters.AddWithValue("$diagnosticCount", (object?)assessment.DiagnosticCount ?? DBNull.Value);
        command.Parameters.AddWithValue("$savedUtc",
            assessment.SavedUtc ?? DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$proposalId", (object?)assessment.ProposalId?.Value ?? DBNull.Value);
        command.Parameters.AddWithValue("$proposalIntentDigest", (object?)assessment.ProposalIntentDigest ?? DBNull.Value);
        command.Parameters.AddWithValue("$assessor", assessment.Assessor);
        command.Parameters.AddWithValue("$kind", assessment.Kind);
        command.Parameters.AddWithValue("$scopeJson", prepared.ScopeJson);
        command.Parameters.AddWithValue("$scopeDigest", assessment.ScopeDigest);
        command.Parameters.AddWithValue("$tokeniserName", (object?)words?.TokeniserName ?? DBNull.Value);
        command.Parameters.AddWithValue("$tokeniserVersion", (object?)words?.TokeniserVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("$baselineToken", assessment.BaselineToken);
        command.Parameters.AddWithValue("$invocationId", (object?)material?.Invocation?.InvocationId ?? DBNull.Value);
        command.Parameters.AddWithValue("$replacesAssessmentId", (object?)assessment.ReplacesAssessmentId ?? DBNull.Value);
        command.Parameters.AddWithValue("$baseAssessmentId", (object?)prepared.EffectiveBaseId ?? DBNull.Value);
        command.Parameters.AddWithValue("$selectionWordsPayload", (object?)prepared.SelectionWordsPayload?.Hash ?? DBNull.Value);
        command.Parameters.AddWithValue("$scopePayload", (object?)prepared.ScopePayload?.Hash ?? DBNull.Value);
        command.Parameters.AddWithValue("$workDeltaPayload", (object?)prepared.WorkDeltaPayload?.Hash ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private static long AllocateAssessedWordIds(SqliteConnection connection, SqliteTransaction transaction, int count)
    {
        // AUTOINCREMENT never reuses an id, so the next one is past both the sequence and the table.
        using var next = connection.CreateCommand();
        next.Transaction = transaction;
        next.CommandText = """
            SELECT MAX(COALESCE((SELECT seq FROM sqlite_sequence WHERE name = 'AssessedWords'), 0),
                       COALESCE((SELECT MAX(AssessedWordId) FROM AssessedWords), 0));
            """;
        var highWater = (long)next.ExecuteScalar()!;
        // Ids never wrap or repeat; the Assessment rolls back instead (pinned by `IdAllocationNeverWraps`).
        if (highWater > long.MaxValue - count)
            throw new InvalidOperationException(
                "The project's store has no assessed-word ids left, so the Assessment was not recorded.");
        return highWater + 1;
    }

    private static void InsertWordsChunked<TRow>(
        SqliteConnection connection, SqliteTransaction transaction, string assessmentId,
        IReadOnlyList<TRow> rows, Func<TRow, int, (AssessedWord Word, int Ordinal)> select,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return;
        var firstId = AllocateAssessedWordIds(connection, transaction, rows.Count);
        for (var start = 0; start < rows.Count; start += WordInsertChunkSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(WordInsertChunkSize, rows.Count - start);
            var (wordRows, analyses) = PrepareChunk(assessmentId, rows, start, count, firstId, (row, idx) =>
            {
                var selected = select(row, idx);
                return (selected.Word, selected.Ordinal >= 0 ? selected.Ordinal : idx);
            });
            InsertPreparedWordAndAnalysisChunk(connection, transaction, wordRows, analyses);
        }
    }

    private static void InsertPreparedWordAndAnalysisChunk(
        SqliteConnection connection, SqliteTransaction transaction, AssessedWordRow[] wordRows, AnalysisRow[] analyses)
    {
        var collector = new PayloadCollector();
        for (var i = 0; i < wordRows.Length; i++) wordRows[i].Write(collector);
        if (collector.Payloads.Count > 0)
        {
            InsertRows(connection, transaction, collector.Payloads.Select(payload => new PayloadRow { Payload = payload }).ToArray(),
                " ON CONFLICT(Hash) DO UPDATE SET Payload = CASE WHEN Payload = excluded.Payload THEN Payload ELSE NULL END");
        }
        InsertRows(connection, transaction, wordRows);
        if (analyses.Length > 0) InsertRows(connection, transaction, analyses);
    }

    private static readonly int PrepareParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8);

    // Many rows per statement keep the write lock to a few statements per hundred words.
    private const int RowsPerStatement = 100;

    private static void InsertRows<TRow>(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<TRow> rows, string suffix = "") where TRow : struct, IStoredRow =>
        RowInserter.InsertBatched(connection, transaction, rows, RowsPerStatement, suffix);

    private const string HeaderSelectSql = """
        SELECT AssessmentId, ProposalId, ProposalIntentDigest, Assessor, Kind, ScopeJson, ScopeDigest,
               TokeniserName, TokeniserVersion, BaselineToken, SelectionName, SelectionWordsJson, SelectionSha256,
               SelectionProvenanceJson, OutcomeDigest, SemanticDigest, GrammarSourceSha256, ModelFingerprint,
               Pipeline, DiagnosticCount, SavedUtc,
               (SELECT EvidenceJson FROM AssessmentInvocations ai WHERE ai.InvocationId = Assessments.InvocationId) AS InvocationEvidenceJson,
               ReplacesAssessmentId, SubjectKind, SubjectJson,
               (SELECT InputProfileJson FROM AssessmentInvocations ai WHERE ai.InvocationId = Assessments.InvocationId) AS InvocationInputProfileJson,
               BaseAssessmentId,
               (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = Assessments.SelectionWordsPayload) AS SelectionWordsPayload,
               (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = Assessments.ScopePayload) AS ScopePayload,
               (Assessments.SelectionWordsPayload IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = Assessments.SelectionWordsPayload)) OR
               (Assessments.ScopePayload IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = Assessments.ScopePayload)) AS HeaderPayloadMissing
        FROM Assessments
        """;

    private static AssessmentRecord? ReadHeader(SqliteConnection connection, SqliteTransaction? transaction, string assessmentId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = HeaderSelectSql + " WHERE AssessmentId = $id;";
        command.Parameters.AddWithValue("$id", assessmentId);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadHeader(new NamedColumns(reader)) : null;
    }

    private static AssessmentRecord? GetHeader(SqliteConnection connection, string assessmentId) =>
        ReadHeader(connection, null, assessmentId);

    private static AssessmentRecord ReadHeader(NamedColumns row)
    {
        RepositoryReadCounters.RecordDeserialized();
        if (row.Bool("HeaderPayloadMissing"))
            throw new InvalidDataException("An Assessment header payload is missing.");
        var scopeJson = row.IsNull("ScopePayload") ? row.String("ScopeJson") : Decompress(row, "ScopePayload");
        AssessmentSubject subject = row.String("SubjectKind") switch
        {
            "words" => new AssessmentSubject.Words(new Selection(row.String("SelectionName"),
                JsonSerializer.Deserialize<List<string>>(
                    row.OptionalString("SelectionWordsJson") ??
                    (row.IsNull("SelectionWordsPayload") ? throw new InvalidDataException("Missing selection words.") : Decompress(row, "SelectionWordsPayload")))!,
                row.String("SelectionSha256"),
                row.OptionalString("SelectionProvenanceJson") is { } provenance
                    ? JsonSerializer.Deserialize<CorpusProvenance>(provenance) : null),
                row.String("TokeniserName"), row.String("TokeniserVersion")),
            "phonologyExamples" => new AssessmentSubject.PhonologyExamples(
                JsonSerializer.Deserialize<SIL.Motif.Contract.Phonology.PhonologyRevisionReference>(row.String("SubjectJson"),
                    SIL.Motif.Contract.Phonology.PhonologyJson.CreateOptions())
                ?? throw new InvalidDataException("Missing phonology subject.")),
            _ => throw new InvalidDataException("Unknown stored Assessment subject."),
        };
        return new AssessmentRecord(
            AssessmentId: row.String("AssessmentId"),
            ProposalId: row.OptionalString("ProposalId") is { } proposalId ? CanonicalId.Parse(proposalId) : null,
            ProposalIntentDigest: row.OptionalString("ProposalIntentDigest"),
            Assessor: row.String("Assessor"),
            Kind: row.String("Kind"),
            ScopeJson: scopeJson,
            ScopeDigest: row.String("ScopeDigest"),
            Subject: subject,
            BaselineToken: row.String("BaselineToken"),
            OutcomeDigest: row.OptionalString("OutcomeDigest"),
            SemanticDigest: row.OptionalString("SemanticDigest"),
            GrammarSourceSha256: row.String("GrammarSourceSha256"),
            ModelFingerprint: row.OptionalString("ModelFingerprint"),
            Pipeline: row.OptionalString("Pipeline"),
            DiagnosticCount: row.OptionalInt("DiagnosticCount"),
            SavedUtc: row.String("SavedUtc"),
            Details: subject is AssessmentSubject.Words
                ? new AssessmentRecordDetails.Unloaded(
                    row.OptionalString("InvocationEvidenceJson") is { } evidence
                        ? ReadInvocation(evidence, row.OptionalString("InvocationInputProfileJson")) : null)
                : new AssessmentRecordDetails.Unloaded())
        {
            ReplacesAssessmentId = row.OptionalString("ReplacesAssessmentId"),
            BaseAssessmentId = row.OptionalString("BaseAssessmentId"),
        };
    }

    private static AssessmentRecordDetails.Words LoadWordDetails(SqliteConnection connection,
        AssessmentRecord header, IReadOnlyList<AssessedWord> rows,
        SqliteTransaction? transaction = null)
    {
        header.RequireWords();
        return new AssessmentRecordDetails.Words(rows, header.Invocation);
    }

    private static BatchInvocationEvidence ReadInvocation(string json, string? profileJson)
    {
        try
        {
            var evidence = JsonSerializer.Deserialize<BatchInvocationEvidence>(json, InvocationJsonOptions)
                ?? throw new JsonException("Missing invocation evidence.");
            return profileJson is null ? evidence : evidence with
            {
                InputProfile = JsonSerializer.Deserialize<BatchInputProfile>(profileJson, InvocationJsonOptions)
                    ?? throw new JsonException("Missing invocation input profile."),
            };
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "The stored invocation evidence is obsolete or invalid; delete the project .motif.db file and recreate the Assessments.",
                exception);
        }
    }

    private static byte[] Compress(string value)
    {
        using var output = new MemoryStream();
        using (var compressed = new BrotliStream(output, CompressionLevel.Optimal, leaveOpen: true))
            compressed.Write(Encoding.UTF8.GetBytes(value));
        return output.ToArray();
    }

    // Streams through the compressor so the serialized rows never exist as one string or one byte array.
    private static byte[] CompressJson<T>(T value)
    {
        using var output = new MemoryStream();
        using (var compressed = new BrotliStream(output, CompressionLevel.Optimal, leaveOpen: true))
            JsonSerializer.Serialize(compressed, value);
        return output.ToArray();
    }

    private static string Decompress(NamedColumns row, string column) =>
        DecompressBytes((byte[])row.Value(column));

    private static string DecompressBytes(byte[] compressedBytes) =>
        Encoding.UTF8.GetString(StoredPayload.DecompressBytes(compressedBytes));

    private static DeltaManifest? ReadDeltaManifest(byte[]? workDeltaBytes) =>
        workDeltaBytes is null ? null
        : JsonSerializer.Deserialize<DeltaManifest>(DecompressBytes(workDeltaBytes))
          ?? throw new InvalidDataException("Invalid Assessment work delta payload.");

    private static string ResolveWordSetOwner(SqliteConnection connection, SqliteTransaction? transaction, string assessmentId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COALESCE((SELECT OwnerAssessmentId FROM AssessmentWordSetBindings WHERE AssessmentId = $id), $id);";
        command.Parameters.AddWithValue("$id", assessmentId);
        return (command.ExecuteScalar() as string) ?? assessmentId;
    }

    private sealed record HopHeader(string? BaseAssessmentId, byte[]? WorkDeltaBytes, IReadOnlyList<string> SelectionWords);

    private static HopHeader? ReadHopHeader(
        SqliteConnection connection, SqliteTransaction? transaction, string ownerId, bool includeSelection)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = includeSelection
            ? """
              SELECT BaseAssessmentId, SelectionWordsJson,
                     (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = Assessments.SelectionWordsPayload) AS SelectionWordsPayload,
                     (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = Assessments.WorkDeltaPayload) AS WorkDeltaPayload,
                     (WorkDeltaPayload IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = Assessments.WorkDeltaPayload)) OR
                     (SelectionWordsPayload IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = Assessments.SelectionWordsPayload)) AS PayloadMissing
              FROM Assessments WHERE AssessmentId = $id;
              """
            : """
              SELECT BaseAssessmentId,
                     (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = Assessments.WorkDeltaPayload) AS WorkDeltaPayload,
                     (WorkDeltaPayload IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = Assessments.WorkDeltaPayload)) AS PayloadMissing
              FROM Assessments WHERE AssessmentId = $id;
              """;
        command.Parameters.AddWithValue("$id", ownerId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var row = new NamedColumns(reader);
        if (row.Bool("PayloadMissing"))
            throw new InvalidDataException("An Assessment header payload is missing.");
        var baseId = row.OptionalString("BaseAssessmentId");
        var workDeltaBytes = row.IsNull("WorkDeltaPayload") ? null : (byte[])row.Value("WorkDeltaPayload");
        IReadOnlyList<string> selectionWords = [];
        if (includeSelection)
        {
            var wordsJson = row.OptionalString("SelectionWordsJson")
                ?? (row.IsNull("SelectionWordsPayload") ? "[]" : Decompress(row, "SelectionWordsPayload"));
            selectionWords = JsonSerializer.Deserialize<List<string>>(wordsJson) ?? [];
        }
        return new HopHeader(baseId, workDeltaBytes, selectionWords);
    }

    private static List<AssessmentChainHop> ResolveChain(
        SqliteConnection connection, SqliteTransaction? transaction, string assessmentId)
    {
        var chain = new List<AssessmentChainHop>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var currentId = assessmentId;
        while (currentId is not null)
        {
            var ownerId = ResolveWordSetOwner(connection, transaction, currentId);
            if (!visited.Add(ownerId))
                throw new InvalidDataException($"Circular BaseAssessmentId reference detected at '{ownerId}'.");
            var header = ReadHopHeader(connection, transaction, ownerId, includeSelection: true)
                ?? throw new InvalidDataException($"Base Assessment '{ownerId}' is missing.");
            chain.Add(new AssessmentChainHop(ownerId, header.BaseAssessmentId, header.WorkDeltaBytes, header.SelectionWords));
            currentId = header.BaseAssessmentId;
        }
        chain.Reverse();
        return chain;
    }

    private static List<TWord> MergeChain<TWord>(
        IReadOnlyList<AssessmentChainHop> chain,
        IReadOnlySet<string>? wordForms,
        bool ordered,
        Func<AssessmentChainHop, List<(int OrdinalIndex, TWord Item)>> readHop,
        Func<TWord, string> getWord,
        Func<TWord, WorkDeltaEntry, TWord>? applyWorkUpdate = null,
        Func<TWord, TWord>? clearEnrichment = null)
    {
        if (chain.Count == 1 && (wordForms is null || !ordered))
            return readHop(chain[0]).ConvertAll(item => item.Item);

        var byWord = new Dictionary<string, TWord>(StringComparer.Ordinal);
        var currentOrder = ordered && wordForms is null ? new List<string>() : null;
        for (var hopIndex = 0; hopIndex < chain.Count; hopIndex++)
        {
            var hop = chain[hopIndex];
            var manifest = ReadDeltaManifest(hop.WorkDeltaBytes);
            HashSet<string>? removedSet;
            if (manifest is { RestrictToSelection: true })
            {
                var kept = hop.SelectionWords.ToHashSet(StringComparer.Ordinal);
                if (manifest.KeptExtras is { Count: > 0 } extras) kept.UnionWith(extras);
                if (manifest.RemovedWords is { Count: > 0 } removedInSelection) kept.ExceptWith(removedInSelection);
                var dropped = byWord.Keys.Where(w => !kept.Contains(w)).ToList();
                foreach (var w in dropped)
                    if (wordForms is null || wordForms.Contains(w)) byWord.Remove(w);
                removedSet = currentOrder is null ? null
                    : currentOrder.Where(w => !kept.Contains(w)).ToHashSet(StringComparer.Ordinal);
            }
            else
            {
                removedSet = manifest?.RemovedWords is { Count: > 0 } removed
                    ? removed.ToHashSet(StringComparer.Ordinal) : null;
                if (removedSet is not null)
                    foreach (var w in removedSet)
                        if (wordForms is null || wordForms.Contains(w)) byWord.Remove(w);
            }
            if (applyWorkUpdate is not null && manifest?.WorkUpdates is { Count: > 0 } workUpdates)
            {
                foreach (var entry in workUpdates)
                    if ((wordForms is null || wordForms.Contains(entry.Word)) && byWord.TryGetValue(entry.Word, out var existing))
                        byWord[entry.Word] = applyWorkUpdate(existing, entry);
            }

            if (clearEnrichment is not null && manifest is { ClearsEnrichment: true })
                foreach (var word in byWord.Keys.ToArray()) byWord[word] = clearEnrichment(byWord[word]);

            var hopRows = readHop(hop);
            var deltaOrdinals = currentOrder is null ? null : new List<(int OrdinalIndex, string Word)>(hopRows.Count);
            foreach (var (ordinal, item) in hopRows)
            {
                var word = getWord(item);
                byWord[word] = item;
                deltaOrdinals?.Add((ordinal, word));
            }
            if (currentOrder is not null)
            {
                if (hopIndex == 0) currentOrder = hopRows.ConvertAll(item => getWord(item.Item));
                else if (manifest?.WordOrder is { } explicitOrder) currentOrder = [.. explicitOrder];
                else currentOrder = ComputeMergedOrder(hop.SelectionWords, currentOrder, deltaOrdinals!, removedSet);
            }
        }

        if (currentOrder is not null)
        {
            var orderedList = new List<TWord>(currentOrder.Count);
            foreach (var w in currentOrder) orderedList.Add(byWord[w]);
            return orderedList;
        }
        if (wordForms is null) return [.. byWord.Values];

        var tipSelection = chain[^1].SelectionWords;
        var rank = new Dictionary<string, int>(tipSelection.Count, StringComparer.Ordinal);
        for (var i = 0; i < tipSelection.Count; i++) rank.TryAdd(tipSelection[i], i);
        return byWord.Values
            .OrderBy(item => rank.TryGetValue(getWord(item), out var idx) ? idx : int.MaxValue)
            .ThenBy(getWord, StringComparer.Ordinal)
            .ToList();
    }

    internal enum WordProjection
    {
        Full,
        MorphologyOnly,
        CorrectnessOnly,
        OverviewOnly,
    }

    // One streaming pass over a word/analysis join, grouped by word — no N+1 querying.
    private static List<AssessedWord> ReadWords(SqliteConnection connection, string assessmentId,
        IReadOnlySet<string>? wordForms = null, SqliteTransaction? transaction = null,
        WordProjection projection = WordProjection.Full)
    {
        var chain = ResolveChain(connection, transaction, assessmentId);
        return MergeChain(
            chain, wordForms, ordered: wordForms is null,
            hop => ReadWordsDirect(connection, hop.OwnerAssessmentId, wordForms, transaction,
                requireContiguous: ReferenceEquals(hop, chain[0]) && wordForms is null, projection: projection),
            static word => word.Word,
            ApplyWorkUpdate,
            static word => word with
            {
                OccurrenceCount = null, MissedApprovedCount = null, ReadingGrades = null, MissedApproved = null,
                AnalysisComparison = null,
            });
    }

    private static AssessedWord ApplyWorkUpdate(AssessedWord word, WorkDeltaEntry entry)
    {
        var updated = word with { ParserWork = entry.ParserWork };
        if (entry.ElapsedChanged) updated = updated with { ElapsedMs = entry.ElapsedMs };
        if (entry.AttemptsChanged || entry.Attempts is not null)
        {
            updated = updated with
            {
                Attempts = entry.Attempts,
                Morphology = updated.Morphology is null ? null : updated.Morphology with { Attempts = entry.Attempts },
            };
        }
        return updated;
    }

    internal static string WordReadSql(WordProjection projection) => projection switch
    {
        WordProjection.MorphologyOnly => """
          SELECT aw.AssessedWordId, aw.Word, aw.Outcome, aw.ElapsedMs, aw.RawSignature, aw.OrdinalIndex,
                 aw.IsIncomplete, aw.Attempts, aw.ParserWork, aw.LowercaseOf,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson) AS MorphologyPayload,
                 (aw.MorphologyJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson)) AS PayloadMissing
          FROM AssessedWords aw
          WHERE aw.AssessmentId = $id
            AND ($forms IS NULL OR aw.Word IN (SELECT value FROM json_each($forms)))
          ORDER BY aw.AssessedWordId;
          """,
        WordProjection.CorrectnessOnly => """
          SELECT aw.AssessedWordId, aw.Word, aw.Outcome, aw.ElapsedMs, aw.RawSignature, aw.OrdinalIndex,
                 aw.IsIncomplete, aw.Attempts, aw.ParserWork, aw.LowercaseOf,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson) AS MorphologyPayload,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.CorrectnessJson) AS CorrectnessPayload,
                 (aw.MorphologyJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson)) OR
                 (aw.CorrectnessJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.CorrectnessJson)) AS PayloadMissing
          FROM AssessedWords aw
          WHERE aw.AssessmentId = $id
            AND ($forms IS NULL OR aw.Word IN (SELECT value FROM json_each($forms)))
          ORDER BY aw.AssessedWordId;
          """,
        WordProjection.OverviewOnly => """
          SELECT aw.AssessedWordId, aw.Word, aw.Outcome, aw.ElapsedMs, aw.RawSignature, aw.OrdinalIndex,
                 aw.ProjectStanding, aw.OccurrenceCount, aw.MissedApprovedCount, aw.IsIncomplete, aw.Attempts,
                 aw.ParserWork, aw.LowercaseOf,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson) AS MorphologyPayload,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.ReadingGradesJson) AS ReadingGradesPayload,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.AnalysisComparisonJson) AS AnalysisComparisonPayload,
                 (aw.MorphologyJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson)) OR
                 (aw.ReadingGradesJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.ReadingGradesJson)) OR
                 (aw.AnalysisComparisonJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.AnalysisComparisonJson)) AS PayloadMissing
          FROM AssessedWords aw
          WHERE aw.AssessmentId = $id
            AND ($forms IS NULL OR aw.Word IN (SELECT value FROM json_each($forms)))
          ORDER BY aw.AssessedWordId;
          """,
        _ => """
          SELECT aw.AssessedWordId, aw.Word, aw.Outcome, aw.ElapsedMs,
                 pa.CategoryGuid, pa.MorphemeGuidsJson, pa.RootIndex, pa.IdentityDigest, aw.RawSignature,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson) AS MorphologyPayload,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.CorrectnessJson) AS CorrectnessPayload, aw.OrdinalIndex, aw.ProjectStanding, aw.OccurrenceCount,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.ReadingGradesJson) AS ReadingGradesPayload,
                 aw.MissedApprovedCount, aw.IsIncomplete,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.MissedApprovedJson) AS MissedApprovedPayload, aw.Attempts,
                 (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.AnalysisComparisonJson) AS AnalysisComparisonPayload,
                 aw.ParserWork,
                 (aw.MorphologyJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson)) OR
                 (aw.CorrectnessJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.CorrectnessJson)) OR
                 (aw.ReadingGradesJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.ReadingGradesJson)) OR
                 (aw.AnalysisComparisonJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.AnalysisComparisonJson)) OR
                 (aw.MissedApprovedJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.MissedApprovedJson)) AS PayloadMissing,
                 aw.LowercaseOf
          FROM AssessedWords aw
          LEFT JOIN ParsedAnalyses pa ON pa.AssessedWordId = aw.AssessedWordId
          WHERE aw.AssessmentId = $id
            AND ($forms IS NULL OR aw.Word IN (SELECT value FROM json_each($forms)))
          ORDER BY aw.AssessedWordId, pa.OrdinalIndex;
          """,
    };

    private static List<(int OrdinalIndex, AssessedWord Word)> ReadWordsDirect(
        SqliteConnection connection, string ownerAssessmentId,
        IReadOnlySet<string>? wordForms, SqliteTransaction? transaction, bool requireContiguous,
        WordProjection projection = WordProjection.Full)
    {
        var words = InOrdinalOrder(
            StreamWordsDirect(connection, ownerAssessmentId, wordForms, transaction, projection).ToList());
        if (requireContiguous && words.Where((word, index) => word.OrdinalIndex != index).Any())
            throw new InvalidDataException("Assessment case ordinals must be contiguous and begin at zero.");
        return words;
    }

    // Stored order, one word at a time.
    private static IEnumerable<(int OrdinalIndex, AssessedWord Word)> StreamWordsDirect(
        SqliteConnection connection, string ownerAssessmentId,
        IReadOnlySet<string>? wordForms, SqliteTransaction? transaction, WordProjection projection)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = WordReadSql(projection);
        command.Parameters.AddWithValue("$id", ownerAssessmentId);
        command.Parameters.AddWithValue("$forms", wordForms is null ? DBNull.Value :
            JsonSerializer.Serialize(wordForms));

        long? currentWordId = null;
        int currentOrdinal = 0;
        string currentWord = "";
        string currentOutcome = "";
        int? currentElapsedMs = null;
        string? currentSignature = null;
        ParseWordEvidence? currentMorphology = null;
        WordCorrectness? currentCorrectness = null;
        string? currentStanding = null;
        int? currentOccurrenceCount = null;
        IReadOnlyList<string>? currentReadingGrades = null;
        WordAnalysisComparison? currentComparison = null;
        int? currentMissedApprovedCount = null;
        IReadOnlyList<ParserReading>? currentMissedApproved = null;
        bool currentIncomplete = false;
        int? currentAttempts = null;
        long? currentParserWork = null;
        string? currentLowercaseOf = null;
        List<ParsedAnalysis> currentAnalyses = [];

        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        var row = new NamedColumns(reader);
        while (reader.Read())
        {
            var wordId = row.Long("AssessedWordId");
            if (wordId != currentWordId)
            {
                if (row.Bool("PayloadMissing")) throw new InvalidDataException("An Assessment word payload is missing.");
                if (currentWordId is not null)
                {
                    RepositoryReadCounters.RecordDeserialized();
                    yield return (currentOrdinal, new AssessedWord(currentWord, currentOutcome, currentAnalyses, currentElapsedMs, currentSignature)
                    { Morphology = currentMorphology, Correctness = currentCorrectness,
                        ProjectStanding = currentStanding, OccurrenceCount = currentOccurrenceCount,
                        ReadingGrades = currentReadingGrades, AnalysisComparison = currentComparison, MissedApprovedCount = currentMissedApprovedCount,
                        MissedApproved = currentMissedApproved, IsIncomplete = currentIncomplete,
                        Attempts = currentAttempts, ParserWork = currentParserWork, LowercaseOf = currentLowercaseOf });
                }
                currentWordId = wordId;
                currentOrdinal = row.Int("OrdinalIndex");
                currentWord = row.String("Word");
                currentOutcome = row.String("Outcome");
                currentElapsedMs = row.OptionalInt("ElapsedMs");
                currentSignature = row.OptionalString("RawSignature");
                // Older copies hold real times; a delta over one must not show them.
                currentMorphology = row.IsNull("MorphologyPayload") ? null : CanonicalizeMorphology(
                    JsonSerializer.Deserialize<ParseWordEvidence>(Decompress(row, "MorphologyPayload"), ParseMorphEvidence.StoredJsonOptions));
                currentIncomplete = row.Int("IsIncomplete") != 0;
                currentAttempts = row.OptionalInt("Attempts");
                currentParserWork = row.OptionalLong("ParserWork");
                currentLowercaseOf = row.OptionalString("LowercaseOf");
                currentAnalyses = [];
                if (projection is WordProjection.CorrectnessOnly or WordProjection.Full)
                {
                    currentCorrectness = row.IsNull("CorrectnessPayload") ? null
                        : JsonSerializer.Deserialize<WordCorrectness>(Decompress(row, "CorrectnessPayload"), ParseMorphEvidence.JsonOptions);
                }
                if (projection is WordProjection.OverviewOnly or WordProjection.Full)
                {
                    currentStanding = row.OptionalString("ProjectStanding");
                    currentOccurrenceCount = row.OptionalInt("OccurrenceCount");
                    currentReadingGrades = row.IsNull("ReadingGradesPayload") ? null : JsonSerializer.Deserialize<string[]>(Decompress(row, "ReadingGradesPayload"));
                    currentMissedApprovedCount = row.OptionalInt("MissedApprovedCount");
                    currentComparison = row.IsNull("AnalysisComparisonPayload") ? null
                        : JsonSerializer.Deserialize<WordAnalysisComparison>(Decompress(row, "AnalysisComparisonPayload"), ParseMorphEvidence.JsonOptions);
                }
                if (projection == WordProjection.Full)
                {
                    currentMissedApproved = row.IsNull("MissedApprovedPayload") ? null
                        : JsonSerializer.Deserialize<ParserReading[]>(Decompress(row, "MissedApprovedPayload"), ParseMorphEvidence.JsonOptions);
                }
            }

            if (projection == WordProjection.Full && !row.IsNull("IdentityDigest")) // NULL here means no analysis row; the column itself is NOT NULL.
            {
                RepositoryReadCounters.RecordDeserialized();
                currentAnalyses.Add(new ParsedAnalysis(
                    CategoryGuid: row.OptionalString("CategoryGuid"),
                    MorphemeGuids: JsonSerializer.Deserialize<List<string>>(row.String("MorphemeGuidsJson"))!,
                    RootIndex: row.Int("RootIndex"),
                    IdentityDigest: row.String("IdentityDigest")));
            }
        }

        if (currentWordId is not null)
        {
            RepositoryReadCounters.RecordDeserialized();
            yield return (currentOrdinal, new AssessedWord(currentWord, currentOutcome, currentAnalyses, currentElapsedMs, currentSignature)
            { Morphology = currentMorphology, Correctness = currentCorrectness,
                ProjectStanding = currentStanding, OccurrenceCount = currentOccurrenceCount,
                ReadingGrades = currentReadingGrades, AnalysisComparison = currentComparison, MissedApprovedCount = currentMissedApprovedCount,
                MissedApproved = currentMissedApproved, IsIncomplete = currentIncomplete,
                Attempts = currentAttempts, ParserWork = currentParserWork, LowercaseOf = currentLowercaseOf });
        }
    }

    // Ordering by ordinal in SQL would sort every payload as temporary data.
    private static List<(int OrdinalIndex, T Item)> InOrdinalOrder<T>(List<(int OrdinalIndex, T Item)> rows) =>
        rows.OrderBy(row => row.OrdinalIndex).ToList();

    internal sealed record OwnDeltaWords(
        string? BaseAssessmentId,
        IReadOnlyList<AssessedWord> ChangedWords,
        IReadOnlyList<string> RemovedWords);

    internal OwnDeltaWords ReadOwnDeltaWords(string assessmentId, bool includeRestrictedRemoved = true)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var ownerId = ResolveWordSetOwner(connection, transaction, assessmentId);
        var header = ReadHopHeader(connection, transaction, ownerId, includeSelection: false)
            ?? throw new KeyNotFoundException($"Assessment '{assessmentId}' was not found.");
        var manifest = ReadDeltaManifest(header.WorkDeltaBytes);
        var words = ReadWordsDirect(connection, ownerId, null, transaction, requireContiguous: header.BaseAssessmentId is null)
            .ConvertAll(item => item.Word);
        if (manifest is { RestrictToSelection: true } && header.BaseAssessmentId is not null && includeRestrictedRemoved)
        {
            var fullHeader = ReadHopHeader(connection, transaction, ownerId, includeSelection: true)
                ?? throw new KeyNotFoundException($"Assessment '{assessmentId}' was not found.");
            var kept = fullHeader.SelectionWords.ToHashSet(StringComparer.Ordinal);
            if (manifest.KeptExtras is { Count: > 0 } extras) kept.UnionWith(extras);
            if (manifest.RemovedWords is { Count: > 0 } removedInSelection) kept.ExceptWith(removedInSelection);
            foreach (var w in words) kept.Add(w.Word);
            var baseChain = ResolveChain(connection, transaction, header.BaseAssessmentId);
            var baseNames = MergeChain(
                baseChain, null, ordered: false,
                hop => ReadWordNamesDirect(connection, transaction, hop.OwnerAssessmentId),
                static name => name);
            var removed = baseNames.Where(name => !kept.Contains(name)).ToArray();
            return new OwnDeltaWords(header.BaseAssessmentId, words, removed);
        }
        return new OwnDeltaWords(header.BaseAssessmentId, words, manifest?.RemovedWords ?? []);
    }

    private static List<(int OrdinalIndex, string Word)> ReadWordNamesDirect(
        SqliteConnection connection, SqliteTransaction transaction, string ownerAssessmentId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT OrdinalIndex, Word FROM AssessedWords WHERE AssessmentId = $id ORDER BY OrdinalIndex;";
        command.Parameters.AddWithValue("$id", ownerAssessmentId);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        var list = new List<(int OrdinalIndex, string Word)>();
        while (reader.Read())
            list.Add((reader.GetInt32(0), reader.GetString(1)));
        return list;
    }

    internal void VerifyChainsAvailable(IEnumerable<string> assessmentIds)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        foreach (var id in assessmentIds)
            _ = ResolveChain(connection, transaction, id);
    }

    internal Dictionary<(string? WritingSystemId, string Original), List<string>> ReadLowercaseMappingsByPartition(
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> partitions)
    {
        var result = new Dictionary<(string? WritingSystemId, string Original), List<string>>();
        if (partitions.Count == 0) return result;
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        foreach (var (writingSystemId, assessmentIds) in partitions)
        {
            var removed = new HashSet<string>(StringComparer.Ordinal);
            var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var id in assessmentIds)
            {
                List<AssessmentChainHop> chain;
                try { chain = ResolveChain(connection, transaction, id); }
                catch (Exception exception) when (exception is AssessmentExpiredException or InvalidDataException or KeyNotFoundException)
                {
                    continue;
                }
                foreach (var hop in chain)
                {
                    var manifest = ReadDeltaManifest(hop.WorkDeltaBytes);
                    HashSet<string>? kept = null;
                    HashSet<string>? removedSet = null;
                    if (manifest is { RestrictToSelection: true })
                    {
                        kept = hop.SelectionWords.ToHashSet(StringComparer.Ordinal);
                        if (manifest.KeptExtras is { Count: > 0 } extras) kept.UnionWith(extras);
                        if (manifest.RemovedWords is { Count: > 0 } removedInSelection) kept.ExceptWith(removedInSelection);
                        foreach (var kv in pairs.Where(kv => !kept.Contains(kv.Key) || !kept.Contains(kv.Value)).ToArray())
                        {
                            pairs.Remove(kv.Key);
                            removed.Add(kv.Key);
                        }
                    }
                    else if (manifest?.RemovedWords is { Count: > 0 } removedWords)
                    {
                        removedSet = removedWords.ToHashSet(StringComparer.Ordinal);
                        foreach (var kv in pairs.Where(kv => removedSet.Contains(kv.Key) || removedSet.Contains(kv.Value)).ToArray())
                        {
                            pairs.Remove(kv.Key);
                            removed.Add(kv.Key);
                        }
                    }
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = "SELECT Word, LowercaseOf FROM AssessedWords WHERE AssessmentId = $id;";
                    command.Parameters.AddWithValue("$id", hop.OwnerAssessmentId);
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        var lower = reader.GetString(0);
                        if (reader.IsDBNull(1))
                        {
                            pairs.Remove(lower);
                        }
                        else
                        {
                            var orig = reader.GetString(1);
                            if ((kept is not null && (!kept.Contains(lower) || !kept.Contains(orig))) ||
                                (removedSet is not null && (removedSet.Contains(lower) || removedSet.Contains(orig))))
                            {
                                pairs.Remove(lower);
                            }
                            else
                            {
                                pairs[lower] = orig;
                                removed.Remove(lower);
                            }
                        }
                    }
                }
            }
            foreach (var (lower, original) in pairs)
            {
                var key = (writingSystemId, original);
                if (!result.TryGetValue(key, out var list)) result[key] = list = [];
                if (!list.Contains(lower, StringComparer.Ordinal)) list.Add(lower);
            }
        }
        return result;
    }

    internal IReadOnlyList<AssessedWord> ReadWords(string assessmentId, IReadOnlySet<string>? wordForms)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadWords(connection, assessmentId, wordForms, transaction);
    }

    internal Dictionary<(string? WritingSystemId, string Word), bool>? ReadWordParsedMapByPartition(
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> partitions)
    {
        if (partitions.Count == 0 || partitions.All(p => p.AssessmentIds.Count == 0)) return null;
        var parsed = new Dictionary<(string? WritingSystemId, string Word), bool>();
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        foreach (var (writingSystemId, assessmentIds) in partitions)
        {
            foreach (var assessmentId in assessmentIds)
            {
                List<AssessmentChainHop> chain;
                try { chain = ResolveChain(connection, transaction, assessmentId); }
                catch (Exception exception) when (exception is AssessmentExpiredException or InvalidDataException or KeyNotFoundException)
                {
                    return null;
                }
                for (var hopIndex = 0; hopIndex < chain.Count; hopIndex++)
                {
                    var hop = chain[hopIndex];
                    var manifest = ReadDeltaManifest(hop.WorkDeltaBytes);
                    if (manifest is { RestrictToSelection: true })
                    {
                        var kept = hop.SelectionWords.ToHashSet(StringComparer.Ordinal);
                        if (manifest.KeptExtras is { Count: > 0 } extras) kept.UnionWith(extras);
                        if (manifest.RemovedWords is { Count: > 0 } removedInSelection) kept.ExceptWith(removedInSelection);
                        foreach (var key in parsed.Keys.Where(k => k.WritingSystemId == writingSystemId && !kept.Contains(k.Word)).ToArray())
                            parsed.Remove(key);
                    }
                    else if (manifest?.RemovedWords is { Count: > 0 } removed)
                        foreach (var word in removed) parsed.Remove((writingSystemId, word));

                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = """
                        SELECT aw.Word, EXISTS (SELECT 1 FROM ParsedAnalyses pa WHERE pa.AssessedWordId = aw.AssessedWordId)
                        FROM AssessedWords aw
                        WHERE aw.AssessmentId = $id;
                        """;
                    command.Parameters.AddWithValue("$id", hop.OwnerAssessmentId);
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                        parsed[(writingSystemId, reader.GetString(0))] = reader.GetInt64(1) != 0;
                }
            }
        }
        return parsed;
    }

    internal bool HasTimedOutWord(string assessmentId)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        List<AssessmentChainHop> chain;
        try { chain = ResolveChain(connection, transaction, assessmentId); }
        catch (Exception exception) when (exception is AssessmentExpiredException or InvalidDataException or KeyNotFoundException)
        {
            return true;
        }
        var rows = MergeChain(
            chain, null, ordered: false,
            hop => ReadWordTimeoutHop(connection, transaction, hop.OwnerAssessmentId),
            static item => item.Word);
        return rows.Any(static item => item.TimedOut);
    }

    internal const string TimeoutHopSql = """
        SELECT aw.OrdinalIndex, aw.Word, aw.Outcome,
               CASE WHEN aw.Outcome NOT IN ('memory-capped', 'timed-out') AND aw.IsIncomplete != 0
                    THEN (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson)
                    ELSE NULL END AS MorphologyPayload
        FROM AssessedWords aw
        WHERE aw.AssessmentId = $id
        ORDER BY aw.AssessedWordId;
        """;

    private static List<(int OrdinalIndex, (string Word, bool TimedOut) Item)> ReadWordTimeoutHop(
        SqliteConnection connection, SqliteTransaction transaction, string ownerAssessmentId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = TimeoutHopSql;

        command.Parameters.AddWithValue("$id", ownerAssessmentId);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        var list = new List<(int OrdinalIndex, (string Word, bool TimedOut) Item)>();
        while (reader.Read())
        {
            var outcome = reader.GetString(2);
            var timedOut = outcome == "timed-out";
            if (!timedOut && outcome != "memory-capped" && !reader.IsDBNull(3))
            {
                var morphology = JsonSerializer.Deserialize<ParseWordEvidence>(
                    DecompressBytes((byte[])reader.GetValue(3)), ParseMorphEvidence.StoredJsonOptions);
                timedOut = ParseEnding.Of(outcome, morphology).HitTimeLimit;
            }
            list.Add((reader.GetInt32(0), (reader.GetString(1), timedOut)));
        }
        return InOrdinalOrder(list);
    }

    internal Dictionary<(string? WritingSystemId, string Word), (bool IsIncomplete, long? ParserWork)> ReadWordWorkByPartition(
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> partitions)
    {
        var result = new Dictionary<(string? WritingSystemId, string Word), (bool IsIncomplete, long? ParserWork)>();
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        foreach (var (ws, assessmentIds) in partitions)
        {
            foreach (var assessmentId in assessmentIds)
            {
                List<AssessmentChainHop> chain;
                try { chain = ResolveChain(connection, transaction, assessmentId); }
                catch (Exception exception) when (exception is AssessmentExpiredException or InvalidDataException or KeyNotFoundException)
                {
                    continue;
                }
                var rows = MergeChain(
                    chain, null, ordered: false,
                    hop => ReadWordWorkHop(connection, transaction, hop.OwnerAssessmentId),
                    static item => item.Word,
                    static (item, entry) => (item.Word, item.Incomplete, entry.ParserWork));
                foreach (var (word, incomplete, work) in rows)
                    if (!result.TryGetValue((ws, word), out var held) || (!incomplete && (held.IsIncomplete || work is not null)))
                        result[(ws, word)] = (incomplete, work);
            }
        }
        return result;
    }

    private static List<(int OrdinalIndex, (string Word, bool Incomplete, long? ParserWork) Item)> ReadWordWorkHop(
        SqliteConnection connection, SqliteTransaction transaction, string ownerAssessmentId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT OrdinalIndex, Word, IsIncomplete, ParserWork FROM AssessedWords WHERE AssessmentId = $id ORDER BY OrdinalIndex;";
        command.Parameters.AddWithValue("$id", ownerAssessmentId);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        var list = new List<(int OrdinalIndex, (string Word, bool Incomplete, long? ParserWork) Item)>();
        while (reader.Read())
            list.Add((reader.GetInt32(0), (reader.GetString(1), reader.GetInt64(2) != 0, reader.IsDBNull(3) ? null : reader.GetInt64(3))));
        return list;
    }

    internal sealed record AssessmentWordReuseFacts(
        int Count, bool AnyIncomplete, bool AnyMissingCorrectness, HashSet<string> Words,
        HashSet<string>? CompleteWords = null, HashSet<string>? CompleteWithCorrectnessWords = null);

    /// <summary>Reads only word-level reuse columns without decompressing any stored JSON payloads.</summary>
    internal AssessmentWordReuseFacts? ReadWordReuseFacts(
        string assessmentId, IReadOnlySet<string>? filterWords = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assessmentId);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SELECT SubjectKind FROM Assessments WHERE AssessmentId = $id;";
            check.Parameters.AddWithValue("$id", assessmentId);
            var subjectKind = check.ExecuteScalar() as string
                ?? throw new AssessmentExpiredException(assessmentId);
            if (subjectKind != "words") return null;
        }
        var chain = ResolveChain(connection, transaction, assessmentId);
        var rows = MergeChain(
            chain, null, ordered: false,
            hop => ReadWordReuseHop(connection, transaction, hop.OwnerAssessmentId,
                requireContiguous: ReferenceEquals(hop, chain[0])),
            static item => item.Word);

        var anyIncomplete = false;
        var anyMissingCorrectness = false;
        var words = new HashSet<string>(rows.Count, StringComparer.Ordinal);
        var completeWords = filterWords is null ? null : new HashSet<string>(StringComparer.Ordinal);
        var completeWithCorrectnessWords = filterWords is null ? null : new HashSet<string>(StringComparer.Ordinal);
        foreach (var (word, incomplete, hasCorrectness) in rows)
        {
            if (incomplete) anyIncomplete = true;
            if (!hasCorrectness) anyMissingCorrectness = true;
            words.Add(word);
            if (filterWords is not null && !incomplete && filterWords.Contains(word))
            {
                completeWords!.Add(word);
                if (hasCorrectness) completeWithCorrectnessWords!.Add(word);
            }
        }
        return new AssessmentWordReuseFacts(rows.Count, anyIncomplete, anyMissingCorrectness, words,
            completeWords, completeWithCorrectnessWords);
    }

    private static List<(int OrdinalIndex, (string Word, bool Incomplete, bool HasCorrectness) Item)> ReadWordReuseHop(
        SqliteConnection connection, SqliteTransaction transaction, string ownerAssessmentId, bool requireContiguous)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT aw.OrdinalIndex, aw.Word, aw.IsIncomplete, aw.CorrectnessJson IS NOT NULL AS HasCorrectness,
                   (aw.MorphologyJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson)) OR
                   (aw.CorrectnessJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.CorrectnessJson)) OR
                   (aw.ReadingGradesJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.ReadingGradesJson)) OR
                   (aw.AnalysisComparisonJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.AnalysisComparisonJson)) OR
                   (aw.MissedApprovedJson IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AssessmentWordPayloads WHERE Hash = aw.MissedApprovedJson)) AS PayloadMissing
            FROM AssessedWords aw
            WHERE aw.AssessmentId = $id
            ORDER BY aw.OrdinalIndex;
            """;
        command.Parameters.AddWithValue("$id", ownerAssessmentId);
        RepositoryReadCounters.QueryExecuted();
        using var reader = command.ExecuteReader();
        var row = new NamedColumns(reader);
        var list = new List<(int OrdinalIndex, (string Word, bool Incomplete, bool HasCorrectness) Item)>();
        while (reader.Read())
        {
            if (row.Bool("PayloadMissing")) throw new InvalidDataException("An Assessment word payload is missing.");
            var ordinal = row.Int("OrdinalIndex");
            if (requireContiguous && ordinal != list.Count)
                throw new InvalidDataException("Assessment case ordinals must be contiguous and begin at zero.");
            list.Add((ordinal, (row.String("Word"), row.Int("IsIncomplete") != 0, row.Int("HasCorrectness") != 0)));
        }
        return list;
    }

    internal sealed record BaselineBudgetHeader(
        string AssessmentId, string SavedUtc, string BaselineToken, BatchInvocationEvidence? Invocation);

    internal readonly record struct BaselineWordBudgetRow(
        string Word, string Outcome, int? ElapsedMs, long? ParserWork, bool MorphologyTimedOut, bool MorphologyCapped);

    internal const string BaselineBudgetSql = """
        SELECT aw.OrdinalIndex, aw.Word, aw.Outcome, aw.ElapsedMs, aw.ParserWork,
               CASE WHEN aw.IsIncomplete != 0 AND aw.Outcome NOT IN ('timed-out', 'capped', 'memory-capped')
                    THEN (SELECT Payload FROM AssessmentWordPayloads WHERE Hash = aw.MorphologyJson)
                    ELSE NULL END AS MorphologyPayload
        FROM AssessedWords aw
        WHERE aw.AssessmentId = COALESCE((SELECT OwnerAssessmentId FROM AssessmentWordSetBindings WHERE AssessmentId = $id), $id)
        ORDER BY aw.AssessedWordId;
        """;

    /// <summary>Streams Baseline Assessments for budget projection without loading word JSON payloads.</summary>
    internal void ForEachBaselineBudget(
        IReadOnlyList<string> kinds,
        Func<IReadOnlyList<BaselineBudgetHeader>, bool> acceptHeaders,
        Action<BaselineBudgetHeader, BaselineWordBudgetRow> visitWord)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var headers = new List<BaselineBudgetHeader>();
        foreach (var kind in kinds)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT AssessmentId, SavedUtc, BaselineToken,
                       (SELECT EvidenceJson FROM AssessmentInvocations ai WHERE ai.InvocationId = Assessments.InvocationId) AS InvocationEvidenceJson,
                       (SELECT InputProfileJson FROM AssessmentInvocations ai WHERE ai.InvocationId = Assessments.InvocationId) AS InvocationInputProfileJson
                FROM Assessments
                WHERE Kind = $kind AND ProposalId IS NULL AND SubjectKind = 'words'
                ORDER BY SavedUtc, AssessmentId;
                """;
            command.Parameters.AddWithValue("$kind", kind);
            RepositoryReadCounters.QueryExecuted();
            using var reader = command.ExecuteReader();
            var cols = new NamedColumns(reader);
            while (reader.Read())
            {
                var evidenceJson = cols.OptionalString("InvocationEvidenceJson");
                var invocation = evidenceJson is null ? null : ReadInvocation(evidenceJson, cols.OptionalString("InvocationInputProfileJson"));
                headers.Add(new BaselineBudgetHeader(cols.String("AssessmentId"), cols.String("SavedUtc"),
                    cols.String("BaselineToken"), invocation));
            }
        }
        if (!acceptHeaders(headers)) return;

        using var wordCommand = connection.CreateCommand();
        wordCommand.Transaction = transaction;
        wordCommand.CommandText = BaselineBudgetSql;
        var idParameter = wordCommand.Parameters.Add("$id", SqliteType.Text);
        foreach (var header in headers)
        {
            var chain = ResolveChain(connection, transaction, header.AssessmentId);
            if (chain.Count == 1)
            {
                idParameter.Value = chain[0].OwnerAssessmentId;
                RepositoryReadCounters.QueryExecuted();
                using var reader = wordCommand.ExecuteReader();
                var cols = new NamedColumns(reader);
                var rows = new List<(int OrdinalIndex, BaselineWordBudgetRow Row)>();
                while (reader.Read())
                {
                    var timedOut = false;
                    var capped = false;
                    if (!cols.IsNull("MorphologyPayload"))
                    {
                        var morphology = JsonSerializer.Deserialize<ParseWordEvidence>(Decompress(cols, "MorphologyPayload"),
                            ParseMorphEvidence.StoredJsonOptions);
                        timedOut = morphology?.TimedOut == true;
                        capped = morphology?.Capped == true;
                    }
                    rows.Add((cols.Int("OrdinalIndex"), new BaselineWordBudgetRow(
                        cols.String("Word"), cols.String("Outcome"), cols.OptionalInt("ElapsedMs"),
                        cols.OptionalLong("ParserWork"), timedOut, capped)));
                }
                foreach (var (_, row) in InOrdinalOrder(rows)) visitWord(header, row);
            }
            else
            {
                foreach (var word in ReadWords(connection, header.AssessmentId, null, transaction))
                {
                    var timedOut = word.IsIncomplete && word.Outcome is not ("timed-out" or "capped" or "memory-capped") && word.Morphology?.TimedOut == true;
                    var capped = word.IsIncomplete && word.Outcome is not ("timed-out" or "capped" or "memory-capped") && word.Morphology?.Capped == true;
                    visitWord(header, new BaselineWordBudgetRow(word.Word, word.Outcome, word.ElapsedMs, word.ParserWork, timedOut, capped));
                }
            }
        }
    }

    /// <summary>Returns the Assessment id that owns the stored word set for <paramref name="assessmentId"/>.</summary>
    internal string WordSetOwnerOf(string assessmentId)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE((SELECT OwnerAssessmentId FROM AssessmentWordSetBindings WHERE AssessmentId = $id), $id);";
        command.Parameters.AddWithValue("$id", assessmentId);
        return (command.ExecuteScalar() as string) ?? assessmentId;
    }

    /// <summary>Reads an Assessment with only its morphology payload and scalar fields needed for Trial before-evidence.</summary>
    internal AssessmentRecord GetForTrialBefore(string assessmentId)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return Get(connection, transaction, assessmentId, WordProjection.MorphologyOnly);
    }

    /// <summary>Reads an Assessment with only morphology and correctness payloads for regression comparisons.</summary>
    internal AssessmentRecord GetForCorrectness(string assessmentId, IReadOnlySet<string>? wordForms = null)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var header = ReadHeader(connection, transaction, assessmentId) ??
            throw new KeyNotFoundException($"Assessment '{assessmentId}' was not found.");
        return header.Subject is AssessmentSubject.PhonologyExamples
            ? header with { Details = PhonologyAssessmentRepository.ReadDetails(connection, header.AssessmentId, transaction) }
            : header with { Details = LoadWordDetails(connection, header,
                ReadWords(connection, assessmentId, wordForms, transaction, WordProjection.CorrectnessOnly), transaction) };
    }

    /// <summary>Reads an Assessment with only the payloads needed for Overview metrics (no parsed-analysis join).</summary>
    internal AssessmentRecord GetForOverview(string assessmentId)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return Get(connection, transaction, assessmentId, WordProjection.OverviewOnly);
    }
}
