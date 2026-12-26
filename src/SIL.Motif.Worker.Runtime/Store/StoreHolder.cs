using System.Diagnostics;
using System.Globalization;

namespace SIL.Motif.Worker.Store;

/// <summary>A runner that has a project store open, as its sidecar file records it.</summary>
/// <param name="Pid">The runner's process id.</param>
/// <param name="Build">The build identity of the runner (see <see cref="RunnerIdentity.BuildId"/>).</param>
/// <param name="Root">The worker root the runner serves.</param>
/// <param name="StartedUtc">When the runner process started, as an ISO 8601 UTC time; empty when unknown.</param>
/// <param name="Host">The host the runner wrote the file on (<see cref="RunnerProcess.HostId"/>); empty in a file from before the field existed.</param>
public sealed record StoreHolderInfo(int Pid, string Build, string Root, string StartedUtc, string Host = "");

/// <summary>
/// Records which runner has a project store open, in a sidecar file beside it, so a refusal that finds the
/// store in use can name the process to stop.
/// </summary>
/// <remarks>
/// The use lease is shared, so two runners of different roots can hold one store; each writes its own file,
/// named by pid, and a reader keeps only the files whose process is still alive. A crashed runner's file is
/// deleted by the next reader. Pinned by `AHolderFileNamesTheLiveRunnerAndAFileForADeadProcessIsRemoved`.
/// </remarks>
public static class StoreHolder
{
    private const string Suffix = ".holder-";

    /// <summary>Where the process <paramref name="pid"/> records itself as a holder of <paramref name="storePath"/>.</summary>
    public static string PathFor(string storePath, int pid) =>
        storePath + Suffix + pid.ToString(CultureInfo.InvariantCulture);

    /// <summary>Records this process as a holder of <paramref name="storePath"/>; best-effort.</summary>
    /// <returns>A handle that removes the record when disposed, if the record is still its own.</returns>
    public static IDisposable Publish(string storePath, string root)
    {
        var path = PathFor(storePath, Environment.ProcessId);
        var token = Guid.NewGuid().ToString("N");
        var temp = storePath + ".tmp-holder-" + token;
        try
        {
            File.WriteAllText(temp, string.Join("\n", Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                RunnerIdentity.BuildId, root, RunnerProcess.SelfStartText, token, RunnerProcess.HostId));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDelete(temp);
        }
        return new Mark(path, token);
    }

