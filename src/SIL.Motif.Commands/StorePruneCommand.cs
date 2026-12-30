using Microsoft.Data.Sqlite;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker;

namespace SIL.Motif.Commands;

/// <summary>
/// The project whose older unreferenced Assessment evidence should be removed.
/// </summary>
/// <param name="ProjectPath">The saved project path whose store is pruned.</param>
/// <param name="Apply">
/// Removes the set that an earlier run without it named by id. Without it the verb only reads the stores, reports what a
/// prune would remove and the id that names that set, and changes nothing.
/// </param>
/// <param name="PlanId">The id an earlier run without Apply returned, naming the set that Apply removes.</param>
/// <param name="ForgetMissing">
/// <c>all</c>, or the <c>.fwdata</c> path of one, drops Known projects whose folder is gone now, without waiting for the
/// 30-day grace. Without apply the verb lists them, and apply must pass the same value.
/// </param>
public sealed record StorePruneRequest(string ProjectPath, bool Apply = false, string? PlanId = null,
    string? ForgetMissing = null)
{
    /// <summary>The word that selects every missing Known project; anything else is the <c>.fwdata</c> path of one.</summary>
    public const string AllMissing = "all";

    internal ForgetMissingSelection? Selection => string.IsNullOrWhiteSpace(ForgetMissing) ? null
        : string.Equals(ForgetMissing, AllMissing, StringComparison.Ordinal)
            ? new ForgetMissingSelection(true, [])
            : new ForgetMissingSelection(false, [ForgetMissing]);
}

/// <summary>
/// The number of removed Assessments and project-store file sizes around reclamation. <c>FullyVacuumed</c> says the
/// file was rewritten to give back free pages; <c>BytesInUse</c> is the store's pages in use. <c>AssessmentsKept</c> counts
/// the surviving Assessments by the first reason that keeps them, and <c>RunDirectoriesKept</c> the project's run
/// directories by reason. <c>SourcesRemoved</c>, <c>BaselinesRemoved</c>, <c>UserDataBytesRemoved</c>,
/// <c>UserDataBytesKept</c> and <c>UserDataKept</c> describe the sweep of the per-user data folder that
/// <c>store prune</c> runs afterwards (ADR 0023). <c>ClosedProposalsEvicted</c> and <c>TrialJobsRemoved</c> count the closed
/// Proposals whose Trial evidence was dropped and the Trial Jobs that went with it; <c>SidecarBytesRemoved</c> and
/// <c>SidecarBytesKept</c> are the review-input, review-before and legacy sidecar files beside the store, and
/// <c>SidecarOverBudget</c> says live evidence alone holds more than the sidecar target. <c>SchemaBackupsRemoved</c> counts
/// the <c>.schemaN.bak</c> copies older upgrades left. A run with <c>Applied</c> false says in every removed count and byte total what would go; nothing was written, and
/// <c>PlanId</c> names that set for the apply. <c>Files</c> lists every file and folder outside the store that the run removes or would remove. <c>AssessmentBytesRemoved</c> estimates the store bytes those Assessments hold from row and payload lengths,
/// <c>UserDataGroups</c> counts the per-user runs, sources and Baselines by family, disposition and reason with bytes, and
/// <c>Retained</c> names, for the largest kept entries, the stores and records that keep them. A Plan does not cover
/// the sidecar files or schema backups; <c>HolderFilesRemoved</c> and <c>HolderBytesRemoved</c> count the stale
/// <c>.holder-&lt;pid&gt;</c> files of dead processes beside the store that the run removes or, in a Plan, would remove, and
/// <c>Files</c> names them, and <c>HolderFilesKeptHostUnknown</c> lists holder files of an older format whose host cannot be told and whose folder may be shared, which stay; <c>MissingProjects</c> lists each Known project whose folder is gone, which keeps every unowned run, source and Baseline until it is forgotten; it keeps a run or source a live parse is reading as <c>inUse</c>, as an Apply does.
/// </summary>
public sealed record StorePruneResponse(int AssessmentsRemoved, long BytesBefore, long BytesAfter, bool CheckpointComplete,
    int InvocationDirectoriesRemoved = 0, int UnownedDirectoriesKept = 0, long UnownedBytesKept = 0,
    bool UnownedSizeComplete = true, string? InvocationParentPath = null, bool FullyVacuumed = false,
    long BytesInUse = 0,
    IReadOnlyDictionary<string, int>? AssessmentsKept = null, IReadOnlyDictionary<string, int>? RunDirectoriesKept = null,
    int SourcesRemoved = 0, int BaselinesRemoved = 0, long UserDataBytesRemoved = 0, long UserDataBytesKept = 0,
    IReadOnlyDictionary<string, int>? UserDataKept = null,
    int ClosedProposalsEvicted = 0, int TrialJobsRemoved = 0, long SidecarBytesRemoved = 0, long SidecarBytesKept = 0,
    bool SidecarOverBudget = false, int SchemaBackupsRemoved = 0, long SchemaBackupBytesRemoved = 0,
    bool Applied = false, string? PlanId = null, long AssessmentBytesRemoved = 0, IReadOnlyList<SweepGroup>? UserDataGroups = null,
    IReadOnlyList<SweepRetained>? Retained = null, IReadOnlyList<string>? Files = null,
    IReadOnlyList<MissingProject>? MissingProjects = null, int HolderFilesRemoved = 0, long HolderBytesRemoved = 0,
    IReadOnlyList<string>? HolderFilesKeptHostUnknown = null)
{
    /// <summary>The bytes the worker root's runs, sources and Baselines should hold together: 5 GiB.</summary>
    public const long UserDataBudgetBytes = 5L * 1024 * 1024 * 1024;

    /// <summary>Whether the runs, sources and Baselines left by this run still hold more than <see cref="UserDataBudgetBytes"/>; a warning, never a refusal.</summary>
    public bool UserDataOverBudget => UserDataBytesKept > UserDataBudgetBytes;
}

