using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The right to build one parse index: an OS-held lock beside it, so a dead holder frees it by dying, and a small holder file that says
/// who has it, how far it is, and who waits. The waiter reads the holder file to tell its user what it waits for.
/// </summary>
internal sealed record BuildWaiting(TimeSpan NoticeEvery, TimeSpan PollEvery, bool NoWait = false)
{
    /// <summary>A notice every 30 s, the lock tried twice a second.</summary>
    public static BuildWaiting Default { get; } = new(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(500));
}

internal sealed class BuildLock : IDisposable
{
    private readonly FileStream _lock;
    private readonly string _holderPath;
    private readonly Holder _holder;
    private DateTime _lastWrite = DateTime.MinValue;

    private BuildLock(FileStream lockStream, string holderPath, Holder holder)
    {
        _lock = lockStream;
        _holderPath = holderPath;
        _holder = holder;
    }

    /// <summary>What a holder publishes to the queries that wait for it.</summary>
    internal sealed record Holder(int Pid, string Command, string? Project, string Grammar, DateTime StartedAt, int Done, int Total, DateTime ReportedAt);

    /// <summary>Records how far the build is, at most about every two seconds.</summary>
    public void Progress(int done, int total)
    {
        if (done < total && DateTime.UtcNow - _lastWrite < TimeSpan.FromSeconds(2)) return;
        Publish(_holder with { Done = done, Total = total, ReportedAt = DateTime.UtcNow });
    }

