using SIL.Motif.Host;
using System.Diagnostics;
using System.Globalization;
using SIL.Motif.Host.Platform;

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
        FwDataPath = MachineScope.FullPath(fwDataPath);
        _holderPath = PathFor(fwDataPath) + HolderSuffix;
    }

    /// <summary>True for the lock file and holder file a lease keeps beside a project (by file name, so a folder so named does not count).</summary>
    public static bool IsLeaseFile(string path) =>
        Path.GetFileName(path).Contains(FileSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The full path of the project this lease covers.</summary>
    public string FwDataPath { get; }

    /// <summary>False once the lease is disposed; a save under a released lease is refused.</summary>
    public bool IsHeld => Volatile.Read(ref _released) == 0;

    /// <summary>Returns the project-adjacent lease path for a FieldWorks project.</summary>
    public static string PathFor(string fwDataPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fwDataPath);
        return MachineScope.FullPath(fwDataPath) + FileSuffix;
    }

    /// <summary>Runs after a failed lock attempt in <see cref="TryAcquire(string, TimeSpan?, CancellationToken)"/>, before waiting for the next attempt.</summary>
    internal static readonly TestHook<Action> WaitAttemptHook = new();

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
                WaitAttemptHook.Value?.Invoke();
                var remaining = limit - deadline.Elapsed;
                if (remaining <= TimeSpan.Zero) return null;
                // A cancelled wait ends at once, so Ctrl+C does not sit out the rest of the bound.
                cancellationToken.WaitHandle.WaitOne(remaining < RetryInterval ? remaining : RetryInterval);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    // The lock file itself cannot be read while held, so the holder names itself in a file beside it.
    private void WriteHolder(string fwDataPath)
    {
        var holderPath = PathFor(fwDataPath) + HolderSuffix;
        var staging = holderPath + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp";
        try
        {
            using var process = Process.GetCurrentProcess();
            File.WriteAllText(staging, process.Id.ToString(CultureInfo.InvariantCulture) + " " + process.ProcessName);
            File.Move(staging, holderPath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try { if (File.Exists(staging)) File.Delete(staging); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }

    public static string? ReadHolder(string fwDataPath)
    {
        var holderPath = PathFor(fwDataPath) + HolderSuffix;
        try
        {
            // FileShare.Delete lets the holder replace or delete its record while a waiter reads it.
            using var stream = new FileStream(holderPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd().Trim();
            if (text.Length == 0) return null;
            var space = text.IndexOf(' ');
            var pidText = space > 0 ? text[..space] : text;
            if (!int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ||
                !IsHolderProcessAlive(pid))
                return null;
            return text;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool IsHolderProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (Exception exception) when (exception is InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return true;
        }
    }

    /// <summary>
    /// Releases the lease and deletes <paramref name="projectFolder"/> only if no non-lease files remain.
    /// On Unix, unlinks the lease files and empty directory while still holding the lock descriptor so a concurrent
    /// acquirer never has its newly opened lock file unlinked; on Windows, where an exclusive open cannot be unlinked,
    /// checks under the lease, disposes the handle, and deletes only if no other acquirer or file arrived.
    /// </summary>
    internal void ReleaseAndRemoveFolderIfEmpty(string projectFolder,
        Action? beforeLockFilesDeleted = null, Action? afterLockFilesDeleted = null)
    {
        if (!IsHeld) return;

        if (HostPlatform.IsWindows)
        {
            try
            {
                var underLease = Directory.EnumerateFileSystemEntries(projectFolder).ToArray();
                if (underLease.Any(entry => !IsLeaseFile(Path.GetFileName(entry)))) return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return;
            }
            finally
            {
                Dispose();
            }

            try
            {
                beforeLockFilesDeleted?.Invoke();
                var entries = Directory.EnumerateFileSystemEntries(projectFolder).ToArray();
                if (entries.Any(entry => !IsLeaseFile(Path.GetFileName(entry)))) return;
                foreach (var file in entries) File.Delete(file);
                afterLockFilesDeleted?.Invoke();
                Directory.Delete(projectFolder, recursive: false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Not empty (another create's files) or still held: leave it.
            }
            return;
        }

        if (Interlocked.Exchange(ref _released, 1) != 0) return;
        try
        {
            beforeLockFilesDeleted?.Invoke();
            var entries = Directory.EnumerateFileSystemEntries(projectFolder).ToArray();
            if (entries.Any(entry => !IsLeaseFile(Path.GetFileName(entry))))
            {
                try { File.Delete(_holderPath); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                return;
            }
            foreach (var file in entries) File.Delete(file);
            afterLockFilesDeleted?.Invoke();
            Directory.Delete(projectFolder, recursive: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Not empty (another create's files arrived): leave it.
        }
        finally
        {
            _stream.Dispose();
        }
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