/// <summary>Removes older unreferenced Assessments and reclaims their database pages.</summary>
public static class StorePruneCommand
{
    /// <summary>Plans a prune without writing, or with <c>Apply</c> removes exactly the planned set while no parse is running.</summary>
    public static CommandOutcome<StorePruneResponse> Run(StorePruneRequest request)
    {
        var previous = Forget.Value;
        Forget.Value = request.Selection;
        try { return RunSelected(request); }
        finally { Forget.Value = previous; }
    }

    // A typo in a named path must refuse, not forget nothing quietly.
    internal static string? UnknownForgetPath(StorePruneRequest request, string root)
    {
        var selection = request.Selection;
        if (selection is null || selection.All) return null;
        var known = KnownProjectRegistry.ListExisting(root).Select(project => project.FullFwDataPath).ToArray();
        foreach (var path in selection.Paths)
        {
            var full = MachineScope.FullPath(path);
            var isMissing = known.Any(item => HostPaths.Comparer.Equals(item, full)) &&
                !File.Exists(Path.ChangeExtension(full, ".motif.db")) && !Directory.Exists(Path.GetDirectoryName(full));
            if (!isMissing) return path;
        }
        return null;
    }

    // The selection of missing projects for this call, read where the sweep is built.
    private static readonly AsyncLocal<ForgetMissingSelection?> Forget = new();

