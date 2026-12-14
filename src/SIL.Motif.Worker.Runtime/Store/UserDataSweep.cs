using System.Globalization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.PanGloss;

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
/// <param name="OverBudget">
/// The families (<c>assessment-sources</c>, <c>assessment-runs</c>, <c>baselines</c>) or <c>total</c> still over their
/// budget after the sweep because what is left is referenced, in use, recent or one of the newest few.
/// </param>
/// <param name="Kept">
/// The entries kept, counted by reason: <c>referenced</c> by a live store; <c>projectFolderMissing</c> while a Known
/// project's folder is missing (an absent drive) within the grace; <c>storeUnreadable</c> while a live store cannot be
/// read; <c>ownerStoreUnreadable</c> for a run whose owner store exists or may exist but cannot be read;
/// <c>markerUnreadable</c>, <c>markerInvalid</c> or <c>markerLink</c> for an owner marker that cannot be read, names no
/// valid path or is a link; <c>recent</c> (younger than the minimum age), <c>withinBudget</c>, <c>inUse</c> while
/// a parse reads the run or the shared sources, <c>newest</c> (one of the newest few of its family, kept whatever the
/// budget), or <c>failed</c>.
/// </param>
/// <param name="Groups">Every entry counted by family, whether it went (or would go) or stayed, and reason, with bytes.</param>
/// <param name="Retained">
/// A dry run only: the largest referenced entries with the stores and records that name them, so the pin can be found.
/// </param>
public sealed record UserDataSweepResult(int RunsRemoved, int SourcesRemoved, int BaselinesRemoved,
    int ProjectsForgotten, long BytesRemoved, long BytesKept, int UnreadableStores, IReadOnlyList<string> Failures,
    IReadOnlyDictionary<string, int>? Kept = null, IReadOnlyList<string>? OverBudget = null,
    IReadOnlyList<SweepGroup>? Groups = null, IReadOnlyList<SweepRetained>? Retained = null);

/// <summary>The entries of one family that share a disposition (<c>removed</c> or <c>kept</c>) and reason.</summary>
public sealed record SweepGroup(string Family, string Disposition, string Reason, int Count, long Bytes);

/// <summary>A kept entry and the records that name it: up to five as <c>store: kind id</c>, then how many more.</summary>
public sealed record SweepRetained(string Family, string Name, long Bytes, IReadOnlyList<string> RetainedBy, int More);

/// <summary>A store a caller already has open, so the sweep reads its references as that connection sees them.</summary>
public sealed record HeldStore(string Path, SqliteConnection Connection, SqliteTransaction? Transaction);

/// <summary>Tunes <see cref="UserDataSweep"/>; the defaults are what the worker uses.</summary>
public sealed record UserDataSweepOptions
{
    /// <summary>The bytes the run, source and Baseline families may hold together: 5 GB.</summary>
    public long BudgetBytes { get; init; } = 5L * 1024 * 1024 * 1024;

    private static readonly HashSet<string> WarnedValues = new(StringComparer.Ordinal);

    /// <summary>The bytes the retained Assessment source copies may hold: 3 GB.</summary>
    public long SourcesBudgetBytes { get; init; } = 3L * 1024 * 1024 * 1024;

    /// <summary>The bytes the Assessment run directories may hold: 1 GB.</summary>
    public long RunsBudgetBytes { get; init; } = 1L * 1024 * 1024 * 1024;

    /// <summary>
    /// How many of the most recently used entries of each family the budget never removes, referenced or not.
    /// </summary>
    public int KeepNewest { get; init; } = 3;

