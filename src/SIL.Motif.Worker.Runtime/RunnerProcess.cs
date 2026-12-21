using System.Diagnostics;
using System.Globalization;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Worker;

/// <summary>Process start times, which tell a runner a record names from a later process that reused its pid.</summary>
public static class RunnerProcess
{
    /// <summary>How far a recorded start time may differ from the process's own and still be the same process.</summary>
    public static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(2);

    /// <summary>This process's start time as an ISO 8601 UTC text, or empty when the system will not say.</summary>
    public static string SelfStartText { get; } = Format(StartOf(Environment.ProcessId));

    /// <summary>The start time of the live process <paramref name="pid"/>, or null when it is gone or unreadable.</summary>
    public static DateTimeOffset? StartOf(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
            System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="recorded"/> names <paramref name="actual"/> within <see cref="StartTolerance"/>.</summary>
    public static bool SameStart(string? recorded, DateTimeOffset actual) =>
        DateTimeOffset.TryParse(recorded, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when) &&
        (when - actual).Duration() <= StartTolerance;

    /// <summary>Formats a start time the way records hold it.</summary>
    public static string Format(DateTimeOffset? start) =>
        start?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>
    /// Names this host for records that hold a pid: the machine name, the platform and, on Linux, the pid namespace.
    /// A pid means one process only on the host that wrote it, so a record from a Windows or another pid namespace's
    /// runner (a shared <c>/mnt/c</c> or <c>H:</c> folder, a container) never matches and is never judged by a local pid.
    /// </summary>
    public static string HostId { get; } = Environment.MachineName + "|" +
        (HostPlatform.IsWindows ? "windows" : HostPlatform.IsMacOS ? "macos" : "linux") + "|" + PidNamespace() + "|" + BootId();

    // Linux only; a changed boot id makes older records foreign, so they are kept.
    private static string BootId()
    {
        try { return HostPlatform.IsLinux ? File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim() : string.Empty; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return string.Empty; }
    }

    private static string PidNamespace()
    {
        try { return new FileInfo("/proc/self/ns/pid").LinkTarget ?? string.Empty; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return string.Empty; }
    }

    // Types one host owns alone; any other (network, FUSE, 9p, overlay) is not local.
    private static readonly string[] LocalFilesystems =
        ["ext2", "ext3", "ext4", "xfs", "btrfs", "f2fs", "zfs", "jfs", "reiserfs"];

    /// <summary>Whether the directory, symlinks resolved, is on a filesystem that only this host reaches; false when that cannot be told.</summary>
    /// <param name="directory">The absolute folder to classify.</param>
    /// <param name="mountInfo">Mount table lines in the kernel's mountinfo format; the host's own when null.</param>
    /// <param name="windows">Treats the host as Windows (or not); the real platform when null.</param>
    /// <remarks>
    /// Linux wants a known local type, no bind mount of a subdirectory and no drive-mount folder. macOS rules out its
    /// volumes folder. Windows is never local: every drive is also reachable from WSL, whose runners it cannot see.
    /// </remarks>
    public static bool IsLocalFilesystem(string directory, IEnumerable<string>? mountInfo = null, bool? windows = null)
    {
        if (windows ?? HostPlatform.IsWindows) return false;
        try
        {
            var full = RealPath(directory);
            if (HostPlatform.IsLinux)
            {
                if (full == "/mnt" || full.StartsWith("/mnt/", StringComparison.Ordinal)) return false;
                string? type = null;
                var bind = false;
                var best = -1;
                foreach (var line in mountInfo ?? File.ReadLines("/proc/self/mountinfo"))
                {
                    var split = line.IndexOf(" - ", StringComparison.Ordinal);
                    if (split < 0) continue;
                    var left = line[..split].Split(' ');
                    var right = line[(split + 3)..].Split(' ');
                    if (left.Length < 5 || right.Length < 1) continue;
                    var mount = left[4].Replace("\\040", " ");
                    var under = mount == "/" || full == mount || full.StartsWith(mount + "/", StringComparison.Ordinal);
                    if (!under || mount.Length < best) continue;
                    best = mount.Length;
                    type = right[0];
                    bind = left[3] != "/";
                }
                return type is not null && !bind && LocalFilesystems.Contains(type, StringComparer.Ordinal);
            }
            if (HostPlatform.IsMacOS && (full == "/Volumes" || full.StartsWith("/Volumes/", StringComparison.Ordinal)))
                return false;
            var root = Path.GetPathRoot(full);
            return !string.IsNullOrEmpty(root) && new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return false;
        }
    }

    // The absolute path with every symlink along it resolved; throws IOException past 40 links.
    private static string RealPath(string path)
    {
        var pending = new Stack<string>(path.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse());
        var root = "/";
        var current = root;
        var links = 0;
        while (pending.Count > 0)
        {
            var part = pending.Pop();
            if (part == ".") continue;
            if (part == "..") { current = Path.GetDirectoryName(current) ?? "/"; continue; }
            var next = Path.Combine(current, part);
            var target = new FileInfo(next).LinkTarget;
            if (target is null) { current = next; continue; }
            if (++links > 40) throw new IOException("Too many symbolic links: " + path);
            var absolute = target.StartsWith('/') ? target : Path.Combine(current, target);
            var parts = absolute.Split('/', StringSplitOptions.RemoveEmptyEntries);
            current = root;
            foreach (var piece in parts.Reverse()) pending.Push(piece);
        }
        return current;
    }
}
