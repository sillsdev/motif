using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>
/// A directory a test owns, created under the one per-run root this test process gives Motif's temporary directory,
/// and deleted when the test disposes it.
/// </summary>
/// <remarks>
/// <para>
/// The first use in a process points <c>MOTIF_TEMP_ROOT</c> at <see cref="RunRoot"/>, so <c>MachineScope.TempRoot</c>
/// in the test process, and in the CLI and runner processes it starts with their environment, lands under that root
/// without mutating <c>TMPDIR</c>, <c>TMP</c> or <c>TEMP</c> (except during a coverage-map build, where coverlet's
/// child tracker reads <c>Path.GetTempPath()</c>). On Linux, when <see cref="OriginalTempPath"/> is not already under
/// <c>/dev/shm</c>, <see cref="ScratchBase"/> is <c>/dev/shm</c> so test scratch stays off SSD: the process waits
/// up to <see cref="ScratchWaitLimit"/> for it to be writable with at least 512 MiB free and <c>MemAvailable</c> at
/// least 4 GiB, then ends the process with the figures, which the test console shows as the reason. Only
/// <c>MOTIF_TEST_NO_TMPFS=1</c> keeps it on <see cref="OriginalTempPath"/>. A process exit hook
/// deletes the root, so a run that forgets a directory still leaves nothing behind. A run that is killed skips that
/// hook, so the next process to start sweeps the roots of dead owners that have also sat untouched for
/// <see cref="MinimumAge"/> (or <see cref="TmpfsMinimumAge"/> under <c>/dev/shm</c>; see <see cref="ShouldDeleteRoot"/>).
/// </para>
/// <para>
/// A directory made through <see cref="Create"/> carries a name prefix that <see cref="GuardedPrefixes"/> lists;
/// <see cref="FindLeaks"/> reports any of them still present when a test run ends, which the test framework turns
/// into a failed run. The test code deletes nothing outside <see cref="RunRoot"/>.
/// </para>
/// </remarks>
public sealed class TestTempDirectory : IDisposable
{
    /// <summary>The name prefixes whose directories every test disposes; a leftover one fails the run.</summary>
    public static readonly string[] GuardedPrefixes =
    [
        "source-approval-", "allomorph-rule-retirement-acceptance-", "motif-baseline-capture-argv-",
        "parsimony-measure-baseline-", "motif-lock-",
    ];

    /// <summary>The Linux tmpfs mount test scratch goes to.</summary>
    public const string LinuxTmpfsRoot = "/dev/shm";

    /// <summary>Environment variable that asks for test scratch on the disk instead of <see cref="LinuxTmpfsRoot"/>.</summary>
    public const string NoTmpfsVariable = "MOTIF_TEST_NO_TMPFS";

    /// <summary>Minimum available space on <see cref="LinuxTmpfsRoot"/> required to place <see cref="RunRoot"/> there.</summary>
    public const long MinimumTmpfsFreeBytes = 512L << 20;

    /// <summary>Minimum <c>MemAvailable</c> from <c>/proc/meminfo</c> required to place <see cref="RunRoot"/> on tmpfs.</summary>
    public const long MinimumMemAvailableBytes = 4L << 30;

    /// <summary>How long a test process waits for room on <see cref="LinuxTmpfsRoot"/> before it fails.</summary>
    public static readonly TimeSpan ScratchWaitLimit = TimeSpan.FromSeconds(30);

    private static readonly ConcurrentDictionary<string, byte> Live = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> Stuck = new(StringComparer.Ordinal);
    private static readonly DateTime StartedUtc = DateTime.UtcNow;
    private static readonly HashSet<string> PreexistingOutside;
    private bool _disposed;