    /// <summary>
    /// The options a runner uses: the defaults, with <c>MOTIF_ASSESSMENT_SOURCES_MAX_BYTES</c>,
    /// <c>MOTIF_ASSESSMENT_RUNS_MAX_BYTES</c> and <c>MOTIF_ASSESSMENT_KEEP_NEWEST</c> overriding a budget or the
    /// floor when set to a non-negative integer. A value that is set but not one is warned about once and the default stays.
    /// </summary>
    public static UserDataSweepOptions FromEnvironment(Func<string, string?>? read = null, Action<string>? warn = null)
    {
        read ??= Environment.GetEnvironmentVariable;
        var defaults = new UserDataSweepOptions();
        return defaults with
        {
            SourcesBudgetBytes = Read("MOTIF_ASSESSMENT_SOURCES_MAX_BYTES", defaults.SourcesBudgetBytes),
            RunsBudgetBytes = Read("MOTIF_ASSESSMENT_RUNS_MAX_BYTES", defaults.RunsBudgetBytes),
            KeepNewest = (int)Math.Min(int.MaxValue, Read("MOTIF_ASSESSMENT_KEEP_NEWEST", defaults.KeepNewest)),
        };

        long Read(string name, long fallback)
        {
            var text = read(name);
            if (string.IsNullOrWhiteSpace(text)) return fallback;
            if (long.TryParse(text, System.Globalization.NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                return value;
            bool first;
            lock (WarnedValues) first = WarnedValues.Add(name + "=" + text);
            if (first) warn?.Invoke($"warning: {name}='{text}' is not a non-negative integer; using the default {fallback}.");
            return fallback;
        }
    }

    /// <summary>The age below which an unreferenced run is left alone, because a writer may not have recorded it yet.</summary>
    public TimeSpan MinimumAge { get; init; } = TimeSpan.FromDays(7);

    /// <summary>The age below which no entry is removed, even to meet the budget.</summary>
    public TimeSpan BudgetMinimumAge { get; init; } = TimeSpan.FromHours(24);

    /// <summary>How long a Known project whose folder is gone stays registered.</summary>
    public TimeSpan ProjectGrace { get; init; } = TimeSpan.FromDays(30);
}

/// <summary>
/// Removes what no live project store references from the per-user data folder: Assessment runs, retained
/// Assessment sources and published Baselines, including those of projects that no longer exist.
/// </summary>
/// <remarks>
/// A store is live when its Known project still has a Motif file next to a FieldWorks project, or when a run
/// directory's owner marker names it and it exists. An entry is referenced when any live store names it, by id,
/// digest or path, in the tables that hold evidence, and a referenced entry is never removed. An unreferenced run
/// goes once it is older than <see cref="UserDataSweepOptions.MinimumAge"/>; an unreferenced Baseline or source goes
/// only when the families exceed their budget, oldest first, once a day old. Nothing unowned goes unless every Known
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
        ("Assessments", "InvocationId"), ("Assessments", "CachePath"), ("Assessments", "ScopeJson"),
        ("AssessmentInvocations", "InvocationId"), ("AssessmentInvocations", "EvidenceJson"),
        ("RetainedInvocations", "ArtifactInvocationId"), ("RetainedInvocations", "BaselineFwDataPath"),
        ("Baselines", "RootDirectory"), ("Baselines", "FwDataPath"), ("Baselines", "BundleDigest"),
        ("ParsimonyBundles", "BaselineRootDirectory"), ("ParsimonyBundles", "EvidenceDirectory"),
        ("ParsimonyBundles", "BaselineDigest"), ("ParsimonyBuildClaims", "BaselineRootDirectory"),
        ("JobPayloads", "InputJson"), ("Jobs", "ResultJson"), ("Reports", "ReportJson"), ("Reports", "EvidenceJson"),
        ("Proposals", "DraftJson"), ("Proposals", "AnchorJson"), ("ProposalRevisions", "ProposalJson"),
        ("Receipts", "ReceiptJson"),
    ];

    private readonly string _root;
    private readonly KnownProjectRegistry _projects;
    private readonly TimeProvider _clock;
    private readonly UserDataSweepOptions _options;
    private readonly IReadOnlyCollection<string> _alsoLive;
    private readonly HeldStore? _held;
    private readonly bool _dryRun;

