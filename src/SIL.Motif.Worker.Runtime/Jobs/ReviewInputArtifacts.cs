using SIL.Motif.Host;
using System.Security.Cryptography;
using System.Text.Json;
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
        var protectedJobs = new HashSet<string>(StringComparer.Ordinal);
        var publishedJobs = new HashSet<string>(StringComparer.Ordinal);
        var before = new HashSet<string>(StringComparer.Ordinal);
        var ledgers = new HashSet<string>(StringComparer.Ordinal);
        using (var exists = connection.CreateCommand())
        {
            exists.Transaction = transaction;
            exists.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='ReviewReports';";
            if (exists.ExecuteScalar() is not null)
            {
                using var reports = connection.CreateCommand();
                reports.Transaction = transaction;
                reports.CommandText = "SELECT TrialJobId, InputReferencesJson, DetailAvailable FROM ReviewReports;";
                using var reader = reports.ExecuteReader();
                while (reader.Read())
                {
                    publishedJobs.Add(reader.GetString(0));
                    if (reader.GetInt64(2) == 0 && reader.GetString(1) == "[]") continue;
                    protectedJobs.Add(reader.GetString(0));
                    ledgers.Add(Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(reader.GetString(0)))));
                    foreach (var reference in JsonSerializer.Deserialize<string[]>(reader.GetString(1)) ?? [])
                    {
                        if (reference is null) throw new InvalidDataException("A retained report input reference is invalid.");
                        if (reference.StartsWith("review-before:", StringComparison.Ordinal)) before.Add(reference[14..]);
                        else retained.Add(reference.StartsWith("sha256:", StringComparison.Ordinal) ? reference[7..] : reference);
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
            jobs.CommandText = "SELECT JobId, Status, InputJson FROM Jobs JOIN JobPayloads USING (JobId) WHERE Kind = $kind;";
            jobs.Parameters.AddWithValue("$kind", TrialJobHandler.TrialKind);
            using var reader = jobs.ExecuteReader();
            while (reader.Read())
            {
                var input = TrialJobInput.Parse(reader.GetString(2));
                if (input.ReviewInputs is not { } reference) continue;
                var proposalId = ProposalJsonParser.Parse(input.ProposalJson).ProposalId.Value;
                var active = !JobStateMachine.IsTerminal(JobStatusJson.Parse(reader.GetString(1)));
                if (active || !publishedJobs.Contains(reader.GetString(0)) || protectedJobs.Contains(reader.GetString(0)) ||
                    statuses.TryGetValue(proposalId, out var status) && ProposalDifferenceRetention.KeepsWordDetail(status))
                {
                    retained.Add(reference.Sha256);
                    if (input.ReviewBeforePartial is { } partial) before.Add(partial);
                    ledgers.Add(Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(reader.GetString(0)))));
                }
            }
        }
        doomed.AddRange(UnretainedSidecars(MotifDataPaths.ReviewBefore(databasePath), before));
        doomed.AddRange(UnretainedSidecars(MotifDataPaths.ReviewEvidence(databasePath), ledgers));
        if (!Directory.Exists(directory)) return doomed;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            var digest = Path.GetFileNameWithoutExtension(path);
            if (digest.Length == 64 && digest.All(Uri.IsHexDigit) && !retained.Contains(digest)) doomed.Add(path);
        }
        foreach (var path in Directory.EnumerateFiles(directory, "*.tmp"))
        {
            var parts = Path.GetFileName(path).Split('.');
            if (parts.Length == 3 && parts[0].Length == 64 && parts[0].All(Uri.IsHexDigit) &&
                Guid.TryParseExact(parts[1], "N", out _)) doomed.Add(path);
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

    /// <summary>Atomically stores the captured inputs and returns their digest.</summary>
    public static ReviewInputReference Store(MotifDatabase database, ReviewInputArtifact artifact)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(artifact);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(artifact, MotifJson.CreateOptions());
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var directory = MotifDataPaths.ReviewInputs(database.FullPath);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, digest + ".json");
        if (!File.Exists(path))
        {
            var temporary = Path.Combine(directory, $"{digest}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllBytes(temporary, bytes);
                try { File.Move(temporary, path, overwrite: false); }
                catch (IOException) when (File.Exists(path)) { }
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
            throw new InvalidOperationException("The stored review input artifact does not match its digest.");
        return new ReviewInputReference(digest);
    }

    /// <summary>Reads the artifact only if its bytes match the captured digest.</summary>
    public static ReviewInputArtifact Read(MotifDatabase database, ReviewInputReference reference)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(reference);
        if (reference.Sha256.Length != 64 || reference.Sha256.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidOperationException("The review input reference is invalid.");
        var path = Path.Combine(MotifDataPaths.ReviewInputs(database.FullPath), reference.Sha256 + ".json");
        var bytes = File.ReadAllBytes(path);
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), reference.Sha256, StringComparison.Ordinal))
            throw new InvalidOperationException("The review input artifact no longer matches its digest.");
        return JsonSerializer.Deserialize<ReviewInputArtifact>(bytes, MotifJson.CreateOptions())
            ?? throw new InvalidOperationException("The review input artifact is invalid.");
    }
}