    private void Publish(Holder holder)
    {
        _lastWrite = DateTime.UtcNow;
        try
        {
            var temporary = _holderPath + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(holder));
            File.Move(temporary, _holderPath, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Waits for the lock as long as <paramref name="waiting"/> allows, or not at all when told not to wait; the caller's token ends the wait. A holder that died freed the OS lock, so it is taken
    /// over, and the notice says so. Null when the folder will not let a lock file be made, and the build then goes ahead without one.
    /// </summary>
    public static BuildLock? Acquire(string indexPath, string grammarPath, string? project, int total, Action<string> notice, BuildWaiting waiting,
        CancellationToken cancellationToken)
    {
        var lockPath = indexPath + ".lock";
        var holderPath = indexPath + ".holder";
        var ticket = indexPath + ".wait." + Environment.ProcessId;
        var nextNotice = DateTime.MinValue;
        var clock = SIL.Motif.Host.Timing.TimingLanes.Current.Clock;
        var waitStart = clock.GetTimestamp();
        var waiter = PanGlossSlotWait.Waiter;
        // As for a parser slot: a caller's own --wait-timeout-ms replaces the default.
        var given = PanGlossSlotWait.Current?.Allowance;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    var previous = ReadHolder(holderPath);
                    if (previous is not null && previous.Pid != Environment.ProcessId && !IsAlive(previous))
                        notice($"taking over the parse index build: pid {previous.Pid} ({previous.Command}) held it and is gone");
                    var holder = new Holder(Environment.ProcessId, Command(), project, grammarPath, DateTime.UtcNow, 0, total, DateTime.UtcNow);
                    var acquired = new BuildLock(stream, holderPath, holder);
                    acquired.Publish(holder);
                    given?.Spend(clock.GetElapsedTime(waitStart));
                    return acquired;
                }
                catch (IOException exception) when (IsLockHeld(exception))
                {
                    var seen = ReadLiveHolder(holderPath);
                    if (waiting.NoWait) throw Busy("another query is building this parse index and --no-wait was given", seen, indexPath);
                    if (!File.Exists(ticket)) { try { File.WriteAllText(ticket, ""); } catch (Exception write) when (write is IOException or UnauthorizedAccessException) { } }
                    if (DateTime.UtcNow >= nextNotice)
                    {
                        notice(WaitingNotice(ReadLiveHolder(holderPath), indexPath));
                        nextNotice = DateTime.UtcNow + waiting.NoticeEvery;
                    }
                    var waited = clock.GetElapsedTime(waitStart);
                    if (waited >= (given?.Left ?? PanGlossSlotWait.PatienceOf(waiter)))
                        throw Busy(string.Create(CultureInfo.InvariantCulture,
                                $"another query was still building this parse index after {waited.TotalSeconds:0} s"),
                            ReadLiveHolder(holderPath), indexPath,
                            ". " + PanGlossSlotsBusyException.Advice(given is not null, waiter));
                    Thread.Sleep(waiting.PollEvery);
                }
                catch (IOException exception)
                {
                    throw new RealizesIndexException($"the parse index lock {Path.GetFileName(lockPath)} could not be taken: {exception.Message}");
                }
                catch (UnauthorizedAccessException) { return null; }
            }
        }
        finally
        {
            try { File.Delete(ticket); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static SIL.Motif.Contract.Query.QueryRefusalException Busy(string reason, Holder? holder, string indexPath,
        string advice = "") =>
        new(new SIL.Motif.Contract.Commands.Refusal(SIL.Motif.Contract.Commands.RefusalCodes.QueryParseIndexBusy, SIL.Motif.Contract.Responses.FailureReason.Refused,
            reason + ": " + HolderText(holder) + advice,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["index"] = Path.GetFileName(indexPath) }));

    private static string HolderText(Holder? holder)
    {
        if (holder is null) return "the holder has not said who it is";
        var project = holder.Project is null ? "" : $", project {PanGlossSlotHolder.ProjectName(holder.Project)}";
        var progress = holder.Total > 0
            ? $"{holder.Done} of {holder.Total} word types parsed, last reported {(DateTime.UtcNow - holder.ReportedAt).TotalSeconds:0} s ago"
            : "progress not reported yet";
        return $"pid {holder.Pid} ({holder.Command}){project}, started {holder.StartedAt:u}, running {(DateTime.UtcNow - holder.StartedAt):d\\.hh\\:mm\\:ss}, {progress}";
    }

    internal static string WaitingNotice(Holder? holder, string indexPath)
    {
        var (position, waiting) = Queue(indexPath);
        var place = $"you are waiting {position} of {waiting}";
        if (holder is null) return $"another query is building this parse index; waiting for it ({place})";
        return $"another query is building this parse index; waiting for it: {HolderText(holder)}; {place}";
    }

    // Tickets are informational: the OS lock decides who builds next, but the earliest ticket is the one to expect.
    private static (int Position, int Waiting) Queue(string indexPath)
    {
        var directory = Path.GetDirectoryName(indexPath)!;
        var mine = Path.GetFileName(indexPath) + ".wait." + Environment.ProcessId;
        var live = new List<(DateTime Created, int Pid)>();
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles(Path.GetFileName(indexPath) + ".wait.*"))
            {
                if (!int.TryParse(file.Name[(file.Name.LastIndexOf('.') + 1)..], out var pid)) continue;
                if (file.Name != mine && !IsAlive(pid)) { try { file.Delete(); } catch (IOException) { } continue; }
                live.Add((file.CreationTimeUtc, pid));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        live.Sort();
        var at = live.FindIndex(entry => entry.Pid == Environment.ProcessId);
        return (at < 0 ? live.Count + 1 : at + 1, Math.Max(live.Count, at < 0 ? live.Count + 1 : 1));
    }

    private static string Command() => KindOfRun(Environment.GetCommandLineArgs());

    /// <summary>The program and verb of a run, without its options, words or paths.</summary>
    internal static string KindOfRun(IReadOnlyList<string> arguments)
    {
        var program = Path.GetFileNameWithoutExtension(arguments[0]);
        return arguments.Count > 1 && arguments[1].All(character => char.IsAsciiLetter(character) || character == '-') &&
               !arguments[1].StartsWith('-')
            ? program + " " + arguments[1]
            : program;
    }

    private static Holder? ReadHolder(string path)
    {
        try { return JsonSerializer.Deserialize<Holder>(File.ReadAllText(path)); }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    // A crashed holder's file names a process that is gone: it says nothing.
    private static Holder? ReadLiveHolder(string path) => ReadHolder(path) is { } holder && IsAlive(holder) ? holder : null;

    private static bool IsAlive(Holder holder) => IsAlive(holder.Pid);

    internal static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception) { return true; }
    }

    /// <summary>
    /// True for the error a lock held by another process gives: a sharing or lock violation on Windows (32, 33), the would-block
    /// error from flock on Unix. Any other failure (a missing folder, a read-only one, a full disk) is not a wait.
    /// </summary>
    internal static bool IsLockHeld(IOException exception) =>
        HostPlatform.IsWindows ? (exception.HResult & 0xFFFF) is 32 or 33 : exception.HResult is 11 or 35;

    /// <summary>True when nobody holds the lock file, so it may be deleted.</summary>
    internal static bool IsFree(string lockPath)
    {
        try
        {
            using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            return true;
        }
        catch (IOException exception) when (IsLockHeld(exception)) { return false; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Says the build is over, then releases the lock.</summary>
    public void Dispose()
    {
        try { File.Delete(_holderPath); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        _lock.Dispose();
    }
}
