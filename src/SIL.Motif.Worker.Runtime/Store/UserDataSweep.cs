using System.Globalization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Worker.Store;

/// <summary>What one sweep of the per-user data folder removed and what it kept.</summary>
/// <param name="RunsRemoved">Assessment run directories removed.</param>
/// <param name="SourcesRemoved">Retained Assessment source files removed.</param>
/// <param name="BaselinesRemoved">Published Baseline directories removed.</param>
/// <param name="ProjectsForgotten">Known projects whose folder is gone and that were dropped from the machine store.</param>
/// <param name="BytesRemoved">
/// The bytes freed. For what a dead process left in a scratch folder it is an upper bound: a copy that shares its blocks
/// frees less, and a file with another hard link counts as nothing.
/// </param>
/// <param name="BytesKept">The bytes the three families hold afterwards.</param>
/// <param name="UnreadableStores">Live stores whose references could not be read, which blocks the removal of unowned entries.</param>
/// <param name="Failures">Entries that could not be removed, with the reason.</param>
/// <param name="Kept">
/// The entries kept, counted by reason: <c>referenced</c> by a live store; <c>projectFolderMissing</c> while a Known
/// project's folder is missing (an absent drive) within the grace; <c>storeUnreadable</c> while a live store cannot be
/// read; <c>ownerStoreUnreadable</c> for a run whose owner store exists or may exist but cannot be read;
/// <c>markerUnreadable</c>, <c>markerInvalid</c> or <c>markerLink</c> for an owner marker that cannot be read, names no
/// valid path or is a link; <c>recent</c> (younger than the minimum age), <c>inUse</c> while
/// a parse reads the run or the shared sources, or <c>failed</c>.
/// </param>
/// <param name="Groups">Every entry counted by family, whether it went (or would go) or stayed, and reason, with bytes.</param>
/// <param name="Retained">
/// A dry run only: the largest referenced entries with the stores and records that name them, so the pin can be found.
/// </param>
/// <param name="Paths">Every file and folder the sweep removed, or in a dry run would remove, sorted.</param>
/// <param name="MissingProjects">The Known projects whose folder is gone, each with when it was first seen missing and whether this run forgets it.</param>
public sealed record UserDataSweepResult(int RunsRemoved, int SourcesRemoved, int BaselinesRemoved,
    int ProjectsForgotten, long BytesRemoved, long BytesKept, int UnreadableStores, IReadOnlyList<string> Failures,
    IReadOnlyDictionary<string, int>? Kept = null,
    IReadOnlyList<SweepGroup>? Groups = null, IReadOnlyList<SweepRetained>? Retained = null,
    IReadOnlyList<string>? Paths = null, IReadOnlyList<MissingProject>? MissingProjects = null);

/// <summary>A Known project whose folder is gone; it blocks every unowned removal until forgotten or its grace ends.</summary>
/// <param name="Path">The project's <c>.fwdata</c> path.</param>
/// <param name="FirstMissingUtc">When a sweep first saw the folder missing; null when no applied sweep has yet.</param>
/// <param name="Forgotten">Whether this run forgets the project (a Plan says it would).</param>
public sealed record MissingProject(string Path, DateTimeOffset? FirstMissingUtc, bool Forgotten);

/// <summary>Which missing Known projects a run forgets now, without waiting for the grace: all of them, or the named paths.</summary>
/// <param name="All">Forget every missing project.</param>
/// <param name="Paths">Forget only the missing projects at these <c>.fwdata</c> paths.</param>
public sealed record ForgetMissingSelection(bool All, IReadOnlyList<string> Paths)
{
    internal bool Matches(string fullFwDataPath) => All ||
        Paths.Any(path => HostPaths.Comparer.Equals(MachineScope.FullPath(path), fullFwDataPath));
}

/// <summary>The entries of one family that share a disposition (<c>removed</c> or <c>kept</c>) and reason.</summary>
public sealed record SweepGroup(string Family, string Disposition, string Reason, int Count, long Bytes);

/// <summary>A kept entry and the records that name it: up to five as <c>store: kind id</c>, then how many more.</summary>
public sealed record SweepRetained(string Family, string Name, long Bytes, IReadOnlyList<string> RetainedBy, int More);

/// <summary>A store a caller already has open, so the sweep reads its references as that connection sees them.</summary>
public sealed record HeldStore(string Path, SqliteConnection Connection, SqliteTransaction? Transaction);

/// <summary>Tunes <see cref="UserDataSweep"/>; the defaults are what the worker uses.</summary>
public sealed record UserDataSweepOptions
{
    /// <summary>The age below which no entry is removed, because a writer may not have recorded it yet.</summary>
    public TimeSpan MinimumAge { get; init; } = TimeSpan.FromHours(24);

    /// <summary>How long a Known project whose folder is gone stays registered.</summary>
    public TimeSpan ProjectGrace { get; init; } = TimeSpan.FromDays(30);

    /// <summary>The missing projects to forget now; null forgets only those past <see cref="ProjectGrace"/>.</summary>
    public ForgetMissingSelection? ForgetMissing { get; init; }
}

/// <summary>
/// Removes what no live project store references from the per-user data folder: Assessment runs, retained
/// Assessment sources and published Baselines, including those of projects that no longer exist.
/// </summary>
/// <remarks>
/// A store is live when its Known project still has a Motif file next to a FieldWorks project, or when a run
/// directory's owner marker names it and it exists. An entry is referenced when any live store names it, by id,
/// digest or path, in the tables that hold evidence, and a referenced entry is never removed. An unreferenced run
/// goes once it is older than <see cref="UserDataSweepOptions.MinimumAge"/>, as does an unreferenced Baseline or source.
/// Nothing unowned goes unless every Known
/// project is accounted for: its store was read, it has no store in a folder that exists, or its folder has been
/// missing since a marker written by an earlier sweep for the grace. A store that cannot be read, or a project whose
/// folder is missing (an absent drive), keeps every unowned entry. A run whose owner store is proven absent counts as
/// unowned: it goes on the ordinary age rule, its marker with it, and its marker no longer blocks source removal. An
/// unparseable marker, or an owner store that exists but cannot be read, keeps the run.
/// </remarks>
public sealed class UserDataSweep
{
    private static readonly string[] Families =
        [MotifDataPaths.AssessmentRunsFolder, MotifDataPaths.AssessmentSourcesFolder, MotifDataPaths.BaselinesFolder];

    private sealed record ReferenceSource(string Table, string Column, string? FromClause = null, string? WhereClause = null);

    private const string ActiveJobStatusSql = "('queued', 'running', 'waiting-for-baseline', 'waiting-for-project-host')";
    private const string ClosedProposalStatusSql = "('applied', 'rejected', 'withdrawn', 'superseded')";
    private const string OpenProposalPredicateSql = "(DraftName IS NOT NULL OR Status NOT IN " + ClosedProposalStatusSql + ")";

