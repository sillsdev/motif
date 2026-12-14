using Microsoft.Data.Sqlite;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker;

namespace SIL.Motif.Commands;

/// <summary>
/// The project whose older unreferenced Assessment evidence should be removed, and optionally a store size other than
/// <see cref="StorePruneCommand.StoreBudgetBytes"/> to prune down to.
/// </summary>
/// <param name="ProjectPath">The saved project path whose store is pruned.</param>
/// <param name="ByteBudget">Optional store size in bytes to prune down to, instead of the default budget.</param>
/// <param name="DryRun">
/// Runs the same reference walk and reports what would be removed and what each kept source's retainers are, changing no store.
/// </param>
public sealed record StorePruneRequest(string ProjectPath, long? ByteBudget = null, bool DryRun = false);

/// <summary>
/// The number of removed Assessments and project-store file sizes around reclamation. <c>FullyVacuumed</c> says the
/// file was rewritten to give back free pages; <c>OverBudget</c> says the store still holds more than
/// <c>ByteBudget</c> (counted as <c>BytesInUse</c>) because everything left is needed. <c>AssessmentsKept</c> counts
/// the surviving Assessments by the first reason that keeps them, and <c>RunDirectoriesKept</c> the project's run
/// directories by reason. <c>SourcesRemoved</c>, <c>BaselinesRemoved</c>, <c>UserDataBytesRemoved</c>,
/// <c>UserDataBytesKept</c> and <c>UserDataKept</c> describe the sweep of the per-user data folder that
/// <c>store prune</c> runs afterwards (ADR 0023). <c>ClosedProposalsEvicted</c> and <c>TrialJobsRemoved</c> count the closed
/// Proposals whose Trial evidence was dropped and the Trial Jobs that went with it; <c>SidecarBytesRemoved</c> and
/// <c>SidecarBytesKept</c> are the export, review-evidence and review-input files beside the store, and
/// <c>SidecarOverBudget</c> says live evidence alone holds more than the sidecar target. <c>SchemaBackupsRemoved</c> counts
/// the <c>.schemaN.bak</c> copies older upgrades left. On a dry run (<c>DryRun</c>) every removed count and byte total says
/// what would go and nothing was written; <c>AssessmentBytesRemoved</c> is the store bytes those Assessments hold,
/// <c>UserDataGroups</c> counts the per-user runs, sources and Baselines by family, disposition and reason with bytes, and
/// <c>Retained</c> names, for the largest kept entries, the stores and records that keep them. A dry run does not cover
/// the sidecar files or schema backups; it keeps a run or source a live parse is reading as <c>inUse</c>, as a real prune does.
/// </summary>
public sealed record StorePruneResponse(int AssessmentsRemoved, long BytesBefore, long BytesAfter, bool CheckpointComplete,
    int InvocationDirectoriesRemoved = 0, int UnownedDirectoriesKept = 0, long UnownedBytesKept = 0,
    bool UnownedSizeComplete = true, string? InvocationParentPath = null, bool FullyVacuumed = false,
    bool OverBudget = false, long ByteBudget = 0, long BytesInUse = 0,
    IReadOnlyDictionary<string, int>? AssessmentsKept = null, IReadOnlyDictionary<string, int>? RunDirectoriesKept = null,
    int SourcesRemoved = 0, int BaselinesRemoved = 0, long UserDataBytesRemoved = 0, long UserDataBytesKept = 0,
    IReadOnlyDictionary<string, int>? UserDataKept = null,
    int ClosedProposalsEvicted = 0, int TrialJobsRemoved = 0, long SidecarBytesRemoved = 0, long SidecarBytesKept = 0,
    bool SidecarOverBudget = false, int SchemaBackupsRemoved = 0, long SchemaBackupBytesRemoved = 0,
    bool DryRun = false, long AssessmentBytesRemoved = 0, IReadOnlyList<SweepGroup>? UserDataGroups = null,
    IReadOnlyList<SweepRetained>? Retained = null);

/// <summary>Removes older unreferenced Assessments and reclaims their database pages.</summary>
public static class StorePruneCommand
{
    /// <summary>The bytes a project store may use before its oldest unneeded evidence is removed: 100 MB.</summary>
    public const long StoreBudgetBytes = 100L * 1024 * 1024;

