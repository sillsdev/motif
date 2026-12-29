using SIL.Motif.Host.Platform;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// The one small record naming the process that holds the machine-wide PanGloss slots, kept beside the slot locks
/// so a waiter can say who it is waiting for. The slots stay the truth; the record is only a label.
/// </summary>
/// <remarks>
/// A crashed holder leaves its record behind. A record is stale, and ignored, when its pid is dead or when
/// that pid's process started at a different time (the pid was reused).
/// </remarks>
internal sealed record PanGlossSlotHolder(
    int Pid, DateTime ProcessStartUtc, string SourceSha, string Purpose, string ProjectPath, DateTime TakenUtc)
{
    /// <summary>The largest record read back; a bigger file is not one of ours.</summary>
    internal const int MaxRecordBytes = 4096;

    private const int MaxFieldLength = 260;
    private static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The record file for a slot set: beside the first slot's lock file on Unix, and in the machine-wide
    /// ProgramData folder on Windows, where the slots are global and a per-user folder would hide the record.
    /// </summary>
    internal static string PathFor(IReadOnlyList<string> slotNames)
    {
        var lockPath = MachineScope.GetLockPath(slotNames[0], machineWide: true);
        if (!HostPlatform.IsWindows || MachineScope.Name is not null)
            return lockPath + ".holder";
        return MotifDataPaths.MachineDataFile(Path.GetFileName(lockPath) + ".holder");
    }

    /// <summary>The record files of a slot set: one for each slot a single run may hold, the first also for both.</summary>
    internal static IReadOnlyList<string> PathsFor(IReadOnlyList<string> slotNames) =>
        slotNames.Select(name => PathFor([name])).ToArray();

    /// <summary>The first live holder any of <paramref name="paths"/> names, or null.</summary>
    internal static PanGlossSlotHolder? ReadAny(IReadOnlyList<string> paths) =>
        paths.Select(path => Read(path)).FirstOrDefault(holder => holder is not null);

    private const int ReplaceAttempts = 10;
    private static readonly TimeSpan ReplaceRetryDelay = TimeSpan.FromMilliseconds(20);

    /// <summary>Records the current process as the holder. Nothing here may fail the work that holds the slots.</summary>
    internal static void Record(string path, string purpose, string projectPath)
    {
        try
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
            ForCurrentProcess(purpose, projectPath, DateTime.UtcNow).Write(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Trace.TraceWarning("PanGloss slot holder record not written: {0}", exception.Message);
        }
    }

    /// <summary>Describes the current process as a holder for <paramref name="purpose"/>.</summary>
    internal static PanGlossSlotHolder ForCurrentProcess(string purpose, string projectPath, DateTime nowUtc)
    {
        using var self = Process.GetCurrentProcess();
        return new PanGlossSlotHolder(Environment.ProcessId, self.StartTime.ToUniversalTime(),
            MotifProductVersion.BuildSourceSha ?? MotifProductVersion.CurrentText, purpose, projectPath, nowUtc);
    }

    /// <summary>Writes the record, replacing any earlier one. A failure to write never blocks the work.</summary>
    internal void Write(string path, Action? beforeRetry = null)
    {
        var temporary = path + "." + Environment.ProcessId + ".tmp";
        try
        {
            var bounded = this with
            {
                SourceSha = Cap(SourceSha), Purpose = Cap(Purpose), ProjectPath = Cap(ProjectPath),
            };
            File.WriteAllText(temporary, JsonSerializer.Serialize(bounded));
            // An open reader blocks the replace on Windows for the moment it reads, so retry a few times.
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temporary, path, overwrite: true);
                    break;
                }
                catch (Exception exception) when (attempt < ReplaceAttempts
                    && exception is IOException or UnauthorizedAccessException)
                {
                    beforeRetry?.Invoke();
                    Thread.Sleep(ReplaceRetryDelay);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("PanGloss slot holder record not written: {0}", exception.Message);
            try { File.Delete(temporary); }
            catch (Exception leftover) when (leftover is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Deletes the record only if this process wrote it, so a successor's record survives. A delete that fails is
    /// reported through <paramref name="report"/>, and the record is emptied so it cannot name this process as a holder.
    /// </summary>
    internal static void Delete(string path, int pid, Action<string>? report = null)
    {
        try
        {
            if (Read(path, includeStale: true) is { } held && held.Pid != pid) return;
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            var emptied = false;
            try
            {
                File.WriteAllBytes(path, []);
                emptied = true;
            }
            catch (Exception emptyFailure) when (emptyFailure is IOException or UnauthorizedAccessException) { }
            var line = "PanGloss slot holder record not deleted" + (emptied ? " (emptied instead): " : ": ") + exception.Message;
            if (report is null) Trace.TraceWarning(line);
            else report(line);
        }
    }

    /// <summary>The live holder's record, or null when there is none, it is unreadable or it is stale.</summary>
    internal static PanGlossSlotHolder? Read(string path, bool includeStale = false,
        Func<int, DateTime?>? processStart = null)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxRecordBytes) return null;
            // FileShare.Delete lets a holder replace or delete the record while a waiter reads it.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var text = new StreamReader(stream);
            var record = JsonSerializer.Deserialize<PanGlossSlotHolder>(text.ReadToEnd());
            if (record is null || record.SourceSha is null || record.Purpose is null || record.ProjectPath is null)
                return null;
            return includeStale || !record.IsStale(processStart) ? record : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether the recorded process is gone, or is a different process that reused its pid.</summary>
    /// <param name="processStart">Where a process started, or null if it is not running; defaults to the real process table.</param>
    internal bool IsStale(Func<int, DateTime?>? processStart = null)
    {
        var started = (processStart ?? ReadProcessStart)(Pid);
        return started is null || (started.Value - ProcessStartUtc).Duration() > StartTolerance;
    }

    /// <summary>How many whole seconds the holder has held the slot as of <paramref name="nowUtc"/>.</summary>
    internal long HeldSeconds(DateTime nowUtc) => Math.Max(0, (long)(nowUtc - TakenUtc).TotalSeconds);

    /// <summary>The holder's identifying fields without its elapsed age.</summary>
    internal string DescribeIdentity()
    {
        var project = ProjectPath.Length == 0 ? "" : $"project {ProjectPath}, ";
        return string.Create(CultureInfo.InvariantCulture,
            $"pid {Pid}, {Purpose}, {project}motif {SourceSha}");
    }

    /// <summary>One line naming the holder, for a waiter's notice or refusal.</summary>
    internal string Describe(DateTime nowUtc) =>
        string.Create(CultureInfo.InvariantCulture, $"{DescribeIdentity()}, held {HeldSeconds(nowUtc)} s");

    /// <summary>A project's name: its file name without folders or the FieldWorks extension.</summary>
    internal static string ProjectName(string project)
    {
        var name = project[(project.LastIndexOfAny(['/', '\\']) + 1)..];
        return name.EndsWith(".fwdata", StringComparison.OrdinalIgnoreCase) ? name[..^".fwdata".Length] : name;
    }

    private static string Cap(string value) =>
        value.Length <= MaxFieldLength ? value : value[..MaxFieldLength];

    private static DateTime? ReadProcessStart(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : process.StartTime.ToUniversalTime();
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }
}
