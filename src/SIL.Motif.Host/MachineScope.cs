using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Host;

/// <summary>
/// Derives every machine-wide lock name, lock file path and temp root Motif uses, so two processes that must meet at
/// one lock compute the same name.
/// </summary>
/// <remarks>
/// A name, temp path or working-directory read is made here and nowhere else; the test-hygiene rules ban a raw temp-path or current-directory call outside this file.
/// </remarks>
public static class MachineScope
{
    private const int MaximumLinkHops = 40;
    private const int MaximumRealPathDepth = 32;

    /// <summary>
    /// The folder temporary files go in for this flow: <see cref="MotifSettings.TempRoot"/> (including a flow-scoped
    /// override from <see cref="UseTempRoot"/> or <c>MotifSettings.Push</c>), else the operating system's temporary folder.
    /// </summary>
    public static string TempRoot => MotifSettings.NonBlank(MotifSettings.TempRoot) ?? Path.GetTempPath();

    /// <summary>Makes <see cref="TempRoot"/> answer <paramref name="directory"/> for this async flow until the result is disposed, without touching the process environment.</summary>
    internal static IDisposable UseTempRoot(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        return AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.TempRoot] = directory });
    }

    private static readonly AsyncLocal<string?> CurrentDirectoryOverride = new();

    /// <summary>
    /// The working directory this flow resolves relative paths against: the one a test scoped with <see cref="UseCurrentDirectory"/>,
    /// else the process's.
    /// </summary>
    public static string CurrentDirectory => CurrentDirectoryOverride.Value ?? Directory.GetCurrentDirectory();

    /// <summary>Makes <see cref="CurrentDirectory"/> answer <paramref name="directory"/> for this async flow until the result is disposed, without moving the process.</summary>
    internal static IDisposable UseCurrentDirectory(string directory)
    {
        var previous = CurrentDirectoryOverride.Value;
        CurrentDirectoryOverride.Value = directory;
        return new RestoreCurrentDirectory(previous);
    }

    private sealed class RestoreCurrentDirectory(string? previous) : IDisposable
    {
        public void Dispose() => CurrentDirectoryOverride.Value = previous;
    }

    /// <summary>
    /// The absolute path a user-given path names: a relative one resolves against <paramref name="baseDirectory"/>, else this flow's
    /// <see cref="CurrentDirectory"/>, so a test's scoped working directory applies and the process one is never read behind its back. A fully qualified path never consults the base, so a deleted working directory cannot fail it.
    /// </summary>
    public static string FullPath(string path, string? baseDirectory = null) =>
        Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : Path.GetFullPath(path, baseDirectory ?? CurrentDirectory);

    /// <summary>A folder or file path under the temp root.</summary>
    public static string Scratch(params string[] segments) => Path.Combine([TempRoot, .. segments]);

    /// <summary>A path under the temp root named <paramref name="prefix"/>, a fresh GUID and <paramref name="suffix"/>.</summary>
    public static string UniqueScratch(string prefix, string suffix = "") =>
        Scratch(prefix + Guid.NewGuid().ToString("N") + suffix);

    /// <summary>The <c>MOTIF_MACHINE_SCOPE</c> name that isolates this process's machine-wide locks, or null for the real machine.</summary>
    public static string? Name => MotifSettings.NonBlank(MotifSettings.MachineScope);

    /// <summary>
    /// The folder holding the current user's lock files. It ignores <c>TMPDIR</c> and the temp root, so two processes of
    /// one user meet at one file whatever temporary folder each has.
    /// </summary>
    internal static string UserLockFolder => HostPlatform.IsWindows
        ? WindowsLockFolder(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
        : "/tmp/motif-user-" + UnixNative.GetEffectiveUserId();

    /// <summary>The Windows lock folder under a user's local application data folder.</summary>
    /// <exception cref="IOException">The account has no such folder.</exception>
    internal static string WindowsLockFolder(string localAppData) => Path.IsPathFullyQualified(localAppData)
        ? Path.Combine(MotifDataPaths.UserRoot(localAppData), "Locks")
        : throw new IOException("Motif cannot place its lock files: this account has no local application data " +
            "folder. Load the user profile, or run Motif as a user that has one.");

    /// <summary>Creates a lock file's folder; a user's Unix folder is also made private, and refused when it is another's.</summary>
    internal static void PrepareLockFolder(string folder)
    {
        if (!HostPlatform.IsWindows && folder == UserLockFolder) SecurePrivateFolder(folder);
        else Directory.CreateDirectory(folder);
    }

    /// <summary>Creates <paramref name="folder"/> for this user alone.</summary>
    /// <exception cref="IOException">The folder is a link or belongs to another user.</exception>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    internal static void SecurePrivateFolder(string folder) =>
        SecurePrivateFolder(folder, UnixNative.GetEffectiveUserId());

    /// <summary>Creates <paramref name="folder"/> for <paramref name="user"/> alone, so a test can name another user.</summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    internal static void SecurePrivateFolder(string folder, uint user, string kind = "lock")
    {
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var refusal = $"Motif cannot use the {kind} folder '{folder}': it must be a folder this user owns. " +
            "Ask its owner or an administrator to remove it.";
        Directory.CreateDirectory(folder, ownerOnly);
        // A link could redirect this user's files into ones someone else chose.
        if (new DirectoryInfo(folder).LinkTarget is not null) throw new IOException(refusal);
        // Root may change any folder's mode, so ownership is read rather than inferred from the change.
        if (FileIdentity.ReadUnixOwner(folder) != user) throw new IOException(refusal);
        try { File.SetUnixFileMode(folder, ownerOnly); }
        // The folder is this user's by now, so a refused lock folder is one this process may not write.
        catch (UnauthorizedAccessException exception) when (kind != "lock") { throw new IOException(refusal, exception); }
    }

    /// <summary>The lock file for a lock name: one file per name for the machine, or for the current user.</summary>
    internal static string GetLockPath(string name, bool machineWide)
    {
        var identity = machineWide ? "machine:" + name :
            HostPlatform.IsWindows ? "user:" + Environment.UserName + ":" + name :
                "user:" + UnixNative.GetEffectiveUserId() + ":" + name;
        var directory = LockFolder(machineWide);
        if (Name is { } scope) directory = ScopeFolder(scope);
        return Path.Combine(directory, "motif-lock-" + Sha256Lower(identity));
    }

    /// <summary>The registry file that lists the lock files a process holds.</summary>
    internal static string GetRegistryPath(bool machineWide)
    {
        if (Name is { } scope)
            return Path.Combine(ScopeFolder(scope), machineWide ? "registry-machine" : "registry-user");

        var directory = LockFolder(machineWide);
        var name = machineWide ? "motif-lock-registry-machine" :
            "motif-lock-registry-user-" + UnixNative.GetEffectiveUserId();
        return Path.Combine(directory, name);
    }

    // Only Unix has a folder every user shares; on Windows each lock file is the current user's own.
    private static string LockFolder(bool machineWide) =>
        machineWide && !HostPlatform.IsWindows ? "/tmp" : UserLockFolder;

    /// <summary>
    /// The name the PanGloss slots are keyed on: null on the real machine, so every project shares the parser limit, and
    /// the scope plus a hash of the worker root under a scope, so two simulated machines' work never shares a slot.
    /// </summary>
    internal static string? SlotScope =>
        Name is not { } scope ? null
        : MotifSettings.NonBlank(MotifSettings.WorkerRoot) is { } root
            ? scope + "-" + Sha256Lower(HostPaths.Key(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))))[..12]
            : scope;

    private const string ScopesFolderName = "SIL.Motif.MachineScopes";

    /// <summary>The folder every machine scope's own folder lives in; it ignores temp-folder overrides so a child finds its parent's scope.</summary>
    internal static string ScopesRoot => Path.Combine(HostPlatform.IsWindows ? UserLockFolder : ScopesParent.Value, ScopesFolderName);

    // Each lock taken writes a holder file, so on Linux these stay in shared memory.
    private static readonly Lazy<string> ScopesParent = new(() => HostPlatform.IsMacOS
        ? "/tmp" // macOS never has /dev/shm, so a warning would tell nobody anything.
        : ChooseScopesParent("/dev/shm", "/tmp", line => InvocationOutput.Notice(NoticeKinds.Warning, line)));

    /// <summary>
    /// <paramref name="sharedMemory"/> when a folder can be made in it, else <paramref name="temp"/> with one warning.
    /// Free space plays no part, so every process that shares a scope reaches the same answer.
    /// </summary>
    internal static string ChooseScopesParent(string sharedMemory, string temp, Action<string> warn)
    {
        if (!Directory.Exists(sharedMemory)) return Fallback("it is missing");
        var probe = Path.Combine(sharedMemory, "motif-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(sharedMemory, ScopesFolderName));
            Directory.CreateDirectory(probe);
            Directory.Delete(probe);
            return sharedMemory;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Fallback(exception.Message);
        }

        string Fallback(string why)
        {
            warn($"warning: lock scopes go in '{temp}', not '{sharedMemory}': {why}");
            return temp;
        }
    }

    /// <summary>The one folder that holds a machine scope's lock files and registry.</summary>
    private static string ScopeFolder(string scope) => Path.Combine(ScopesRoot, Sha256Lower(scope));

    /// <summary>The two machine-wide PanGloss parser slots, or the current machine scope's own pair.</summary>
    internal static IReadOnlyList<string> PanGlossSlots(string? scope) =>
        string.IsNullOrWhiteSpace(scope)
            ? ["Global\\MotifPanGlossSlot-0", "Global\\MotifPanGlossSlot-1"]
            : [$"Global\\MotifPanGlossSlot-{scope}-0", $"Global\\MotifPanGlossSlot-{scope}-1"];

    /// <summary>The one lock the small PanGloss lane takes, named beside the capacity slots so a test scope isolates it.</summary>
    internal static string PanGlossSmallLane(IReadOnlyList<string> slotNames) => slotNames[0] + "-small";

    /// <summary>The one lock single-word diagnostic explain/trace runs take, isolated from the shared small lane.</summary>
    internal static string PanGlossDiagnosticLane(IReadOnlyList<string> slotNames) => slotNames[0] + "-diagnostic";

    /// <summary>The runner-ownership lock for one user, before any worker root.</summary>
    internal static string WorkerOwner(string userNamespace) => HostPlatform.IsWindows
        ? @"Local\SIL.Motif.Worker.Owner." + userNamespace
        : "SIL.Motif.Worker.Owner." + userNamespace;

    /// <summary>The runner-ownership lock for one user and worker root, named for the root's real path.</summary>
    public static string WorkerOwnerForRoot(string workerRoot, string userNamespace)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(userNamespace);
        var root = ResolvePhysicalPath(workerRoot);
        return WorkerOwner(userNamespace) + ".Root." + Sha256Upper(HostPaths.Key(root));
    }

    /// <summary>The lock a runner-start waiter holds while it waits for ownership.</summary>
    public static string WorkerWakeWaiter(string ownerName) => ownerName + ".WakeWaiter";

    /// <summary>The package-update activity gate, or the current machine scope's own.</summary>
    internal static string UpdateGate()
    {
        const string name = "SIL.Motif.UpdateActivity";
        return Name is { } scope ? name + ".Test." + scope : name;
    }

    /// <summary>The request file an updater writes to ask idle runners of a gate to exit.</summary>
    internal static string UpdateRetirementMarker(string gateName) =>
        GetLockPath(gateName + ".RetireIdleWorkers", machineWide: false) + ".request";

    /// <summary>Holds the lock of <paramref name="kind"/> on <paramref name="key"/>, named by <see cref="LockName"/>.</summary>
    /// <remarks>
    /// A transient kind removes its lock file on release, so names unique per resource do not pile up in the lock folder.
    /// <paramref name="access"/> matters only for the kinds that share a lock between readers.
    /// </remarks>
    internal static WorkerMutexOwner Lock(LockKind kind, string key, string? detail = null,
        WorkerLockAccess access = WorkerLockAccess.Exclusive)
    {
        var name = LockName(kind, key, detail);
        return kind switch
        {
            LockKind.AssessmentRun or LockKind.ParseLease or LockKind.JobExecution or LockKind.ProjectStartup
                or LockKind.ProjectStartupOpening or LockKind.ProjectStartupIndexing or LockKind.EntryOwner or LockKind.TrialReport => WorkerMutexOwner.ForTransientRoot(name),
            LockKind.ReviewInputs or LockKind.TrialScratch => WorkerMutexOwner.ForRoot(name),
            LockKind.AssessmentSources => new WorkerMutexOwner(name, machineWide: true, access),
            LockKind.WritingSystemRepository => new WorkerMutexOwner(name),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    /// <summary>The lock name for a resource: the kind's prefix and a hash of the resource's normalized path or identity.</summary>
    /// <param name="key">A path or an identity; a path is normalized the way the kind's peers normalize it.</param>
    /// <param name="detail">The second part of a two-part resource, such as the report in one store.</param>
    internal static string LockName(LockKind kind, string key, string? detail = null) => kind switch
    {
        LockKind.WritingSystemRepository =>
            "Motif.SerializedGlobalWritingSystemRepository." + Sha256Upper(HostPaths.Key(key)),
        LockKind.AssessmentRun => "Global\\Motif.AssessmentRun." + Sha256Upper(FoldCase(Path.GetFullPath(key))),
        LockKind.AssessmentSources => "Global\\Motif.AssessmentSources." + Sha256Upper(FoldCase(Path.GetFullPath(key))),
        LockKind.ParseLease => "Global\\Motif.ParseLease." + Sha256Lower(ParseLeasePath(key)),
        LockKind.TrialReport => "Global\\Motif.TrialReport." + Sha256Lower(ParseLeasePath(key) + "\n" + detail),
        LockKind.ReviewInputs => "Global\\Motif.ReviewInputs." + Sha256Lower(ParseLeasePath(key)),
        LockKind.JobExecution => "Global\\Motif.JobExecution." + Sha256Lower(FoldCase(key) + "\n" + detail),
        LockKind.TrialScratch => "Global\\Motif.TrialScratch." + Path.GetFileName(Path.GetFullPath(key))[..2],
        LockKind.ProjectStartup => "Global\\Motif.ProjectStartup." + Sha256Lower(key),
        LockKind.ProjectStartupOpening => "Global\\Motif.ProjectStartup.Opening." + Sha256Lower(key),
        LockKind.ProjectStartupIndexing => "Global\\Motif.ProjectStartup.Indexing." + Sha256Lower(key),
        LockKind.EntryOwner => "Global\\Motif.EntryOwner." + Sha256Lower(FoldCase(Path.GetFullPath(key))),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static string ParseLeasePath(string dataSource)
    {
        var path = RealPath(Path.GetFullPath(dataSource), 0);
        var foldCase = HostPaths.IgnoreCase ||
            (HostPlatform.IsLinux && path.StartsWith("/mnt/", StringComparison.Ordinal));
        return foldCase ? path.ToUpperInvariant() : path;
    }

    private static string FoldCase(string path) => HostPaths.Key(path);

    private static string Sha256Upper(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string Sha256Lower(string text) => Sha256Upper(text).ToLowerInvariant();

    private static string ResolvePhysicalPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var pathRoot = Path.GetPathRoot(fullPath) ?? throw new ArgumentException("The root path is invalid.", nameof(path));
        var current = pathRoot;
        var remaining = new LinkedList<string>(fullPath[pathRoot.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries));
        var hops = 0;
        while (remaining.First is { } first)
        {
            remaining.RemoveFirst();
            var candidate = Path.Combine(current, first.Value);
            FileSystemInfo entry = Directory.Exists(candidate) ? new DirectoryInfo(candidate) : new FileInfo(candidate);
            // One hop at a time: a target can itself pass through a linked folder, as /var does on macOS.
            var target = entry.Exists ? entry.ResolveLinkTarget(returnFinalTarget: false) : null;
            if (target is null)
            {
                current = candidate;
                continue;
            }
            if (++hops > MaximumLinkHops) throw new IOException("The runner root passes through too many symbolic links.");
            var targetPath = Path.GetFullPath(target.FullName);
            var targetRoot = Path.GetPathRoot(targetPath) ?? pathRoot;
            current = targetRoot;
            var targetSegments = targetPath[targetRoot.Length..].Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            for (var index = targetSegments.Length - 1; index >= 0; index--) remaining.AddFirst(targetSegments[index]);
        }
        return Path.TrimEndingDirectorySeparator(current);
    }

    /// <summary>The path with every symbolic link in it, ancestors and the file itself, followed.</summary>
    private static string RealPath(string path, int depth)
    {
        if (depth > MaximumRealPathDepth) return path;
        var parent = Path.GetDirectoryName(path);
        if (parent is null) return path;
        var resolved = Path.Combine(RealPath(parent, depth + 1), Path.GetFileName(path));
        try
        {
            FileSystemInfo entry = Directory.Exists(resolved) ? new DirectoryInfo(resolved) : new FileInfo(resolved);
            if (entry.LinkTarget is not null && entry.ResolveLinkTarget(true) is { } target)
                return RealPath(Path.GetFullPath(target.FullName), depth + 1);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return resolved;
    }
}

/// <summary>The resources whose machine-wide lock <see cref="MachineScope.Lock"/> hands out.</summary>
internal enum LockKind
{
    /// <summary>One writing-system repository folder, so saves to it are serialized.</summary>
    WritingSystemRepository,

    /// <summary>One Assessment invocation directory's lease.</summary>
    AssessmentRun,

    /// <summary>The shared-reader or exclusive-collector lock on a managed folder of Assessment sources.</summary>
    AssessmentSources,

    /// <summary>The one parse per store, named for the store's real path.</summary>
    ParseLease,

    /// <summary>The building of one Trial's report in a store; the detail is the job id.</summary>
    TrialReport,

    /// <summary>A Trial's review input artifacts in one store.</summary>
    ReviewInputs,

    /// <summary>One queued job marked as executing, so a waiter can tell it from one that died; the detail is the job id.</summary>
    JobExecution,

    /// <summary>Pruning of Trial scratch folders that share a two-character folder prefix.</summary>
    TrialScratch,

    /// <summary>LibLCM startup on one project file, keyed by its file identity.</summary>
    ProjectStartup,

    /// <summary>Marks the holder of a project's startup as opening the project.</summary>
    ProjectStartupOpening,

    /// <summary>Marks the holder of a project's startup as indexing a Source.</summary>
    ProjectStartupIndexing,

    /// <summary>One shared worker-root entry's owner marker file.</summary>
    EntryOwner,
}
