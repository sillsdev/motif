using SIL.Motif.Host;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;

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
        using (var connection = database.OpenConnection()) dataSource = MachineScope.FullPath(connection.DataSource);
        var owner = MachineScope.Lock(LockKind.ParseLease, dataSource);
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

    /// <summary>Runs after a failed lock attempt in <see cref="TryAcquireWithin"/>, before waiting for the next attempt.</summary>
    internal static readonly TestHook<Action> WaitAttemptHook = new();

    /// <summary>Takes the lease, waiting up to <paramref name="patience"/> for a holder that is about to hand it over.</summary>
    /// <remarks>A queued job's own enqueuer releases its lease just after the job becomes visible; the worker waits that out.</remarks>
    public static ProjectParseLease? TryAcquireWithin(MotifDatabase database, TimeSpan patience, CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + patience;
        while (true)
        {
            if (TryAcquire(database) is { } lease) return lease;
            if (DateTime.UtcNow >= deadline) return null;
            WaitAttemptHook.Value?.Invoke();
            if (cancellationToken.WaitHandle.WaitOne(50)) return null;
        }
    }

    /// <summary>How long a queued acquire waits for the project parse lease before giving up; a cancelled token ends the wait early.</summary>
    internal static readonly TestHook<TimeSpan?> QueuePatience = new();

    /// <summary>Takes the lease for a read that queues behind the parse that holds it, up to <see cref="QueuePatience"/>.</summary>
    public static ProjectParseLease? TryAcquireQueued(MotifDatabase database, CancellationToken cancellationToken = default) =>
        TryAcquireWithin(database, QueuePatience.Value ?? TimeSpan.FromSeconds(120), cancellationToken);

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
        var comparison = HostPaths.Comparison;
        if (!string.Equals(MachineScope.FullPath(connection.DataSource), _dataSource, comparison))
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