    /// <summary>
    /// Creates a sweep of <paramref name="root"/>, the folder that holds the machine store. <paramref name="alsoLive"/>
    /// names stores that count as live even when no Known project lists them, such as the store a prune holds open.
    /// </summary>
    public UserDataSweep(string root, KnownProjectRegistry projects, TimeProvider? clock = null,
        UserDataSweepOptions? options = null, IReadOnlyCollection<string>? alsoLive = null,
        HeldStore? held = null, bool dryRun = false)
    {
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
    /// Sweeps right after a release: no byte budget, so every unreferenced source and run older than
    /// <paramref name="minimumAge"/> goes, counting <paramref name="storePath"/> as live. Cancelling stops the sweep.
    /// </summary>
    public static UserDataSweepResult SweepAfterRelease(string root, string storePath, TimeSpan minimumAge,
        CancellationToken cancellationToken)
    {
        try
        {
            using var machine = MachineDatabase.Open(root);
            return Release(machine, root, storePath, minimumAge, held: null, dryRun: false).Sweep(cancellationToken);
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
        TimeSpan minimumAge, CancellationToken cancellationToken, HeldStore held)
    {
        try
        {
            return Release(machine, root, storePath, minimumAge, held, dryRun: true).Sweep(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new UserDataSweepResult(0, 0, 0, 0, 0, 0, 0, ["stopped"]);
        }
    }

    private static UserDataSweep Release(MachineDatabase machine, string root, string storePath, TimeSpan minimumAge,
        HeldStore? held, bool dryRun) =>
        new(root, new KnownProjectRegistry(machine), options: new UserDataSweepOptions
        {
            BudgetBytes = 0, SourcesBudgetBytes = 0, RunsBudgetBytes = 0, KeepNewest = 0,
            BudgetMinimumAge = minimumAge,
        }, alsoLive: [storePath], held: held, dryRun: dryRun);

    /// <summary>
    /// Releases the retained source folders named by <paramref name="sourceDigests"/> (the sha256 of each folder's
    /// content) that no live store names, and touches nothing else. It takes the exclusive source lease without
    /// waiting, so a source a parse still holds is kept; <paramref name="storePath"/> counts as live.
    /// Returns how many folders it removed.
    /// </summary>
    public static int ReleaseSources(string root, string? storePath, IReadOnlyCollection<string> sourceDigests,
        CancellationToken cancellationToken)
    {
        var hex = sourceDigests.Select(digest => digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest["sha256:".Length..] : digest)
            .Where(value => value.Length == 64 && value.All(char.IsAsciiHexDigit)).Distinct(StringComparer.Ordinal).ToArray();
        var sources = Path.Combine(Path.GetFullPath(root), "assessment-sources");
        var present = hex.Select(value => Path.Combine(sources, value)).Where(Directory.Exists).ToArray();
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
            .ReleaseCandidates(present, cancellationToken);
    }

    private int ReleaseCandidates(IReadOnlyList<string> folders, CancellationToken cancellationToken)
    {
        using var lease = StatsCacheLock.CreateSharedSourceLock(Path.GetDirectoryName(folders[0])!, exclusive: true);
        if (!lease.TryAcquire()) return 0;
        var tokens = TryReadCurrentTokens([], out _);
        if (tokens is null) return 0;
        var removed = 0;
        foreach (var folder in folders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (tokens.Contains(Path.GetFileName(folder))) continue;
            try
            {
                Delete(folder);
                removed++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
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
        using var lease = StatsCacheLock.CreateSharedSourceLock(sources, exclusive: true);
        // A parse that holds the shared lease may be publishing or reading, so nothing under it is touched.
        if (!lease.TryAcquire()) return new OrphanSweepResult(trash, 0, 0, 0, failures);
        var tokens = TryReadCurrentTokens([], out _);
        if (tokens is null) return new OrphanSweepResult(trash, 0, 0, 0, failures);
        foreach (var path in Directory.EnumerateDirectories(sources))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (name.StartsWith(".tmp-", StringComparison.Ordinal))
            {
                if (TryRemove(path)) staging++;
            }
            else if (!name.Contains(".trash-", StringComparison.Ordinal) && !tokens.Contains(name) && TryRemove(path))
                sourcesRemoved++;
        }
        var runs = Path.Combine(_root, "assessment-runs");
        if (Directory.Exists(runs))
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            foreach (var path in Directory.EnumerateDirectories(runs))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                if (name.Contains(".trash-", StringComparison.Ordinal) || tokens.Contains(name)) continue;
                if (!File.Exists(path + ".owner") || now - Directory.GetLastWriteTimeUtc(path) < OrphanRunAge) continue;
                using var runLease = StatsCacheLock.Create(path);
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
                using var markerLease = StatsCacheLock.Create(run);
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
        foreach (var workspace in Directory.EnumerateDirectories(_root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_dryRun || !Directory.Exists(Path.Combine(workspace, "artifacts", "effects"))) continue;
            try
            {
                var cleaner = new WorkspaceCleaner(new WorkspaceOwnership(_root));
                var result = cleaner.CleanupEffects(Path.GetFileName(workspace), new DateTimeOffset(now, TimeSpan.Zero));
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
            if (File.Exists(marker) && now - File.GetLastWriteTimeUtc(marker) >= _options.ProjectGrace)
            {
                if (!_dryRun)
                {
                    _projects.Forget(project.WorkspaceKey);
                    File.Delete(marker);
                }
                forgotten++;
            }
            else missingProjects++;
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
                    var described = Describe(family, path, now);
                    entries.Add(touchFailed.Contains(Path.GetFullPath(path)) ? described with { LastWriteUtc = now } : described);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    failures.Add(path + ": " + exception.Message);
                }
            }
        }

        foreach (var entry in entries)
            if (entry.OwnerStore is { } owner && TryFullPath(owner, out var ownerPath) && File.Exists(ownerPath))
                liveStores.TryAdd(ownerPath, false);
        foreach (var store in _alsoLive)
            if (TryFullPath(store, out var full) && File.Exists(full)) liveStores.TryAdd(full, false);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        var unreadableStores = 0;
        foreach (var store in liveStores.Keys.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadStore(store, (_, _, text) => AddTokens(text, tokens))) continue;
            liveStores[store] = true;
            unreadableStores++;
        }
        var unreadable = missingProjects + unreadableStores;
        var blockedBy = missingProjects > 0 ? "projectFolderMissing" : "storeUnreadable";

        var removable = new List<Entry>();
        var keptBy = new Dictionary<Entry, string>();
        foreach (var entry in entries)
        {
            if (tokens.Contains(entry.Key)) { keptBy[entry] = "referenced"; continue; }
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
            keptBy[entry] = "withinBudget";
            removable.Add(entry);
        }

        long removedBytes = 0;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var remaining = entries.Sum(entry => entry.Bytes);
        var ordered = removable.OrderBy(entry => entry.LastWriteUtc).ToList();
        var familyBytes = entries.GroupBy(entry => entry.Family).ToDictionary(group => group.Key, group => group.Sum(e => e.Bytes));
        // The newest few of each family, by last use, are never traded for space.
        var newest = new HashSet<Entry>();
        foreach (var group in entries.GroupBy(entry => entry.Family))
            foreach (var entry in group.OrderByDescending(entry => entry.LastWriteUtc).Take(_options.KeepNewest))
                newest.Add(entry);
        bool NeedsRoom(Entry entry) => remaining > _options.BudgetBytes ||
            familyBytes.GetValueOrDefault(entry.Family) > FamilyBudget(entry.Family);
        var removedSet = new HashSet<Entry>();
        var removedBy = new Dictionary<Entry, string>();
        // One exclusive source lease covers every source removal, so the stores are reread once, not per source.
        WorkerMutexOwner? sourceLease = null;
        string? sourceRefusal = null;
        HashSet<string>? sourceTokens = null;
        try
        {
            // Only runs age out by themselves; a Baseline or source is removed under the budget alone.
            foreach (var entry in ordered.Where(entry => entry.Family == "assessment-runs" &&
                         now - entry.LastWriteUtc >= _options.MinimumAge))
                Remove(entry, "unreferenced");
            foreach (var entry in ordered.Where(entry => !removedSet.Contains(entry) &&
                         now - entry.LastWriteUtc >= _options.BudgetMinimumAge))
            {
                if (!NeedsRoom(entry)) continue;
                if (newest.Contains(entry)) { keptBy[entry] = "newest"; continue; }
                Remove(entry, "unreferenced");
            }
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
            removedBytes, remaining, unreadable, failures, kept, OverBudgetFamilies(), groups, retained);

        string KeptReason(Entry entry)
        {
            var reason = keptBy[entry];
            if (reason == "withinBudget" && newest.Contains(entry)) reason = "newest";
            if (reason == "withinBudget" && now - entry.LastWriteUtc < _options.BudgetMinimumAge) reason = "recent";
            return reason;
        }

        List<string> OverBudgetFamilies()
        {
            var over = Families.Where(family => familyBytes.GetValueOrDefault(family) > FamilyBudget(family)).ToList();
            if (remaining > _options.BudgetBytes) over.Add("total");
            return over;
        }

        void Remove(Entry entry, string reason)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var runLease = entry.Family == "assessment-runs" ? StatsCacheLock.Create(entry.Path) : null;
                if (runLease is not null && !runLease.TryAcquire())
                {
                    keptBy[entry] = "inUse";
                    return;
                }
                if (entry.Family == "assessment-sources")
                {
                    if (sourceTokens is null && sourceRefusal is null) RecheckSources(entry.Path);
                    if (sourceTokens is null)
                    {
                        keptBy[entry] = sourceRefusal!;
                        return;
                    }
                    keptBy[entry] = "referenced";
                    if (sourceTokens.Contains(entry.Key)) return;
                }
                if (!_dryRun)
                {
                    Delete(entry.Path);
                    foreach (var sidecar in new[] { entry.Path + ".owner", entry.Path + ".prune" })
                        if (File.Exists(sidecar)) File.Delete(sidecar);
                }
                removedBy[entry] = reason;
                removedBytes += entry.Bytes;
                remaining -= entry.Bytes;
                familyBytes[entry.Family] -= entry.Bytes;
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
        void RecheckSources(string sourcePath)
        {
            sourceLease?.Dispose();
            sourceLease = null;
            sourceLease = StatsCacheLock.CreateSharedSourceLock(Path.GetDirectoryName(sourcePath)!, exclusive: true);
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
            sourceTokens = TryReadCurrentTokens(liveStores.Keys, out var refusal);
            sourceRefusal = refusal;
        }
    }

    // Everything a live store names now; null, with a reason, when a store cannot be vouched for.
    private HashSet<string>? TryReadCurrentTokens(IEnumerable<string> knownStores, out string refusal)
    {
        refusal = "storeUnreadable";
        var currentTokens = new HashSet<string>(StringComparer.Ordinal);
        var currentStores = new HashSet<string>(knownStores, PathComparer);
        foreach (var project in _projects.List())
        {
            var store = Path.ChangeExtension(project.FullFwDataPath, ".motif.db");
            if (File.Exists(store)) currentStores.Add(Path.GetFullPath(store));
            else if (!Directory.Exists(Path.GetDirectoryName(project.FullFwDataPath)))
            {
                refusal = "projectFolderMissing";
                return null;
            }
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
                        refusal = "markerLink";
                        return null;
                    }
                    store = File.ReadAllText(owner).Trim();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    refusal = "markerUnreadable";
                    return null;
                }
                if (!TryFullPath(store, out var fullStore))
                {
                    refusal = "markerInvalid";
                    return null;
                }
                var presence = Probe(fullStore);
                // A store proven absent names nothing; one that may exist but cannot be seen blocks.
                if (presence == Presence.Absent) continue;
                if (presence != Presence.Present)
                {
                    refusal = "ownerStoreUnreadable";
                    return null;
                }
                currentStores.Add(fullStore);
            }
        foreach (var store in currentStores)
            if (!ReadStore(store, (_, _, text) => AddTokens(text, currentTokens))) return null;
        return currentTokens;
    }

