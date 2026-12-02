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
        var directory = Path.GetDirectoryName(dataSource) ?? "";
        if (Directory.Exists(directory) && new DirectoryInfo(directory).ResolveLinkTarget(true) is { } target)
            dataSource = Path.Combine(target.FullName, Path.GetFileName(dataSource));
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) dataSource = dataSource.ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dataSource))).ToLowerInvariant();
    }

    public static Refusal BusyRefusal() => new(RefusalCodes.ParseAlreadyRunning, FailureReason.Busy,
        "A parse is already running for this project in another Motif window or process. " +
        "Use that window to see its progress or cancel it.");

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
