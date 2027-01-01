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

    /// <summary>Stored in full instead when the base has a word these rows do not.</summary>
    public bool FullUnlessBaseCovered { get; init; }

    /// <summary>Stored over the base even when a new word falls between its words; new words then read last.</summary>
    public bool NewWordsMayReadLast { get; init; }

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

    /// <summary>
    /// The parse times of the whole run added up, or null when a word of the run had none or the record was not read
    /// from a stored run.
    /// </summary>
    public long? RunElapsedMs { get; init; }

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
        var items = PrepareBatchItems(headers);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        InsertItems(connection, transaction, items);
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
        var preparedItems = PrepareBatchItems(headers);
        using var resources = new TrialPublicationResources(_database.OpenConnection(), _trialPublicationStorage, jobId);
        var connection = resources.Connection;
        var transaction = resources.BeginTransaction(deferred: false);
        try
        {
            new JobRepository(_database).CompleteTrialForClaim(connection, transaction, jobId, claimToken,
                completionJson);
            InsertItems(connection, transaction, preparedItems);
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

    /// <summary>Encodes records for <see cref="InsertPrepared"/>, before the caller takes the write lock.</summary>
    internal static PreparedRecords PrepareRecords(IReadOnlyList<NewAssessmentRecord> assessments) =>
        new(PrepareBatchItems(PrepareBatchHeaders(assessments)));

    /// <summary>Inserts prepared records inside the caller's transaction, releasing each once it is written.</summary>
    internal static void InsertPrepared(SqliteConnection connection, SqliteTransaction transaction,
        PreparedRecords prepared, CancellationToken cancellationToken = default) =>
        InsertItems(connection, transaction, prepared.Items, cancellationToken);

    internal sealed class PreparedRecords
    {
        internal PreparedRecords(PreparedBatchItem[] items) => Items = items;
        internal PreparedBatchItem[] Items { get; }
    }

    // A word layer is encoded before the transaction; SharedWith names an earlier item with the same words.
    internal sealed record PreparedBatchItem(
        PreparedAssessmentHeader Header,
        WordLayers.PreparedLayer? Words = null,
        int? SharedWith = null);

    private static PreparedBatchItem[] PrepareBatchItems(IReadOnlyList<PreparedAssessmentHeader> assessments)
    {
        var items = new PreparedBatchItem[assessments.Count];
        for (var index = 0; index < assessments.Count; index++)
        {
            var header = assessments[index];
            if (header.Record.Material is not AssessmentRecordMaterial.Words material)
            {
                items[index] = new PreparedBatchItem(header);
                continue;
            }

            int? shared = null;
            for (var earlier = 0; material.Rows.Count > 0 && shared is null && earlier < index; earlier++)
                if (items[earlier].Words is not null &&
                    SameWordMaterial(assessments[earlier].Record.Words, material.Rows))
                    shared = earlier;
            items[index] = shared is null
                ? new PreparedBatchItem(header, WordLayers.Prepare(material.Rows))
                : new PreparedBatchItem(header, SharedWith: shared);
        }

        return items;
    }

    private static void InsertItems(SqliteConnection connection, SqliteTransaction transaction,
        PreparedBatchItem[] items, CancellationToken cancellationToken = default)
    {
        var stored = new (long LayerId, string? BaseAssessmentId)[items.Length];
        for (var index = 0; index < items.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = items[index];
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
            switch (assessment.Material)
            {
                case AssessmentRecordMaterial.Words:
                    stored[index] = item.SharedWith is { } owner
                        ? stored[owner]
                        : InsertWords(connection, transaction, assessment, item.Words!);
                    var header = prepared with
                    {
                        LayerId = stored[index].LayerId, EffectiveBaseId = stored[index].BaseAssessmentId,
                    };
                    InsertHeaderPayloads(connection, transaction, header);
                    InsertHeader(connection, transaction, header);
                    break;
                case AssessmentRecordMaterial.PhonologyExamples examples:
                    InsertHeaderPayloads(connection, transaction, prepared);
                    InsertHeader(connection, transaction, prepared);
                    PhonologyAssessmentRepository.Insert(connection, transaction, assessment, examples);
                    break;
                default: throw new ArgumentException("Unknown Assessment material.");
            }
            items[index] = null!;
        }
    }

    // The words' layer, on the base's when the record names one, and the base the header then names.
    private static (long LayerId, string? BaseAssessmentId) InsertWords(SqliteConnection connection,
        SqliteTransaction transaction, NewAssessmentRecord assessment, WordLayers.PreparedLayer words)
    {
        if (assessment.BaseAssessmentId is not { } requested)
            return (WordLayers.Insert(connection, transaction, null, words), null);
        var baseHeader = ReadHeader(connection, transaction, requested)
            ?? throw new KeyNotFoundException($"Base Assessment '{requested}' was not found.");
        baseHeader.RequireWords();
        if (WordReader.LayerOf(connection, transaction, requested) is not { } baseLayer)
            return (WordLayers.Insert(connection, transaction, null, words), requested);
        var (layer, coversBase) = WordLayers.Append(connection, transaction, baseLayer, words,
            assessment.NewWordsMayReadLast);
        return (layer, assessment.FullUnlessBaseCovered && !coversBase ? null : requested);
    }

    private static void InsertHeaderPayloads(
        SqliteConnection connection, SqliteTransaction transaction, PreparedAssessmentHeader prepared)
    {
        var payloads = new List<StoredPayload>(3);
        if (prepared.SelectionWordsPayload is { } swp) payloads.Add(swp);
        if (prepared.ScopePayload is { } sp) payloads.Add(sp);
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
                !string.Equals(a.ProjectStanding, b.ProjectStanding, StringComparison.Ordinal) ||
                a.OccurrenceCount != b.OccurrenceCount ||
                a.MissedApprovedCount != b.MissedApprovedCount ||
                a.IsIncomplete != b.IsIncomplete ||
                a.Attempts != b.Attempts ||
                a.ParserWork != b.ParserWork ||
                !string.Equals(a.LowercaseOf, b.LowercaseOf, StringComparison.Ordinal) ||
                !SameJson(a.Morphology, b.Morphology, ParseMorphEvidence.StoredJsonOptions) ||
                !SameJson(a.Correctness, b.Correctness, ParseMorphEvidence.JsonOptions) ||
                !SameJson(a.ReadingGrades, b.ReadingGrades, null) ||
                !SameJson(a.MissedApproved, b.MissedApproved, ParseMorphEvidence.JsonOptions) ||
                !SameJson(a.AnalysisComparison, b.AnalysisComparison, ParseMorphEvidence.JsonOptions))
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
    internal sealed record PreparedAssessmentHeader(
        NewAssessmentRecord Record,
        string? InvocationJson,
        string? SelectionWordsJson,
        StoredPayload? SelectionWordsPayload,
        string ScopeJson,
        StoredPayload? ScopePayload,
        string? SelectionProvenanceJson,
        string? EffectiveBaseId = null,
        long? LayerId = null);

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

    internal static ParseWordEvidence? CanonicalizeMorphology(ParseWordEvidence? morphology) =>
        morphology is null ? null
        : morphology.ElapsedMs >= 0 ? morphology with { ElapsedMs = 0, Index = 0 }
        : morphology with { Index = 0 };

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
                WordReader.Read(connection, transaction, assessmentId, null, projection), transaction) };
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
        command.CommandText =
            "SELECT LayerId FROM Assessments WHERE Kind = $kind ORDER BY SavedUtc DESC, AssessmentId DESC LIMIT 1;";
        command.Parameters.AddWithValue("$kind", kind);
        RepositoryReadCounters.QueryExecuted();
        return command.ExecuteScalar() is long layer ? WordLayers.Totals(connection, transaction, layer) : default;
    }

    /// <summary>
    /// The mean elapsed milliseconds per word of the newest Assessment of one kind, without loading any word or payload.
    /// Null when there is no such Assessment, no layer, or no usable timing.
    /// </summary>
    internal decimal? ReadNewestWordElapsedMean(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind)) throw new ArgumentException("A kind is required.", nameof(kind));
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT LayerId FROM Assessments WHERE Kind = $kind ORDER BY SavedUtc DESC, AssessmentId DESC LIMIT 1;";
        command.Parameters.AddWithValue("$kind", kind);
        RepositoryReadCounters.QueryExecuted();
        return command.ExecuteScalar() is long layer ? WordLayers.MeanElapsedMs(connection, transaction, layer) : null;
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

    internal sealed record BaselineOutcomeSummary(
        string AssessmentId, string SavedUtc, int Complete, int Incomplete, int Skipped);

    /// <summary>
    /// Lists Baseline Assessment outcome counts for one kind, oldest first, without loading any word or payload.
    /// </summary>
    internal IReadOnlyList<BaselineOutcomeSummary> ListBaselineOutcomeSummaries(string kind)
    {
        if (kind.IsStoredKind(AssessmentKind.PhonologyExamples))
            throw new ArgumentException("This read requires a Words Assessment kind.");
        if (string.IsNullOrWhiteSpace(kind)) throw new ArgumentException("A kind is required.", nameof(kind));
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var rows = new List<(string AssessmentId, string SavedUtc, long? LayerId)>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                "SELECT AssessmentId, SavedUtc, LayerId FROM Assessments WHERE Kind = $kind AND ProposalId IS NULL ORDER BY SavedUtc, AssessmentId;";
            command.Parameters.AddWithValue("$kind", kind);
            RepositoryReadCounters.QueryExecuted();
            using var reader = command.ExecuteReader();
            while (reader.Read())
                rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt64(2)));
        }

        var summaries = new List<BaselineOutcomeSummary>(rows.Count);
        foreach (var (assessmentId, savedUtc, layerId) in rows)
        {
            var (complete, incomplete, skipped) = layerId is { } layer
                ? WordLayers.OutcomeCounts(connection, transaction, layer)
                : (0, 0, 0);
            summaries.Add(new BaselineOutcomeSummary(assessmentId, savedUtc, complete, incomplete, skipped));
        }

        return summaries;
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
            Details = LoadWordDetails(connection, header, WordReader.Read(connection, transaction, header.AssessmentId, null), transaction)
        }).ToList();
    }

    /// <inheritdoc />
    public AssessmentRecord? FindLatestBaselineAssessment(
        string kind, string baselineToken, string selectionSha256, IReadOnlyList<string> selectionWords) =>
        FindLatestBaselineAssessment(kind, baselineToken, selectionSha256, selectionWords, WordProjection.Full);

    internal AssessmentRecord? FindLatestBaselineAssessment(
        string kind, string baselineToken, string selectionSha256, IReadOnlyList<string> selectionWords,
        WordProjection projection)
    {
        if (kind.IsStoredKind(AssessmentKind.PhonologyExamples))
            throw new ArgumentException("This read requires a Words Assessment kind.");
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(baselineToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(selectionSha256);
        ArgumentNullException.ThrowIfNull(selectionWords);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return FindLatestBaselineAssessment(connection, transaction, kind, baselineToken, selectionSha256, selectionWords, projection);
    }

    internal AssessmentRecord? FindLatestBaselineAssessmentHeader(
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
        return FindLatestBaselineAssessmentHeader(connection, transaction, kind, baselineToken, selectionSha256, selectionWords);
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
            Details = LoadWordDetails(connection, header, WordReader.Read(connection, transaction, header.AssessmentId, null, projection), transaction)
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
            Details = LoadWordDetails(connection, header, WordReader.Read(connection, transaction, header.AssessmentId,
                selectionWords.ToHashSet(StringComparer.Ordinal)), transaction),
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
            Details = LoadWordDetails(connection, header, WordReader.Read(connection, transaction, header.AssessmentId, selected), transaction),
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
            Details = LoadWordDetails(connection, header, WordReader.Read(connection, transaction, header.AssessmentId, selectedForms), transaction),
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
            Details = LoadWordDetails(connection, header, WordReader.Read(connection, transaction, header.AssessmentId, null), transaction),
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
        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE MotifMetadata SET CurrentAssessmentId = $id WHERE Id = 1;";
        update.Parameters.AddWithValue("$id", assessmentId);
        update.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <inheritdoc />
    public AssessmentRecord? GetCurrent()
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var header = ReadCurrentHeader(connection, transaction);
        if (header is null) return null;
        return header with
        {
            Details = LoadWordDetails(connection, header, WordReader.Read(connection, transaction, header.AssessmentId, null), transaction)
        };
    }

    /// <summary>Gets the project's current Assessment header without loading its words, or <c>null</c> when none is set.</summary>
    internal AssessmentRecord? GetCurrentHeader()
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadCurrentHeader(connection, transaction);
    }

    private static AssessmentRecord? ReadCurrentHeader(SqliteConnection connection, SqliteTransaction transaction)
    {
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
        return header;
    }

    /// <summary>Reads every distinct word form stored in an Assessment's chain without decoding morphs or judgements.</summary>
    internal List<string> ReadWordForms(string assessmentId)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return WordReader.LayerOf(connection, transaction, assessmentId) is { } layer
            ? WordLayers.AllWords(connection, transaction, layer)
            : [];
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
                 BaseAssessmentId, SelectionWordsPayload, ScopePayload, LayerId)
            VALUES
                ($id, $subjectKind, $subjectJson, $selectionName, $selectionWords, $selectionSha, $selectionProvenance,
                 $outcomeDigest, $semanticDigest, $grammarSha, $modelFingerprint, $pipeline,
                 $diagnosticCount, $savedUtc, $proposalId, $proposalIntentDigest, $assessor, $kind,
                 $scopeJson, $scopeDigest, $tokeniserName, $tokeniserVersion, $baselineToken, $invocationId, $replacesAssessmentId,
                 $baseAssessmentId, $selectionWordsPayload, $scopePayload, $layerId);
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
        command.Parameters.AddWithValue("$layerId", (object?)prepared.LayerId ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private const int RowsPerStatement = 100;

    private static void InsertRows<TRow>(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<TRow> rows, string suffix = "") where TRow : struct, IStoredRow =>
        RowInserter.InsertBatched(connection, transaction, rows, RowsPerStatement, suffix);

    private static string Decompress(NamedColumns row, string column) =>
        Encoding.UTF8.GetString(StoredPayload.DecompressBytes((byte[])row.Value(column)));

    private const string HeaderSelectSql = """
        SELECT AssessmentId, ProposalId, ProposalIntentDigest, Assessor, Kind, ScopeJson, ScopeDigest,
               TokeniserName, TokeniserVersion, BaselineToken, SelectionName, SelectionWordsJson, SelectionSha256,
               SelectionProvenanceJson, OutcomeDigest, SemanticDigest, GrammarSourceSha256, ModelFingerprint,
               Pipeline, DiagnosticCount, SavedUtc,
               (SELECT EvidenceJson FROM AssessmentInvocations ai WHERE ai.InvocationId = Assessments.InvocationId) AS InvocationEvidenceJson,
               ReplacesAssessmentId, SubjectKind, SubjectJson,
               (SELECT InputProfileJson FROM AssessmentInvocations ai WHERE ai.InvocationId = Assessments.InvocationId) AS InvocationInputProfileJson,
               BaseAssessmentId,
               (SELECT ElapsedMs FROM ResultLayers WHERE LayerId = Assessments.LayerId AND UntimedWords = 0) AS RunElapsedMs,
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
            RunElapsedMs = row.OptionalLong("RunElapsedMs"),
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



    internal enum WordProjection
    {
        Full,
        MorphologyOnly,
        CorrectnessOnly,
        OverviewOnly,
    }

    internal sealed record OwnDeltaWords(
        string? BaseAssessmentId,
        IReadOnlyList<string> ChangedWords,
        IReadOnlyList<string> RemovedWords);

    /// <summary>
    /// The words whose result differs from the base's and the base's words this Assessment lacks; every word when it
    /// names no base.
    /// </summary>
    internal Dictionary<string, WordLayers.RawRow> ReadRawRows(string assessmentId, IReadOnlySet<string>? wordForms = null)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return WordReader.ReadRaw(connection, transaction, assessmentId, wordForms);
    }

    /// <summary>The Assessments whose parse ran on this grammar under this parser build, newest first.</summary>
    internal IReadOnlyList<string> ListByGrammar(string grammarDigest, string parserSha256, string semantics)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT a.AssessmentId FROM Assessments a JOIN AssessmentInvocations i " +
            "ON i.InvocationId = a.InvocationId WHERE json_extract(i.EvidenceJson, '$.GrammarDigest') = $grammar " +
            "AND json_extract(i.EvidenceJson, '$.GrammarDigestSemantics') = $semantics " +
            "AND json_extract(i.EvidenceJson, '$.ExecutableBytesSha256') = $parser " +
            "ORDER BY a.SavedUtc DESC, a.AssessmentId DESC;";
        command.Parameters.AddWithValue("$grammar", grammarDigest);
        command.Parameters.AddWithValue("$semantics", semantics);
        command.Parameters.AddWithValue("$parser", parserSha256);
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>The stored rows of <paramref name="words"/> in an Assessment, a batch at a time.</summary>
    internal IEnumerable<IReadOnlyList<AssessedWord>> ReadWordBatches(string assessmentId, IReadOnlyList<string> words)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        if (WordReader.LayerOf(connection, transaction, assessmentId) is not { } layer) yield break;
        foreach (var batch in WordLayers.ReadBatches(connection, transaction, layer, words)) yield return batch;
    }

    internal OwnDeltaWords ReadOwnDeltaWords(string assessmentId)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var header = ReadHeader(connection, transaction, assessmentId)
            ?? throw new KeyNotFoundException($"Assessment '{assessmentId}' was not found.");
        var layer = WordReader.LayerOf(connection, transaction, assessmentId);
        if (header.BaseAssessmentId is { } baseId &&
            WordReader.LayerOf(connection, transaction, baseId) is { } baseLayer && layer is { } own)
        {
            var (changed, removed) = WordLayers.Differences(connection, transaction, baseLayer, own);
            return new OwnDeltaWords(baseId, changed, removed);
        }

        return new OwnDeltaWords(header.BaseAssessmentId,
            layer is { } ownLayer ? WordLayers.AllWords(connection, transaction, ownLayer) : [], []);
    }

    /// <summary>The incomplete words among those <see cref="ReadOwnDeltaWords"/> names as changed.</summary>
    internal IReadOnlyList<string> ReadOwnIncompleteWords(string assessmentId)
    {
        var changed = ReadOwnDeltaWords(assessmentId).ChangedWords;
        using var connection = _database.OpenConnection();
        return [.. WordReader.Facts(connection, null, assessmentId, changed)
            .Where(word => word.IsIncomplete).Select(word => word.Word)];
    }

    internal void VerifyChainsAvailable(IEnumerable<string> assessmentIds)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        foreach (var id in assessmentIds)
            _ = WordReader.LayerOf(connection, transaction, id);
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
            var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var id in assessmentIds)
            {
                Dictionary<string, string> ownPairs;
                try { ownPairs = WordReader.LowercasePairs(connection, transaction, id); }
                catch (InvalidDataException) { continue; }
                var keptPairs = ownPairs;
                if ((pairs.Count > 0 || ownPairs.Count > 0) &&
                    ReadHeader(connection, transaction, id)?.BaseAssessmentId is { } baseId)
                {
                    // A word of the base that this run left out is no longer a form of anything.
                    var candidates = pairs.Keys.Concat(pairs.Values).Concat(ownPairs.Values)
                        .Distinct(StringComparer.Ordinal).ToList();
                    var inBase = WordReader.PresentWords(connection, transaction, baseId, candidates);
                    if (inBase.Count > 0)
                    {
                        var inOwn = WordReader.PresentWords(connection, transaction, id, inBase);
                        inBase.ExceptWith(inOwn);
                        if (inBase.Count > 0)
                        {
                            foreach (var lower in pairs.Where(pair => inBase.Contains(pair.Key) || inBase.Contains(pair.Value))
                                         .Select(pair => pair.Key).ToArray())
                                pairs.Remove(lower);
                            keptPairs = new Dictionary<string, string>(ownPairs, StringComparer.Ordinal);
                            foreach (var lower in keptPairs.Where(pair => inBase.Contains(pair.Value))
                                         .Select(pair => pair.Key).ToArray())
                                keptPairs.Remove(lower);
                        }
                    }
                }
                if (pairs.Count > 0)
                {
                    // A later layer's row that clears lowercaseOf replaces the earlier link.
                    var present = WordReader.PresentWords(connection, transaction, id, pairs.Keys.ToList());
                    foreach (var lower in present.Where(word => !keptPairs.ContainsKey(word)).ToArray())
                        pairs.Remove(lower);
                }
                foreach (var (word, original) in keptPairs) pairs[word] = original;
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
        return WordReader.Read(connection, transaction, assessmentId, wordForms);
    }

    /// <inheritdoc cref="WordReader.StreamMorphology"/>
    internal IEnumerable<AssessedWord> StreamMorphology(string assessmentId, IReadOnlySet<string> wordForms)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        foreach (var word in WordReader.StreamMorphology(connection, transaction, assessmentId, wordForms))
            yield return word;
    }

    /// <summary>For each word an Assessment finished parsing, whether it has a reading.</summary>
    internal Dictionary<string, bool> ReadCompletedWordStates(string assessmentId)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var item in WordReader.Facts(connection, transaction, assessmentId))
        {
            if (item.Unfinished) continue;
            result[item.Word] = item.StoredReadings > 0;
        }
        return result;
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
                List<LayerFacts> words;
                try { words = WordReader.Facts(connection, transaction, assessmentId); }
                catch (InvalidDataException) { return null; }
                foreach (var item in words) parsed[(writingSystemId, item.Word)] = item.StoredReadings > 0;
            }
        }
        return parsed;
    }

    internal bool HasTimedOutWord(string assessmentId)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        List<LayerFacts> words;
        try { words = WordReader.Facts(connection, transaction, assessmentId); }
        catch (InvalidDataException) { return true; }
        return words.Any(static item => item.Outcome == "timed-out" ||
            item.Outcome != "memory-capped" && item.IsIncomplete && item.TimedOut);
    }

    internal Dictionary<(string? WritingSystemId, string Word), ParserWorkSum.Side> ReadWordWorkByPartition(
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> partitions)
    {
        var result = new Dictionary<(string? WritingSystemId, string Word), ParserWorkSum.Side>();
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        foreach (var (ws, assessmentIds) in partitions)
        {
            foreach (var assessmentId in assessmentIds)
            {
                List<LayerFacts> words;
                try { words = WordReader.Facts(connection, transaction, assessmentId); }
                catch (InvalidDataException) { continue; }
                static bool Stopped(LayerFacts item) => item.IsIncomplete || item.Capped || item.TimedOut ||
                    item.Outcome is "capped" or "timed-out" or "memory-capped";
                // Only a row without a full answer needs its evidence read, to see whether the grammar is why.
                var open = words.Where(item => item.Unfinished && !Stopped(item)).Select(item => item.Word)
                    .ToHashSet(StringComparer.Ordinal);
                var answered = open.Count == 0 ? [] : WordReader.Read(connection, transaction, assessmentId, open)
                    .Where(word => word.Outcome is "analysed" or "no-analysis" &&
                        word.Morphology is { InvalidShape: false, Refusal: null, Unavailable.Count: > 0 } evidence &&
                        evidence.Unavailable.All(BatchInvocationEvidence.IsUnsupportedGrammarWarning))
                    .Select(word => word.Word).ToHashSet(StringComparer.Ordinal);
                foreach (var item in words)
                {
                    var stopped = Stopped(item);
                    var inPart = answered.Contains(item.Word);
                    // Only the work limit counts here: a word stopped for memory did not reach it.
                    var side = new ParserWorkSum.Side(item.ParserWork, stopped,
                        item.Capped && item.Outcome != "memory-capped", !stopped && item.Unfinished && !inPart, inPart,
                        item.ScreenedOut);
                    // A search of the word, from any of the Assessments, beats a screen that skipped it.
                    if (!result.TryGetValue((ws, item.Word), out var held) || held.Screened && !side.Screened ||
                        (!side.Screened && side.Finished && (!held.Finished || side.Work is not null)))
                        result[(ws, item.Word)] = side;
                }
            }
        }
        return result;
    }

    internal sealed record AssessmentWordReuseFacts(
        int Count, bool AnyIncomplete, bool AnyMissingCorrectness, HashSet<string> Words,
        HashSet<string>? CompleteWords = null, HashSet<string>? CompleteWithCorrectnessWords = null);

    /// <summary>Reads only word-level reuse columns without decompressing any stored JSON payloads.</summary>
    internal AssessmentWordReuseFacts? ReadWordReuseFacts(
        string assessmentId, IReadOnlySet<string>? filterWords = null, Func<int?, long?, bool>? serves = null)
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
        var rows = WordReader.Facts(connection, transaction, assessmentId);

        var anyIncomplete = false;
        var anyMissingCorrectness = false;
        var words = new HashSet<string>(rows.Count, StringComparer.Ordinal);
        var completeWords = filterWords is null ? null : new HashSet<string>(StringComparer.Ordinal);
        var completeWithCorrectnessWords = filterWords is null ? null : new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in rows)
        {
            var (word, incomplete, hasCorrectness) = (item.Word, item.IsIncomplete, item.HasCorrectness);
            if (incomplete) anyIncomplete = true;
            if (!hasCorrectness) anyMissingCorrectness = true;
            words.Add(word);
            if (filterWords is not null && !incomplete && filterWords.Contains(word) &&
                serves?.Invoke(item.ElapsedMs, item.ParserWork) != false)
            {
                completeWords!.Add(word);
                if (hasCorrectness) completeWithCorrectnessWords!.Add(word);
            }
        }
        return new AssessmentWordReuseFacts(rows.Count, anyIncomplete, anyMissingCorrectness, words,
            completeWords, completeWithCorrectnessWords);
    }

    internal sealed record BaselineBudgetHeader(
        string AssessmentId, string SavedUtc, string BaselineToken, BatchInvocationEvidence? Invocation);

    internal readonly record struct BaselineWordBudgetRow(
        string Word, string Outcome, int? ElapsedMs, long? ParserWork, bool MorphologyTimedOut, bool MorphologyCapped);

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

        foreach (var header in headers)
        {
            foreach (var word in WordReader.Facts(connection, transaction, header.AssessmentId))
            {
                var stopped = word.IsIncomplete && word.Outcome is not ("capped" or "timed-out" or "memory-capped");
                visitWord(header, new BaselineWordBudgetRow(word.Word, word.Outcome, word.ElapsedMs, word.ParserWork,
                    stopped && word.TimedOut, stopped && word.Capped));
            }
        }
    }

    /// <summary>A key equal for Assessments that share their stored words.</summary>
    internal string WordSetOwnerOf(string assessmentId)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT CAST(LayerId AS TEXT) FROM Assessments WHERE AssessmentId = $id;";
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
                WordReader.Read(connection, transaction, assessmentId, wordForms, WordProjection.CorrectnessOnly), transaction) };
    }

    /// <summary>Reads an Assessment with only the payloads needed for Overview metrics (no parsed-analysis join).</summary>
    internal AssessmentRecord GetForOverview(string assessmentId)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return Get(connection, transaction, assessmentId, WordProjection.OverviewOnly);
    }
}