    // Every live column that can name a run, source or Baseline; closed records and terminal jobs do not pin bytes.
    private static readonly ReferenceSource[] ReferenceSources =
    [
        new("Assessments", "InvocationId"),
        new("Assessments", "ScopeJson"),
        new("AssessmentInvocations", "InvocationId"),
        new("AssessmentInvocations", "EvidenceJson"),
        new("RetainedInvocations", "ArtifactInvocationId"),
        new("RetainedInvocations", "BaselineFwDataPath"),
        new("Baselines", "RootDirectory"),
        new("Baselines", "FwDataPath"),
        new("Baselines", "BundleDigest"),
        new("ParsimonyBundles", "BaselineRootDirectory"),
        new("ParsimonyBundles", "EvidenceDirectory"),
        new("ParsimonyBundles", "BaselineDigest"),
        new("ParsimonyBuildClaims", "BaselineRootDirectory"),
        new("JobPayloads", "InputJson", "JobPayloads JOIN Jobs ON Jobs.JobId = JobPayloads.JobId",
            "JobPayloads.InputJson IS NOT NULL AND Jobs.Status IN " + ActiveJobStatusSql),
        new("Jobs", "ResultJson", null, "ResultJson IS NOT NULL AND Status IN " + ActiveJobStatusSql),
        new("Reports", "ReportJson", null,
            "ReportJson IS NOT NULL AND (Kind IS NULL OR Kind != 'parsimony') " +
            "AND (ProposalId IS NULL OR NOT EXISTS (SELECT 1 FROM Proposals p WHERE p.ProposalId = Reports.ProposalId " +
            "AND p.DraftName IS NULL AND p.Status IN " + ClosedProposalStatusSql + "))"),
        new("Reports", "EvidenceJson", null,
            "EvidenceJson IS NOT NULL AND (Kind IS NULL OR Kind != 'parsimony') " +
            "AND (ProposalId IS NULL OR NOT EXISTS (SELECT 1 FROM Proposals p WHERE p.ProposalId = Reports.ProposalId " +
            "AND p.DraftName IS NULL AND p.Status IN " + ClosedProposalStatusSql + "))"),
        new("Proposals", "DraftJson", null, "DraftJson IS NOT NULL AND " + OpenProposalPredicateSql),
        new("Proposals", "AnchorJson", null, "AnchorJson IS NOT NULL AND " + OpenProposalPredicateSql),
        new("ProposalRevisions", "ProposalJson", null,
            "ProposalJson IS NOT NULL AND EXISTS (SELECT 1 FROM Proposals p WHERE p.ProposalId = ProposalRevisions.ProposalId " +
            "AND (p.DraftName IS NOT NULL OR p.Status NOT IN " + ClosedProposalStatusSql + "))"),
    ];

    private readonly string _root;
    private readonly KnownProjectRegistry _projects;
    private readonly TimeProvider _clock;
    private readonly UserDataSweepOptions _options;
    private readonly IReadOnlyCollection<string> _alsoLive;
    private readonly HeldStore? _held;
    private readonly bool _dryRun;
    private readonly IReadOnlySet<string>? _allowed;

    /// <summary>
    /// Creates a sweep of <paramref name="root"/>, the folder that holds the machine store. <paramref name="alsoLive"/>
    /// names stores that count as live even when no Known project lists them, such as the store a prune holds open.
    /// </summary>
    public UserDataSweep(string root, KnownProjectRegistry projects, TimeProvider? clock = null,
        UserDataSweepOptions? options = null, IReadOnlyCollection<string>? alsoLive = null,
        HeldStore? held = null, bool dryRun = false, IReadOnlySet<string>? allowed = null)
    {
        _allowed = allowed;
        _held = held;
        _dryRun = dryRun;
        _alsoLive = alsoLive ?? [];
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = MachineScope.FullPath(root);
        _projects = projects ?? throw new ArgumentNullException(nameof(projects));
        _clock = clock ?? TimeProvider.System;
        _options = options ?? new UserDataSweepOptions();
    }

