using SIL.Motif.Host;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Jobs;

/// <summary>A content-addressed review input artifact beside a project's managed store.</summary>
public sealed record ReviewInputReference(string Sha256);

/// <summary>The frozen inputs and exact source bytes used to produce them.</summary>
public sealed record ReviewInputArtifact(FrozenReviewInputs Inputs, IReadOnlyDictionary<string, byte[]> Sources)
{
    /// <summary>The submitted spelling of each case before parser normalization.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? SubmittedForms { get; init; }

    /// <summary>Lowercase forms associated with the frozen Baseline scope, by case key.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? BeforeExpansionForms { get; init; }

    /// <summary>The Baseline whose project and decisions were captured.</summary>
    public BaselineToken? Baseline { get; init; }
    /// <summary>The writing-system file digest measured with the captured Baseline.</summary>
    public string? BaselineSidecarDigest { get; init; }
    /// <summary>The captured Assessment scope used for the candidate.</summary>
    public AssessmentScopeConfiguration? Scope { get; init; }
    /// <summary>The Trial limits captured for an exact diagnostic rerun.</summary>
    public TrialLimits? Limits { get; init; }
    /// <summary>The retained Baseline file and its bytes at capture, when available for a diagnostic trace.</summary>
    public string? BaselineFile { get; init; }
    /// <summary>The SHA-256 of the captured Baseline file.</summary>
    public string? BaselineFileDigest { get; init; }
}

/// <summary>Stores and verifies a Trial's immutable review input artifact.</summary>
public static class ReviewInputArtifacts
{
    /// <summary>Runs after a failed lock attempt in <see cref="Acquire"/>, before waiting for the next attempt.</summary>
    internal static readonly TestHook<Action> WaitAttemptHook = new();

    private static readonly object InFlightGate = new();
    private static readonly Dictionary<(string StoreKey, string Sha256), int> InFlightPins = new();

    /// <summary>Pins an in-flight artifact (and its referenced catalog) against sweeps in this process until disposed.</summary>
    internal static IDisposable PinInFlight(string databasePath, string sha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        if (!ReviewInputCatalog.IsHexDigest(sha256))
            throw new ArgumentException("The review input reference is invalid.", nameof(sha256));
        var key = (MachineScope.LockName(LockKind.ReviewInputs, databasePath), sha256);
        lock (InFlightGate)
            InFlightPins[key] = InFlightPins.GetValueOrDefault(key) + 1;
        return new InFlightPin(key);
    }

    private static void AddInFlightPins(string databasePath, HashSet<string> retained)
    {
        lock (InFlightGate)
        {
            if (InFlightPins.Count == 0) return;
            var storeKey = MachineScope.LockName(LockKind.ReviewInputs, databasePath);
            foreach (var (key, _) in InFlightPins)
                if (string.Equals(key.StoreKey, storeKey, StringComparison.Ordinal))
                    retained.Add(key.Sha256);
        }
    }

