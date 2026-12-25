using Microsoft.Data.Sqlite;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Worker.Assess;

/// <summary>Resolves run-specific artifact directories inside the owned worker root.</summary>
/// <remarks>The final directory is left absent so publication can refuse an invocation id that already exists.</remarks>
public sealed class AssessmentRunStore : IAssessorCachePathResolver
{
    private const string RootSegment = MotifDataPaths.AssessmentRunsFolder;
    private readonly IWorkspaceOwnership _ownership;
    private readonly string? _projectStorePath;

    private readonly Action<string> _report;

    /// <param name="report">
    /// Receives a line for each best-effort cleanup that failed; when null, <see cref="ReportCleanup"/>.
    /// </param>
    public AssessmentRunStore(IWorkspaceOwnership ownership, string? projectStorePath = null, Action<string>? report = null)
    {
        _report = report ?? ReportCleanup;
        _ownership = ownership ?? throw new ArgumentNullException(nameof(ownership));
        _projectStorePath = projectStorePath is null ? null : MachineScope.FullPath(projectStorePath);
    }

    /// <inheritdoc />
    public string? ParseResumeDirectory =>
        _projectStorePath is null ? null : MotifDataPaths.ParseResume(_projectStorePath);

    /// <inheritdoc />
    public string SharedArtifactDirectory
    {
        get
        {
            var path = MotifDataPaths.AssessmentSources(_ownership.WorkerRoot);
            RequireOwned(path);
            return path;
        }
    }