    /// <summary>
    /// Sweeps right after a release: every unreferenced source, run and Baseline older than
    /// <paramref name="minimumAge"/> goes, counting <paramref name="storePath"/> as live. Cancelling stops the sweep.
    /// </summary>
    public static UserDataSweepResult SweepAfterRelease(string root, string storePath, TimeSpan minimumAge,
        CancellationToken cancellationToken, IReadOnlySet<string>? allowed = null, ForgetMissingSelection? forget = null)
    {
        try
        {
            using var machine = MachineDatabase.Open(root);
            return Release(machine, root, storePath, minimumAge, held: null, dryRun: false, allowed, forget).Sweep(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new UserDataSweepResult(0, 0, 0, 0, 0, 0, 0, ["stopped"]);
        }
    }

    /// <summary>
    /// Runs the walk of <see cref="SweepAfterRelease"/> and reports what would go, writing and deleting nothing.
    /// <paramref name="machine"/> is the machine store opened read-only; <paramref name="held"/> names the project store
    /// the caller reads, a private copy that it may change freely. A run or source a live parse is reading is kept as <c>inUse</c>.
    /// </summary>
    public static UserDataSweepResult PreviewAfterRelease(MachineDatabase machine, string root, string storePath,
        TimeSpan minimumAge, CancellationToken cancellationToken, HeldStore held, ForgetMissingSelection? forget = null)
    {
        try
        {
            return Release(machine, root, storePath, minimumAge, held, dryRun: true, allowed: null, forget).Sweep(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new UserDataSweepResult(0, 0, 0, 0, 0, 0, 0, ["stopped"]);
        }
    }

    private static UserDataSweep Release(MachineDatabase machine, string root, string storePath, TimeSpan minimumAge,
        HeldStore? held, bool dryRun, IReadOnlySet<string>? allowed, ForgetMissingSelection? forget = null) =>
        new(root, new KnownProjectRegistry(machine), options: new UserDataSweepOptions { MinimumAge = minimumAge, ForgetMissing = forget },
            alsoLive: [storePath], held: held, dryRun: dryRun, allowed: allowed);

    /// <summary>
    /// Releases the retained source folders named by <paramref name="sourceDigests"/> (the sha256 of each folder's
    /// content) that no live store names, and touches nothing else. It takes the exclusive source lease without
    /// waiting, so a source a parse still holds is kept; <paramref name="storePath"/> counts as live.
    /// Returns how many folders it removed.
    /// </summary>
    public static int ReleaseSources(string root, string? storePath, IReadOnlyCollection<string> sourceDigests,
        CancellationToken cancellationToken) =>
        ReleaseNamed(root, MotifDataPaths.AssessmentSourcesFolder, storePath, sourceDigests, cancellationToken, out _);

    /// <summary>
    /// Releases the published Baseline folders named by <paramref name="baselineDigests"/> (the sha256 of each bundle)
    /// that no live store names, and touches nothing else. A Baseline a Job, Dry Run, Receipt, Report, Parsimony bundle
    /// or another project still names stays, checked under the exclusive source lease taken without waiting;
    /// <paramref name="deferred"/> is true when that lease or a store was not available, so the caller keeps the work
    /// pending. <paramref name="storePath"/> counts as live. Returns how many folders it removed.
    /// </summary>
    public static int ReleaseBaselines(string root, string? storePath, IReadOnlyCollection<string> baselineDigests,
        CancellationToken cancellationToken, out bool deferred) =>
        ReleaseNamed(root, MotifDataPaths.BaselinesFolder, storePath, baselineDigests, cancellationToken, out deferred);

    /// <summary>
    /// Releases aged unreferenced entries in <c>assessment-sources/</c> (both directories and regular files such as
    /// <c>&lt;sha256&gt;.json</c>) older than <paramref name="minimumAge"/>, reading the machine store read-only
    /// without upgrading it, touching other families, or forgetting missing projects. Returns how many entries went.
    /// </summary>
    internal static int ReleaseAgedSources(string root, string? storePath, TimeSpan minimumAge,
        CancellationToken cancellationToken)
    {
        var fullRoot = MachineScope.FullPath(root);
        var sources = MotifDataPaths.AssessmentSources(fullRoot);
        if (!Directory.Exists(sources)) return 0;
        MachineDatabase machine;
        try { machine = MachineDatabase.OpenExistingReadOnly(root); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException
            or SqliteException)
        {
            return 0;
        }
        using var open = machine;
        var sweep = new UserDataSweep(root, new KnownProjectRegistry(machine),
            alsoLive: storePath is null ? [] : [storePath]);
        var now = sweep._clock.GetUtcNow().UtcDateTime;
        var touchFailed = new HashSet<string>(
            Host.Assess.AssessmentSourceFolders.TakeTouchFailures().Select(path => MachineScope.FullPath(path)), PathComparer);
        var candidates = new List<string>();
        foreach (var path in Directory.EnumerateFileSystemEntries(sources))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsSidecar(path) || IsTransient(path) || TryCheckReparsePoint(path)) continue;
            if (touchFailed.Contains(MachineScope.FullPath(path))) continue;
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                var lastWrite = (attributes & FileAttributes.Directory) != 0
                    ? DirectoryNewestWriteTimeUtc(path)
                    : File.GetLastWriteTimeUtc(path);
                if (lastWrite > now) lastWrite = now;
                if (now - lastWrite >= minimumAge) candidates.Add(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return candidates.Count == 0 ? 0
            : sweep.ReleaseCandidates(MotifDataPaths.AssessmentSourcesFolder, candidates, cancellationToken, out _);
    }

    /// <summary>
    /// Releases both the named retained source digests and any aged unreferenced entries in
    /// <c>assessment-sources/</c> in a single machine-wide token accounting pass. Named digests are
    /// not filtered by <c>minimumAge</c> or touch failures; aged entries follow the same rules as
    /// <see cref="ReleaseAgedSources"/>.
    /// </summary>
    internal static int ReleaseSourcesAndAged(string root, string? storePath,
        IReadOnlyCollection<string> sourceDigests, TimeSpan minimumAge, CancellationToken cancellationToken)
    {
        var fullRoot = MachineScope.FullPath(root);
        var sources = MotifDataPaths.AssessmentSources(fullRoot);
        if (!Directory.Exists(sources)) return 0;
        var hex = NormalizeHexDigests(sourceDigests);
        MachineDatabase machine;
        try { machine = MachineDatabase.OpenExistingReadOnly(root); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException
            or SqliteException)
        {
            return 0;
        }
        using var open = machine;
        var sweep = new UserDataSweep(root, new KnownProjectRegistry(machine),
            alsoLive: storePath is null ? [] : [storePath]);
        var now = sweep._clock.GetUtcNow().UtcDateTime;
        var touchFailed = new HashSet<string>(
            Host.Assess.AssessmentSourceFolders.TakeTouchFailures().Select(path => MachineScope.FullPath(path)), PathComparer);
        var candidates = new List<string>();
        foreach (var path in Directory.EnumerateFileSystemEntries(sources))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsSidecar(path) || IsTransient(path) || TryCheckReparsePoint(path)) continue;
            if (hex.Contains(EntryKey(path)))
            {
                candidates.Add(path);
                continue;
            }
            if (touchFailed.Contains(MachineScope.FullPath(path))) continue;
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                var lastWrite = (attributes & FileAttributes.Directory) != 0
                    ? DirectoryNewestWriteTimeUtc(path)
                    : File.GetLastWriteTimeUtc(path);
                if (lastWrite > now) lastWrite = now;
                if (now - lastWrite >= minimumAge) candidates.Add(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return candidates.Count == 0 ? 0
            : sweep.ReleaseCandidates(MotifDataPaths.AssessmentSourcesFolder, candidates, cancellationToken, out _);
    }

    private static HashSet<string> NormalizeHexDigests(IReadOnlyCollection<string> digests) =>
        digests.Select(digest => digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest["sha256:".Length..] : digest)
            .Where(value => value.Length == 64 && value.All(char.IsAsciiHexDigit))
            .ToHashSet(StringComparer.Ordinal);

    private static int ReleaseNamed(string root, string family, string? storePath, IReadOnlyCollection<string> digests,
        CancellationToken cancellationToken, out bool deferred)
    {
        deferred = false;
        var hex = NormalizeHexDigests(digests);
        if (hex.Count == 0) return 0;
        var parent = Path.Combine(MachineScope.FullPath(root), family);
        if (!Directory.Exists(parent)) return 0;
        var present = Directory.EnumerateFileSystemEntries(parent)
            .Where(path => !IsSidecar(path) && !IsTransient(path) && !TryCheckReparsePoint(path) && hex.Contains(EntryKey(path)))
            .ToArray();
        if (present.Length == 0) return 0;
        // A cleanup path never creates or upgrades the machine store: with none, the next runner start sweeps instead.
        MachineDatabase machine;
        try { machine = MachineDatabase.OpenExistingReadOnly(root); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException
            or SqliteException)
        {
            // A missing, older-schema or unreadable store is left alone by this cleanup.
            return 0;
        }
        using var open = machine;
        return new UserDataSweep(root, new KnownProjectRegistry(machine), alsoLive: storePath is null ? [] : [storePath])
            .ReleaseCandidates(family, present, cancellationToken, out deferred);
    }

    private int ReleaseCandidates(string family, IReadOnlyList<string> entries, CancellationToken cancellationToken, out bool deferred)
    {
        deferred = false;
        // One lock guards every family: a reader publishes sources from a Baseline while it holds the shared lease.
        var sources = MotifDataPaths.AssessmentSources(_root);
        Directory.CreateDirectory(sources);
        using var lease = AssessmentRunLock.CreateSharedSourceLock(sources, exclusive: true);
        if (!lease.TryAcquire())
        {
            deferred = true;
            return 0;
        }
        var candidateKeys = entries.Select(EntryKey).ToHashSet(StringComparer.Ordinal);
        var accounting = ReadTokenAccounting([], missingProjectStores: null, candidateKeys);
        var removed = 0;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = EntryKey(entry);
            if (accounting.Tokens.Contains(key)) continue;
            if (!TryReadEntryOwners(family, key, runPath: null, out var owners, out var markerFailure) ||
                OwnerBlockReason(owners, markerFailure, accounting) is not null)
            {
                deferred = true;
                continue;
            }
            try
            {
                // Before the folder: a file that will not go then keeps its entry, and a later sweep tries both again.
                if (family == MotifDataPaths.BaselinesFolder)
                    foreach (var file in GuideReads(entry)) Delete(file);
                Delete(entry);
                EntryOwners.Remove(_root, family, key);
                removed++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { deferred = true; }
        }
        return removed;
    }

    /// <summary>What <see cref="SweepOrphans"/> removed.</summary>
    /// <param name="Trash">Folders renamed for deletion that a crash left behind.</param>
    /// <param name="Staging">Half-published source folders (<c>.tmp-*</c>).</param>
    /// <param name="Sources">Retained source folders no live store names and no parse holds.</param>
    /// <param name="Runs">Run folders no live store names, older than <see cref="OrphanRunAge"/> and not held.</param>
    /// <param name="Failures">Entries that could not be removed, with the reason.</param>
    public sealed record OrphanSweepResult(int Trash, int Staging, int Sources, int Runs, IReadOnlyList<string> Failures);

    /// <summary>
    /// A run folder is a crash orphan only after this long, because its parse lock is released a moment before its
    /// Assessment is recorded.
    /// </summary>
    public static readonly TimeSpan OrphanRunAge = TimeSpan.FromHours(1);

    /// <summary>
    /// Removes what a crashed Assess or Trial left behind: trash and staging folders, retained
    /// sources no live store names, and old unreferenced runs. It skips anything a live
    /// process holds by the existing locks, and keeps entries owned by an unreadable or missing store. Baselines and
    /// live state are never touched.
    /// </summary>
    public OrphanSweepResult SweepOrphans(CancellationToken cancellationToken = default)
    {
        var failures = new List<string>();
        var trash = 0;
        var staging = 0;
        var sourcesRemoved = 0;
        var runsRemoved = 0;
        var now = _clock.GetUtcNow().UtcDateTime;
        foreach (var family in Families)
        {
            var directory = Path.Combine(_root, family);
            if (!Directory.Exists(directory)) continue;
            foreach (var path in Directory.EnumerateFileSystemEntries(directory).Where(path =>
                         Path.GetFileName(path).Contains(".trash-", StringComparison.Ordinal)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryRemove(path)) trash++;
            }
        }
        var sources = MotifDataPaths.AssessmentSources(_root);
        if (!Directory.Exists(sources) && !Directory.Exists(MotifDataPaths.AssessmentRuns(_root)))
            return new OrphanSweepResult(trash, 0, 0, 0, failures);
        Directory.CreateDirectory(sources);
        using var lease = AssessmentRunLock.CreateSharedSourceLock(sources, exclusive: true);
        // A parse that holds the shared lease may be publishing or reading, so nothing under it is touched.
        if (!lease.TryAcquire()) return new OrphanSweepResult(trash, 0, 0, 0, failures);
        var candidatePaths = new List<(string Path, string Key, bool IsSource)>();
        var candidateKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFileSystemEntries(sources))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (IsSidecar(path)) continue;
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(path + ": " + exception.Message);
                continue;
            }
            if (name.Contains(".trash-", StringComparison.Ordinal)) continue;
            if (IsStagingName(name))
            {
                if (TryRemove(path)) staging++;
                continue;
            }
            var key = EntryKey(path);
            candidateKeys.Add(key);
            candidatePaths.Add((path, key, IsSource: true));
        }
        var runs = MotifDataPaths.AssessmentRuns(_root);
        if (Directory.Exists(runs))
        {
            foreach (var path in Directory.EnumerateDirectories(runs))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                if (name.Contains(".trash-", StringComparison.Ordinal)) continue;
                candidateKeys.Add(name);
                candidatePaths.Add((path, name, IsSource: false));
            }
        }
        var accounting = ReadTokenAccounting([], missingProjectStores: null, candidateKeys);
        foreach (var (path, key, isSource) in candidatePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (isSource)
            {
                if (accounting.Tokens.Contains(key)) continue;
                if (!TryReadEntryOwners(MotifDataPaths.AssessmentSourcesFolder, key, runPath: null, out var owners, out var markerFailure) ||
                    OwnerBlockReason(owners, markerFailure, accounting) is not null)
                    continue;
                if (TryRemove(path))
                {
                    try { EntryOwners.Remove(_root, MotifDataPaths.AssessmentSourcesFolder, key); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        failures.Add(path + ": " + exception.Message);
                    }
                    sourcesRemoved++;
                }
            }
            else
            {
                if (accounting.Tokens.Contains(key)) continue;
                if (!File.Exists(path + ".owner") || now - Directory.GetLastWriteTimeUtc(path) < OrphanRunAge) continue;
                if (!TryReadEntryOwners(MotifDataPaths.AssessmentRunsFolder, key, path, out var owners, out var markerFailure) ||
                    OwnerBlockReason(owners, markerFailure, accounting) is not null)
                    continue;
                using var runLease = AssessmentRunLock.Create(path);
                if (!runLease.TryAcquire()) continue;
                if (!TryRemove(path)) continue;
                foreach (var sidecar in new[] { path + ".owner", path + ".prune" })
                    try { File.Delete(sidecar); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        failures.Add(sidecar + ": " + exception.Message);
                    }
                runsRemoved++;
            }
        }
        if (Directory.Exists(runs))
        {
            // A marker whose run folder never appeared or is already gone, left by a crash.
            foreach (var sidecar in Directory.EnumerateFiles(runs).Where(IsSidecar))
            {
                var run = sidecar[..sidecar.LastIndexOf('.')];
                if (Directory.Exists(run) || now - File.GetLastWriteTimeUtc(sidecar) < OrphanRunAge) continue;
                // An Assess waiting for admission holds the run lock and has no folder yet.
                using var markerLease = AssessmentRunLock.Create(run);
                if (!markerLease.TryAcquire() || Directory.Exists(run)) continue;
                try { File.Delete(sidecar); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    failures.Add(sidecar + ": " + exception.Message);
                }
            }
        }
        return new OrphanSweepResult(trash, staging, sourcesRemoved, runsRemoved, failures);

        bool TryRemove(string path)
        {
            try
            {
                Delete(path);
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(path + ": " + exception.Message);
                return false;
            }
        }
    }

    // An assess of a Trial's copy stages its link beside that job's folder.
    private static string[] TrialLinkStagingRoots() => Directory.Exists(MotifDataPaths.TrialScratchRoot)
        ? Directory.GetDirectories(MotifDataPaths.TrialScratchRoot, "*" + BaselineScratchFactory.StagingSuffix)
        : [];

    /// <summary>Runs one sweep, checking <paramref name="cancellationToken"/> between entries.</summary>
    public UserDataSweepResult Sweep(CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var failures = new List<string>();
        var paths = new List<string>();
        foreach (var workspace in Directory.EnumerateDirectories(_root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(Path.Combine(workspace, "artifacts", "effects"))) continue;
            try
            {
                var cleaner = new WorkspaceCleaner(new WorkspaceOwnership(_root));
                var result = cleaner.CleanupEffects(Path.GetFileName(workspace), new DateTimeOffset(now, TimeSpan.Zero), _dryRun, _allowed);
                paths.AddRange(result.DeletedPaths);
                failures.AddRange(result.Failures.Select(failure => failure.Path + ": " + failure.Message));
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
            {
                failures.Add(workspace + ": " + exception.Message);
            }
        }
        var leftovers = ScratchCopies.SweepLeftovers(_root, _projects.List().Select(project => project.FullFwDataPath),
            [BaselineScratchFactory.StagingRootFor(MotifDataPaths.Baselines(_root)),
                Baselines.BaselineCapturePublisher.StagingRootIn(MotifDataPaths.Baselines(_root)),
                BaselineScratchFactory.StagingRootFor(MotifDataPaths.AssessmentSources(_root)),
                .. TrialLinkStagingRoots(),
                .. RamScratch.Root is { } memory ? [memory] : Array.Empty<string>()],
            now, _dryRun, _allowed);
        paths.AddRange(leftovers.Paths);
        var liveStores = new Dictionary<string, bool>(PathComparer);
        var forgotten = 0;
        var missingProjects = 0;
        var missingProjectStores = new HashSet<string>(PathComparer);
        var missing = new List<MissingProject>();
        foreach (var project in _projects.List())
        {
            var store = Path.ChangeExtension(project.FullFwDataPath, ".motif.db");
            var marker = MissingMarker(project.WorkspaceKey);
            if (File.Exists(store) || Directory.Exists(Path.GetDirectoryName(project.FullFwDataPath)))
            {
                if (!_dryRun && File.Exists(marker)) File.Delete(marker);
                if (File.Exists(store) || MotifDatabase.StoppedPartway(store))
                    liveStores[MachineScope.FullPath(store)] = false;
                continue;
            }
            // The grace runs from the first sweep that saw the folder missing, not from the project's last use.
            if (!File.Exists(marker) && !_dryRun)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
                File.WriteAllText(marker, project.FullFwDataPath);
                File.SetLastWriteTimeUtc(marker, now);
            }
            var forgetNow = _options.ForgetMissing?.Matches(project.FullFwDataPath) == true;
            var pastGrace = File.Exists(marker) && now - File.GetLastWriteTimeUtc(marker) >= _options.ProjectGrace;
            missing.Add(new MissingProject(project.FullFwDataPath,
                File.Exists(marker) ? new DateTimeOffset(File.GetLastWriteTimeUtc(marker), TimeSpan.Zero) : null, forgetNow || pastGrace));
            if (pastGrace || forgetNow)
            {
                if (_allowed is not null && !_allowed.Contains("known-project:" + project.WorkspaceKey)) continue;
                if (!_dryRun)
                {
                    _projects.Forget(project.WorkspaceKey);
                    File.Delete(marker);
                }
                paths.Add("known-project:" + project.WorkspaceKey);
                forgotten++;
            }
            else
            {
                missingProjects++;
                missingProjectStores.Add(MachineScope.FullPath(store));
            }
        }

        // A source whose use could not be recorded may be in use, so it counts as used just now for this sweep.
        var touchFailed = new HashSet<string>(
            Host.Assess.AssessmentSourceFolders.TakeTouchFailures().Select(path => MachineScope.FullPath(path)), PathComparer);
        var entries = new List<Entry>();
        foreach (var family in Families)
        {
            var directory = Path.Combine(_root, family);
            if (!Directory.Exists(directory)) continue;
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsSidecar(path) || IsTransient(path)) continue;
                try
                {
                    var described = Describe(family, path, now);
                    entries.Add(touchFailed.Contains(MachineScope.FullPath(path)) ? described with { LastWriteUtc = now } : described);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    failures.Add(path + ": " + exception.Message);
                }
            }
        }

        foreach (var entry in entries)
            foreach (var owner in entry.OwnerStores)
                if (TryFullPath(owner, out var ownerPath) && File.Exists(ownerPath))
                    liveStores.TryAdd(ownerPath, false);
        foreach (var store in _alsoLive)
            if (TryFullPath(store, out var full) && File.Exists(full)) liveStores.TryAdd(full, false);
        var candidateKeys = entries.Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        var readableStores = new HashSet<string>(PathComparer);
        var unreadableStoreSet = new HashSet<string>(PathComparer);
        var unreadableStores = 0;
        foreach (var store in liveStores.Keys.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadStore(store, candidateKeys, (_, _, key) => tokens.Add(key)))
            {
                readableStores.Add(store);
                continue;
            }
            liveStores[store] = true;
            unreadableStoreSet.Add(store);
            unreadableStores++;
        }
        var unreadable = missingProjects + unreadableStores;
        var initialAccounting = new TokenAccounting(tokens, readableStores, unreadableStoreSet, missingProjectStores);

        var removable = new List<Entry>();
        var keptBy = new Dictionary<Entry, string>();
        foreach (var entry in entries)
        {
            if (tokens.Contains(entry.Key)) { keptBy[entry] = "referenced"; continue; }
            if (OwnerBlockReason(entry.OwnerStores, entry.MarkerFailure, initialAccounting) is { } reason)
            {
                keptBy[entry] = reason;
                continue;
            }
            keptBy[entry] = "recent";
            removable.Add(entry);
        }

        var removedBytes = leftovers.Bytes;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var remaining = entries.Sum(entry => entry.Bytes);
        var ordered = removable.OrderBy(entry => entry.LastWriteUtc).ToList();
        var removedSet = new HashSet<Entry>();
        var removedBy = new Dictionary<Entry, string>();
        // One exclusive source lease covers every source removal, so the stores are reread once, not per source.
        WorkerMutexOwner? sourceLease = null;
        string? sourceRefusal = null;
        TokenAccounting? sourceAccounting = null;
        try
        {
            foreach (var entry in ordered.Where(entry => now - entry.LastWriteUtc >= _options.MinimumAge))
                Remove(entry, "unreferenced");
        }
        finally
        {
            sourceLease?.Dispose();
        }

        var kept = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in entries.Where(entry => !removedSet.Contains(entry)))
        {
            var reason = KeptReason(entry);
            kept[reason] = kept.GetValueOrDefault(reason) + 1;
        }
        var groups = entries
            .Select(entry => removedSet.Contains(entry)
                ? (entry.Family, Disposition: "removed", Reason: removedBy[entry], entry.Bytes)
                : (entry.Family, Disposition: "kept", Reason: KeptReason(entry), entry.Bytes))
            .GroupBy(item => (item.Family, item.Disposition, item.Reason))
            .OrderBy(group => group.Key.Family, StringComparer.Ordinal).ThenBy(group => group.Key.Disposition, StringComparer.Ordinal)
            .ThenBy(group => group.Key.Reason, StringComparer.Ordinal)
            .Select(group => new SweepGroup(group.Key.Family, group.Key.Disposition, group.Key.Reason, group.Count(),
                group.Sum(item => item.Bytes)))
            .ToList();
        var retained = _dryRun
            ? FindRetainers(entries.Where(entry => !removedSet.Contains(entry) && keptBy[entry] == "referenced"),
                liveStores.Where(store => !store.Value).Select(store => store.Key).ToList())
            : null;
        return new UserDataSweepResult(counts.GetValueOrDefault(MotifDataPaths.AssessmentRunsFolder),
            counts.GetValueOrDefault(MotifDataPaths.AssessmentSourcesFolder),
            counts.GetValueOrDefault(MotifDataPaths.BaselinesFolder), forgotten,
            removedBytes, remaining, unreadable, failures, kept, groups, retained, [.. paths.Order(StringComparer.Ordinal)],
            missing);

        string KeptReason(Entry entry) => keptBy[entry];

        void Remove(Entry entry, string reason)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var runLease = entry.Family == MotifDataPaths.AssessmentRunsFolder ? AssessmentRunLock.Create(entry.Path) : null;
                if (runLease is not null && !runLease.TryAcquire())
                {
                    keptBy[entry] = "inUse";
                    return;
                }
                if (entry.Family is MotifDataPaths.AssessmentSourcesFolder or MotifDataPaths.BaselinesFolder)
                {
                    if (sourceAccounting is null && sourceRefusal is null) RecheckSources();
                    if (sourceAccounting is null)
                    {
                        keptBy[entry] = sourceRefusal!;
                        return;
                    }
                    if (sourceAccounting.Tokens.Contains(entry.Key))
                    {
                        keptBy[entry] = "referenced";
                        return;
                    }
                    if (OwnerBlockReason(entry.OwnerStores, entry.MarkerFailure, sourceAccounting) is { } ownerBlock)
                    {
                        keptBy[entry] = ownerBlock;
                        return;
                    }
                }
                var sidecars = new List<string>();
                if (entry.Family == MotifDataPaths.AssessmentRunsFolder)
                {
                    sidecars.Add(entry.Path + ".owner");
                    sidecars.Add(entry.Path + ".prune");
                }
                var guideReads = entry.Family == MotifDataPaths.BaselinesFolder ? GuideReads(entry.Path) : [];
                sidecars.AddRange(guideReads);
                var ownerMarker = EntryOwners.MarkerPathIfPresent(_root, entry.Family, entry.Key);
                if (_allowed is not null && !_allowed.Contains(entry.Path))
                {
                    keptBy[entry] = "unplanned";
                    return;
                }
                if (!_dryRun)
                {
                    foreach (var file in guideReads)
                        if (_allowed is null || _allowed.Contains(file)) File.Delete(file);
                    Delete(entry.Path);
                    foreach (var sidecar in sidecars)
                        if (File.Exists(sidecar) && (_allowed is null || _allowed.Contains(sidecar))) File.Delete(sidecar);
                    EntryOwners.Remove(_root, entry.Family, entry.Key, _allowed);
                }
                removedBy[entry] = reason;
                paths.Add(entry.Path);
                if (_dryRun)
                {
                    foreach (var sidecar in sidecars)
                        if (File.Exists(sidecar)) paths.Add(sidecar);
                    if (ownerMarker is not null) paths.Add(ownerMarker);
                }
                removedBytes += entry.Bytes;
                remaining -= entry.Bytes;
                counts[entry.Family] = counts.GetValueOrDefault(entry.Family) + 1;
                removedSet.Add(entry);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                keptBy[entry] = "failed";
                failures.Add(entry.Path + ": " + exception.Message);
            }
        }

        // Rereads every store under the exclusive lease, so no parse names a source between check and removal.
        void RecheckSources()
        {
            sourceLease?.Dispose();
            sourceLease = null;
            // One lock guards every family, so a Baseline goes under the same lease as a source.
            sourceLease = AssessmentRunLock.CreateSharedSourceLock(MotifDataPaths.AssessmentSources(_root), exclusive: true);
            if (!sourceLease.TryAcquire())
            {
                sourceRefusal = "inUse";
                return;
            }
            // A dry run only probes the lease, so it does not keep a starting parse waiting while it reads the stores.
            if (_dryRun)
            {
                sourceLease.Dispose();
                sourceLease = null;
            }
            sourceAccounting = ReadTokenAccounting(liveStores.Keys, missingProjectStores, candidateKeys);
            sourceRefusal = null;
        }
    }

    // Matching candidate keys across readable live stores, plus unreadable or missing-folder stores.
    private TokenAccounting ReadTokenAccounting(IEnumerable<string> knownStores, HashSet<string>? missingProjectStores,
        HashSet<string> candidateKeys)
    {
        var currentTokens = new HashSet<string>(StringComparer.Ordinal);
        var currentStores = new HashSet<string>(knownStores, PathComparer);
        var unreadable = new HashSet<string>(PathComparer);
        var missing = missingProjectStores is not null
            ? new HashSet<string>(missingProjectStores, PathComparer)
            : new HashSet<string>(PathComparer);
        foreach (var project in _projects.List())
        {
            var store = MachineScope.FullPath(Path.ChangeExtension(project.FullFwDataPath, ".motif.db"));
            if (File.Exists(store) || MotifDatabase.StoppedPartway(store)) currentStores.Add(store);
            else if (missingProjectStores is null && !Directory.Exists(Path.GetDirectoryName(project.FullFwDataPath)))
                missing.Add(store);
        }
        foreach (var store in _alsoLive)
            if (TryFullPath(store, out var full) && File.Exists(full)) currentStores.Add(full);
        var runRoot = MotifDataPaths.AssessmentRuns(_root);
        if (Directory.Exists(runRoot))
        {
            foreach (var owner in Directory.EnumerateFiles(runRoot, "*.owner"))
            {
                try
                {
                    if ((File.GetAttributes(owner) & FileAttributes.ReparsePoint) != 0) continue;
                    var store = File.ReadAllText(owner).Trim();
                    if (TryFullPath(store, out var fullStore) && Probe(fullStore) == Presence.Present)
                        currentStores.Add(fullStore);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
        }
        foreach (var family in new[] { MotifDataPaths.BaselinesFolder, MotifDataPaths.AssessmentSourcesFolder })
        {
            var ownerDirectory = Path.Combine(MotifDataPaths.EntryOwners(_root), family);
            if (!Directory.Exists(ownerDirectory)) continue;
            try
            {
                if ((File.GetAttributes(MotifDataPaths.EntryOwners(_root)) & FileAttributes.ReparsePoint) != 0 ||
                    (File.GetAttributes(ownerDirectory) & FileAttributes.ReparsePoint) != 0) continue;
                var markers = new HashSet<string>(PathComparer);
                foreach (var file in Directory.EnumerateFiles(ownerDirectory))
                {
                    if (EntryOwners.TryResolveMarkerPath(file, out var marker))
                        markers.Add(marker);
                }
                foreach (var marker in markers)
                {
                    try
                    {
                        foreach (var store in EntryOwners.ReadOwnersLocked(marker))
                        {
                            if (TryFullPath(store, out var fullStore) && Probe(fullStore) == Presence.Present)
                                currentStores.Add(fullStore);
                        }
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        var readable = new HashSet<string>(PathComparer);
        foreach (var store in currentStores)
        {
            if (ReadStore(store, candidateKeys, (_, _, key) => currentTokens.Add(key))) readable.Add(store);
            else unreadable.Add(store);
        }
        return new TokenAccounting(currentTokens, readable, unreadable, missing);
    }

    private static string? OwnerBlockReason(IReadOnlyList<string> owners, string? markerFailure, TokenAccounting accounting)
    {
        if (markerFailure is not null) return markerFailure;
        foreach (var owner in owners)
        {
            if (!TryFullPath(owner, out var ownerPath)) return "markerInvalid";
            // A stopped upgrade or restore has no store to read, and what it names is still wanted.
            if (MotifDatabase.StoppedPartway(ownerPath)) return "ownerStoreUnreadable";
            if (accounting.MissingProjectStores.Contains(ownerPath)) return "projectFolderMissing";
            if (accounting.UnreadableStores.Contains(ownerPath)) return "ownerStoreUnreadable";
            if (!accounting.ReadableStores.Contains(ownerPath) && Probe(ownerPath) != Presence.Absent)
                return "ownerStoreUnreadable";
        }
        return null;
    }

    private static string EntryKey(string path)
    {
        var name = Path.GetFileName(path);
        return Directory.Exists(path) ? name : name.Split('.')[0];
    }

    private static DateTime DirectoryNewestWriteTimeUtc(string directory)
    {
        var newest = Directory.GetLastWriteTimeUtc(directory);
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories))
            if (file.LastWriteTimeUtc > newest) newest = file.LastWriteTimeUtc;
        return newest;
    }

    private string MissingMarker(string workspaceKey) => Path.Combine(MotifDataPaths.MissingProjects(_root),
        string.Concat(workspaceKey.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_')));

    private static bool TryFullPath(string path, out string full)
    {
        try
        {
            full = MachineScope.FullPath(path);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            full = path;
            return false;
        }
    }

    private enum Presence { Present, Absent, Unknown }

    // Absent only when the file system says the path does not exist; any other failure leaves it unknown.
    private static Presence Probe(string path)
    {
        try
        {
            File.GetAttributes(path);
            return Presence.Present;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return Presence.Absent;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return Presence.Unknown;
        }
    }

    // A staging entry or an entry renamed for deletion: never a live entry.
    private static bool IsStagingName(string name) =>
        name.StartsWith(".tmp-", StringComparison.Ordinal) || name.Contains(".tmp-", StringComparison.Ordinal);

    private static bool IsTransient(string path)
    {
        var name = Path.GetFileName(path);
        return IsStagingName(name) || name.Contains(".trash-", StringComparison.Ordinal);
    }

    private static bool IsSidecar(string path) => path.EndsWith(".owner", StringComparison.Ordinal) ||
        path.EndsWith(".prune", StringComparison.Ordinal) || path.EndsWith(MotifDataPaths.GuideReadSuffix, StringComparison.Ordinal);

    // The files the Guide reads keep beside a Baseline folder go with it.
    private static string[] GuideReads(string baseline) => Directory.GetFiles(Path.GetDirectoryName(baseline)!, Path.GetFileName(baseline) + ".*")
        .Where(file => file.EndsWith(MotifDataPaths.GuideReadSuffix, StringComparison.Ordinal)).ToArray();

    private Entry Describe(string family, string path, DateTime now)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("A link is never followed.");
        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        var name = Path.GetFileName(path);
        var key = isDirectory ? name : name.Split('.')[0];
        long bytes = 0;
        var newest = isDirectory ? Directory.GetLastWriteTimeUtc(path) : File.GetLastWriteTimeUtc(path);
        if (isDirectory)
        {
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                bytes += file.Length;
                if (file.LastWriteTimeUtc > newest) newest = file.LastWriteTimeUtc;
            }
        }
        else bytes = new FileInfo(path).Length;
        TryReadEntryOwners(family, key, family == MotifDataPaths.AssessmentRunsFolder ? path : null,
            out var owners, out var markerFailure);
        if (newest > now) newest = now;
        return new Entry(family, path, key, bytes, newest, owners, markerFailure);
    }

    private bool TryReadEntryOwners(string family, string key, string? runPath,
        out IReadOnlyList<string> owners, out string? markerFailure)
    {
        var list = new List<string>();
        owners = list;
        markerFailure = null;
        if (runPath is not null)
        {
            var marker = runPath + ".owner";
            if (File.Exists(marker) || (TryCheckReparsePoint(marker)))
            {
                try
                {
                    if ((File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0)
                    {
                        markerFailure = "markerLink";
                        return false;
                    }
                    var owner = File.ReadAllText(marker).Trim();
                    if (owner.Length > 0) list.Add(owner);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    markerFailure = "markerUnreadable";
                    return false;
                }
            }
        }
        if (!EntryOwners.TryReadOwners(_root, family, key, out var entryOwners, out markerFailure))
            return false;
        foreach (var owner in entryOwners)
            if (!list.Contains(owner, PathComparer)) list.Add(owner);
        return true;
    }

    private static bool TryCheckReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    // Rename to a trash name, then delete: a crash leaves trash, never a half-deleted live folder.
    private static void Delete(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("A link is refused.");
        if ((attributes & FileAttributes.Directory) == 0)
        {
            File.Delete(path);
            return;
        }
        var trash = path + ".trash-" + Guid.NewGuid().ToString("N");
        Directory.Move(path, trash);
        DeleteTree(trash);
    }

    // Bottom-up delete that stops at the first link.
    private static void DeleteTree(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("A link inside the entry is refused.");
        if ((attributes & FileAttributes.Directory) == 0)
        {
            File.Delete(path);
            return;
        }
        foreach (var child in Directory.EnumerateFileSystemEntries(path))
            DeleteTree(child);
        Directory.Delete(path);
    }

    // The kind and id column of each reference table, for naming what retains an entry.
    private static readonly Dictionary<string, (string Kind, string IdColumn)> RetainerKinds = new(StringComparer.Ordinal)
    {
        ["Assessments"] = ("Assessment", "AssessmentId"), ["AssessmentInvocations"] = ("Assessment run", "InvocationId"),
        ["RetainedInvocations"] = ("Retained run", "InvocationId"), ["Baselines"] = ("Baseline", "ProjectKey"),
        ["ParsimonyBundles"] = ("Baseline bundle", "BundleId"), ["ParsimonyBuildClaims"] = ("Baseline build", "BundleId"),
        ["JobPayloads"] = ("Trial job", "JobId"), ["Jobs"] = ("Trial job", "JobId"), ["Reports"] = ("ReviewReport", "ReportId"),
        ["Proposals"] = ("Proposal", "ProposalId"), ["ProposalRevisions"] = ("Proposal", "ProposalId"),
    };

    private const int RetainedEntriesReported = 10;
    private const int RetainersPerEntry = 5;

    // The largest referenced entries, each with the first few records that name it, so a lane can find the pin.
    private IReadOnlyList<SweepRetained> FindRetainers(IEnumerable<Entry> referenced, IReadOnlyList<string> stores)
    {
        var top = referenced.OrderByDescending(entry => entry.Bytes).ThenBy(entry => entry.Path, StringComparer.Ordinal)
            .Take(RetainedEntriesReported).ToList();
        var byKey = top.GroupBy(entry => entry.Key).ToDictionary(group => group.Key, group => group.First());
        var topKeys = byKey.Keys.ToHashSet(StringComparer.Ordinal);
        var found = top.ToDictionary(entry => entry, _ => new List<string>());
        foreach (var store in stores.OrderBy(store => store, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(store);
            ReadStore(store, topKeys, (table, id, key) =>
            {
                var entry = byKey[key];
                var label = $"{name}: {RetainerKinds[table].Kind} {id}";
                if (!found[entry].Contains(label)) found[entry].Add(label);
            }, withIds: true);
        }
        return top.Select(entry =>
        {
            var by = found[entry].Order(StringComparer.Ordinal).ToList();
            return new SweepRetained(entry.Family, Path.GetFileName(entry.Path), entry.Bytes,
                by.Take(RetainersPerEntry).ToList(), Math.Max(0, by.Count - RetainersPerEntry));
        }).ToList();
    }

    // Visits each matching candidate key with its table and record id; a held store counts uncommitted changes.
    private bool ReadStore(string storePath, HashSet<string> candidateKeys, Action<string, string, string> onMatch,
        bool withIds = false)
    {
        if (_held is { } held && SamePath(held.Path, storePath))
            return ReadFrom(held.Connection, held.Transaction, candidateKeys, onMatch, withIds);
        try
        {
            using var connection = new MotifSqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = storePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5,
            }.ToString());
            connection.Open();
            return ReadFrom(connection, null, candidateKeys, onMatch, withIds);
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private static bool SamePath(string left, string right) =>
        TryFullPath(left, out var a) && TryFullPath(right, out var b) && PathComparer.Equals(a, b);

    private static bool ReadFrom(SqliteConnection connection, SqliteTransaction? transaction,
        HashSet<string> candidateKeys, Action<string, string, string> onMatch, bool withIds)
    {
        try
        {
            if (Pragma(connection, transaction, "application_id") != MotifSchema.ApplicationId ||
                Pragma(connection, transaction, "user_version") > MotifSchema.CurrentSchema)
                return false;
            if (candidateKeys.Count == 0) return true;
            var matcher = new CandidateTokenMatcher(candidateKeys);
            foreach (var source in ReferenceSources)
            {
                try
                {
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    var id = RetainerKinds[source.Table].IdColumn;
                    var from = source.FromClause ?? source.Table;
                    var where = source.WhereClause ?? $"{source.Column} IS NOT NULL";
                    var selectColumn = source.FromClause is null ? source.Column : $"{source.Table}.{source.Column}";
                    var selectId = source.FromClause is null ? id : $"{source.Table}.{id}";
                    command.CommandText = withIds
                        ? $"SELECT {selectColumn}, {selectId} FROM {from} WHERE {where};"
                        : $"SELECT {selectColumn} FROM {from} WHERE {where};";
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        var recordId = withIds ? Convert.ToString(reader.GetValue(1), CultureInfo.InvariantCulture)! : "";
                        var fieldType = reader.GetFieldType(0);
                        if (fieldType == typeof(string) || fieldType == typeof(byte[]))
                        {
                            using var stream = reader.GetStream(0);
                            ScanMatchingTokens(stream, matcher, source.Table, recordId, onMatch);
                        }
                        else
                        {
                            var text = Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!;
                            ScanMatchingTokens(text.AsSpan(), matcher, source.Table, recordId, onMatch);
                        }
                    }
                }
                catch (SqliteException exception) when (exception.SqliteErrorCode == 1)
                {
                    // An older store may lack the table or column; it then cannot name a file through it.
                }
            }
            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private static long Pragma(SqliteConnection connection, SqliteTransaction? transaction, string name)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA {name};";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private sealed class CandidateTokenMatcher
    {
        public readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> Lookup;
        public readonly int MaxLength;

        public CandidateTokenMatcher(HashSet<string> candidateKeys)
        {
            Lookup = candidateKeys.GetAlternateLookup<ReadOnlySpan<char>>();
            var max = 0;
            foreach (var key in candidateKeys)
                if (key.Length > max) max = key.Length;
            MaxLength = max;
        }
    }

    private static bool IsTokenByte(byte value) =>
        (uint)(value - '0') <= 9u || (uint)(value - 'A') <= 25u || (uint)(value - 'a') <= 25u ||
        value is (byte)'-' or (byte)'_';

    private static void ScanMatchingTokens(Stream stream, CandidateTokenMatcher matcher,
        string table, string recordId, Action<string, string, string> onMatch)
    {
        if (matcher.MaxLength < 8) return;
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        var charBuffer = System.Buffers.ArrayPool<char>.Shared.Rent(matcher.MaxLength);
        try
        {
            var tokenLength = 0;
            var tooLong = false;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) != 0)
            {
                for (var index = 0; index < read; index++)
                {
                    var value = buffer[index];
                    if (IsTokenByte(value))
                    {
                        if (!tooLong)
                        {
                            if (tokenLength < matcher.MaxLength) charBuffer[tokenLength++] = (char)value;
                            else tooLong = true;
                        }
                        continue;
                    }
                    if (!tooLong && tokenLength >= 8 &&
                        matcher.Lookup.TryGetValue(charBuffer.AsSpan(0, tokenLength), out var matched))
                        onMatch(table, recordId, matched);
                    tokenLength = 0;
                    tooLong = false;
                }
            }
            if (!tooLong && tokenLength >= 8 &&
                matcher.Lookup.TryGetValue(charBuffer.AsSpan(0, tokenLength), out var finalMatched))
                onMatch(table, recordId, finalMatched);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            System.Buffers.ArrayPool<char>.Shared.Return(charBuffer);
        }
    }

    private static void ScanMatchingTokens(ReadOnlySpan<char> text, CandidateTokenMatcher matcher,
        string table, string recordId, Action<string, string, string> onMatch)
    {
        if (matcher.MaxLength < 8) return;
        var start = -1;
        for (var index = 0; index <= text.Length; index++)
        {
            var inToken = index < text.Length && (char.IsAsciiLetterOrDigit(text[index]) || text[index] is '-' or '_');
            if (inToken)
            {
                if (start < 0) start = index;
                continue;
            }
            if (start >= 0 && index - start >= 8 && index - start <= matcher.MaxLength &&
                matcher.Lookup.TryGetValue(text[start..index], out var matched))
                onMatch(table, recordId, matched);
            start = -1;
        }
    }

    private static StringComparer PathComparer => HostPaths.Comparer;

    private sealed record TokenAccounting(
        HashSet<string> Tokens,
        HashSet<string> ReadableStores,
        HashSet<string> UnreadableStores,
        HashSet<string> MissingProjectStores);

    private sealed record Entry(string Family, string Path, string Key, long Bytes, DateTime LastWriteUtc,
        IReadOnlyList<string> OwnerStores, string? MarkerFailure);
}