    private long FamilyBudget(string family) => family switch
    {
        "assessment-sources" => _options.SourcesBudgetBytes,
        "assessment-runs" => _options.RunsBudgetBytes,
        _ => long.MaxValue,
    };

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

    private static Entry Describe(string family, string path, DateTime now)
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
        return new Entry(family, path, key, bytes, newest, string.IsNullOrEmpty(owner) ? null : owner, markerUnreadable);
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
            ReadStore(store, (table, id, text) =>
            {
                var tokens = new HashSet<string>(StringComparer.Ordinal);
                AddTokens(text, tokens);
                foreach (var token in tokens)
                {
                    if (!byKey.TryGetValue(token, out var entry)) continue;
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
    private bool ReadStore(string storePath, Action<string, string, string> visit, bool withIds = false)
    {
        if (_held is { } held && SamePath(held.Path, storePath))
            return ReadFrom(held.Connection, held.Transaction, visit, withIds);
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = storePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5,
            }.ToString());
            connection.Open();
            return ReadFrom(connection, null, visit, withIds);
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private static bool SamePath(string left, string right) =>
        TryFullPath(left, out var a) && TryFullPath(right, out var b) && PathComparer.Equals(a, b);

    private static bool ReadFrom(SqliteConnection connection, SqliteTransaction? transaction,
        Action<string, string, string> visit, bool withIds)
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
                    command.CommandText = withIds
                        ? $"SELECT {column}, {id} FROM {table} WHERE {column} IS NOT NULL;"
                        : $"SELECT {column} FROM {table} WHERE {column} IS NOT NULL;";
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                        visit(table, withIds ? Convert.ToString(reader.GetValue(1), CultureInfo.InvariantCulture)! : "",
                            reader.GetValue(0) is byte[] bytes ? System.Text.Encoding.UTF8.GetString(bytes)
                                : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!);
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

    private static StringComparer PathComparer => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed record Entry(string Family, string Path, string Key, long Bytes, DateTime LastWriteUtc,
        string? OwnerStore, bool MarkerUnreadable);
}
