using System.Globalization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Worker.Store;

/// <summary>What one sweep of the per-user data folder removed and what it kept.</summary>
/// <param name="RunsRemoved">Assessment run directories removed.</param>
/// <param name="SourcesRemoved">Retained Assessment source files removed.</param>
/// <param name="BaselinesRemoved">Published Baseline directories removed.</param>
/// <param name="ProjectsForgotten">Known projects whose folder is gone and that were dropped from the machine store.</param>
/// <param name="BytesRemoved">The bytes freed.</param>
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
        Paths.Any(path => HostPaths.Comparer.Equals(System.IO.Path.GetFullPath(path), fullFwDataPath));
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
    private static readonly string[] Families = ["assessment-runs", "assessment-sources", "baselines"];

    // Every column that can name a run, source or Baseline; absent tables and columns in older stores are skipped.
    private static readonly (string Table, string Column)[] ReferenceColumns =
    [
        ("Assessments", "InvocationId"), ("Assessments", "ScopeJson"),
        ("AssessmentInvocations", "InvocationId"), ("AssessmentInvocations", "EvidenceJson"),
        ("RetainedInvocations", "ArtifactInvocationId"), ("RetainedInvocations", "BaselineFwDataPath"),
        ("Baselines", "RootDirectory"), ("Baselines", "FwDataPath"), ("Baselines", "BundleDigest"),
        ("ParsimonyBundles", "BaselineRootDirectory"), ("ParsimonyBundles", "EvidenceDirectory"),
        ("ParsimonyBundles", "BaselineDigest"), ("ParsimonyBuildClaims", "BaselineRootDirectory"),
        ("JobPayloads", "InputJson"), ("Jobs", "ResultJson"), ("Reports", "ReportJson"), ("Reports", "EvidenceJson"),
        ("Proposals", "DraftJson"), ("Proposals", "AnchorJson"), ("ProposalRevisions", "ProposalJson"),
        ("Receipts", "ReceiptJson"),
    ];

    private const string TerminalStatuses = "('applied', 'rejected', 'superseded', 'withdrawn')";

    // History that cites a file without needing its bytes (ADR 0023 D11): a Receipt, and a closed Proposal's record.
    // It still holds runs, which the Assessment retention releases; it does not hold a source or a Baseline.
    private static readonly Dictionary<string, string> HistoricalSql = new(StringComparer.Ordinal)
    {
        ["Receipts"] = "1",
        ["ProposalRevisions"] = $"COALESCE((SELECT p.DraftName IS NULL AND p.Status IN {TerminalStatuses} FROM Proposals p WHERE p.ProposalId = ProposalRevisions.ProposalId), 0)",
        ["Proposals"] = $"(DraftName IS NULL AND Status IN {TerminalStatuses})",
    };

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
        _root = Path.GetFullPath(root);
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
        ReleaseNamed(root, "assessment-sources", storePath, sourceDigests, cancellationToken, out _);

    /// <summary>
    /// Releases the published Baseline folders named by <paramref name="baselineDigests"/> (the sha256 of each bundle)
    /// that no live store names, and touches nothing else. A Baseline a Job, Dry Run, Receipt, Report, Parsimony bundle
    /// or another project still names stays, checked under the exclusive source lease taken without waiting;
    /// <paramref name="deferred"/> is true when that lease or a store was not available, so the caller keeps the work
    /// pending. <paramref name="storePath"/> counts as live. Returns how many folders it removed.
    /// </summary>
    public static int ReleaseBaselines(string root, string? storePath, IReadOnlyCollection<string> baselineDigests,
        CancellationToken cancellationToken, out bool deferred) =>
        ReleaseNamed(root, "baselines", storePath, baselineDigests, cancellationToken, out deferred);

    private static int ReleaseNamed(string root, string family, string? storePath, IReadOnlyCollection<string> digests,
        CancellationToken cancellationToken, out bool deferred)
    {
        deferred = false;
        var hex = digests.Select(digest => digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest["sha256:".Length..] : digest)
            .Where(value => value.Length == 64 && value.All(char.IsAsciiHexDigit)).Distinct(StringComparer.Ordinal).ToArray();
        var parent = Path.Combine(Path.GetFullPath(root), family);
        var present = hex.Select(value => Path.Combine(parent, value)).Where(Directory.Exists).ToArray();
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
            .ReleaseCandidates(present, family, cancellationToken, out deferred);
    }

    private int ReleaseCandidates(IReadOnlyList<string> folders, string family, CancellationToken cancellationToken,
        out bool deferred)
    {
        deferred = false;
        // One lock guards every family: a reader publishes sources from a Baseline while it holds the shared lease.
        var sources = Path.Combine(_root, "assessment-sources");
        Directory.CreateDirectory(sources);
        using var lease = AssessmentRunLock.CreateSharedSourceLock(sources, exclusive: true);
        if (!lease.TryAcquire())
        {
            deferred = true;
            return 0;
        }
        var current = ReadCurrent([], filesOnly: true);
        var removed = 0;
        foreach (var folder in folders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = Path.GetFileName(folder);
            if (current.Files.Contains(key)) continue;
            if (current.RefusalFor(EntryOwners.Read(_root, family, key)) is not null)
            {
                deferred = true;
                continue;
            }
            try
            {
                Delete(folder);
                EntryOwners.Remove(_root, family, key);
                removed++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { deferred = true; }
        }
        return removed;
    }

    /// <summary>
    /// Releases the Baselines that <paramref name="storePath"/> published and that are not its current one
    /// (<paramref name="currentDigest"/>), when no live store still names them. Returns how many it removed.
    /// </summary>
    public static int ReleaseSupersededBaselines(string root, string storePath, string? currentDigest,
        CancellationToken cancellationToken, out bool deferred)
    {
        var current = currentDigest is not null && currentDigest.StartsWith("sha256:", StringComparison.Ordinal)
            ? currentDigest["sha256:".Length..] : currentDigest;
        var owned = EntryOwners.KeysOwnedBy(root, "baselines", storePath)
            .Where(key => !string.Equals(key, current, StringComparison.Ordinal)).ToArray();
        if (owned.Length == 0)
        {
            deferred = false;
            return 0;
        }
        return ReleaseNamed(root, "baselines", storePath, owned, cancellationToken, out deferred);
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
    /// Removes what a crashed Assess or Trial left behind: trash and staging folders, retained sources no live store
    /// names, and old unreferenced runs. It skips anything a live process holds by the existing locks, and removes
    /// nothing at all when a store cannot be read. Baselines and the live state are never touched.
    /// </summary>
    public OrphanSweepResult SweepOrphans(CancellationToken cancellationToken = default)
    {
        var failures = new List<string>();
        var trash = 0;
        var staging = 0;
        var sourcesRemoved = 0;
        var runsRemoved = 0;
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
        var sources = Path.Combine(_root, "assessment-sources");
        if (!Directory.Exists(sources) && !Directory.Exists(Path.Combine(_root, "assessment-runs")))
            return new OrphanSweepResult(trash, 0, 0, 0, failures);
        Directory.CreateDirectory(sources);
        using var lease = AssessmentRunLock.CreateSharedSourceLock(sources, exclusive: true);
        // A parse that holds the shared lease may be publishing or reading, so nothing under it is touched.
        if (!lease.TryAcquire()) return new OrphanSweepResult(trash, 0, 0, 0, failures);
        var current = ReadCurrent([], filesOnly: false);
        var tokens = current.Runs;
        foreach (var path in Directory.EnumerateDirectories(sources))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (name.StartsWith(".tmp-", StringComparison.Ordinal))
            {
                if (!current.AnyBlock && TryRemove(path)) staging++;
            }
            else if (!name.Contains(".trash-", StringComparison.Ordinal) && !current.Files.Contains(name) &&
                     current.RefusalFor(EntryOwners.Read(_root, "assessment-sources", name)) is null && TryRemove(path))
            {
                EntryOwners.Remove(_root, "assessment-sources", name);
                sourcesRemoved++;
            }
        }
        var runs = Path.Combine(_root, "assessment-runs");
        if (Directory.Exists(runs) && !current.AnyBlock)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            foreach (var path in Directory.EnumerateDirectories(runs))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                if (name.Contains(".trash-", StringComparison.Ordinal) || tokens.Contains(name)) continue;
                if (!File.Exists(path + ".owner") || now - Directory.GetLastWriteTimeUtc(path) < OrphanRunAge) continue;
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
        var liveStores = new Dictionary<string, bool>(PathComparer);
        var forgotten = 0;
        var missingProjects = 0;
        var missing = new List<MissingProject>();
        var missingStores = new HashSet<string>(PathComparer);
        foreach (var project in _projects.List())
        {
            var store = Path.ChangeExtension(project.FullFwDataPath, ".motif.db");
            var marker = MissingMarker(project.WorkspaceKey);
            if (File.Exists(store) || Directory.Exists(Path.GetDirectoryName(project.FullFwDataPath)))
            {
                if (!_dryRun && File.Exists(marker)) File.Delete(marker);
                if (File.Exists(store)) liveStores[Path.GetFullPath(store)] = false;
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
                if (_allowed is not null && !_allowed.Contains("known-project:" + project.WorkspaceKey))
                {
                    missingStores.Add(Path.GetFullPath(store));
                    continue;
                }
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
                missingStores.Add(Path.GetFullPath(store));
            }
        }

        // A source whose use could not be recorded may be in use, so it counts as used just now for this sweep.
        var touchFailed = new HashSet<string>(
            Host.Assess.AssessmentSourceFolders.TakeTouchFailures().Select(Path.GetFullPath), PathComparer);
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
                    var described = Describe(_root, family, path, now);
                    entries.Add(touchFailed.Contains(Path.GetFullPath(path)) ? described with { LastWriteUtc = now } : described);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    failures.Add(path + ": " + exception.Message);
                }
            }
        }

        foreach (var entry in entries)
        {
            if (entry.OwnerStore is { } owner && TryFullPath(owner, out var ownerPath) && File.Exists(ownerPath))
                liveStores.TryAdd(ownerPath, false);
            foreach (var each in entry.Owners ?? [])
                if (TryFullPath(each, out var eachPath) && File.Exists(eachPath)) liveStores.TryAdd(eachPath, false);
        }
        foreach (var store in _alsoLive)
            if (TryFullPath(store, out var full) && File.Exists(full)) liveStores.TryAdd(full, false);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        var fileTokens = new HashSet<string>(StringComparer.Ordinal);
        var unreadableStores = 0;
        foreach (var store in liveStores.Keys.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadStore(store, (_, _, text, historical) =>
                {
                    AddTokens(text, tokens);
                    if (!historical) AddTokens(text, fileTokens);
                })) continue;
            liveStores[store] = true;
            unreadableStores++;
        }
        var unreadable = missingProjects + unreadableStores;
        var blockedBy = missingProjects > 0 ? "projectFolderMissing" : "storeUnreadable";

        var removable = new List<Entry>();
        var keptBy = new Dictionary<Entry, string>();
        foreach (var entry in entries)
        {
            if ((entry.Family == "assessment-runs" ? tokens : fileTokens).Contains(entry.Key)) { keptBy[entry] = "referenced"; continue; }
            if (entry.Owners is not null)
            {
                // A Baseline or source with known owners waits only on those projects.
                var waiting = OwnersBlock(entry.Owners, liveStores, missingStores);
                if (waiting is not null) { keptBy[entry] = waiting; continue; }
                keptBy[entry] = "recent";
                removable.Add(entry);
                continue;
            }
            if (entry.MarkerUnreadable) { keptBy[entry] = "markerUnreadable"; continue; }
            if (entry.OwnerStore is { } owner)
            {
                if (!TryFullPath(owner, out var ownerPath)) { keptBy[entry] = "markerInvalid"; continue; }
                if (liveStores.TryGetValue(ownerPath, out var ownerUnreadable))
                {
                    if (ownerUnreadable) { keptBy[entry] = "ownerStoreUnreadable"; continue; }
                }
                else if (Probe(ownerPath) != Presence.Absent) { keptBy[entry] = "ownerStoreUnreadable"; continue; }
            }
            if (unreadable > 0) { keptBy[entry] = blockedBy; continue; }
            keptBy[entry] = "recent";
            removable.Add(entry);
        }

        long removedBytes = 0;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var remaining = entries.Sum(entry => entry.Bytes);
        var ordered = removable.OrderBy(entry => entry.LastWriteUtc).ToList();
        var removedSet = new HashSet<Entry>();
        var removedBy = new Dictionary<Entry, string>();
        // One exclusive source lease covers every source removal, so the stores are reread once, not per source.
        WorkerMutexOwner? sourceLease = null;
        string? sourceRefusal = null;
        Current? sourceState = null;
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
        return new UserDataSweepResult(counts.GetValueOrDefault("assessment-runs"),
            counts.GetValueOrDefault("assessment-sources"), counts.GetValueOrDefault("baselines"), forgotten,
            removedBytes, remaining, unreadable, failures, kept, groups, retained, [.. paths.Order(StringComparer.Ordinal)],
            missing);

        string KeptReason(Entry entry) => keptBy[entry];

        void Remove(Entry entry, string reason)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var runLease = entry.Family == "assessment-runs" ? AssessmentRunLock.Create(entry.Path) : null;
                if (runLease is not null && !runLease.TryAcquire())
                {
                    keptBy[entry] = "inUse";
                    return;
                }
                if (entry.Family is "assessment-sources" or "baselines")
                {
                    if (sourceState is null && sourceRefusal is null) RecheckSources();
                    if (sourceState is null)
                    {
                        keptBy[entry] = sourceRefusal!;
                        return;
                    }
                    keptBy[entry] = "referenced";
                    if (sourceState.Files.Contains(entry.Key)) return;
                    if (sourceState.RefusalFor(entry.Owners) is { } waiting)
                    {
                        keptBy[entry] = waiting;
                        return;
                    }
                }
                if (_allowed is not null && !_allowed.Contains(entry.Path))
                {
                    keptBy[entry] = "unplanned";
                    return;
                }
                if (!_dryRun)
                {
                    Delete(entry.Path);
                    if (entry.Family != "assessment-runs") EntryOwners.Remove(_root, entry.Family, entry.Key);
                    foreach (var sidecar in new[] { entry.Path + ".owner", entry.Path + ".prune" })
                        if (File.Exists(sidecar) && (_allowed is null || _allowed.Contains(sidecar))) File.Delete(sidecar);
                }
                removedBy[entry] = reason;
                paths.Add(entry.Path);
                foreach (var sidecar in new[] { entry.Path + ".owner", entry.Path + ".prune" })
                    if (_dryRun && File.Exists(sidecar)) paths.Add(sidecar);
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
            sourceLease = AssessmentRunLock.CreateSharedSourceLock(Path.Combine(_root, "assessment-sources"), exclusive: true);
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
            sourceState = ReadCurrent(liveStores.Keys, filesOnly: true);
        }
    }

    // What every live store names now, and which stores could not be vouched for.
    private sealed class Current
    {
        internal HashSet<string> Runs { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> Files { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, string> Blocked { get; } = new(PathComparer);
        internal HashSet<string> Read { get; } = new(PathComparer);
        internal string? Unattributable { get; set; }

        internal bool AnyBlock => Blocked.Count > 0 || Unattributable is not null;

        // Why an entry cannot go: an entry with known owners waits only on those stores; any other entry waits on every store.
        internal string? RefusalFor(IReadOnlyList<string>? owners)
        {
            if (owners is null)
            {
                if (Unattributable is not null) return Unattributable;
                if (Blocked.Count == 0) return null;
                return Blocked.Values.Contains("projectFolderMissing") ? "projectFolderMissing" : Blocked.Values.First();
            }
            foreach (var owner in owners)
            {
                if (!TryFullPath(owner, out var full)) return "markerInvalid";
                if (Blocked.TryGetValue(full, out var reason)) return reason;
                if (!Read.Contains(full) && Probe(full) != Presence.Absent) return "ownerStoreUnreadable";
            }
            return null;
        }
    }

    private Current ReadCurrent(IEnumerable<string> knownStores, bool filesOnly)
    {
        var current = new Current();
        var currentStores = new HashSet<string>(knownStores, PathComparer);
        foreach (var project in _projects.List())
        {
            var store = Path.ChangeExtension(project.FullFwDataPath, ".motif.db");
            if (File.Exists(store)) currentStores.Add(Path.GetFullPath(store));
            else if (!Directory.Exists(Path.GetDirectoryName(project.FullFwDataPath)) &&
                     _options.ForgetMissing?.Matches(project.FullFwDataPath) != true)
                current.Blocked[Path.GetFullPath(store)] = "projectFolderMissing";
        }
        foreach (var store in _alsoLive)
            if (TryFullPath(store, out var full) && File.Exists(full)) currentStores.Add(full);
        var runRoot = Path.Combine(_root, "assessment-runs");
        if (Directory.Exists(runRoot))
            foreach (var owner in Directory.EnumerateFiles(runRoot, "*.owner"))
            {
                string store;
                try
                {
                    if ((File.GetAttributes(owner) & FileAttributes.ReparsePoint) != 0)
                    {
                        current.Unattributable = "markerLink";
                        continue;
                    }
                    store = File.ReadAllText(owner).Trim();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    current.Unattributable = "markerUnreadable";
                    continue;
                }
                if (!TryFullPath(store, out var fullStore))
                {
                    current.Unattributable = "markerInvalid";
                    continue;
                }
                var presence = Probe(fullStore);
                // A store proven absent names nothing; one that may exist but cannot be seen blocks.
                if (presence == Presence.Absent) continue;
                if (presence != Presence.Present)
                {
                    current.Blocked[fullStore] = "ownerStoreUnreadable";
                    continue;
                }
                currentStores.Add(fullStore);
            }
        foreach (var store in currentStores)
        {
            if (current.Blocked.ContainsKey(store)) continue;
            if (ReadStore(store, (_, _, text, historical) =>
                {
                    if (!filesOnly) AddTokens(text, current.Runs);
                    if (!historical) AddTokens(text, current.Files);
                }, filesOnly: filesOnly))
                current.Read.Add(store);
            else current.Blocked[store] = "storeUnreadable";
        }
        return current;
    }

    private string MissingMarker(string workspaceKey) => Path.Combine(_root, "missing-projects",
        string.Concat(workspaceKey.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_')));

    private static bool TryFullPath(string path, out string full)
    {
        try
        {
            full = Path.GetFullPath(path);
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

    // A staging folder or a folder renamed for deletion: never a live entry.
    private static bool IsTransient(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith(".tmp-", StringComparison.Ordinal) || name.Contains(".trash-", StringComparison.Ordinal);
    }

    private static bool IsSidecar(string path) => path.EndsWith(".owner", StringComparison.Ordinal) ||
        path.EndsWith(".prune", StringComparison.Ordinal);

    // An owner that is unreadable or on a missing project holds the entry; one that is gone holds nothing.
    private static string? OwnersBlock(IReadOnlyList<string> owners, Dictionary<string, bool> liveStores,
        HashSet<string> missingStores)
    {
        foreach (var owner in owners)
        {
            if (!TryFullPath(owner, out var full)) return "markerInvalid";
            if (liveStores.TryGetValue(full, out var unreadable))
            {
                if (unreadable) return "ownerStoreUnreadable";
            }
            else if (missingStores.Contains(full)) return "projectFolderMissing";
            else if (Probe(full) != Presence.Absent) return "ownerStoreUnreadable";
        }
        return null;
    }

    private static Entry Describe(string root, string family, string path, DateTime now)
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
        string? owner = null;
        var markerUnreadable = false;
        var marker = path + ".owner";
        if (family == "assessment-runs" && File.Exists(marker))
            try { owner = File.ReadAllText(marker).Trim(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { markerUnreadable = true; }
        if (newest > now) newest = now;
        var owners = family == "assessment-runs" ? null : EntryOwners.Read(root, family, key);
        return new Entry(family, path, key, bytes, newest, string.IsNullOrEmpty(owner) ? null : owner, markerUnreadable, owners);
    }

    // Rename to a trash name, then delete: a crash leaves trash, never a half-deleted live folder.
    private static void Delete(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.Directory) == 0)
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
        if ((File.GetAttributes(path) & FileAttributes.Directory) == 0)
        {
            File.Delete(path);
            return;
        }
        foreach (var child in Directory.EnumerateFileSystemEntries(path))
        {
            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A link inside the entry is refused.");
            DeleteTree(child);
        }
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
        ["Receipts"] = ("Receipt", "ReceiptId"),
    };

    private const int RetainedEntriesReported = 10;
    private const int RetainersPerEntry = 5;

    // The largest referenced entries, each with the first few records that name it, so a lane can find the pin.
    private IReadOnlyList<SweepRetained> FindRetainers(IEnumerable<Entry> referenced, IReadOnlyList<string> stores)
    {
        var top = referenced.OrderByDescending(entry => entry.Bytes).ThenBy(entry => entry.Path, StringComparer.Ordinal)
            .Take(RetainedEntriesReported).ToList();
        var byKey = top.GroupBy(entry => entry.Key).ToDictionary(group => group.Key, group => group.First());
        var found = top.ToDictionary(entry => entry, _ => new List<string>());
        foreach (var store in stores.OrderBy(store => store, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(store);
            ReadStore(store, (table, id, text, historical) =>
            {
                var tokens = new HashSet<string>(StringComparer.Ordinal);
                AddTokens(text, tokens);
                foreach (var token in tokens)
                {
                    if (!byKey.TryGetValue(token, out var entry) || (historical && entry.Family != "assessment-runs")) continue;
                    var label = $"{name}: {RetainerKinds[table].Kind} {id}";
                    if (!found[entry].Contains(label)) found[entry].Add(label);
                }
            }, withIds: true);
        }
        return top.Select(entry =>
        {
            var by = found[entry].Order(StringComparer.Ordinal).ToList();
            return new SweepRetained(entry.Family, Path.GetFileName(entry.Path), entry.Bytes,
                by.Take(RetainersPerEntry).ToList(), Math.Max(0, by.Count - RetainersPerEntry));
        }).ToList();
    }

    // Visits each reference value with its table and record id; a held store counts uncommitted changes.
    private bool ReadStore(string storePath, Action<string, string, string, bool> visit, bool withIds = false,
        bool filesOnly = false)
    {
        if (_held is { } held && SamePath(held.Path, storePath))
            return ReadFrom(held.Connection, held.Transaction, visit, withIds, filesOnly);
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = storePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5,
            }.ToString());
            connection.Open();
            return ReadFrom(connection, null, visit, withIds, filesOnly);
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private static bool SamePath(string left, string right) =>
        TryFullPath(left, out var a) && TryFullPath(right, out var b) && PathComparer.Equals(a, b);

    private static bool ReadFrom(SqliteConnection connection, SqliteTransaction? transaction,
        Action<string, string, string, bool> visit, bool withIds, bool filesOnly)
    {
        try
        {
            if (Pragma(connection, transaction, "application_id") != MotifSchema.ApplicationId ||
                Pragma(connection, transaction, "user_version") > MotifSchema.CurrentSchema)
                return false;
            foreach (var (table, column) in ReferenceColumns)
            {
                try
                {
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    var id = RetainerKinds[table].IdColumn;
                    var historical = HistoricalSql.GetValueOrDefault(table, "0");
                    command.CommandText = $"SELECT {column}, {(withIds ? id : "''")}, {historical} FROM {table} " +
                        $"WHERE {column} IS NOT NULL{(filesOnly ? $" AND NOT ({historical})" : "")};";
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                        visit(table, withIds ? Convert.ToString(reader.GetValue(1), CultureInfo.InvariantCulture)! : "",
                            reader.GetValue(0) is byte[] bytes ? System.Text.Encoding.UTF8.GetString(bytes)
                                : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!,
                            reader.GetInt64(2) != 0);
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

    private static void AddTokens(string text, HashSet<string> tokens)
    {
        var start = -1;
        for (var index = 0; index <= text.Length; index++)
        {
            var inToken = index < text.Length && (char.IsAsciiLetterOrDigit(text[index]) || text[index] is '-' or '_');
            if (inToken)
            {
                if (start < 0) start = index;
                continue;
            }
            if (start >= 0 && index - start >= 8) tokens.Add(text[start..index]);
            start = -1;
        }
    }

    private static StringComparer PathComparer => HostPaths.Comparer;

    private sealed record Entry(string Family, string Path, string Key, long Bytes, DateTime LastWriteUtc,
        string? OwnerStore, bool MarkerUnreadable, IReadOnlyList<string>? Owners = null);
}
