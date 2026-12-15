using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Host;

/// <summary>
/// Derives every machine-wide lock name, lock file path and temp root Motif uses, so two processes that must meet at
/// one lock compute the same name and a test scope can move them all.
/// </summary>
/// <remarks>
/// A name or temp path is built here and nowhere else; the test-hygiene rules ban a raw temp-path call outside this file.
/// </remarks>
public static class MachineScope
{
    private const int MaximumLinkHops = 40;
    private const int MaximumRealPathDepth = 32;

    /// <summary>The folder temporary files go in for this process.</summary>
    public static string TempRoot => Path.GetTempPath();

    /// <summary>A folder or file path under the temp root.</summary>
    public static string Scratch(params string[] segments) => Path.Combine([TempRoot, .. segments]);

    /// <summary>A path under the temp root named <paramref name="prefix"/>, a fresh GUID and <paramref name="suffix"/>.</summary>
    public static string UniqueScratch(string prefix, string suffix = "") =>
        Scratch(prefix + Guid.NewGuid().ToString("N") + suffix);

    /// <summary>The lock file for a lock name: one file per name, shared across temp-folder overrides when machine-wide.</summary>
    internal static string GetLockPath(string name, bool machineWide)
    {
        var identity = machineWide ? "machine:" + name :
            OperatingSystem.IsWindows() ? "user:" + Environment.UserName + ":" + name :
                "user:" + UnixNative.GetEffectiveUserId() + ":" + name;
        var directory = machineWide && !OperatingSystem.IsWindows() ? "/tmp" : TempRoot;
        var testNamespace = MotifSettings.Text(MotifSettings.TestWorkerLockNamespace);
        if (!string.IsNullOrWhiteSpace(testNamespace))
        {
            directory = Path.GetFullPath(testNamespace);
            Directory.CreateDirectory(directory);
        }
        return Path.Combine(directory, "motif-lock-" + Sha256Lower(identity));
    }

    /// <summary>The registry file that lists the lock files a process holds.</summary>
    internal static string GetRegistryPath(bool machineWide)
    {
        var testNamespace = MotifSettings.Text(MotifSettings.TestWorkerLockRegistryNamespace);
        if (!string.IsNullOrWhiteSpace(testNamespace))
        {
            var scope = machineWide ? "machine:" : "user:";
            return Scratch("SIL.Motif.Tests.WorkerLockRegistries", Sha256Lower(scope + testNamespace), "registry");
        }

        var directory = machineWide && !OperatingSystem.IsWindows() ? "/tmp" : TempRoot;
        var name = machineWide ? "motif-lock-registry-machine" :
            "motif-lock-registry-user-" + UnixNative.GetEffectiveUserId();
        return Path.Combine(directory, name);
    }

    /// <summary>The two machine-wide PanGloss parser slots, or a test namespace's own pair.</summary>
    internal static IReadOnlyList<string> PanGlossSlots(string? testProcessNamespace) =>
        string.IsNullOrWhiteSpace(testProcessNamespace)
            ? ["Global\\MotifPanGlossSlot-0", "Global\\MotifPanGlossSlot-1"]
            : [$"Global\\MotifPanGlossSlot-{testProcessNamespace}-0", $"Global\\MotifPanGlossSlot-{testProcessNamespace}-1"];

    /// <summary>The one lock the small PanGloss lane takes, named beside the capacity slots so a test scope isolates it.</summary>
    internal static string PanGlossSmallLane(IReadOnlyList<string> slotNames) => slotNames[0] + "-small";

    /// <summary>The runner-ownership lock for one user, before any worker root.</summary>
    internal static string WorkerOwner(string userNamespace) => OperatingSystem.IsWindows()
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

    /// <summary>The package-update activity gate, or a test namespace's own.</summary>
    internal static string UpdateGate()
    {
        const string name = "SIL.Motif.UpdateActivity";
        var testNamespace = MotifSettings.Text(MotifSettings.TestUpdateGateNamespace);
        return string.IsNullOrWhiteSpace(testNamespace) ? name : name + ".Test." + testNamespace;
    }

    /// <summary>The request file an updater writes to ask idle runners of a gate to exit.</summary>
    internal static string UpdateRetirementMarker(string gateName) =>
        GetLockPath(gateName + ".RetireIdleWorkers", machineWide: false) + ".request";

    /// <summary>Serializes writes to one global writing-system repository folder.</summary>
    internal static string WritingSystemRepository(string normalizedRepositoryPath)
    {
        return "Motif.SerializedGlobalWritingSystemRepository." + Sha256Upper(HostPaths.Key(normalizedRepositoryPath));
    }

    /// <summary>The lease on one Assessment invocation directory.</summary>
    public static string StatsCache(string directory) => "Global\\Motif.StatsCache." + Sha256Upper(FoldCase(Path.GetFullPath(directory)));

    /// <summary>The shared-reader or exclusive-collector lock on a managed folder of Assessment sources.</summary>
    public static string AssessmentSources(string directory) =>
        "Global\\Motif.AssessmentSources." + Sha256Upper(FoldCase(Path.GetFullPath(directory)));

    /// <summary>The one-parse-per-store lock, named for the store's real path.</summary>
    public static string ParseLease(string dataSource)
    {
        var path = RealPath(Path.GetFullPath(dataSource), 0);
        var foldCase = HostPaths.IgnoreCase ||
            (OperatingSystem.IsLinux() && path.StartsWith("/mnt/", StringComparison.Ordinal));
        if (foldCase) path = path.ToUpperInvariant();
        return "Global\\Motif.ParseLease." + Sha256Lower(path);
    }

    /// <summary>Guards a Trial's review input artifacts in one store.</summary>
    internal static string ReviewInputs(string databasePath) =>
        "Global\\Motif.ReviewInputs." + Sha256Lower(FoldCase(Path.GetFullPath(databasePath)));

    /// <summary>Guards one review report's row artifacts while they are read or deleted.</summary>
    internal static string ReviewReading(string databasePath, string reportId) =>
        "Global\\Motif.ReviewReading." + Sha256Lower(FoldCase(Path.GetFullPath(databasePath)) + "\n" + reportId);

    /// <summary>Marks one queued job as executing, so a waiter can tell it from one that died.</summary>
    internal static string JobExecution(string databasePath, string jobId) =>
        "Global\\Motif.JobExecution." + Sha256Lower(FoldCase(databasePath) + "\n" + jobId);

    /// <summary>Serializes pruning of Trial scratch folders that share a two-character folder prefix.</summary>
    internal static string TrialScratch(string directory) =>
        "Global\\Motif.TrialScratch." + Path.GetFileName(Path.GetFullPath(directory))[..2];

    /// <summary>Serializes publication into one Baseline root.</summary>
    internal static string BaselinePublication(string baselineRoot)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baselineRoot));
        return "MotifBaselinePublication-" + Sha256Lower(HostPaths.Key(normalizedRoot));
    }

    /// <summary>The named mutex that excludes LibLCM startup on one project file, from its file identity.</summary>
    internal static string ProjectStartup(string prefix, string identityKey) => NamedHandleName.Create(prefix, identityKey);

    /// <summary>The marker mutex that tells a waiter whether the holder is opening the project or indexing a Source.</summary>
    internal static string ProjectStartupMarker(string startupName, bool sourceIndex) => startupName + (sourceIndex ? ".I" : ".O");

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