    private static CommandOutcome<StorePruneResponse> RunSelected(StorePruneRequest request)
    {
        if (UnknownForgetPath(request, RunnerOptions.ResolveRoot()) is { } unknown)
            return CommandOutcome<StorePruneResponse>.Refused(new Refusal(RefusalCodes.StorePruneForgetUnknown,
                FailureReason.InvalidArgument,
                $"{unknown} is not a Known project whose folder is gone, so --forget-missing has nothing to forget there. Nothing was removed.",
                new Dictionary<string, string> { ["path"] = unknown }));
        if (!request.Apply) return RunPlan(request);
        if (string.IsNullOrWhiteSpace(request.PlanId))
            return CommandOutcome<StorePruneResponse>.Refused(new Refusal(RefusalCodes.StorePrunePlanRequired,
                FailureReason.InvalidArgument,
                "An Apply removes exactly what a Plan named. Run `store prune` without --apply to get a plan id, then repeat with --apply --plan <planId>."));
        return ProjectStoreCommand.Run(request.ProjectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            using var lease = Contention.TryAcquireParseLease(database);
            if (lease is null) return CommandOutcome<StorePruneResponse>.Refused(ProjectParseLease.BusyRefusal());
            try
            {
                new ProjectConfigurationReader().Read(project);
                return RunHeld(database, project, lease, AssessmentRetention.StandaloneRetainedPerKind,
                    compact: true, sweepUserData: true, expectedPlanId: request.PlanId);
            }
            catch (ProjectConfigurationException exception)
            {
                return CommandOutcome<StorePruneResponse>.Refused(new Refusal(
                    "config.invalid", FailureReason.Refused, exception.Message));
            }
        });
    }

    /// <summary>Reports what a prune would remove, reading both stores read-only and changing no store.</summary>
    internal static CommandOutcome<StorePruneResponse> RunPlan(StorePruneRequest request, string? managedRoot = null)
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
                return CommandOutcome<StorePruneResponse>.Refused(NoStore("machine", MotifDataPaths.MachineDatabase(root),
                    exception is FileNotFoundException ? "is missing" : "cannot be read as it is (" + exception.Message + ")"));
            }
            using (machine)
            {
                try
                {
                    new ProjectConfigurationReader().Read(project);
                    return PlanHeld(database, project, machine, root, AssessmentRetention.StandaloneRetainedPerKind);
                }
                catch (ProjectConfigurationException exception)
                {
                    return CommandOutcome<StorePruneResponse>.Refused(new Refusal(
                        "config.invalid", FailureReason.Refused, exception.Message));
                }
            }
        });
    }

    // An Apply reads the machine store the way its Plan did, so both name the same per-user files.
    private static MachineDatabase? OpenMachineForApply(string root, out Refusal? refusal)
    {
        refusal = null;
        try
        {
            return MachineDatabase.OpenExistingReadOnly(root);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException or SqliteException)
        {
            refusal = NoStore("machine", MotifDataPaths.MachineDatabase(root),
                exception is FileNotFoundException ? "is missing" : "cannot be read as it is (" + exception.Message + ")");
            return null;
        }
    }

    private static Refusal NoStore(string which, string storePath, string problem = "does not exist") =>
        new(RefusalCodes.StorePrunePlanNoStore, FailureReason.Refused,
            $"A plan only reads, and the {which} store '{Path.GetFileName(storePath)}' {problem}. " +
            "Run a command that writes to it to create or upgrade the store, then plan again.",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["store"] = which, ["storePath"] = storePath });

    // One read snapshot with the removals hidden behind temp views, so no copy of the store is made.
    private static CommandOutcome<StorePruneResponse> PlanHeld(MotifDatabase database, ProjectLocator project,
        MachineDatabase machine, string root, int keepPerKind)
    {
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var before = new FileInfo(database.FullPath).Length;
        var bytesInUse = AssessmentRetention.BytesInUse(connection, transaction);
        using var plan = new RetentionPlan(connection, transaction);
        var walk = WalkRetention(database, project, connection, transaction, plan, keepPerKind, [],
            fullPass: true, default, line => { }, explain: true);
        if (walk.Refusal is not null) return CommandOutcome<StorePruneResponse>.Refused(walk.Refusal);
        var estimate = plan.EstimateBytes();
        var files = PlanFiles(database, project, connection, transaction, machine, root, walk.RemovedInvocations, default);
        plan.RecordFiles(files.Paths);
        var preview = files.UserData;
        return CommandOutcome<StorePruneResponse>.Success(new StorePruneResponse(walk.Removed, before, before, true,
            BytesInUse: bytesInUse,
            AssessmentsKept: walk.Kept, SourcesRemoved: preview.SourcesRemoved, BaselinesRemoved: preview.BaselinesRemoved,
            UserDataBytesRemoved: preview.BytesRemoved, UserDataBytesKept: preview.BytesKept,
            UserDataKept: preview.Kept, InvocationDirectoriesRemoved: preview.RunsRemoved,
            ClosedProposalsEvicted: walk.Closed.Proposals, TrialJobsRemoved: walk.Closed.Jobs, PlanId: plan.Id,
            AssessmentBytesRemoved: estimate, UserDataGroups: preview.Groups, Retained: preview.Retained, MissingProjects: preview.MissingProjects,
            Files: plan.Files, HolderFilesRemoved: files.HolderFiles.Dead.Count, HolderBytesRemoved: StoreHolder.BytesOf(files.HolderFiles.Dead),
            HolderFilesKeptHostUnknown: files.HolderFiles.KeptHostUnknown));
    }

    private sealed record PlannedFiles(IReadOnlyList<string> Paths, UserDataSweepResult UserData,
        StoreHolder.HolderScan HolderFiles);

    // Read through the plan's views so a Plan and an Apply name the same files.
    private static PlannedFiles PlanFiles(MotifDatabase database, ProjectLocator project, SqliteConnection connection, SqliteTransaction transaction,
        MachineDatabase machine, string root, IReadOnlyList<string> removedInvocations, CancellationToken cancellationToken)
    {
        var paths = new List<string>();
        var holderFiles = StoreHolder.Scan(database.FullPath);
        paths.AddRange(holderFiles.Dead);
        paths.AddRange(ReviewInputArtifacts.Unretained(connection, transaction, database.FullPath));
        paths.AddRange(ClosedProposalEvidence.LegacyDirectories(database.FullPath));
        paths.AddRange(ParseResumeStore.Expired(MotifDataPaths.ParseResume(database.FullPath), DateTime.UtcNow));
        paths.AddRange(JobWordLists.Unretained(connection, transaction, database.FullPath, DateTime.UtcNow));
        paths.AddRange(StoreBackupRetention.SchemaBackupsToRemove(database.FullPath,
            StoreBackups.BackupsRoot(database.FullPath, project), StoreBackups.PreUpgrade, MotifSchema.CurrentSchema));
        try
        {
            var cache = new AssessmentRunStore(new WorkspaceOwnership(root), database.FullPath);
            paths.AddRange(cache.ReclaimCandidates(connection, transaction, removedInvocations, UnreferencedRunAge));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or InvalidOperationException
            or UnauthorizedAccessException) { }
        var userData = UserDataSweep.PreviewAfterRelease(machine, root, database.FullPath, UnreferencedRunAge,
            cancellationToken, new HeldStore(database.FullPath, connection, transaction), Forget.Value);
        paths.AddRange(userData.Paths ?? []);
        return new PlannedFiles(paths, userData, holderFiles);
    }

    private sealed record RetentionWalk(Refusal? Refusal, int Removed, IReadOnlyList<string> RemovedInvocations,
        IReadOnlyDictionary<string, int> Kept, ClosedEvidenceEviction Closed);

    // The reference walk a Plan and an Apply share; it only records into the plan, never deletes.
    private static RetentionWalk WalkRetention(MotifDatabase database, ProjectLocator project, SqliteConnection connection,
        SqliteTransaction transaction, RetentionPlan plan, int keepPerKind,
        IReadOnlyCollection<string>? protectedAssessments, bool fullPass, CancellationToken cancellationToken,
        Action<string> progress, bool explain)
    {
        var current = EvidenceSets.ResolveCurrentIds(database, project, true, connection, transaction);
        if (!current.Succeeded)
            return new RetentionWalk(current.Refusal!, 0, [], new Dictionary<string, int>(), default!);
        var ids = current.Value;
        string[] roots = ids is null ? [] : [ids.RootAssessmentId, .. ids.ReplacementAssessmentIds, .. ids.MeasurementIds.Values];
        roots = [.. roots, .. protectedAssessments ?? []];
        var cache = new AssessmentRetention.RetentionCache(connection, transaction);
        var removed = AssessmentRetention.PlanStandalone(connection, transaction, plan, keepPerKind, roots,
            out var removedInvocations, cancellationToken, progress, cache);
        removed += AssessmentRetention.PlanSupersededTrials(connection, transaction, plan, out var supersededRuns,
            cancellationToken, cache);
        removedInvocations = [.. removedInvocations, .. supersededRuns];
        var closed = ClosedProposalEvidence.PlanEviction(connection, transaction, plan, roots, fullPass, cache);
        removed += closed.Assessments;
        removedInvocations = [.. removedInvocations, .. closed.RemovedInvocations];
        plan.RecordDifferenceDrop(ProposalDifferenceRetention.ClosedWithDetail(connection, transaction));
        var kept = explain ? AssessmentRetention.ExplainKept(connection, transaction, roots, cache) : new Dictionary<string, int>();
        return new RetentionWalk(null, removed, removedInvocations, kept, closed);
    }

    internal sealed record ReleasedRows(Refusal? Refusal, int Removed, IReadOnlyList<string> RemovedInvocations,
        IReadOnlyDictionary<string, int> Kept, ClosedEvidenceEviction Closed,
        IReadOnlyList<string>? SourceCandidates = null, IReadOnlyList<string>? Files = null);

    private sealed record ReleasedFiles(SidecarSweep Sidecars, (IReadOnlyList<string> Removed, long Bytes) Holders, (IReadOnlyList<string> Removed, long Bytes) SchemaBackups,
        (int Pruned, int UnownedCount, long UnownedBytes, bool SizeComplete, string Parent,
            IReadOnlyDictionary<string, int> Kept) Reclaimed, UserDataSweepResult? Swept, bool Stopped);

    // Step 1 of a release: the row removals, in one transaction. Nothing on disk changes until it has committed.
    internal static ReleasedRows ReleaseRows(SqliteConnection connection, MotifDatabase database, ProjectLocator project,
        ProjectParseLease lease, int keepPerKind, IReadOnlyCollection<string>? protectedAssessments,
        bool fullPass, CancellationToken cancellationToken, Action<string> progress, bool collectSources = false,
        string? expectedPlanId = null, MachineDatabase? machine = null, string? root = null, bool explain = true,
        int largeRemovalWords = AssessmentRetention.LargeRemovalWords)
    {
        using var onDisk = AssessmentRetention.TemporaryFilesForRemoval(connection, largeRemovalWords);
        using var transaction = connection.BeginTransaction();
        lease.EnsureHeld(connection);
        using var plan = new RetentionPlan(connection, transaction);
        var walk = WalkRetention(database, project, connection, transaction, plan, keepPerKind,
            protectedAssessments, fullPass, cancellationToken, progress, explain: explain);
        if (walk.Refusal is not null) return new ReleasedRows(walk.Refusal, 0, [], walk.Kept, walk.Closed);
        var sourcesOf = collectSources
            ? SourceDigestsByInvocation(connection, transaction, walk.RemovedInvocations)
            : null;
        if (expectedPlanId is not null)
        {
            plan.RecordFiles(PlanFiles(database, project, connection, transaction, machine!, root!, walk.RemovedInvocations,
                cancellationToken).Paths);
            if (!string.Equals(expectedPlanId, plan.Id, StringComparison.Ordinal))
                return new ReleasedRows(StalePlan(expectedPlanId, plan.Id), 0, [], walk.Kept, walk.Closed);
        }
        var replayed = plan.Replay(lease, cancellationToken, progress);
        transaction.Commit();
        var candidates = sourcesOf is null ? null
            : replayed.RemovedInvocations.SelectMany(name => sourcesOf.GetValueOrDefault(name) ?? []).Distinct(StringComparer.Ordinal).ToArray();
        return new ReleasedRows(null, replayed.Assessments, replayed.RemovedInvocations, walk.Kept, walk.Closed, candidates,
            expectedPlanId is null ? null : plan.Files);
    }

    private static Refusal StalePlan(string expected, string current) =>
        new(RefusalCodes.StorePrunePlanStale, FailureReason.Refused,
            $"The store changed since plan {expected}: it now plans {current}. Nothing was removed. Run `store prune` without --apply to plan again, then apply the new plan id.",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["expectedPlanId"] = expected, ["currentPlanId"] = current });

    // The 64-hex folder digests each removed run's evidence names, read from main before replay deletes them.
    private static Dictionary<string, string[]> SourceDigestsByInvocation(SqliteConnection connection,
        SqliteTransaction transaction, IReadOnlyList<string> removedInvocations)
    {
        var found = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var ids = removedInvocations.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return found;
        const int BatchSize = 500;
        for (var offset = 0; offset < ids.Length; offset += BatchSize)
        {
            var batch = ids.AsSpan(offset, Math.Min(BatchSize, ids.Length - offset));
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            var placeholders = new string[batch.Length];
            for (var index = 0; index < batch.Length; index++)
            {
                var name = "$p" + index;
                placeholders[index] = name;
                command.Parameters.AddWithValue(name, batch[index]);
            }
            command.CommandText = "SELECT InvocationId, EvidenceJson FROM main.AssessmentInvocations " +
                "WHERE InvocationId IN (" + string.Join(",", placeholders) + ");";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var digests = System.Text.RegularExpressions.Regex.Matches(reader.GetString(1), "(?<![0-9a-zA-Z])[0-9a-f]{64}(?![0-9a-zA-Z])")
                    .Select(match => match.Value).Distinct(StringComparer.Ordinal).ToArray();
                if (digests.Length > 0) found[reader.GetString(0)] = digests;
            }
        }
        return found;
    }

    // Step 2: the files the committed rows no longer name. Safe to repeat or skip; a later release redoes it.
    private static ReleasedFiles ReleaseFiles(MotifDatabase database, ProjectLocator project, ProjectParseLease lease,
        string? managedRoot, IReadOnlyList<string> removedInvocations, bool sweepUserData, CancellationToken cancellationToken,
        IReadOnlySet<string>? allowed = null, IReadOnlyCollection<string>? evictedReviewReportIds = null)
    {
        var sidecars = ClosedProposalEvidence.SweepFiles(database, default, allowed, evictedReviewReportIds);
        // Only an Apply of a Plan removes holder files; a release after a saved Apply leaves them to the next prune.
        var holders = allowed is null ? ([], 0L) : StoreHolder.RemoveStale(database.FullPath, allowed);
        var schemaBackups = StoreBackupRetention.RemoveSchemaBackups(database.FullPath,
            StoreBackups.BackupsRoot(database.FullPath, project), StoreBackups.PreUpgrade, MotifSchema.CurrentSchema, allowed);
        // A stopped sweep committed whole removals; the rest wait for the next release, so skip the slow compaction.
        var stopped = cancellationToken.IsCancellationRequested;
        var root = managedRoot ?? RunnerOptions.ResolveRoot();
        var ownership = WorkspaceOwnership.Bootstrap(root);
        var cache = new AssessmentRunStore(ownership, database.FullPath);
        // The held parse lease means no run of this project is unrecorded, so an hour covers clock and publish skew.
        var reclaimed = cache.Reclaim(database, lease, removedInvocations, sweepUserData ? UnreferencedRunAge : null, allowed);
        var swept = sweepUserData && !stopped ? SweepUserData(root, database.FullPath, cancellationToken, allowed) : null;
        return new ReleasedFiles(sidecars, holders, schemaBackups, reclaimed, swept, stopped);
    }

    /// <summary>What <see cref="ReleaseSuperseded"/> removed.</summary>
    internal sealed record SupersededRelease(int Assessments, int Runs, int Sources);

    /// <summary>
    /// Releases what a committed Apply superseded, with the walk <c>store prune</c> makes but no compaction: the row
    /// removals commit first, then the runs, the source entries of those runs, and any aged unreferenced
    /// <c>assessment-sources</c> entries go (reading the machine store read-only without sweeping other families or
    /// forgetting missing projects), followed by a non-blocking WAL checkpoint and incremental vacuum. A crash between
    /// commit and file release leaves unreferenced files only, which the next release or <c>store prune</c> removes.
    /// <paramref name="live"/> names the Assessments the Apply just made current; they and anything a live Trial,
    /// Proposal or Baseline pin references stay.
    /// </summary>
    internal static SupersededRelease ReleaseSuperseded(MotifDatabase database, ProjectLocator project,
        ProjectParseLease lease, IReadOnlyCollection<string> live, string? managedRoot = null,
        CancellationToken cancellationToken = default, Action? afterRowsCommitted = null)
    {
        using var connection = database.OpenConnection();
        var rows = ReleaseRows(connection, database, project, lease, AssessmentRetention.StandaloneRetainedPerKind, live, fullPass: true,
            cancellationToken, line => ProjectDiagnosticLog.AppendLine(project.FullFwDataPath, line), collectSources: true,
            explain: false);
        if (rows.Refusal is not null) throw new InvalidOperationException(rows.Refusal.Message);
        afterRowsCommitted?.Invoke();
        var root = managedRoot ?? RunnerOptions.ResolveRoot();
        var files = ReleaseFiles(database, project, lease, root, rows.RemovedInvocations, sweepUserData: false,
            cancellationToken, evictedReviewReportIds: rows.Closed.EvictedReviewReportIds);
        StoreCompaction.TryCheckpointAndIncrementalVacuum(connection);
        var sources = UserDataSweep.ReleaseSourcesAndAged(root, database.FullPath,
            rows.SourceCandidates ?? [], SupersededTrialRetention.SourceAge, cancellationToken);
        return new SupersededRelease(rows.Removed, files.Reclaimed.Pruned, sources);
    }

    internal static CommandOutcome<StorePruneResponse> RunHeld(MotifDatabase database, ProjectLocator project,
        ProjectParseLease lease, int keepPerKind, string? managedRoot = null,
        CancellationToken cancellationToken = default, Action<string>? progress = null,
        bool compact = false, IReadOnlyCollection<string>? protectedAssessments = null,
        bool sweepUserData = false, string? expectedPlanId = null, Action? afterPlanChecked = null,
        bool releaseSupersededSources = false)
    {
        progress ??= line => ProjectDiagnosticLog.AppendLine(project.FullFwDataPath, line);
        Refusal? noMachine = null;
        using var connection = database.OpenConnection();
        bool beforeCheckpoint;
        long before;
        using (SqliteConnections.TemporaryBusyTimeout(connection, SqliteConnections.NoWaitBusyTimeoutMilliseconds))
        {
            beforeCheckpoint = Checkpoint(connection);
            before = new FileInfo(database.FullPath).Length;
        }
        var planRoot = managedRoot ?? RunnerOptions.ResolveRoot();
        using var planMachine = expectedPlanId is null ? null : OpenMachineForApply(planRoot, out noMachine);
        if (noMachine is not null) return CommandOutcome<StorePruneResponse>.Refused(noMachine);
        var collectSources = releaseSupersededSources && !sweepUserData && expectedPlanId is null;
        var rows = ReleaseRows(connection, database, project, lease, keepPerKind, protectedAssessments,
            fullPass: sweepUserData, cancellationToken, progress, collectSources: collectSources,
            expectedPlanId: expectedPlanId, machine: planMachine, root: planRoot);
        if (rows.Refusal is not null) return CommandOutcome<StorePruneResponse>.Refused(rows.Refusal);
        afterPlanChecked?.Invoke();
        var removed = rows.Removed;
        var kept = rows.Kept;
        var closedEvicted = rows.Closed;
        // An Apply deletes only what its Plan listed, so a file that appeared or aged after the check stays.
        var files = ReleaseFiles(database, project, lease, managedRoot, rows.RemovedInvocations, sweepUserData,
            cancellationToken, rows.Files is null ? null : new HashSet<string>(rows.Files, StringComparer.Ordinal),
            closedEvicted.EvictedReviewReportIds);
        var (sidecars, schemaBackups, reclaimed, swept) = (files.Sidecars, files.SchemaBackups, files.Reclaimed, files.Swept);
        var releasedSources = 0;
        if (collectSources && !files.Stopped)
            releasedSources = UserDataSweep.ReleaseSourcesAndAged(planRoot, database.FullPath,
                rows.SourceCandidates ?? [], SupersededTrialRetention.SourceAge, cancellationToken);
        if (files.Stopped)
            return CommandOutcome<StorePruneResponse>.Success(new StorePruneResponse(removed, before,
                new FileInfo(database.FullPath).Length, false, reclaimed.Pruned, reclaimed.UnownedCount,
                reclaimed.UnownedBytes, reclaimed.SizeComplete, reclaimed.Parent,
                AssessmentsKept: kept, RunDirectoriesKept: reclaimed.Kept, Applied: true, PlanId: expectedPlanId, Files: rows.Files,
                HolderFilesRemoved: files.Holders.Removed.Count, HolderBytesRemoved: files.Holders.Bytes));
        bool first;
        var vacuumed = true;
        bool rewritten;
        bool last;
        using (SqliteConnections.TemporaryBusyTimeout(connection, SqliteConnections.NoWaitBusyTimeoutMilliseconds))
        {
            first = Checkpoint(connection);
            try
            {
                using var vacuum = connection.CreateCommand();
                vacuum.CommandText = "PRAGMA incremental_vacuum;";
                vacuum.ExecuteNonQuery();
            }
            catch (SqliteException exception) when (SqliteConnections.IsBusy(exception))
            {
                vacuumed = false;
            }
            rewritten = compact && vacuumed && StoreCompaction.CompactWhenWorthwhile(connection, database.FullPath);
            last = Checkpoint(connection);
        }
        var after = new FileInfo(database.FullPath).Length;
        var inUse = AssessmentRetention.BytesInUse(connection, null);
        return CommandOutcome<StorePruneResponse>.Success(new StorePruneResponse(removed, before, after,
            beforeCheckpoint && first && last && vacuumed, reclaimed.Pruned, reclaimed.UnownedCount,
            reclaimed.UnownedBytes, reclaimed.SizeComplete, reclaimed.Parent, rewritten,
            inUse, kept, reclaimed.Kept, swept?.SourcesRemoved ?? releasedSources, swept?.BaselinesRemoved ?? 0,
            swept?.BytesRemoved ?? 0, swept?.BytesKept ?? 0, swept?.Kept, closedEvicted.Proposals, closedEvicted.Jobs,
            sidecars.BytesRemoved, sidecars.BytesKept, sidecars.OverBudget, schemaBackups.Removed.Count,
            schemaBackups.Bytes, Applied: true, PlanId: expectedPlanId, Files: rows.Files,
            HolderFilesRemoved: files.Holders.Removed.Count, HolderBytesRemoved: files.Holders.Bytes));
    }

    /// <summary>How old an unreferenced run or source must be before <c>store prune</c> removes it.</summary>
    internal static readonly TimeSpan UnreferencedRunAge = TimeSpan.FromHours(1);

    // Prune holds the lease, so no parse is reading a source while it goes.
    private static UserDataSweepResult SweepUserData(string root, string storePath, CancellationToken cancellationToken,
        IReadOnlySet<string>? allowed) =>
        UserDataSweep.SweepAfterRelease(root, storePath, UnreferencedRunAge, cancellationToken, allowed, Forget.Value);

    private static bool Checkpoint(SqliteConnection connection) => StoreCompaction.TryCheckpoint(connection);
}