    private sealed class InFlightPin((string StoreKey, string Sha256) key) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (InFlightGate)
            {
                if (!InFlightPins.TryGetValue(key, out var count)) return;
                if (count <= 1) InFlightPins.Remove(key);
                else InFlightPins[key] = count - 1;
            }
        }
    }

    internal static WorkerMutexOwner Acquire(string databasePath)
    {
        var owner = NewOwner(databasePath);
        try
        {
            while (!owner.TryAcquire())
            {
                WaitAttemptHook.Value?.Invoke();
                Thread.Sleep(50);
            }
            return owner;
        }
        catch { owner.Dispose(); throw; }
    }

    private static WorkerMutexOwner NewOwner(string databasePath)
    {
        return MachineScope.Lock(LockKind.ReviewInputs, databasePath);
    }

    internal static void Sweep(MotifDatabase database)
    {
        using var lease = Acquire(database.FullPath);
        SweepUnderLease(database);
    }

    internal static void TrySweep(MotifDatabase database, IReadOnlySet<string>? allowed = null)
    {
        using var lease = NewOwner(database.FullPath);
        if (lease.TryAcquire()) SweepUnderLease(database, allowed);
    }

    internal static void SweepUnderLease(MotifDatabase database, IReadOnlySet<string>? allowed = null)
    {
        using var connection = database.OpenConnection();
        foreach (var path in Unretained(connection, null, database.FullPath))
            if (allowed is null || allowed.Contains(path)) File.Delete(path);
    }

    /// <summary>The files a sweep removes: review inputs, ledgers and Before files no retained report or Trial Job still needs.</summary>
    internal static IReadOnlyList<string> Unretained(SqliteConnection connection, SqliteTransaction? transaction, string databasePath)
    {
        var directory = MotifDataPaths.ReviewInputs(databasePath);
        if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return [];
        var doomed = new List<string>();
        var retained = new HashSet<string>(StringComparer.Ordinal);
        var hasInvalidReference = false;
        var protectedJobs = new HashSet<string>(StringComparer.Ordinal);
        var publishedJobs = new HashSet<string>(StringComparer.Ordinal);
        var supersededReleasedJobs = new HashSet<string>(StringComparer.Ordinal);
        var nonSupersededJobs = new HashSet<string>(StringComparer.Ordinal);
        var before = new HashSet<string>(StringComparer.Ordinal);
        using (var exists = connection.CreateCommand())
        {
            exists.Transaction = transaction;
            exists.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='ReviewReports';";
            if (exists.ExecuteScalar() is not null)
            {
                using var reports = connection.CreateCommand();
                reports.Transaction = transaction;
                reports.CommandText = $"""
                    SELECT r.TrialJobId, r.InputReferencesJson, r.DetailAvailable,
                           NOT EXISTS (
                               SELECT 1 FROM ReviewReports r3
                               WHERE r3.ProjectKey = r.ProjectKey
                                 AND r3.ProposalId = r.ProposalId
                                 AND r3.TrialJobId = r.TrialJobId
                                 AND ({ReviewReportRepository.JudgedAtSql("r3")} > {ReviewReportRepository.JudgedAtSql("r")}
                                      OR ({ReviewReportRepository.JudgedAtSql("r3")} = {ReviewReportRepository.JudgedAtSql("r")}
                                          AND r3.ReportId > r.ReportId))
                           ) AS IsNewestForJob,
                           EXISTS (
                               SELECT 1 FROM ReviewReports r2
                               WHERE r2.ProjectKey = r.ProjectKey
                                 AND r2.ProposalId = r.ProposalId
                                 AND r2.TrialJobId != r.TrialJobId
                                 AND ({ReviewReportRepository.JudgedAtSql("r2")} > {ReviewReportRepository.JudgedAtSql("r")}
                                      OR ({ReviewReportRepository.JudgedAtSql("r2")} = {ReviewReportRepository.JudgedAtSql("r")}
                                          AND r2.ReportId > r.ReportId))
                           ) AS HasNewerOtherJob
                    FROM ReviewReports r;
                    """;
                using var reader = reports.ExecuteReader();
                while (reader.Read())
                {
                    var trialJobId = reader.GetString(0);
                    publishedJobs.Add(trialJobId);
                    var isNewestForJob = reader.GetInt64(3) != 0;
                    var hasNewerOtherJob = reader.GetInt64(4) != 0;
                    if (isNewestForJob && !hasNewerOtherJob) nonSupersededJobs.Add(trialJobId);
                    if (reader.GetInt64(2) == 0 && reader.GetString(1) == "[]")
                    {
                        if (isNewestForJob && hasNewerOtherJob) supersededReleasedJobs.Add(trialJobId);
                        continue;
                    }
                    protectedJobs.Add(trialJobId);
                    foreach (var reference in JsonSerializer.Deserialize<string[]>(reader.GetString(1)) ?? [])
                    {
                        if (reference is null) throw new InvalidDataException("A retained report input reference is invalid.");
                        if (reference.StartsWith("review-before:", StringComparison.Ordinal))
                        {
                            before.Add(reference[14..]);
                        }
                        else if (reference.StartsWith("sha256:", StringComparison.Ordinal))
                        {
                            var digest = reference[7..];
                            if (ReviewInputCatalog.IsHexDigest(digest)) retained.Add(digest);
                            else hasInvalidReference = true;
                        }
                        else if (ReviewInputCatalog.IsHexDigest(reference))
                        {
                            retained.Add(reference);
                        }
                    }
                }
            }
        }
        var statuses = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var proposals = connection.CreateCommand())
        {
            proposals.Transaction = transaction;
            proposals.CommandText = "SELECT ProposalId, Status FROM Proposals;";
            using var reader = proposals.ExecuteReader();
            while (reader.Read()) statuses[reader.GetString(0)] = reader.GetString(1);
        }
        using (var jobs = connection.CreateCommand())
        {
            jobs.Transaction = transaction;
            jobs.CommandText = """
                SELECT j.JobId, j.Status, j.TrialProposalId,
                       CASE WHEN json_valid(p.InputJson) AND json_type(p.InputJson) = 'object'
                            THEN json_type(p.InputJson, '$.reviewInputs') END,
                       CASE WHEN json_valid(p.InputJson) AND json_type(p.InputJson, '$.reviewInputs') = 'object'
                            THEN json_extract(p.InputJson, '$.reviewInputs.Sha256') END,
                       CASE WHEN json_valid(p.InputJson) AND json_type(p.InputJson, '$.reviewInputs') = 'object'
                            THEN json_type(p.InputJson, '$.reviewInputs.Sha256') END,
                       CASE WHEN json_valid(p.InputJson) AND json_type(p.InputJson, '$.reviewInputs') = 'object'
                            THEN json_extract(p.InputJson, '$.reviewBeforePartial') END,
                       CASE WHEN json_valid(p.InputJson) AND json_type(p.InputJson, '$.reviewInputs') = 'object'
                            THEN json_type(p.InputJson, '$.reviewBeforePartial') END,
                       CASE WHEN json_valid(p.InputJson) AND json_type(p.InputJson, '$.reviewInputs') = 'object'
                                 AND j.TrialProposalId IS NULL
                            THEN json_extract(p.InputJson, '$.proposalJson') END,
                       CASE WHEN json_valid(p.InputJson) AND json_type(p.InputJson, '$.reviewInputs') = 'object'
                                 AND j.TrialProposalId IS NULL
                            THEN json_type(p.InputJson, '$.proposalJson') END
                FROM Jobs j JOIN JobPayloads p USING (JobId)
                WHERE j.Kind = $kind
                  AND (p.InputJson IS NULL OR NOT json_valid(p.InputJson) OR json_type(p.InputJson) != 'object'
                       OR (json_type(p.InputJson, '$.reviewInputs') IS NOT NULL
                           AND json_type(p.InputJson, '$.reviewInputs') != 'null'));
                """;
            jobs.Parameters.AddWithValue("$kind", TrialJobHandler.TrialKind);
            using var reader = jobs.ExecuteReader();
            while (reader.Read())
            {
                var jobId = reader.GetString(0);
                if (reader.IsDBNull(3) || reader.GetString(3) != "object")
                    throw new InvalidDataException($"Trial job '{jobId}' has malformed input JSON; review input retention is unknown.");
                var proposalId = !reader.IsDBNull(2) ? reader.GetString(2)
                    : !reader.IsDBNull(9) && reader.GetString(9) == "text" && !reader.IsDBNull(8)
                        ? ReadProposalId(reader.GetString(8))
                    : null;
                if (proposalId is null)
                    throw new InvalidDataException($"Trial job '{jobId}' is missing its Proposal identity; review input retention is unknown.");
                var active = !JobStateMachine.IsTerminal(JobStatusJson.Parse(reader.GetString(1)));
                var supersededReleased = supersededReleasedJobs.Contains(jobId) &&
                    !protectedJobs.Contains(jobId) && !nonSupersededJobs.Contains(jobId);
                if (active || !publishedJobs.Contains(jobId) || protectedJobs.Contains(jobId) ||
                    (!supersededReleased && statuses.TryGetValue(proposalId, out var status) &&
                     ProposalLifecycle.KeepsWordDetail(status)))
                {
                    if (!reader.IsDBNull(5) && reader.GetString(5) == "text" &&
                        !reader.IsDBNull(4) && ReviewInputCatalog.IsHexDigest(reader.GetString(4)))
                        retained.Add(reader.GetString(4));
                    else hasInvalidReference = true;
                    if (!reader.IsDBNull(7) && reader.GetString(7) != "null")
                    {
                        if (reader.GetString(7) != "text" || reader.IsDBNull(6))
                            throw new InvalidDataException($"Trial job '{jobId}' has an invalid reviewBeforePartial value.");
                        before.Add(reader.GetString(6));
                    }
                }
            }
        }
        AddInFlightPins(databasePath, retained);
        doomed.AddRange(UnretainedSidecars(MotifDataPaths.ReviewBefore(databasePath), before));
        doomed.AddRange(UnretainedSidecars(MotifDataPaths.ReviewEvidence(databasePath), new HashSet<string>(StringComparer.Ordinal)));
        if (!Directory.Exists(directory)) return doomed;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            var digest = Path.GetFileNameWithoutExtension(path);
            if (ReviewInputCatalog.IsHexDigest(digest) && !retained.Contains(digest)) doomed.Add(path);
        }
        foreach (var path in Directory.EnumerateFiles(directory, "*.tmp"))
        {
            var parts = Path.GetFileName(path).Split('.');
            if (parts.Length == 3 && ReviewInputCatalog.IsHexDigest(parts[0]) &&
                Guid.TryParseExact(parts[1], "N", out _)) doomed.Add(path);
        }
        var catalogDirectory = ReviewInputCatalog.DirectoryFor(directory);
        if (!hasInvalidReference && Directory.Exists(catalogDirectory) &&
            (File.GetAttributes(catalogDirectory) & FileAttributes.ReparsePoint) == 0 &&
            TryCollectReferencedCatalogs(directory, retained, out var retainedCatalogs))
        {
            foreach (var path in Directory.EnumerateFiles(catalogDirectory, "*" + ReviewInputCatalog.FileExtension))
            {
                var digest = Path.GetFileNameWithoutExtension(path);
                if (ReviewInputCatalog.IsHexDigest(digest) && !retainedCatalogs.Contains(digest)) doomed.Add(path);
            }
            foreach (var path in Directory.EnumerateFiles(catalogDirectory, "*.tmp"))
            {
                var parts = Path.GetFileName(path).Split('.');
                if (parts.Length == 3 && ReviewInputCatalog.IsHexDigest(parts[0]) &&
                    Guid.TryParseExact(parts[1], "N", out _)) doomed.Add(path);
            }
        }
        return doomed;
    }

    private static IEnumerable<string> UnretainedSidecars(string directory, HashSet<string> retained)
    {
        if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) yield break;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            var key = Path.GetFileNameWithoutExtension(path);
            if (key.Length == 64 && key.All(Uri.IsHexDigit) && !retained.Contains(key)) yield return path;
        }
    }

    /// <summary>Atomically stores the captured inputs and returns their compressed-byte digest.</summary>
    /// <remarks>Call under <see cref="Acquire"/> (<see cref="LockKind.ReviewInputs"/>) to serialize with sweeps.</remarks>
    public static ReviewInputReference Store(MotifDatabase database, ReviewInputArtifact artifact)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(artifact);
        var directory = MotifDataPaths.ReviewInputs(database.FullPath);
        Directory.CreateDirectory(directory);
        var compact = Pack(directory, artifact);
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(compact, MotifJson.CreateOptions());
        var bytes = ReviewInputCatalog.CompressGZip(jsonBytes);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var path = Path.Combine(directory, digest + ".json");
        if (!File.Exists(path))
        {
            var temporary = Path.Combine(directory, $"{digest}.{Guid.NewGuid():N}.tmp");
            try { ReviewInputCatalog.WriteAtomicFile(path, temporary, bytes); }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        try
        {
            if (!ReviewInputCatalog.ReadBoundedFile(path, ReviewInputCatalog.MaxCompressedFileBytes).AsSpan().SequenceEqual(bytes))
                throw new InvalidOperationException("The stored review input artifact does not match its digest.");
        }
        catch (InvalidDataException exception)
        {
            throw new InvalidOperationException("The stored review input artifact does not match its digest.", exception);
        }
        return new ReviewInputReference(digest);
    }

    /// <summary>Reads the artifact only if its bytes match the captured digest.</summary>
    public static ReviewInputArtifact Read(MotifDatabase database, ReviewInputReference reference)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(reference);
        if (!ReviewInputCatalog.IsHexDigest(reference.Sha256))
            throw new InvalidOperationException("The review input reference is invalid.");
        var directory = MotifDataPaths.ReviewInputs(database.FullPath);
        var path = Path.Combine(directory, reference.Sha256 + ".json");
        try
        {
            var bytes = ReviewInputCatalog.ReadBoundedFile(path, ReviewInputCatalog.MaxCompressedFileBytes);
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), reference.Sha256, StringComparison.Ordinal))
                throw new InvalidOperationException("The review input artifact no longer matches its digest.");
            var jsonBytes = ReviewInputCatalog.DecompressGZip(bytes, ReviewInputCatalog.MaxDecompressedBytes);
            var manifest = JsonSerializer.Deserialize<CompactReviewInputArtifact>(jsonBytes, MotifJson.CreateOptions())
                ?? throw new InvalidOperationException("The review input artifact is invalid.");
            return Unpack(directory, manifest);
        }
        catch (InvalidDataException exception)
        {
            throw new InvalidOperationException("The review input artifact is invalid.", exception);
        }
    }

    private sealed record CompactReviewInputArtifact(
        string ProjectKey,
        string ProposalId,
        string ScopeDigest,
        string EvidenceManifestDigest,
        string? ParserDigest,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CatalogSha256,
        int CatalogCount,
        IReadOnlyList<ReviewSetBinding> Sets,
        IReadOnlyList<string> OmittedSetIds,
        IReadOnlyDictionary<string, byte[]> Sources,
        IReadOnlyList<ReviewPlannedCase> ExtraCases)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public TrialGateDeclaration? DeclaredGate { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public GainGatePolicy? GainGate { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool RecordImport { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string>? ParsimonyBlockOn { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string>? UnlistedWordSets { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string>? UnregisteredWordSets { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<UnreadableWordSet>? UnreadableWordSets { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyDictionary<string, string>? VariantForms { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public byte[]? AttestedBits { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SparseEntry<IReadOnlyList<ReviewMembership>>[]? Memberships { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SparseEntry<IReadOnlyList<ReviewAssertion>>[]? Assertions { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SparseEntry<ExplicitTrialInput>[]? ExplicitInputs { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SparseEntry<string>[]? SubmittedForms { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SparseEntry<string>[]? BeforeExpansionForms { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyDictionary<string, string>? ExtraSubmittedForms { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyDictionary<string, string>? ExtraBeforeExpansionForms { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? UnresolvedCatalogSha256 { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int UnresolvedCatalogCount { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public byte[]? UnresolvedAttestedBits { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public byte[]? UnresolvedDeclaredOnlyBits { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SparseEntry<IReadOnlyList<ReviewMembership>>[]? UnresolvedMemberships { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SparseEntry<IReadOnlyList<ReviewAssertion>>[]? UnresolvedAssertions { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SparseEntry<ExplicitTrialInput>[]? UnresolvedExplicitInputs { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SparseEntry<string>[]? UnresolvedSubmittedForms { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SparseEntry<string>[]? UnresolvedBeforeExpansionForms { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public BaselineToken? Baseline { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? BaselineSidecarDigest { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AssessmentScopeConfiguration? Scope { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public TrialLimits? Limits { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? BaselineFile { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? BaselineFileDigest { get; init; }
    }

    private readonly record struct SparseEntry<T>(int D, T V);

    private sealed record CatalogRef(string? CatalogSha256, string? UnresolvedCatalogSha256 = null);

    private static CompactReviewInputArtifact Pack(string directory, ReviewInputArtifact artifact)
    {
        var inputs = artifact.Inputs;
        var catalogCases = new List<(ReviewPlannedCase Case, ReviewInputCatalog.Entry Entry)>();
        var unresolvedCases = new List<(ReviewPlannedCase Case, ReviewInputCatalog.WordEntry Entry)>();
        var extraCases = new List<ReviewPlannedCase>();
        var wasStrictlySorted = ReviewInputCatalog.IsStrictlySortedByCaseKey(inputs.Cases);
        if (wasStrictlySorted)
        {
            var seenIdentities = new HashSet<(string Ws, string Word, string WordformId)>();
            var seenWords = new HashSet<(byte Kind, string? Ws, string Word)>();
            foreach (var item in inputs.Cases)
            {
                if (ReviewInputCatalog.IsCatalogEligible(item))
                {
                    var entry = new ReviewInputCatalog.Entry(item.WritingSystemId!, item.Word, item.WordformId!);
                    if (seenIdentities.Add((entry.WritingSystemId, entry.Word, entry.WordformId)))
                    {
                        catalogCases.Add((item, entry));
                        continue;
                    }
                }
                else if (ReviewInputCatalog.IsWordCatalogEligible(item, out var wordEntry) &&
                         seenWords.Add((wordEntry.Kind, wordEntry.WritingSystemId, wordEntry.Word)))
                {
                    unresolvedCases.Add((item, wordEntry));
                    continue;
                }
                extraCases.Add(item);
            }
        }
        else
        {
            extraCases.AddRange(inputs.Cases);
        }
        if (unresolvedCases.Count < ReviewInputCatalog.MinWordCatalogCount)
        {
            foreach (var (item, _) in unresolvedCases) extraCases.Add(item);
            unresolvedCases.Clear();
            if (wasStrictlySorted && catalogCases.Count == 0 && extraCases.Count > 1)
                extraCases.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.CaseKey, b.CaseKey));
        }

        string? catalogSha256 = null;
        byte[]? attestedBits = null;
        var memberships = new List<(int Index, IReadOnlyList<ReviewMembership> Value)>();
        var assertions = new List<(int Index, IReadOnlyList<ReviewAssertion> Value)>();
        var explicits = new List<(int Index, ExplicitTrialInput Value)>();
        var caseKeyToIndex = new Dictionary<string, int>(catalogCases.Count, StringComparer.Ordinal);
        if (catalogCases.Count > 0)
        {
            catalogCases.Sort(static (a, b) =>
            {
                var cmp = StringComparer.Ordinal.Compare(a.Entry.WordformId, b.Entry.WordformId);
                if (cmp != 0) return cmp;
                cmp = StringComparer.Ordinal.Compare(a.Entry.WritingSystemId, b.Entry.WritingSystemId);
                return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Entry.Word, b.Entry.Word);
            });
            var entries = new ReviewInputCatalog.Entry[catalogCases.Count];
            var anyAttested = false;
            var bits = new byte[(catalogCases.Count + 7) / 8];
            for (var i = 0; i < catalogCases.Count; i++)
            {
                var (item, entry) = catalogCases[i];
                entries[i] = entry;
                caseKeyToIndex[item.CaseKey] = i;
                if (item.Attested) { bits[i >> 3] |= (byte)(1 << (i & 7)); anyAttested = true; }
                if (item.Memberships.Count > 0) memberships.Add((i, item.Memberships));
                if (item.Assertions.Count > 0) assertions.Add((i, item.Assertions));
                if (item.ExplicitInput is not null) explicits.Add((i, item.ExplicitInput));
            }
            if (anyAttested) attestedBits = bits;
            catalogSha256 = ReviewInputCatalog.EnsureStored(directory, entries);
        }

        string? unresolvedCatalogSha256 = null;
        byte[]? unresolvedAttestedBits = null;
        byte[]? unresolvedDeclaredOnlyBits = null;
        var unresolvedMemberships = new List<(int Index, IReadOnlyList<ReviewMembership> Value)>();
        var unresolvedAssertions = new List<(int Index, IReadOnlyList<ReviewAssertion> Value)>();
        var unresolvedExplicits = new List<(int Index, ExplicitTrialInput Value)>();
        var unresolvedKeyToIndex = new Dictionary<string, int>(unresolvedCases.Count, StringComparer.Ordinal);
        if (unresolvedCases.Count > 0)
        {
            unresolvedCases.Sort(static (a, b) =>
            {
                var cmp = a.Entry.Kind.CompareTo(b.Entry.Kind);
                if (cmp != 0) return cmp;
                cmp = StringComparer.Ordinal.Compare(a.Entry.WritingSystemId, b.Entry.WritingSystemId);
                return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Entry.Word, b.Entry.Word);
            });
            var entries = new ReviewInputCatalog.WordEntry[unresolvedCases.Count];
            var anyAttested = false;
            var anyDeclaredOnly = false;
            var bits = new byte[(unresolvedCases.Count + 7) / 8];
            var declaredOnlyBits = new byte[(unresolvedCases.Count + 7) / 8];
            for (var i = 0; i < unresolvedCases.Count; i++)
            {
                var (item, entry) = unresolvedCases[i];
                entries[i] = entry;
                unresolvedKeyToIndex[item.CaseKey] = i;
                if (item.Attested) { bits[i >> 3] |= (byte)(1 << (i & 7)); anyAttested = true; }
                if (item.DeclaredOnly) { declaredOnlyBits[i >> 3] |= (byte)(1 << (i & 7)); anyDeclaredOnly = true; }
                if (item.Memberships.Count > 0) unresolvedMemberships.Add((i, item.Memberships));
                if (item.Assertions.Count > 0) unresolvedAssertions.Add((i, item.Assertions));
                if (item.ExplicitInput is not null) unresolvedExplicits.Add((i, item.ExplicitInput));
            }
            if (anyAttested) unresolvedAttestedBits = bits;
            if (anyDeclaredOnly) unresolvedDeclaredOnlyBits = declaredOnlyBits;
            unresolvedCatalogSha256 = ReviewInputCatalog.EnsureWordsStored(directory, entries);
        }

        var (submittedSparse, unresolvedSubmittedSparse, extraSubmitted) = PackCaseMap(
            artifact.SubmittedForms, caseKeyToIndex, unresolvedKeyToIndex);
        var (expansionSparse, unresolvedExpansionSparse, extraExpansions) = PackCaseMap(
            artifact.BeforeExpansionForms, caseKeyToIndex, unresolvedKeyToIndex);
        return new CompactReviewInputArtifact(inputs.ProjectKey, inputs.ProposalId,
            inputs.ScopeDigest, inputs.EvidenceManifestDigest, inputs.ParserDigest, catalogSha256,
            catalogCases.Count, inputs.Sets, inputs.OmittedSetIds, artifact.Sources, extraCases)
        {
            DeclaredGate = inputs.DeclaredGate,
            GainGate = inputs.GainGate,
            RecordImport = inputs.RecordImport,
            ParsimonyBlockOn = inputs.ParsimonyBlockOn,
            UnlistedWordSets = inputs.UnlistedWordSets,
            UnregisteredWordSets = inputs.UnregisteredWordSets,
            UnreadableWordSets = inputs.UnreadableWordSets,
            VariantForms = inputs.VariantForms,
            AttestedBits = attestedBits,
            Memberships = EncodeSparse(memberships),
            Assertions = EncodeSparse(assertions),
            ExplicitInputs = EncodeSparse(explicits),
            SubmittedForms = submittedSparse,
            BeforeExpansionForms = expansionSparse,
            ExtraSubmittedForms = extraSubmitted,
            ExtraBeforeExpansionForms = extraExpansions,
            UnresolvedCatalogSha256 = unresolvedCatalogSha256,
            UnresolvedCatalogCount = unresolvedCases.Count,
            UnresolvedAttestedBits = unresolvedAttestedBits,
            UnresolvedDeclaredOnlyBits = unresolvedDeclaredOnlyBits,
            UnresolvedMemberships = EncodeSparse(unresolvedMemberships),
            UnresolvedAssertions = EncodeSparse(unresolvedAssertions),
            UnresolvedExplicitInputs = EncodeSparse(unresolvedExplicits),
            UnresolvedSubmittedForms = unresolvedSubmittedSparse,
            UnresolvedBeforeExpansionForms = unresolvedExpansionSparse,
            Baseline = artifact.Baseline,
            BaselineSidecarDigest = artifact.BaselineSidecarDigest,
            Scope = artifact.Scope,
            Limits = artifact.Limits,
            BaselineFile = artifact.BaselineFile,
            BaselineFileDigest = artifact.BaselineFileDigest,
        };
    }

    private static ReviewInputArtifact Unpack(string directory, CompactReviewInputArtifact compact)
    {
        var entries = compact.CatalogSha256 is not null
            ? ReviewInputCatalog.Read(directory, compact.CatalogSha256)
            : compact.CatalogCount == 0 ? [] : throw new InvalidOperationException("The review input artifact lacks its catalog reference.");
        if (compact.CatalogSha256 is not null && entries.Length != compact.CatalogCount)
            throw new InvalidOperationException("The shared review input catalog size does not match the artifact.");
        if (compact.AttestedBits is not null && compact.AttestedBits.Length < (entries.Length + 7) / 8)
            throw new InvalidOperationException("The review input artifact attested bitmask is truncated.");

        var wordEntries = compact.UnresolvedCatalogSha256 is not null
            ? ReviewInputCatalog.ReadWords(directory, compact.UnresolvedCatalogSha256)
            : compact.UnresolvedCatalogCount == 0 ? [] : throw new InvalidOperationException("The review input artifact lacks its word catalog reference.");
        if (compact.UnresolvedCatalogSha256 is not null && wordEntries.Length != compact.UnresolvedCatalogCount)
            throw new InvalidOperationException("The shared review input word catalog size does not match the artifact.");
        if (compact.UnresolvedAttestedBits is not null && compact.UnresolvedAttestedBits.Length < (wordEntries.Length + 7) / 8)
            throw new InvalidOperationException("The review input artifact attested bitmask is truncated.");
        if (compact.UnresolvedDeclaredOnlyBits is not null && compact.UnresolvedDeclaredOnlyBits.Length < (wordEntries.Length + 7) / 8)
            throw new InvalidOperationException("The review input artifact declared-only bitmask is truncated.");

        var membershipsByIndex = DecodeSparse(compact.Memberships, entries.Length);
        var assertionsByIndex = DecodeSparse(compact.Assertions, entries.Length);
        var explicitsByIndex = DecodeSparse(compact.ExplicitInputs, entries.Length);
        var submittedSparse = DecodeSparse(compact.SubmittedForms, entries.Length);
        var expansionSparse = DecodeSparse(compact.BeforeExpansionForms, entries.Length);

        var wordMembershipsByIndex = DecodeSparse(compact.UnresolvedMemberships, wordEntries.Length);
        var wordAssertionsByIndex = DecodeSparse(compact.UnresolvedAssertions, wordEntries.Length);
        var wordExplicitsByIndex = DecodeSparse(compact.UnresolvedExplicitInputs, wordEntries.Length);
        var wordSubmittedSparse = DecodeSparse(compact.UnresolvedSubmittedForms, wordEntries.Length);
        var wordExpansionSparse = DecodeSparse(compact.UnresolvedBeforeExpansionForms, wordEntries.Length);

        var catalogCaseKeys = new string[entries.Length];
        var wordCaseKeys = new string[wordEntries.Length];
        var cases = new ReviewPlannedCase[entries.Length + wordEntries.Length + compact.ExtraCases.Count];
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            var memberships = membershipsByIndex?.GetValueOrDefault(i) is { } m ? Array.AsReadOnly(m.ToArray()) : (IReadOnlyList<ReviewMembership>)[];
            var assertions = assertionsByIndex?.GetValueOrDefault(i) is { } a ? Array.AsReadOnly(a.ToArray()) : (IReadOnlyList<ReviewAssertion>)[];
            var explicitInput = explicitsByIndex?.GetValueOrDefault(i);
            var attested = compact.AttestedBits is not null && (compact.AttestedBits[i >> 3] & (1 << (i & 7))) != 0;
            var wordKey = ReviewInputCatalog.IdentityWordKey(entry.WritingSystemId, entry.WordformId);
            var caseKey = memberships.Count > 0
                ? ReviewInputCatalog.MembershipCaseKey(wordKey, memberships[0].CaseId)
                : ReviewInputCatalog.OrdinaryCaseKey(wordKey);
            catalogCaseKeys[i] = caseKey;
            cases[i] = new ReviewPlannedCase(caseKey, wordKey, entry.Word, entry.WritingSystemId, entry.WordformId,
                memberships, assertions) { ExplicitInput = explicitInput, Attested = attested };
        }
        var wordOffset = entries.Length;
        for (var i = 0; i < wordEntries.Length; i++)
        {
            var entry = wordEntries[i];
            var memberships = wordMembershipsByIndex?.GetValueOrDefault(i) is { } m ? Array.AsReadOnly(m.ToArray()) : (IReadOnlyList<ReviewMembership>)[];
            var assertions = wordAssertionsByIndex?.GetValueOrDefault(i) is { } a ? Array.AsReadOnly(a.ToArray()) : (IReadOnlyList<ReviewAssertion>)[];
            var explicitInput = wordExplicitsByIndex?.GetValueOrDefault(i);
            var attested = compact.UnresolvedAttestedBits is not null && (compact.UnresolvedAttestedBits[i >> 3] & (1 << (i & 7))) != 0;
            var declaredOnly = compact.UnresolvedDeclaredOnlyBits is not null && (compact.UnresolvedDeclaredOnlyBits[i >> 3] & (1 << (i & 7))) != 0;
            var wordKey = ReviewInputCatalog.WordKeyFor(entry);
            var caseKey = memberships.Count > 0
                ? ReviewInputCatalog.MembershipCaseKey(wordKey, memberships[0].CaseId)
                : ReviewInputCatalog.OrdinaryCaseKey(wordKey);
            wordCaseKeys[i] = caseKey;
            cases[wordOffset + i] = new ReviewPlannedCase(caseKey, wordKey, entry.Word, entry.WritingSystemId, null,
                memberships, assertions) { ExplicitInput = explicitInput, Attested = attested, DeclaredOnly = declaredOnly };
        }
        var extraOffset = wordOffset + wordEntries.Length;
        for (var i = 0; i < compact.ExtraCases.Count; i++) cases[extraOffset + i] = compact.ExtraCases[i];
        if (compact.CatalogSha256 is not null || compact.UnresolvedCatalogSha256 is not null)
            Array.Sort(cases, static (a, b) => StringComparer.Ordinal.Compare(a.CaseKey, b.CaseKey));

        var frozen = new FrozenReviewInputs(compact.ProjectKey, compact.ProposalId, compact.ScopeDigest,
            compact.EvidenceManifestDigest, compact.ParserDigest, Array.AsReadOnly(compact.Sets.ToArray()),
            Array.AsReadOnly(compact.OmittedSetIds.ToArray()), Array.AsReadOnly(cases))
        {
            DeclaredGate = compact.DeclaredGate,
            GainGate = compact.GainGate,
            RecordImport = compact.RecordImport,
            ParsimonyBlockOn = compact.ParsimonyBlockOn,
            UnlistedWordSets = compact.UnlistedWordSets,
            UnregisteredWordSets = compact.UnregisteredWordSets,
            UnreadableWordSets = compact.UnreadableWordSets,
            VariantForms = compact.VariantForms,
        };
        return new ReviewInputArtifact(frozen, new Dictionary<string, byte[]>(compact.Sources, StringComparer.Ordinal))
        {
            SubmittedForms = UnpackCaseMap(compact.ExtraSubmittedForms, submittedSparse, catalogCaseKeys, wordSubmissionSparse: wordSubmittedSparse, wordCaseKeys: wordCaseKeys),
            BeforeExpansionForms = UnpackCaseMap(compact.ExtraBeforeExpansionForms, expansionSparse, catalogCaseKeys, wordSubmissionSparse: wordExpansionSparse, wordCaseKeys: wordCaseKeys),
            Baseline = compact.Baseline,
            BaselineSidecarDigest = compact.BaselineSidecarDigest,
            Scope = compact.Scope,
            Limits = compact.Limits,
            BaselineFile = compact.BaselineFile,
            BaselineFileDigest = compact.BaselineFileDigest,
        };
    }

    private static SparseEntry<T>[]? EncodeSparse<T>(List<(int Index, T Value)> items)
    {
        if (items.Count == 0) return null;
        var result = new SparseEntry<T>[items.Count];
        var prev = 0;
        for (var i = 0; i < items.Count; i++)
        {
            result[i] = new SparseEntry<T>(items[i].Index - prev, items[i].Value);
            prev = items[i].Index;
        }
        return result;
    }

    private static Dictionary<int, T>? DecodeSparse<T>(SparseEntry<T>[]? entries, int catalogCount)
    {
        if (entries is null || entries.Length == 0) return null;
        var map = new Dictionary<int, T>(entries.Length);
        var current = 0;
        for (var i = 0; i < entries.Length; i++)
        {
            var delta = entries[i].D;
            if (delta < 0 || (i > 0 && delta == 0))
                throw new InvalidOperationException("The review input artifact is invalid.");
            current += delta;
            if ((uint)current >= (uint)catalogCount)
                throw new InvalidOperationException("The review input artifact is invalid.");
            map[current] = entries[i].V;
        }
        return map;
    }

    private static (SparseEntry<string>[]? Sparse, SparseEntry<string>[]? WordSparse, Dictionary<string, string>? Extra) PackCaseMap(
        IReadOnlyDictionary<string, string>? map, Dictionary<string, int> caseKeyToIndex, Dictionary<string, int> wordCaseKeyToIndex)
    {
        if (map is null) return (null, null, null);
        var catalogItems = new List<(int Index, string Value)>();
        var wordItems = new List<(int Index, string Value)>();
        var extra = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in map)
        {
            if (caseKeyToIndex.TryGetValue(pair.Key, out var index)) catalogItems.Add((index, pair.Value));
            else if (wordCaseKeyToIndex.TryGetValue(pair.Key, out var wordIndex)) wordItems.Add((wordIndex, pair.Value));
            else extra[pair.Key] = pair.Value;
        }
        catalogItems.Sort(static (a, b) => a.Index.CompareTo(b.Index));
        wordItems.Sort(static (a, b) => a.Index.CompareTo(b.Index));
        return (EncodeSparse(catalogItems), EncodeSparse(wordItems), extra.Count == 0 && (catalogItems.Count > 0 || wordItems.Count > 0) ? null : extra);
    }

    private static IReadOnlyDictionary<string, string>? UnpackCaseMap(
        IReadOnlyDictionary<string, string>? extra, Dictionary<int, string>? sparse, string[] catalogCaseKeys,
        Dictionary<int, string>? wordSubmissionSparse, string[] wordCaseKeys)
    {
        if (extra is null && sparse is null && wordSubmissionSparse is null) return null;
        var result = extra is null
            ? new Dictionary<string, string>((sparse?.Count ?? 0) + (wordSubmissionSparse?.Count ?? 0), StringComparer.Ordinal)
            : new Dictionary<string, string>(extra, StringComparer.Ordinal);
        if (sparse is not null)
            foreach (var (index, value) in sparse) result[catalogCaseKeys[index]] = value;
        if (wordSubmissionSparse is not null)
            foreach (var (index, value) in wordSubmissionSparse) result[wordCaseKeys[index]] = value;
        return result;
    }

    private static bool TryCollectReferencedCatalogs(string directory, HashSet<string> retained,
        out HashSet<string> catalogs)
    {
        catalogs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var digest in retained)
        {
            if (!ReviewInputCatalog.IsHexDigest(digest)) return false;
            var path = Path.Combine(directory, digest + ".json");
            if (!File.Exists(path)) continue;
            if (!TryReadCatalogReference(path, digest, out var catalogSha256, out var unresolvedCatalogSha256)) return false;
            if (catalogSha256 is not null) catalogs.Add(catalogSha256);
            if (unresolvedCatalogSha256 is not null) catalogs.Add(unresolvedCatalogSha256);
        }
        return true;
    }

    private static string? ReadProposalId(string proposalJson)
    {
        using var document = JsonDocument.Parse(proposalJson);
        return document.RootElement.ValueKind == JsonValueKind.Object &&
               document.RootElement.TryGetProperty("proposalId", out var property) &&
               property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static bool TryReadCatalogReference(string artifactPath, string expectedDigest,
        out string? catalogSha256, out string? unresolvedCatalogSha256)
    {
        catalogSha256 = null;
        unresolvedCatalogSha256 = null;
        try
        {
            using var file = new FileStream(artifactPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.CanSeek && file.Length > ReviewInputCatalog.MaxCompressedFileBytes) return false;
            using var boundedFile = new BoundedReadStream(file, ReviewInputCatalog.MaxCompressedFileBytes, hashSha256: true);
            using var gzip = new System.IO.Compression.GZipStream(boundedFile, System.IO.Compression.CompressionMode.Decompress, leaveOpen: true);
            using var boundedJson = new BoundedReadStream(gzip, ReviewInputCatalog.MaxDecompressedBytes, hashSha256: false);
            var decoded = JsonSerializer.Deserialize<CatalogRef>(boundedJson, ReviewInputCatalog.CaptureJsonOptions);
            Drain(boundedJson);
            Drain(boundedFile);
            if (!string.Equals(boundedFile.GetHexSha256(), expectedDigest, StringComparison.Ordinal))
                return false;
            if (decoded is null) return false;
            if (decoded.CatalogSha256 is not null)
            {
                if (!ReviewInputCatalog.IsHexDigest(decoded.CatalogSha256)) return false;
                catalogSha256 = decoded.CatalogSha256;
            }
            if (decoded.UnresolvedCatalogSha256 is not null)
            {
                if (!ReviewInputCatalog.IsHexDigest(decoded.UnresolvedCatalogSha256)) return false;
                unresolvedCatalogSha256 = decoded.UnresolvedCatalogSha256;
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or InvalidOperationException or JsonException)
        {
            return false;
        }
    }

    private static void Drain(Stream stream)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            while (stream.Read(buffer, 0, buffer.Length) != 0) { }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private sealed class BoundedReadStream(Stream inner, long maxBytes, bool hashSha256) : Stream
    {
        private readonly IncrementalHash? _hash = hashSha256 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        private long _readBytes;

        public string GetHexSha256() => Convert.ToHexStringLower(_hash!.GetHashAndReset());

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _readBytes; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            if (read == 0) return 0;
            _readBytes += read;
            if (_readBytes > maxBytes)
                throw new InvalidDataException("The review input payload exceeds the maximum allowed size.");
            _hash?.AppendData(buffer, offset, read);
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            if (read == 0) return 0;
            _readBytes += read;
            if (_readBytes > maxBytes)
                throw new InvalidDataException("The review input payload exceeds the maximum allowed size.");
            _hash?.AppendData(buffer[..read]);
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _hash?.Dispose();
            base.Dispose(disposing);
        }
    }
}