    /// <summary>
    /// Records a failed best-effort cleanup in the project's <c>.motif.log</c>, beside its store and in the format
    /// of the command log. A command that answers in JSON on standard error must keep that stream clean, so with a
    /// project store this never writes to it, and a log that cannot be written drops the line; only a store with
    /// no project (a tool or test) raises it as a notice.
    /// </summary>
    public void ReportCleanup(string line)
    {
        const string StoreSuffix = ".motif.db";
        if (_projectStorePath is null || !_projectStorePath.EndsWith(StoreSuffix, StringComparison.Ordinal))
        {
            if (_projectStorePath is null) InvocationOutput.Notice(NoticeKinds.Info, line);
            return;
        }
        try
        {
            var stamp = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            File.AppendAllText(_projectStorePath[..^StoreSuffix.Length] + ".motif.log", $"{stamp} {line}{Environment.NewLine}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <inheritdoc />
    public void ReleaseUnretainedSource(string sourceSha256)
    {
        try { UserDataSweep.ReleaseSources(_ownership.WorkerRoot, _projectStorePath, [sourceSha256], CancellationToken.None); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Best effort: the next runner start sweeps what this left, but a leak that keeps failing must show.
            try { _report($"warning: could not release the unretained source '{sourceSha256}': {exception.GetType().Name}: {exception.Message}"); }
            catch (Exception reportFailure) when (reportFailure is not OutOfMemoryException) { }
        }
    }

    /// <inheritdoc />
    public void DiscardRunMarker(string directory)
    {
        if (Directory.Exists(directory)) return;
        var owner = OwnerPath(directory);
        if (!File.Exists(owner)) return;
        try { File.Delete(owner); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <inheritdoc />
    public void RecordSharedSourceOwner(string key)
    {
        if (_projectStorePath is null) return;
        try
        {
            RequireOwned(MotifDataPaths.EntryOwners(_ownership.WorkerRoot));
            EntryOwners.Record(_ownership.WorkerRoot, MotifDataPaths.AssessmentSourcesFolder, key, _projectStorePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <inheritdoc />
    public string DirectoryFor(string invocationId)
    {
        if (string.IsNullOrWhiteSpace(invocationId) ||
            invocationId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_') ||
            IsReservedName(invocationId))
            throw new ArgumentException("An invocation id must be a safe ASCII letter, digit, hyphen or underscore segment.",
                nameof(invocationId));

        var path = Path.Combine(_ownership.WorkerRoot, RootSegment, invocationId);
        RequireOwned(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        RequireOwned(path);
        if (_projectStorePath is not null) RecordOwner(path, _projectStorePath);
        return path;
    }

    private void RecordOwner(string directory, string projectStorePath)
    {
        var owner = OwnerPath(directory);
        RequireOwned(owner);
        if (Directory.Exists(directory) && !File.Exists(owner))
            throw new InvalidOperationException("The existing invocation directory has no project owner.");
        try
        {
            using var stream = new FileStream(owner, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream);
            writer.Write(projectStorePath);
        }
        catch (IOException) when (File.Exists(owner))
        {
            var comparison = HostPaths.Comparison;
            if ((File.GetAttributes(owner) & FileAttributes.ReparsePoint) != 0 ||
                !string.Equals(File.ReadAllText(owner), projectStorePath, comparison))
                throw new InvalidOperationException("The invocation directory has another project owner.");
        }
    }

    /// <summary>
    /// Reclaims this project's unreferenced runs and reports directories of unproven ownership, and counts the runs it
    /// kept by reason: <c>referenced</c> by the store, <c>recent</c> (unreferenced but younger than
    /// <paramref name="unreferencedAfter"/>, 30 days by default), <c>inUse</c> by a reader, or <c>unknown</c> when the
    /// store or the directory could not be checked.
    /// </summary>
    public (int Pruned, int UnownedCount, long UnownedBytes, bool SizeComplete, string Parent,
        IReadOnlyDictionary<string, int> Kept) Reclaim(MotifDatabase database, ProjectParseLease lease,
        IReadOnlyCollection<string> invocations, TimeSpan? unreferencedAfter = null, IReadOnlySet<string>? allowed = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(invocations);
        if (!SamePath(database.FullPath, _projectStorePath))
            throw new InvalidOperationException("The Assessment directory owner does not match the project store.");
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
            lease.EnsureHeld(connection);
        var root = Path.Combine(_ownership.WorkerRoot, RootSegment);
        RequireOwned(root);
        var kept = new SortedDictionary<string, int>(StringComparer.Ordinal);
        if (!Directory.Exists(root)) return (0, 0, 0, true, root, kept);
        var cutoff = DateTime.UtcNow - (unreferencedAfter ?? MaximumAge());
        var candidates = invocations.ToHashSet(StringComparer.Ordinal);
        var pruned = 0;
        var unowned = 0;
        long unownedBytes = 0;
        var sizeComplete = true;
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            try
            {
                var owner = OwnerPath(directory);
                if (!_ownership.IsOwned(directory) || !MarkerMatchesProject(owner))
                {
                    unowned++;
                    if (!TryMeasure(directory, out var bytes)) sizeComplete = false;
                    unownedBytes = checked(unownedBytes + bytes);
                    continue;
                }
                var pending = directory + ".prune";
                var candidate = candidates.Contains(Path.GetFileName(directory)) ||
                    candidates.Any(value => SamePath(value, directory));
                if (candidate) MarkPending(pending);
                var retry = IsPending(pending);
                using var cacheLock = AssessmentRunLock.Create(directory);
                if (!cacheLock.TryAcquire()) { Keep("inUse"); continue; }
                if (!MarkerMatchesProject(owner)) continue;
                var state = StoreReferenceStatus(database.FullPath, directory);
                if (state == ReferenceState.Referenced && retry && allowed is null) File.Delete(pending);
                var expired = IsOlderThan(directory, cutoff);
                if (state != ReferenceState.Unreferenced || (!candidate && !retry && !expired) ||
                    !ContainsOnlyOwnedEntries(directory))
                {
                    Keep(state switch
                    {
                        ReferenceState.Referenced => "referenced",
                        ReferenceState.Unreferenced when !candidate && !retry && !expired => "recent",
                        _ => "unknown",
                    });
                    continue;
                }
                if (allowed is not null && !allowed.Contains(directory)) { Keep("unknown"); continue; }
                Directory.Delete(directory, recursive: true);
                try { File.Delete(owner); File.Delete(pending); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                pruned++;
            }
            catch (IOException) { sizeComplete = false; }
            catch (UnauthorizedAccessException) { sizeComplete = false; }
        }
        foreach (var owner in Directory.EnumerateFiles(root, "*.owner"))
        {
            try
            {
                var directory = owner[..^".owner".Length];
                if (Directory.Exists(directory) || !MarkerMatchesProject(owner)) continue;
                using var cacheLock = AssessmentRunLock.Create(directory);
                if (!cacheLock.TryAcquire() || Directory.Exists(directory) || !MarkerMatchesProject(owner)) continue;
                if (allowed is not null && !allowed.Contains(owner)) continue;
                File.Delete(owner);
                var pending = directory + ".prune";
                if (IsPending(pending) && (allowed is null || allowed.Contains(pending))) File.Delete(pending);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return (pruned, unowned, unownedBytes, sizeComplete, root, kept);

        void Keep(string reason) => kept[reason] = kept.GetValueOrDefault(reason) + 1;
    }

    /// <summary>
    /// The run folders and markers <see cref="Reclaim"/> would delete now, with the store read through
    /// <paramref name="connection"/> so a plan sees the references that remain after its removals. Nothing is written or locked.
    /// </summary>
    public IReadOnlyList<string> ReclaimCandidates(SqliteConnection connection, SqliteTransaction? transaction,
        IReadOnlyCollection<string> invocations, TimeSpan? unreferencedAfter = null)
    {
        var root = Path.Combine(_ownership.WorkerRoot, RootSegment);
        RequireOwned(root);
        var doomed = new List<string>();
        if (!Directory.Exists(root)) return doomed;
        var cutoff = DateTime.UtcNow - (unreferencedAfter ?? MaximumAge());
        var candidates = invocations.ToHashSet(StringComparer.Ordinal);
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            try
            {
                var owner = OwnerPath(directory);
                if (!_ownership.IsOwned(directory) || !MarkerMatchesProject(owner)) continue;
                var pending = directory + ".prune";
                var candidate = candidates.Contains(Path.GetFileName(directory)) ||
                    candidates.Any(value => SamePath(value, directory));
                var retry = IsPending(pending);
                var state = StoreReferenceStatus(connection, transaction, directory);
                var expired = IsOlderThan(directory, cutoff);
                if (state != ReferenceState.Unreferenced || (!candidate && !retry && !expired) ||
                    !ContainsOnlyOwnedEntries(directory)) continue;
                doomed.Add(directory);
                doomed.Add(owner);
                if (retry || candidate) doomed.Add(pending);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        foreach (var owner in Directory.EnumerateFiles(root, "*.owner"))
        {
            try
            {
                var directory = owner[..^".owner".Length];
                if (Directory.Exists(directory) || !MarkerMatchesProject(owner)) continue;
                doomed.Add(owner);
                if (IsPending(directory + ".prune")) doomed.Add(directory + ".prune");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return doomed;
    }

    private bool TryMeasure(string directory, out long bytes)
    {
        bytes = 0;
        try
        {
            var pending = new Stack<string>();
            pending.Push(directory);
            while (pending.TryPop(out var current))
            {
                if (!_ownership.IsOwned(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return false;
                foreach (var entry in Directory.EnumerateFileSystemEntries(current))
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                    else bytes = checked(bytes + new FileInfo(entry).Length);
                }
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OverflowException)
        {
            return false;
        }
    }

    private bool MarkerMatchesProject(string owner)
    {
        try
        {
            return _ownership.IsOwned(owner) && File.Exists(owner) &&
                (File.GetAttributes(owner) & FileAttributes.ReparsePoint) == 0 &&
                SamePath(File.ReadAllText(owner), _projectStorePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool IsPending(string pending) => _ownership.IsOwned(pending) && File.Exists(pending) &&
        (File.GetAttributes(pending) & FileAttributes.ReparsePoint) == 0;

    private void MarkPending(string pending)
    {
        if (!_ownership.IsOwned(pending)) return;
        try { using var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.Read); }
        catch (IOException) when (File.Exists(pending)) { }
    }

    private static bool IsOlderThan(string directory, DateTime cutoff) =>
        Directory.GetLastWriteTimeUtc(directory) < cutoff;

    private static bool SamePath(string? first, string? second) => first is not null && second is not null &&
        string.Equals(first, second, HostPaths.Comparison);

    private enum ReferenceState { Unknown, Referenced, Unreferenced }

    private static ReferenceState StoreReferenceStatus(string storePath, string directory)
    {
        try
        {
            if (!Path.IsPathFullyQualified(storePath) || !File.Exists(storePath)) return ReferenceState.Unknown;
            using var connection = new MotifSqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = storePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1,
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA application_id;";
            if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != MotifSchema.ApplicationId)
                return ReferenceState.Unknown;
            command.CommandText = "PRAGMA user_version;";
            if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != MotifSchema.CurrentSchema)
                return ReferenceState.Unknown;
            return StoreReferenceStatus(connection, null, directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException or ArgumentException)
        {
            return ReferenceState.Unknown;
        }
    }

    private static ReferenceState StoreReferenceStatus(SqliteConnection connection, SqliteTransaction? transaction, string directory)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT 1 FROM Assessments WHERE InvocationId = $invocation
                UNION ALL SELECT 1 FROM RetainedInvocations WHERE ArtifactInvocationId = $invocation
                UNION ALL SELECT 1 FROM AssessmentInvocations
                    WHERE json_extract(EvidenceJson, '$.StoppedWordRetry.RetryInvocationId') = $invocation LIMIT 1;
                """;
            command.Parameters.AddWithValue("$invocation", Path.GetFileName(directory));
            if (command.ExecuteScalar() is not null) return ReferenceState.Referenced;
            command.CommandText = """
                SELECT json_extract(EvidenceJson, '$.SourcePath') FROM AssessmentInvocations
                UNION ALL SELECT json_extract(EvidenceJson, '$.WordsPath') FROM AssessmentInvocations
                UNION ALL SELECT json_extract(EvidenceJson, '$.TsvPath') FROM AssessmentInvocations
                UNION ALL SELECT json_extract(EvidenceJson, '$.StandardErrorPath') FROM AssessmentInvocations
                UNION ALL SELECT json_extract(EvidenceJson, '$.AnalysesPath') FROM AssessmentInvocations
                UNION ALL SELECT json_extract(EvidenceJson, '$.ImportedSnapshotPath') FROM AssessmentInvocations
                UNION ALL SELECT BaselineFwDataPath FROM RetainedInvocations;
                """;
            using var reader = command.ExecuteReader();
            var prefix = MachineScope.FullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var comparison = HostPaths.Comparison;
            while (reader.Read())
            {
                if (reader.IsDBNull(0)) continue;
                var path = reader.GetString(0);
                if (string.IsNullOrWhiteSpace(path)) return ReferenceState.Unknown;
                if (MachineScope.FullPath(path).StartsWith(prefix, comparison)) return ReferenceState.Referenced;
            }
            return ReferenceState.Unreferenced;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException or ArgumentException)
        {
            return ReferenceState.Unknown;
        }
    }

    private bool ContainsOnlyOwnedEntries(string directory)
    {
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out var current))
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                if (!_ownership.IsOwned(entry)) return false;
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
            }
        return true;
    }

    private static string OwnerPath(string directory) => directory + ".owner";

    private static TimeSpan MaximumAge() => TimeSpan.FromDays(30);

    private void RequireOwned(string path)
    {
        if (!_ownership.IsOwned(path))
            throw new InvalidOperationException(
                "The Assessment run directory is refused: it resolves outside the worker-owned root or through a reparse point.");
    }

    private static bool IsReservedName(string value) => value.ToUpperInvariant() is
        "CON" or "PRN" or "AUX" or "NUL" or
        "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9" or
        "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9";
}
