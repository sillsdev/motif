using System.Diagnostics;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Host.LcmUtils;

/// <summary>Excludes a Source index read from LibLCM startup on the same project across Motif processes.</summary>
/// <remarks>Release before loading a private copy or indexing its contents.</remarks>
internal sealed class ProjectStartupGate : IDisposable
{
    internal static readonly AsyncLocal<Action?> WaitingForWorkerRead = new();
    private static readonly TimeSpan WaitBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan MarkerBudget = TimeSpan.FromSeconds(1);

    private readonly WorkerMutexOwner _gate;
    private readonly WorkerMutexOwner? _holderMarker;

    private ProjectStartupGate(WorkerMutexOwner gate, WorkerMutexOwner? holderMarker)
    {
        _gate = gate;
        _holderMarker = holderMarker;
    }

    internal static ProjectStartupGate? Enter(string projectPath, CancellationToken cancellationToken = default,
        bool sourceIndex = false, bool waitForAvailability = true, TimeSpan? waitBudget = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ProjectFileIdentity.Read(projectPath) is not { } identity) return null;
        var key = identity.LockKey;
        var gate = MachineScope.Lock(LockKind.ProjectStartup, key);
        WorkerMutexOwner? marker = null;
        var acquired = false;
        try
        {
            acquired = waitForAvailability ? WaitForGate(gate, waitBudget ?? WaitBudget, cancellationToken) : gate.TryAcquire();
            cancellationToken.ThrowIfCancellationRequested();
            if (!acquired) throw new ProjectStartupBusyException(projectPath, ReadHolderKind(key));
            if (ProjectFileIdentity.Read(projectPath) != identity)
                throw new ProjectStartupBusyException(projectPath, null, fileChanged: true);

            // The marker lock held for the gate's lifetime identifies the current holder across processes.
            marker = HoldMarker(key, sourceIndex);
            return new ProjectStartupGate(gate, marker);
        }
        catch
        {
            marker?.Dispose();
            try { if (acquired) gate.Release(); }
            finally { gate.Dispose(); }
            throw;
        }
    }

    private static WorkerMutexOwner? HoldMarker(string key, bool sourceIndex)
    {
        var marker = MachineScope.Lock(sourceIndex ? LockKind.ProjectStartupIndexing : LockKind.ProjectStartupOpening, key);
        // A waiter probing the marker holds it for an instant, so a brief wait keeps the holder identifiable.
        if (PollAcquire(marker, MarkerBudget, CancellationToken.None)) return marker;
        marker.Dispose();
        return null;
    }

    private static bool WaitForGate(WorkerMutexOwner gate, TimeSpan budget, CancellationToken cancellationToken)
    {
        if (gate.TryAcquire()) return true;
        WaitingForWorkerRead.Value?.Invoke();
        return PollAcquire(gate, budget, cancellationToken);
    }

    private static bool PollAcquire(WorkerMutexOwner owner, TimeSpan budget, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (owner.TryAcquire()) return true;
            var remaining = budget - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) return false;
            // A file lock has no timed wait, so the loop polls and cancellation is noticed at each poll.
            Thread.Sleep(remaining < PollInterval ? remaining : PollInterval);
        }
    }

    private static string? ReadHolderKind(string key)
    {
        try
        {
            if (IsHeld(LockKind.ProjectStartupIndexing, key)) return "The Source index worker";
            if (IsHeld(LockKind.ProjectStartupOpening, key)) return "Another Motif project opener";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static bool IsHeld(LockKind marker, string key)
    {
        using var probe = MachineScope.Lock(marker, key);
        return !probe.TryAcquire();
    }

    public void Dispose()
    {
        try { _holderMarker?.Dispose(); }
        finally
        {
            try { _gate.Release(); }
            finally { _gate.Dispose(); }
        }
    }
}