    /// <summary>The live holders of <paramref name="storePath"/>, oldest first; files of dead processes are removed.</summary>
    /// <param name="storePath">The project store whose holders to read.</param>
    /// <param name="isAlive">Decides whether a pid is a running process; the operating system's table when null.</param>
    public static IReadOnlyList<StoreHolderInfo> ReadLive(string storePath, Func<int, bool>? isAlive = null)
    {
        isAlive ??= IsAlive;
        var directory = Path.GetDirectoryName(storePath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return [];
        var holders = new List<StoreHolderInfo>();
        string[] files;
        try { files = Directory.GetFiles(directory, Path.GetFileName(storePath) + Suffix + "*"); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }
        try
        {
            foreach (var temp in Directory.GetFiles(directory, Path.GetFileName(storePath) + ".tmp-holder-*"))
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(temp) > TimeSpan.FromMinutes(1)) TryDelete(temp);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        foreach (var file in files)
        {
            var holder = Parse(file);
            if (holder is not null) { if (isAlive(holder.Pid)) holders.Add(holder); else TryDelete(file); }
            else if (PidOf(file) is not { } named || !isAlive(named)) TryDelete(file);
        }
        return holders.OrderBy(holder => holder.StartedUtc, StringComparer.Ordinal).ToArray();
    }

    /// <summary>What <see cref="Scan"/> found beside a store.</summary>
    /// <param name="Dead">Holder files provably left by a process that is gone from this host.</param>
    /// <param name="KeptHostUnknown">Files with no host field, whose pid is not running here but whose folder may be shared, so they stay.</param>
    public sealed record HolderScan(IReadOnlyList<string> Dead, IReadOnlyList<string> KeptHostUnknown);

    /// <summary>The seams <see cref="Scan"/> decides through; each defaults to the operating system.</summary>
    /// <param name="IsAlive">Whether a pid runs on this host.</param>
    /// <param name="HostId">This host's identity.</param>
    /// <param name="IsLocalFilesystem">Whether a folder is on a local filesystem no other host or pid namespace reaches.</param>
    public sealed record HolderProbe(Func<int, bool>? IsAlive = null,
        string? HostId = null, Func<string, bool>? IsLocalFilesystem = null);

    /// <summary>
    /// Sorts the holder files beside <paramref name="storePath"/> for <c>store prune</c>, deleting none. Only a file named
    /// by a numeric pid is considered. A file is dead only when it is provably so; everything else stays.
    /// </summary>
    /// <remarks>
    /// Dead means: the file records this host and its pid is not running here; or it has no host field (written
    /// before the field existed), its pid is not running here, and the folder is on a local filesystem. A running
    /// pid is always kept, whatever start time the file records: a clock step or resume shifts computed start times, so
    /// that signal can call a live runner dead, while a file kept for a reused pid is harmless and goes once that pid
    /// exits. A file that is unreadable, short, names another pid than its name or has another host is kept. Unlike <see cref="ReadLive"/>, which a refusal and
    /// `worker stop` rely on and which stays pid-only, a wrong answer here deletes a live runner's record for good.
    /// </remarks>
    public static HolderScan Scan(string storePath, HolderProbe? probe = null)
    {
        probe ??= new HolderProbe();
        var isAlive = probe.IsAlive ?? IsAliveOrUninspectable;
        var host = probe.HostId ?? RunnerProcess.HostId;
        var local = probe.IsLocalFilesystem ?? (path => RunnerProcess.IsLocalFilesystem(path));
        var dead = new List<string>();
        var unknown = new List<string>();
        var directory = Path.GetDirectoryName(storePath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return new HolderScan([], []);
        string[] files;
        try { files = Directory.GetFiles(directory, Path.GetFileName(storePath) + Suffix + "*"); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return new HolderScan([], []); }
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            if (PidOf(file) is not { } named) continue;
            var locality = ClassifyLocality(Parse(file), named, directory, host, local);
            if (locality is null) continue;
            if (isAlive(named)) continue;
            if (locality.Value) dead.Add(file); else unknown.Add(file);
        }
        return new HolderScan(dead, unknown);
    }

    /// <summary>Removes the files <see cref="Scan"/> finds dead that are also in <paramref name="allowed"/>, deciding afresh for each.</summary>
    /// <returns>The files removed and the bytes they held.</returns>
    public static (IReadOnlyList<string> Removed, long Bytes) RemoveStale(string storePath,
        IReadOnlySet<string> allowed, HolderProbe? probe = null)
    {
        var removed = new List<string>();
        long bytes = 0;
        foreach (var file in Scan(storePath, probe).Dead)
        {
            if (!allowed.Contains(file)) continue;
            long length;
            try { length = new FileInfo(file).Length; File.Delete(file); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
            removed.Add(file);
            bytes += length;
        }
        return (removed, bytes);
    }

    /// <summary>The total size of <paramref name="files"/>; a missing file counts zero.</summary>
    public static long BytesOf(IEnumerable<string> files) =>
        files.Sum(file => { try { return new FileInfo(file).Length; } catch (IOException) { return 0L; } });

    /// <summary>Removes every record that names <paramref name="pid"/> beside <paramref name="storePath"/>.</summary>
    public static void Remove(string storePath, int pid) => TryDelete(PathFor(storePath, pid));

    /// <summary>
    /// Removes the holder record naming <paramref name="pid"/> beside <paramref name="storePath"/> when it
    /// provably belongs to this host; foreign-host, unreadable, mismatched, and unknown-host files stay.
    /// </summary>
    public static void RemoveIfLocal(string storePath, int pid, HolderProbe? probe = null)
    {
        var path = PathFor(storePath, pid);
        if (!File.Exists(path)) return;
        var directory = Path.GetDirectoryName(storePath);
        if (string.IsNullOrEmpty(directory)) return;
        probe ??= new HolderProbe();
        var host = probe.HostId ?? RunnerProcess.HostId;
        var local = probe.IsLocalFilesystem ?? (dir => RunnerProcess.IsLocalFilesystem(dir));
        if (ClassifyLocality(Parse(path), pid, directory, host, local) == true)
            TryDelete(path);
    }

    private static bool? ClassifyLocality(StoreHolderInfo? holder, int namedPid, string directory,
        string host, Func<string, bool> local)
    {
        if (holder is null || holder.Pid != namedPid) return null;
        if (holder.Host.Length == 0) return local(directory);
        return string.Equals(holder.Host, host, StringComparison.Ordinal) ? true : null;
    }

    // A pid that cannot be inspected (access denied, hidden) may still run, so prune treats it as alive.
    private static bool IsAliveOrUninspectable(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is ArgumentException)
        {
            return false;
        }
        catch (Exception exception) when (exception is InvalidOperationException)
        {
            return false;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or UnauthorizedAccessException
            or NotSupportedException)
        {
            return true;
        }
    }

    private static int? PidOf(string file) =>
        int.TryParse(file[(file.LastIndexOf(Suffix, StringComparison.Ordinal) + Suffix.Length)..], NumberStyles.None,
            CultureInfo.InvariantCulture, out var pid) ? pid : null;

    private static StoreHolderInfo? Parse(string file)
    {
        string[] lines;
        try { lines = File.ReadAllLines(file); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
        return lines.Length >= 4 &&
            int.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            ? new StoreHolderInfo(pid, lines[1], lines[2], lines[3], lines.Length > 5 ? lines[5] : string.Empty)
            : null;
    }

    internal static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private sealed class Mark : IDisposable
    {
        private readonly string _token;
        private string? _path;

        public Mark(string path, string token)
        {
            _path = path;
            _token = token;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _path, null) is not { } path) return;
            try
            {
                var lines = File.ReadAllLines(path);
                if (lines.Length > 4 && lines[4] == _token) File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}