    /// <summary>Applies the project's retention setting while no parse is running; with <c>DryRun</c>, reports what it would do.</summary>
    public static CommandOutcome<StorePruneResponse> Run(StorePruneRequest request) =>
        request.DryRun ? RunDry(request) :
        ProjectStoreCommand.Run(request.ProjectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            using var lease = ProjectParseLease.TryAcquire(database);
            if (lease is null) return CommandOutcome<StorePruneResponse>.Refused(ProjectParseLease.BusyRefusal());
            try
            {
                var count = new ProjectConfigurationReader().Read(project).StandaloneAssessmentCount;
                return RunHeld(database, project, lease, count,
                    byteBudget: request.ByteBudget ?? StoreBudgetBytes, compact: true, sweepUserData: true);
            }
            catch (ProjectConfigurationException exception)
            {
                return CommandOutcome<StorePruneResponse>.Refused(new Refusal(
                    "config.invalid", FailureReason.Refused, exception.Message));
            }
        });

    /// <summary>Reports what a prune would remove, reading both stores read-only and changing no store.</summary>
    internal static CommandOutcome<StorePruneResponse> RunDry(StorePruneRequest request, string? managedRoot = null,
        Func<string, long?>? tempFreeBytes = null)
    {
        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<StorePruneResponse>.Refused(located.Refusal!);
        var absent = CommandOutcome<StorePruneResponse>.Refused(NoStore("project",
            ProjectDatabaseCatalog.DatabasePathFor(located.Value!)));
        return ProjectStoreCommand.ReadExisting(request.ProjectPath, absent, (database, project) =>
        {
            var root = managedRoot ?? RunnerOptions.ResolveRoot();
            MachineDatabase machine;
            try
            {
                machine = MachineDatabase.OpenExistingReadOnly(root);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException or SqliteException)
            {
                return CommandOutcome<StorePruneResponse>.Refused(NoStore("machine", Path.Combine(root, "motif.db"),
                    exception is FileNotFoundException ? "is missing" : "cannot be read as it is (" + exception.Message + ")"));
            }
            using (machine)
            {
                try
                {
                    var count = new ProjectConfigurationReader().Read(project).StandaloneAssessmentCount;
                    return PreviewHeld(database, project, machine, root, count, request.ByteBudget ?? StoreBudgetBytes,
                        tempFreeBytes ?? TempFreeBytes);
                }
                catch (ProjectConfigurationException exception)
                {
                    return CommandOutcome<StorePruneResponse>.Refused(new Refusal(
                        "config.invalid", FailureReason.Refused, exception.Message));
                }
            }
        });
    }

    private static Refusal NoStore(string which, string storePath, string problem = "does not exist") =>
        new(RefusalCodes.StorePruneDryRunNoStore, FailureReason.Refused,
            $"A dry run only reads, and the {which} store '{Path.GetFileName(storePath)}' {problem}. " +
            "Run `store prune` without --dry-run, or any command that writes to it, to create or upgrade the store, then repeat the dry run.",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["store"] = which, ["storePath"] = storePath });

    private const string DryRunCopyPrefix = "motif-dryrun-";

    // The walk deletes as it measures, so a dry run walks a temp-file copy with a capped page cache.
    private static CommandOutcome<StorePruneResponse> PreviewHeld(MotifDatabase database, ProjectLocator project,
        MachineDatabase machine, string root, int keepPerKind, long byteBudget, Func<string, long?> tempFreeBytes)
    {
        var storeBytes = new FileInfo(database.FullPath).Length;
        var copyPath = Path.Combine(Path.GetTempPath(), DryRunCopyPrefix + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            RemoveStaleCopies();
            var free = tempFreeBytes(copyPath);
            if (free is { } available && available < storeBytes + DryRunTempMargin)
                return CommandOutcome<StorePruneResponse>.Refused(NoTempSpace(copyPath, storeBytes, available));
            try
            {
                return PreviewOnCopy(database, project, machine, root, keepPerKind, byteBudget, copyPath);
            }
            catch (SqliteException exception) when (exception.SqliteErrorCode is 13)
            {
                return CommandOutcome<StorePruneResponse>.Refused(NoTempSpace(copyPath, storeBytes, tempFreeBytes(copyPath)));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteCopy(copyPath);
        }
    }

    private static CommandOutcome<StorePruneResponse> PreviewOnCopy(MotifDatabase database, ProjectLocator project,
        MachineDatabase machine, string root, int keepPerKind, long byteBudget, string copyPath)
    {
        using var source = database.OpenConnection();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = copyPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        connection.Open();
        source.BackupDatabase(connection);
        foreach (var pragma in new[]
                 {
                     "PRAGMA journal_mode = DELETE;", "PRAGMA journal_mode = OFF;", "PRAGMA synchronous = OFF;",
                     $"PRAGMA cache_size = -{DryRunCacheKiB};", "PRAGMA foreign_keys = ON;",
                 })
        {
            using var command = connection.CreateCommand();
            command.CommandText = pragma;
            command.ExecuteNonQuery();
        }
        var before = new FileInfo(database.FullPath).Length;
        using var transaction = connection.BeginTransaction();
        var bytesBefore = AssessmentRetention.BytesInUse(connection, transaction);
        var walk = WalkRetention(database, project, connection, transaction, null, keepPerKind, byteBudget, [],
            fullPass: true, default, line => { });
        if (walk.Refusal is not null) return CommandOutcome<StorePruneResponse>.Refused(walk.Refusal);
        var bytesLeft = AssessmentRetention.BytesInUse(connection, transaction);
        var preview = UserDataSweep.PreviewAfterRelease(machine, root, database.FullPath, UnreferencedRunAge,
            default, new HeldStore(database.FullPath, connection, transaction));
        return CommandOutcome<StorePruneResponse>.Success(new StorePruneResponse(walk.Removed, before, before, true,
            ByteBudget: byteBudget, BytesInUse: bytesLeft, OverBudget: bytesLeft > byteBudget,
            AssessmentsKept: walk.Kept, SourcesRemoved: preview.SourcesRemoved, BaselinesRemoved: preview.BaselinesRemoved,
            UserDataBytesRemoved: preview.BytesRemoved, UserDataBytesKept: preview.BytesKept,
            UserDataKept: preview.Kept, InvocationDirectoriesRemoved: preview.RunsRemoved,
            ClosedProposalsEvicted: walk.Closed.Proposals, TrialJobsRemoved: walk.Closed.Jobs, DryRun: true,
            AssessmentBytesRemoved: Math.Max(0, bytesBefore - bytesLeft), UserDataGroups: preview.Groups,
            Retained: preview.Retained));
    }

    /// <summary>The page cache the dry-run copy may use, in KiB.</summary>
    private const int DryRunCacheKiB = 8 * 1024;

    // Room the walk's temp tables and in-place writes may need beyond the copy itself.
    private const long DryRunTempMargin = 16L * 1024 * 1024;

    private static long? TempFreeBytes(string path)
    {
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
            // Unix statvfs takes the folder itself, so a separate /tmp mount is measured; Windows needs a drive root.
            return new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(folder)! : folder).AvailableFreeSpace;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Refusal NoTempSpace(string copyPath, long storeBytes, long? free) =>
        new(RefusalCodes.StorePruneDryRunNoTempSpace, FailureReason.Refused,
            $"A dry run walks a private copy of the {storeBytes}-byte project store in the temp folder, which has " +
            $"{(free is { } available ? available.ToString(System.Globalization.CultureInfo.InvariantCulture) + " bytes" : "an unknown amount")} free. " +
            "Free space there or point TMPDIR (TEMP on Windows) at a larger disk, then repeat the dry run.",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["tempFolder"] = Path.GetDirectoryName(copyPath)!,
                ["storeBytes"] = storeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });

    private static void DeleteCopy(string path)
    {
        foreach (var file in new[] { path, path + "-journal", path + "-wal", path + "-shm" })
            try { File.Delete(file); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    // A crashed dry run leaves its copy behind; a later run removes copies a day old, skipping any still open.
    private static void RemoveStaleCopies()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(Path.GetTempPath(), DryRunCopyPrefix + "*.db"))
                if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-1)) DeleteCopy(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private sealed record RetentionWalk(Refusal? Refusal, int Removed, IReadOnlyList<string> RemovedInvocations,
        IReadOnlyDictionary<string, int> Kept, ClosedEvidenceEviction Closed);

    // The reference walk both a real prune and a dry run make inside the caller's transaction.
    private static RetentionWalk WalkRetention(MotifDatabase database, ProjectLocator project, SqliteConnection connection,
        SqliteTransaction transaction, ProjectParseLease? lease, int keepPerKind, long byteBudget,
        IReadOnlyCollection<string>? protectedAssessments, bool fullPass, CancellationToken cancellationToken,
        Action<string> progress)
    {
        var current = EvidenceSets.ResolveCurrent(database, project, true, connection, transaction);
        if (!current.Succeeded)
            return new RetentionWalk(current.Refusal!, 0, [], new Dictionary<string, int>(), default!);
        var set = current.Value!.Set;
        var roots = set is null ? [] : new[] { set.RootAssessmentId }.OfType<string>()
            .Concat(set.ReplacementAssessmentIds).Concat(set.MeasurementIds.Values).ToArray();
        roots = roots.Concat(protectedAssessments ?? []).ToArray();
        var removed = AssessmentRetention.SweepStandalone(connection, transaction, lease, keepPerKind, roots,
            out var removedInvocations, cancellationToken, progress, byteBudget);
        removed += AssessmentRetention.SweepSupersededTrials(connection, transaction, lease, out var supersededRuns);
        removedInvocations = [.. removedInvocations, .. supersededRuns];
        var closed = ClosedProposalEvidence.Evict(connection, transaction, lease, roots, fullPass: fullPass);
        removed += closed.Assessments;
        removedInvocations = [.. removedInvocations, .. closed.RemovedInvocations];
        ProposalDifferenceRetention.DropForClosedProposals(connection, transaction);
        return new RetentionWalk(null, removed, removedInvocations, AssessmentRetention.ExplainKept(connection, transaction, roots), closed);
    }

    private sealed record ReleasedRows(Refusal? Refusal, int Removed, IReadOnlyList<string> RemovedInvocations,
        IReadOnlyDictionary<string, int> Kept, ClosedEvidenceEviction Closed,
        IReadOnlyList<string>? SourceCandidates = null);

    private sealed record ReleasedFiles(SidecarSweep Sidecars, (IReadOnlyList<string> Removed, long Bytes) SchemaBackups,
        (int Pruned, int UnownedCount, long UnownedBytes, bool SizeComplete, string Parent,
            IReadOnlyDictionary<string, int> Kept) Reclaimed, UserDataSweepResult? Swept, bool Stopped);

    // Step 1 of a release: the row removals, in one transaction. Nothing on disk changes until it has committed.
    private static ReleasedRows ReleaseRows(SqliteConnection connection, MotifDatabase database, ProjectLocator project,
        ProjectParseLease lease, int keepPerKind, long byteBudget, IReadOnlyCollection<string>? protectedAssessments,
        bool fullPass, CancellationToken cancellationToken, Action<string> progress, bool collectSources = false)
    {
        using var transaction = connection.BeginTransaction();
        lease.EnsureHeld(connection);
        var sourcesOf = collectSources ? SourceDigestsByInvocation(connection, transaction) : null;
        var walk = WalkRetention(database, project, connection, transaction, lease, keepPerKind, byteBudget,
            protectedAssessments, fullPass, cancellationToken, progress);
        if (walk.Refusal is not null) return new ReleasedRows(walk.Refusal, 0, [], walk.Kept, walk.Closed);
        transaction.Commit();
        var candidates = sourcesOf is null ? null
            : walk.RemovedInvocations.SelectMany(name => sourcesOf.GetValueOrDefault(name) ?? []).Distinct(StringComparer.Ordinal).ToArray();
        return new ReleasedRows(null, walk.Removed, walk.RemovedInvocations, walk.Kept, walk.Closed, candidates);
    }

    // The 64-hex folder digests each run's evidence names, read before the walk deletes the run's row.
    private static Dictionary<string, string[]> SourceDigestsByInvocation(SqliteConnection connection, SqliteTransaction transaction)
    {
        var found = new Dictionary<string, string[]>(StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT InvocationId, EvidenceJson FROM AssessmentInvocations;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var digests = System.Text.RegularExpressions.Regex.Matches(reader.GetString(1), "(?<![0-9a-zA-Z])[0-9a-f]{64}(?![0-9a-zA-Z])")
                .Select(match => match.Value).Distinct(StringComparer.Ordinal).ToArray();
            if (digests.Length > 0) found[reader.GetString(0)] = digests;
        }
        return found;
    }

    // Step 2: the files the committed rows no longer name. Safe to repeat or skip; a later release redoes it.
    private static ReleasedFiles ReleaseFiles(MotifDatabase database, ProjectLocator project, ProjectParseLease lease,
        string? managedRoot, IReadOnlyList<string> removedInvocations, bool sweepUserData, CancellationToken cancellationToken)
    {
        var sidecars = ClosedProposalEvidence.SweepFiles(database);
        var schemaBackups = StoreBackupRetention.RemoveSchemaBackups(database.FullPath,
            StoreBackups.BackupsRoot(database.FullPath, project), StoreBackups.PreUpgrade, MotifSchema.CurrentSchema);
        // A stopped sweep committed whole removals; the rest wait for the next release, so skip the slow compaction.
        var stopped = cancellationToken.IsCancellationRequested;
        var root = managedRoot ?? RunnerOptions.ResolveRoot();
        var ownership = WorkspaceOwnership.Bootstrap(root);
        var cache = new StatsCacheStore(ownership, database.FullPath);
        // The held parse lease means no run of this project is unrecorded, so an hour covers clock and publish skew.
        var reclaimed = cache.Reclaim(database, lease, removedInvocations, sweepUserData ? UnreferencedRunAge : null);
        var swept = sweepUserData && !stopped ? SweepUserData(root, database.FullPath, cancellationToken) : null;
        return new ReleasedFiles(sidecars, schemaBackups, reclaimed, swept, stopped);
    }

    /// <summary>What <see cref="ReleaseSuperseded"/> removed.</summary>
    internal sealed record SupersededRelease(int Assessments, int Runs, int Sources);

    /// <summary>
    /// Releases what a committed Apply superseded, with the walk <c>store prune</c> makes but no compaction: the row
    /// removals commit first, then the runs and the source folders of exactly those runs go, not a sweep of every store. A crash between the two leaves unreferenced
    /// files only, which the next release or <c>store prune</c> removes. <paramref name="live"/> names the Assessments
    /// the Apply just made current; they and anything a live Trial, Proposal or Baseline pin references stay.
    /// </summary>
    internal static SupersededRelease ReleaseSuperseded(MotifDatabase database, ProjectLocator project,
        ProjectParseLease lease, int keepPerKind, IReadOnlyCollection<string> live, string? managedRoot = null,
        CancellationToken cancellationToken = default, Action? afterRowsCommitted = null)
    {
        using var connection = database.OpenConnection();
        var rows = ReleaseRows(connection, database, project, lease, keepPerKind, StoreBudgetBytes, live, fullPass: true,
            cancellationToken, line => ProjectDiagnosticLog.AppendLine(project.FullFwDataPath, line), collectSources: true);
        if (rows.Refusal is not null) throw new InvalidOperationException(rows.Refusal.Message);
        afterRowsCommitted?.Invoke();
        var files = ReleaseFiles(database, project, lease, managedRoot, rows.RemovedInvocations, sweepUserData: false,
            cancellationToken);
        var sources = UserDataSweep.ReleaseSources(managedRoot ?? RunnerOptions.ResolveRoot(), database.FullPath,
            rows.SourceCandidates ?? [], cancellationToken);
        return new SupersededRelease(rows.Removed, files.Reclaimed.Pruned, sources);
    }

    internal static CommandOutcome<StorePruneResponse> RunHeld(MotifDatabase database, ProjectLocator project,
        ProjectParseLease lease, int keepPerKind, string? managedRoot = null,
        CancellationToken cancellationToken = default, Action<string>? progress = null,
        long byteBudget = StoreBudgetBytes, bool compact = false, IReadOnlyCollection<string>? protectedAssessments = null,
        bool sweepUserData = false)
    {
        progress ??= line => ProjectDiagnosticLog.AppendLine(project.FullFwDataPath, line);
        using var connection = database.OpenConnection();
        using var timeout = connection.CreateCommand();
        timeout.CommandText = "PRAGMA busy_timeout;";
        var previousTimeout = Convert.ToInt64(timeout.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            timeout.CommandText = "PRAGMA busy_timeout = 0;";
            timeout.ExecuteNonQuery();
            var beforeCheckpoint = Checkpoint(connection);
            var before = new FileInfo(database.FullPath).Length;
            timeout.CommandText = $"PRAGMA busy_timeout = {previousTimeout};";
            timeout.ExecuteNonQuery();
            var rows = ReleaseRows(connection, database, project, lease, keepPerKind, byteBudget, protectedAssessments,
                fullPass: sweepUserData, cancellationToken, progress);
            if (rows.Refusal is not null) return CommandOutcome<StorePruneResponse>.Refused(rows.Refusal);
            var removed = rows.Removed;
            var kept = rows.Kept;
            var closedEvicted = rows.Closed;
            var files = ReleaseFiles(database, project, lease, managedRoot, rows.RemovedInvocations, sweepUserData,
                cancellationToken);
            var (sidecars, schemaBackups, reclaimed, swept) = (files.Sidecars, files.SchemaBackups, files.Reclaimed, files.Swept);
            if (files.Stopped)
                return CommandOutcome<StorePruneResponse>.Success(new StorePruneResponse(removed, before,
                    new FileInfo(database.FullPath).Length, false, reclaimed.Pruned, reclaimed.UnownedCount,
                    reclaimed.UnownedBytes, reclaimed.SizeComplete, reclaimed.Parent, ByteBudget: byteBudget,
                    AssessmentsKept: kept, RunDirectoriesKept: reclaimed.Kept));
            timeout.CommandText = "PRAGMA busy_timeout = 0;";
            timeout.ExecuteNonQuery();
            var first = Checkpoint(connection);
            var vacuumed = true;
            try
            {
                using var vacuum = connection.CreateCommand();
                vacuum.CommandText = "PRAGMA incremental_vacuum;";
                vacuum.ExecuteNonQuery();
            }
            catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6)
            {
                vacuumed = false;
            }
            var rewritten = compact && vacuumed && StoreCompaction.CompactWhenWorthwhile(connection, database.FullPath);
            var last = Checkpoint(connection);
            var after = new FileInfo(database.FullPath).Length;
            var inUse = AssessmentRetention.BytesInUse(connection, null);
            return CommandOutcome<StorePruneResponse>.Success(new StorePruneResponse(removed, before, after,
                beforeCheckpoint && first && last && vacuumed, reclaimed.Pruned, reclaimed.UnownedCount,
                reclaimed.UnownedBytes, reclaimed.SizeComplete, reclaimed.Parent, rewritten, inUse > byteBudget,
                byteBudget, inUse, kept, reclaimed.Kept, swept?.SourcesRemoved ?? 0, swept?.BaselinesRemoved ?? 0,
                swept?.BytesRemoved ?? 0, swept?.BytesKept ?? 0, swept?.Kept, closedEvicted.Proposals, closedEvicted.Jobs,
                sidecars.BytesRemoved, sidecars.BytesKept, sidecars.OverBudget, schemaBackups.Removed.Count,
                schemaBackups.Bytes));
        }
        finally
        {
            timeout.CommandText = $"PRAGMA busy_timeout = {previousTimeout};";
            timeout.ExecuteNonQuery();
        }
    }

    /// <summary>How old an unreferenced run or source must be before <c>store prune</c> removes it.</summary>
    internal static readonly TimeSpan UnreferencedRunAge = TimeSpan.FromHours(1);

    // No byte budget: the daily sweep skips sources while any parse reads them, and prune holds the lease.
    private static UserDataSweepResult SweepUserData(string root, string storePath, CancellationToken cancellationToken) =>
        UserDataSweep.SweepAfterRelease(root, storePath, UnreferencedRunAge, cancellationToken);

    private static bool Checkpoint(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        using var reader = command.ExecuteReader();
        return reader.Read() && reader.GetInt64(0) == 0;
    }
}