    static TestTempDirectory()
    {
        OriginalTempPath = Path.GetFullPath(Path.GetTempPath());
        PreexistingOutside = EnumerateGuardedEntries(OriginalTempPath).ToHashSet(StringComparer.Ordinal);
        var isLinux = HostPlatform.IsLinux;
        var noTmpfs = Environment.GetEnvironmentVariable(NoTmpfsVariable);
        long? free = null, memory = null;
        // Before the wait, because the roots of killed runs may be what fills the memory folder.
        if (isLinux) SweepDeadRoots(LinuxTmpfsRoot, "", StartTicksOfProcess, DateTime.UtcNow, TmpfsMinimumAge);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            ScratchBase = WaitForScratchBase(
                () => ChooseScratchBase(OriginalTempPath, isLinux, noTmpfs, LinuxTmpfsRoot,
                    isLinux && IsDirectoryWritable(LinuxTmpfsRoot),
                    free = isLinux ? TryGetAvailableBytes(LinuxTmpfsRoot) : null,
                    memory = isLinux ? TryReadMemAvailableBytes("/proc/meminfo") : null),
                () => $"{LinuxTmpfsRoot} needs {MinimumTmpfsFreeBytes >> 20} MB free (has {(free >> 20)?.ToString() ?? "none"}) " +
                    $"and {MinimumMemAvailableBytes >> 20} MB of RAM available (has {(memory >> 20)?.ToString() ?? "unknown"})",
                ScratchWaitLimit, () => waited.Elapsed, Thread.Sleep, WriteToProcessError);
        }
        catch (InvalidOperationException refusal)
        {
            // A thrown refusal reaches the console under several type initializer errors; a host's last words lead it.
            WriteToProcessError(refusal.Message);
            Environment.Exit(1);
            throw;
        }
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        RunRoot = Path.Combine(ScratchBase, "motif-tests-" + Environment.ProcessId + "-" +
            process.StartTime.Ticks.ToString("x"));
        Directory.CreateDirectory(RunRoot);
        var nowUtc = DateTime.UtcNow;
        SweepDeadRoots(OriginalTempPath, RunRoot, StartTicksOfProcess, nowUtc, MinimumAge);
        // Redirect OS temp only during a coverage-map build so coverlet child hits land inside RunRoot.
        string[] variables = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ShardedTestFramework.CoverageMapVariable))
            ? [MotifSettings.TempRoot]
            : ["TMPDIR", "TMP", "TEMP", MotifSettings.TempRoot];
        foreach (string variable in variables)
            Environment.SetEnvironmentVariable(variable, RunRoot);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteTree(RunRoot);
        System.Runtime.Loader.AssemblyLoadContext.Default.Unloading += _ => DeleteTree(RunRoot);
    }

    private TestTempDirectory(string fullName) => FullName = fullName;

    // Written to the descriptor itself: this runs before any invocation scope exists, where a notice would throw.
    private static void WriteToProcessError(string line)
    {
        using var error = new StreamWriter(new FileStream(new SafeFileHandle(2, ownsHandle: false), FileAccess.Write));
        error.WriteLine(line);
    }

    /// <summary>
    /// Whether a new guarded entry in <see cref="OriginalTempPath"/> fails the run. Another process on a shared
    /// machine can create such an entry while this run is in flight, so only CI and a run that sets
    /// <c>MOTIF_TEST_STRICT_TMP=1</c> on a quiet machine treat it as a leak.
    /// </summary>
    public static bool OutsideCheckIsStrict { get; } =
        Environment.GetEnvironmentVariable("MOTIF_TEST_STRICT_TMP") == "1" ||
        Environment.GetEnvironmentVariable("CI") is { Length: > 0 };

    /// <summary>The operating system's temporary directory captured at startup.</summary>
    public static string OriginalTempPath { get; }

    /// <summary>The parent directory under which <see cref="RunRoot"/> lives (<see cref="LinuxTmpfsRoot"/> when eligible, else <see cref="OriginalTempPath"/>).</summary>
    public static string ScratchBase { get; }

    /// <summary>The one folder every temporary path of this test process lives under.</summary>
    public static string RunRoot { get; }

    /// <summary>The full path of this directory.</summary>
    public string FullName { get; }

    /// <summary>Points <c>MOTIF_TEMP_ROOT</c> at <see cref="RunRoot"/>; safe to call any number of times.</summary>
    public static void EnsureProcessRoot() => _ = RunRoot;

    /// <summary>Creates an empty directory named <paramref name="prefix"/> and a new GUID under <see cref="RunRoot"/>.</summary>
    public static TestTempDirectory Create(string prefix)
    {
        var full = Path.Combine(RunRoot, prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(full);
        Live[full] = 0;
        return new TestTempDirectory(full);
    }

    /// <summary>Combines <see cref="FullName"/> with <paramref name="relative"/>.</summary>
    public string Combine(string relative) => Path.Combine(FullName, relative);

    /// <inheritdoc />
    public override string ToString() => FullName;

    /// <summary>Deletes the directory, retrying briefly where Windows still holds a file open.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Live.TryRemove(FullName, out _);
        if (!DeleteTree(FullName)) Stuck[FullName] = 0;
    }

    /// <summary>
    /// Describes every guarded directory left in <see cref="RunRoot"/> and every new guarded entry in
    /// <see cref="OriginalTempPath"/>; empty when the run cleaned up after itself.
    /// </summary>
    public static IReadOnlyList<string> FindLeaks()
    {
        var leaks = new List<string>();
        foreach (var path in Stuck.Keys.ToArray())
            if (DeleteTree(path)) Stuck.TryRemove(path, out _);
        leaks.AddRange(Live.Keys.Select(path => "not disposed: " + path));
        leaks.AddRange(Stuck.Keys.Select(path => "could not be deleted: " + path));
        foreach (var entry in EnumerateGuardedEntries(RunRoot))
            if (!Live.ContainsKey(entry)) leaks.Add("left in the run root: " + entry);
        if (OutsideCheckIsStrict)
            foreach (var entry in EnumerateGuardedEntries(OriginalTempPath))
            if (!PreexistingOutside.Contains(entry) && Directory.GetLastWriteTimeUtc(entry) >= StartedUtc)
                leaks.Add("new in the temporary directory, outside the run root: " + entry);
        return leaks.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static IEnumerable<string> EnumerateGuardedEntries(string folder)
    {
        foreach (var prefix in GuardedPrefixes)
        {
            IEnumerable<string> entries;
            try { entries = Directory.Exists(folder) ? Directory.EnumerateFileSystemEntries(folder, prefix + "*").ToArray() : []; }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var entry in entries) yield return entry;
        }
    }

    private static readonly Regex RootName = new(@"^motif-tests-(?<pid>[0-9]{1,10})-(?<ticks>[0-9a-f]{1,16})$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>How far two reads of one process start time may differ; Linux derives it from boot time, which drifts.</summary>
    public static readonly TimeSpan StartTimeTolerance = TimeSpan.FromSeconds(5);

    /// <summary>A root newer than this is kept; no test run lasts a day.</summary>
    public static readonly TimeSpan MinimumAge = TimeSpan.FromHours(24);

    /// <summary>A tmpfs root newer than this is kept; killed test hosts should not linger in RAM.</summary>
    public static readonly TimeSpan TmpfsMinimumAge = TimeSpan.FromHours(1);

    /// <summary>
    /// Selects the parent directory for <see cref="RunRoot"/>. Returns <paramref name="originalTempPath"/> off Linux,
    /// when <paramref name="noTmpfs"/> is <c>"1"</c> or when the path is already under <paramref name="tmpfsRoot"/>;
    /// returns <paramref name="tmpfsRoot"/> when it is writable with at least <see cref="MinimumTmpfsFreeBytes"/> free
    /// and at least <see cref="MinimumMemAvailableBytes"/> of RAM available, and null when it does not fit.
    /// </summary>
    public static string? ChooseScratchBase(
        string originalTempPath,
        bool isLinux,
        string? noTmpfs,
        string tmpfsRoot,
        bool tmpfsIsWritable,
        long? tmpfsFreeBytes,
        long? memAvailableBytes)
    {
        if (!isLinux) return originalTempPath;
        if (string.Equals(noTmpfs, "1", StringComparison.Ordinal)) return originalTempPath;
        if (IsUnderDirectory(originalTempPath, tmpfsRoot)) return originalTempPath;
        if (!tmpfsIsWritable) return null;
        if (tmpfsFreeBytes is not { } free || free < MinimumTmpfsFreeBytes) return null;
        if (memAvailableBytes is not { } mem || mem < MinimumMemAvailableBytes) return null;
        return Path.GetFullPath(tmpfsRoot);
    }

    /// <summary>
    /// Asks <paramref name="choose"/> until it names a folder, saying once what it waits for, and throws with
    /// <paramref name="figures"/> when <paramref name="limit"/> passes first.
    /// </summary>
    public static string WaitForScratchBase(Func<string?> choose, Func<string> figures, TimeSpan limit,
        Func<TimeSpan> elapsed, Action<TimeSpan> sleep, Action<string> say)
    {
        var announced = false;
        while (true)
        {
            if (choose() is { } place) return place;
            if (elapsed() >= limit)
                throw new InvalidOperationException($"No room in memory for test scratch after {limit.TotalSeconds:0} s: " +
                    $"{figures()}. Free memory, or set {NoTmpfsVariable}=1 to put test scratch on the disk.");
            if (!announced)
                say($"Test scratch: waiting up to {limit.TotalSeconds:0} s for room in memory: {figures()}.");
            announced = true;
            sleep(TimeSpan.FromSeconds(5));
        }
    }

    /// <summary>Parses <c>MemAvailable</c> in bytes from the contents of Linux <c>/proc/meminfo</c>, or null if absent or malformed.</summary>
    public static long? ParseMemAvailableBytes(string? memInfoContent)
    {
        if (string.IsNullOrEmpty(memInfoContent)) return null;
        foreach (var rawLine in memInfoContent.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("MemAvailable:", StringComparison.Ordinal)) continue;
            var rest = line.AsSpan("MemAvailable:".Length).Trim();
            var space = rest.IndexOf(' ');
            var numberSpan = space < 0 ? rest : rest[..space];
            var unitSpan = space < 0 ? ReadOnlySpan<char>.Empty : rest[(space + 1)..].Trim();
            if (!long.TryParse(numberSpan, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var value)) return null;
            if (value > long.MaxValue / 1024L) return null;
            if (unitSpan.IsEmpty || unitSpan.Equals("kB", StringComparison.OrdinalIgnoreCase))
                return value * 1024L;
            return null;
        }
        return null;
    }

    /// <summary>
    /// Decides whether a folder name is the run root of an owner that is gone: true only when the name matches
    /// exactly, the folder is older than <see cref="MinimumAge"/>, and no process has that pid or the one that does
    /// started at another time. Any doubt, including a lookup that throws, keeps the folder.
    /// </summary>
    /// <param name="folderName">The folder name without its parent path.</param>
    /// <param name="age">How long ago the folder was last written; the age floor guards against clock steps and other pid namespaces.</param>
    /// <param name="startTicksOf">The start time in ticks of the process with a pid, or null when there is none.</param>
    public static bool ShouldDeleteRoot(string folderName, TimeSpan age, Func<int, long?> startTicksOf) =>
        ShouldDeleteRoot(folderName, age, startTicksOf, MinimumAge);

    /// <summary>
    /// Decides whether a folder name is the run root of an owner that is gone using the specified <paramref name="minimumAge"/> floor.
    /// </summary>
    public static bool ShouldDeleteRoot(string folderName, TimeSpan age, Func<int, long?> startTicksOf, TimeSpan minimumAge)
    {
        try
        {
            // A stepped WSL clock or a run in another pid namespace looks dead, so only an old-enough root goes.
            if (age <= minimumAge) return false;
            var match = RootName.Match(folderName);
            if (!match.Success) return false;
            if (!int.TryParse(match.Groups["pid"].Value, out var pid) ||
                !long.TryParse(match.Groups["ticks"].Value, System.Globalization.NumberStyles.AllowHexSpecifier,
                    System.Globalization.CultureInfo.InvariantCulture, out var recorded)) return false;
            if (startTicksOf(pid) is not { } actual) return true;
            var difference = Math.Abs(actual - recorded);
            // The recorded time is local, so a clock change between two runs shifts it by a whole hour.
            return Math.Min(difference, Math.Abs(difference - TimeSpan.TicksPerHour)) > StartTimeTolerance.Ticks;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Deletes the <c>motif-tests-*</c> roots under <paramref name="tempPath"/> that <see cref="ShouldDeleteRoot(string, TimeSpan, Func{int, long?}, TimeSpan)"/> says are dead; never throws.</summary>
    /// <returns>The number of roots deleted.</returns>
    public static int SweepDeadRoots(string tempPath, string ownRoot, Func<int, long?> startTicksOf, DateTime nowUtc) =>
        SweepDeadRoots(tempPath, ownRoot, startTicksOf, nowUtc, MinimumAge);

    /// <summary>Deletes the <c>motif-tests-*</c> roots under <paramref name="tempPath"/> older than <paramref name="minimumAge"/> whose owner is dead; never throws.</summary>
    /// <returns>The number of roots deleted.</returns>
    public static int SweepDeadRoots(string tempPath, string ownRoot, Func<int, long?> startTicksOf, DateTime nowUtc, TimeSpan minimumAge)
    {
        var deleted = 0;
        try
        {
            foreach (var entry in Directory.EnumerateDirectories(tempPath, "motif-tests-*"))
            {
                try
                {
                    if (string.Equals(Path.GetFullPath(entry), Path.GetFullPath(ownRoot), StringComparison.Ordinal)) continue;
                    if (new DirectoryInfo(entry).LinkTarget is not null || (File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) continue;
                    if (!ShouldDeleteRoot(Path.GetFileName(entry), nowUtc - Directory.GetLastWriteTimeUtc(entry), startTicksOf, minimumAge)) continue;
                    if (DeleteOnce(entry)) deleted++;
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
        return deleted;
    }

    private static bool IsUnderDirectory(string path, string directory)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        return string.Equals(fullPath, fullDir, StringComparison.Ordinal) ||
            fullPath.StartsWith(fullDir + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool IsDirectoryWritable(string directory)
    {
        if (!Directory.Exists(directory)) return false;
        var probe = Path.Combine(directory, ".motif-write-probe-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            return true;
        }
        catch (Exception) { return false; }
        finally
        {
            try { if (File.Exists(probe)) File.Delete(probe); }
            catch (Exception) { }
        }
    }

    private static long? TryGetAvailableBytes(string directory)
    {
        try { return new DriveInfo(directory).AvailableFreeSpace; }
        catch (Exception) { return null; }
    }

    private static long? TryReadMemAvailableBytes(string memInfoPath)
    {
        try { return File.Exists(memInfoPath) ? ParseMemAvailableBytes(File.ReadAllText(memInfoPath)) : null; }
        catch (Exception) { return null; }
    }

    private static bool DeleteOnce(string path)
    {
        try { Directory.Delete(path, recursive: true); return true; }
        catch (Exception) { return false; }
    }

    private static long? StartTicksOfProcess(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.StartTime.Ticks;
        }
        catch (ArgumentException) { return null; }
    }

    private static bool DeleteTree(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                return true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            Thread.Sleep(50 * (attempt + 1));
        }
        return !Directory.Exists(path);
    }
}
