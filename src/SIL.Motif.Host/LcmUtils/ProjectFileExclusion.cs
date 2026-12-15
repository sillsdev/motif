namespace SIL.Motif.Host.LcmUtils;

/// <summary>Runs a step that rewrites a project's file while no other Motif process starts LibLCM or a scratch copy on it.</summary>
internal static class ProjectFileExclusion
{
    /// <summary>
    /// Runs <paramref name="act"/> holding the project's startup gate. The gate is keyed by the file's identity, which a file
    /// swap changes, so the Apply lease is the exclusion that holds across the swap.
    /// </summary>
    /// <exception cref="ProjectStartupBusyException">Another process holds the gate.</exception>
    public static T Run<T>(string fwDataPath, Func<T> act)
    {
        ArgumentNullException.ThrowIfNull(act);
        using var gate = ProjectStartupGate.Enter(fwDataPath, waitForAvailability: false);
        return act();
    }
}
