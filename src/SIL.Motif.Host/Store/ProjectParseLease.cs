using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Host.Store;

/// <summary>Admits one parse per project store, with a lock outside the store so a read-only store can still take it.</summary>
/// <remarks>
/// The lock is a machine-wide file lock named for the store's path, the way the job-execution lock works. The operating
/// system drops it when its holder exits, so a crashed or killed caller never leaves one behind.
/// </remarks>
public sealed class ProjectParseLease : IDisposable
{
    private readonly string _dataSource;
    private WorkerMutexOwner? _owner;

    private ProjectParseLease(string dataSource, WorkerMutexOwner owner)
    {
        _dataSource = dataSource;
        _owner = owner;
    }

    public static ProjectParseLease? TryAcquire(MotifDatabase database)
    {
        string dataSource;
        using (var connection = database.OpenConnection()) dataSource = Path.GetFullPath(connection.DataSource);
        var owner = WorkerMutexOwner.ForTransientRoot(LockName(dataSource));
        try
        {
            if (!owner.TryAcquire())
            {
                owner.Dispose();
                return null;
            }
        }
        catch
        {
            owner.Dispose();
            throw;
        }
        return new ProjectParseLease(dataSource, owner);
    }

    /// <summary>The machine-wide lock name for a store, so a test can hold the same lock from another process.</summary>
    internal static string LockName(string dataSource) => "Global\\Motif.ParseLease." + LockKey(Path.GetFullPath(dataSource));

    private static string LockKey(string dataSource)
    {
        dataSource = RealPath(dataSource, 0);
        var foldCase = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ||
            (OperatingSystem.IsLinux() && dataSource.StartsWith("/mnt/", StringComparison.Ordinal));
        if (foldCase) dataSource = dataSource.ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dataSource))).ToLowerInvariant();
    }

    /// <summary>The path with every symbolic link in it, ancestors and the file itself, followed.</summary>
    private static string RealPath(string path, int depth)
    {
        if (depth > 32) return path;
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

    /// <summary>Takes the lease, waiting up to <paramref name="patience"/> for a holder that is about to hand it over.</summary>
    /// <remarks>A queued job's own enqueuer releases its lease just after the job becomes visible; the worker waits that out.</remarks>
    public static ProjectParseLease? TryAcquireWithin(MotifDatabase database, TimeSpan patience, CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + patience;
        while (true)
        {
            if (TryAcquire(database) is { } lease) return lease;
            if (DateTime.UtcNow >= deadline || cancellationToken.WaitHandle.WaitOne(50)) return null;
        }
    }

    /// <summary>How long a queued acquire waits for the project parse lease before giving up; a cancelled token ends the wait early.</summary>
    public static TimeSpan QueuePatience { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>Takes the lease for a read that queues behind the parse that holds it, up to <see cref="QueuePatience"/>.</summary>
    public static ProjectParseLease? TryAcquireQueued(MotifDatabase database, CancellationToken cancellationToken = default) =>
        TryAcquireWithin(database, QueuePatience, cancellationToken);

    public static Refusal BusyRefusal() => new(RefusalCodes.ParseAlreadyRunning, FailureReason.Busy,
        "A parse is already running for this project in another Motif window or process. " +
        "Use that window to see its progress or cancel it.");

    /// <summary>The refusal for a queued acquire that gave up: it says how long it waited and where to look.</summary>
    public static Refusal BusyRefusal(TimeSpan waited) => new(RefusalCodes.ParseAlreadyRunning, FailureReason.Busy,
        $"Waited {waited.TotalSeconds:0}s for another parse of this project to finish and it is still running. " +
        "Check it with `jobs list` (or the Motif window that started it), then repeat this call.");

    /// <summary>Checks that this lease is still held and belongs to the connection's project store.</summary>
    public void EnsureHeld(SqliteConnection connection)
    {
        ObjectDisposedException.ThrowIf(_owner is null, this);
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetFullPath(connection.DataSource), _dataSource, comparison))
            throw new InvalidOperationException("The parse lease belongs to another project store.");
    }

    /// <summary>Gives the admission up, as when a queued job takes over the work; disposing afterwards does nothing.</summary>
    public void Release()
    {
        var owner = _owner;
        _owner = null;
        owner?.Dispose();
    }

    public void Dispose() => Release();
}
