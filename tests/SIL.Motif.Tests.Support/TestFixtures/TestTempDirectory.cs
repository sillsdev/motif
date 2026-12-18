using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using SIL.Motif.Contract.Settings;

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
/// child tracker reads <c>Path.GetTempPath()</c>). A process exit hook deletes the root, so a run that forgets a
/// directory still leaves nothing behind. A run that is killed skips that hook, so the next process to start sweeps
/// the roots of dead owners that have also sat untouched for a day (see <see cref="ShouldDeleteRoot"/>).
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

    private static readonly ConcurrentDictionary<string, byte> Live = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> Stuck = new(StringComparer.Ordinal);
    private static readonly DateTime StartedUtc = DateTime.UtcNow;
    private static readonly HashSet<string> PreexistingOutside;
    private bool _disposed;

    static TestTempDirectory()
    {
        OriginalTempPath = Path.GetFullPath(Path.GetTempPath());
        PreexistingOutside = EnumerateGuardedEntries(OriginalTempPath).ToHashSet(StringComparer.Ordinal);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        RunRoot = Path.Combine(OriginalTempPath, "motif-tests-" + Environment.ProcessId + "-" +
            process.StartTime.Ticks.ToString("x"));
        Directory.CreateDirectory(RunRoot);
        SweepDeadRoots(OriginalTempPath, RunRoot, StartTicksOfProcess, DateTime.UtcNow);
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

    /// <summary>
    /// Whether a new guarded entry in <see cref="OriginalTempPath"/> fails the run. Another process on a shared
    /// machine can create such an entry while this run is in flight, so only CI and a run that sets
    /// <c>MOTIF_TEST_STRICT_TMP=1</c> on a quiet machine treat it as a leak.
    /// </summary>
    public static bool OutsideCheckIsStrict { get; } =
        Environment.GetEnvironmentVariable("MOTIF_TEST_STRICT_TMP") == "1" ||
        Environment.GetEnvironmentVariable("CI") is { Length: > 0 };

    /// <summary>The operating system's temporary directory captured at startup, under which <see cref="RunRoot"/> lives.</summary>
    public static string OriginalTempPath { get; }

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

    /// <summary>
    /// Decides whether a folder name is the run root of an owner that is gone: true only when the name matches
    /// exactly, the folder is older than <see cref="MinimumAge"/>, and no process has that pid or the one that does
    /// started at another time. Any doubt, including a lookup that throws, keeps the folder.
    /// </summary>
    /// <param name="folderName">The folder name without its parent path.</param>
    /// <param name="age">How long ago the folder was last written; the age floor guards against clock steps and other pid namespaces.</param>
    /// <param name="startTicksOf">The start time in ticks of the process with a pid, or null when there is none.</param>
    public static bool ShouldDeleteRoot(string folderName, TimeSpan age, Func<int, long?> startTicksOf)
    {
        try
        {
            // A stepped WSL clock or a run in another pid namespace looks dead, so only a day-old root goes.
            if (age <= MinimumAge) return false;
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

    /// <summary>Deletes the <c>motif-tests-*</c> roots under <paramref name="tempPath"/> that <see cref="ShouldDeleteRoot"/> says are dead; never throws.</summary>
    /// <returns>The number of roots deleted.</returns>
    public static int SweepDeadRoots(string tempPath, string ownRoot, Func<int, long?> startTicksOf, DateTime nowUtc)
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
                    if (!ShouldDeleteRoot(Path.GetFileName(entry), nowUtc - Directory.GetLastWriteTimeUtc(entry), startTicksOf)) continue;
                    if (DeleteOnce(entry)) deleted++;
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
        return deleted;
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
