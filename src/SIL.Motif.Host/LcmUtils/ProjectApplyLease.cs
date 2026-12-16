using System.Diagnostics;
using System.Globalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Host.LcmUtils;

/// <summary>
/// Excludes pending-Draft writes from an Apply, and admits one Apply at a time across processes.
/// </summary>
/// <remarks>
/// Each of those steps opens the project on its own, so without this a second Apply could read the pending changes,
/// slip between the first one's steps, and reach Finalize after the first had already finalized the same Draft. The
/// lease also keeps a pending change from being saved between authorization and the live mutation. It is an
/// exclusive open of a file beside the project, released when its process ends. The file is never deleted, so
/// two callers never hold locks on two different files of one name.
/// </remarks>
internal sealed class ProjectApplyLease : IDisposable
{
    private const string FileSuffix = ".motif-apply.lock";
    private const string HolderSuffix = ".holder";
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(100);

    private readonly FileStream _stream;

    private readonly string _holderPath;

    private int _released;

    private ProjectApplyLease(FileStream stream, string fwDataPath)
    {
        _stream = stream;
        FwDataPath = Path.GetFullPath(fwDataPath);
        _holderPath = PathFor(fwDataPath) + HolderSuffix;
    }

    /// <summary>True for the lock file and holder file a lease keeps beside a project.</summary>
    public static bool IsLeaseFile(string path) =>
        path.Contains(FileSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The full path of the project this lease covers.</summary>
    public string FwDataPath { get; }

    /// <summary>False once the lease is disposed; a save under a released lease is refused.</summary>
    public bool IsHeld => Volatile.Read(ref _released) == 0;

    /// <summary>Returns the project-adjacent lease path for a FieldWorks project.</summary>
    public static string PathFor(string fwDataPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fwDataPath);
        return Path.GetFullPath(fwDataPath) + FileSuffix;
    }

    /// <summary>Takes the lease, or returns <see langword="null"/> while another caller holds it.</summary>
    public static ProjectApplyLease? TryAcquire(string fwDataPath) => TryAcquire(fwDataPath, wait: null);

    /// <summary>Takes the lease, retrying until <paramref name="wait"/> has passed; returns <see langword="null"/> if another caller still holds it.</summary>
    public static ProjectApplyLease? TryAcquire(string fwDataPath, TimeSpan? wait, CancellationToken cancellationToken = default)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var lease = new ProjectApplyLease(new FileStream(PathFor(fwDataPath), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None), fwDataPath);
                lease.WriteHolder(fwDataPath);
                return lease;
            }
            catch (IOException exception) when (ProjectFileHeldException.IsSharingViolation(exception))
            {
                if (wait is not { } limit || deadline.Elapsed >= limit) return null;
                var remaining = limit - deadline.Elapsed;
                // A cancelled wait ends at once, so Ctrl+C does not sit out the rest of the bound.
                cancellationToken.WaitHandle.WaitOne(remaining < RetryInterval ? remaining : RetryInterval);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    // The lock file itself cannot be read while held, so the holder names itself in a file beside it.
    private void WriteHolder(string fwDataPath)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            var holderPath = PathFor(fwDataPath) + HolderSuffix;
            var staging = holderPath + "." + process.Id.ToString(CultureInfo.InvariantCulture) + ".tmp";
            File.WriteAllText(staging, process.Id.ToString(CultureInfo.InvariantCulture) + " " + process.ProcessName);
            File.Move(staging, holderPath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static string? ReadHolder(string fwDataPath)
    {
        try { return File.ReadAllText(PathFor(fwDataPath) + HolderSuffix).Trim(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static Refusal Busy(string projectPath, bool offerWait = false, TimeSpan? waited = null)
    {
        var holder = ReadHolder(projectPath);
        var detail = new Dictionary<string, string>(StringComparer.Ordinal) { ["fwDataPath"] = projectPath };
        if (holder is { Length: > 0 }) detail["holder"] = holder;
        var message = "Another Apply or pending change is in progress for this project" +
            (holder is { Length: > 0 } ? " (held by process " + holder + ")" : "") + "." +
            (waited is { } w ? " It was still running after " + w.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + " s. " : " ") +
            "Repeat the same command when it finishes" +
            (offerWait ? ", or add --lock-wait-timeout-ms <ms> to wait for it." : ".");
        return new("apply.in-progress", FailureReason.Busy, message, detail);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0) return;
        // Removed while the lock is still held, so a waiter never reads the name of a process that has let go.
        try { File.Delete(_holderPath); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        _stream.Dispose();
    }
}
