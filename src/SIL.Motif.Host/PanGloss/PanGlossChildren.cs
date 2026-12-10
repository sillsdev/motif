namespace SIL.Motif.Host.PanGloss;

/// <summary>The PanGloss children this process has running, so a forced exit can kill them rather than orphan them.</summary>
public static class PanGlossChildren
{
    private static readonly HashSet<PanGlossChildProcess> Live = [];

    internal static IDisposable Track(PanGlossChildProcess process)
    {
        lock (Live) Live.Add(process);
        return new Release(process);
    }

    /// <summary>Kills the process tree of every running child; the caller is about to exit.</summary>
    public static void KillAll()
    {
        PanGlossChildProcess[] children;
        lock (Live) children = [.. Live];
        foreach (var child in children)
        {
            try { child.KillProcessTree(); }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or ObjectDisposedException) { }
        }
    }

    private sealed class Release(PanGlossChildProcess process) : IDisposable
    {
        public void Dispose() { lock (Live) Live.Remove(process); }
    }
}
