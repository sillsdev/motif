using SIL.Motif.Host.Platform;

namespace SIL.Motif.Host.LcmUtils;

/// <summary>Keys an existing file by its filesystem identity across alternate names, for the project's startup lock name.</summary>
internal readonly record struct ProjectFileIdentity(ulong Volume, ulong Low, ulong High = 0, string? CanonicalPath = null)
{
    internal string MutexName => CanonicalPath is null
        ? MachineScope.ProjectStartup("Motif.PS.", $"{Volume:X16}.{Low:X16}.{High:X16}")
        : MachineScope.ProjectStartup("Motif.PP.", CanonicalPath);

    internal static ProjectFileIdentity? Read(string path) =>
        FileIdentity.Read(path, pathFallback: true) is { } id ? new(id.Volume, id.Index, id.IndexHigh, id.CanonicalPath) : null;
}
