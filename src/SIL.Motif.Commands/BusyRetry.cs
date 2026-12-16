using SIL.Motif.Host;
using System;
using System.Threading;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Commands;

/// <summary>Runs a step that another process's SQLite lock may refuse, waiting a bounded time for the lock to clear.</summary>
internal static class BusyRetry
{
    private static readonly int[] DefaultBackoffMilliseconds = [200, 600, 1800];

    /// <summary>The waits between attempts; a test puts a short list in force for one scope.</summary>
    internal static readonly TestHook<int[]> BackoffMilliseconds = new();

    /// <summary>The waits in force for this flow: the scope's list, else the shipped one.</summary>
    internal static int[] Backoff => BackoffMilliseconds.Value ?? DefaultBackoffMilliseconds;

    /// <summary>Runs <paramref name="work"/>, retrying only when a BUSY or LOCKED is in the exception chain.</summary>
    internal static void Run(Action work)
    {
        var backoff = Backoff;
        for (var attempt = 0; ; attempt++)
        {
            try { work(); return; }
            catch (Exception exception) when (attempt < backoff.Length && SqliteConnections.IsBusyInChain(exception))
            {
                Thread.Sleep(backoff[attempt]);
            }
        }
    }
}
