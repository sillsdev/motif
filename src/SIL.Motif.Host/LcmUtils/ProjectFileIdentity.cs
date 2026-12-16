using SIL.Motif.Host.Platform;

namespace SIL.Motif.Host.LcmUtils;

/// <summary>Keys an existing file by its filesystem identity across alternate names, for the project's startup lock key.</summary>
internal readonly record struct ProjectFileIdentity(ulong Volume, ulong Low, ulong High = 0, string? CanonicalPath = null)
{
    /// <summary>The key every Motif process derives the project's startup lock from; the prefix tells an identity from a path.</summary>
    internal string LockKey => CanonicalPath is null ? $"id:{Volume:X16}.{Low:X16}.{High:X16}" : "path:" + CanonicalPath;

    internal static ProjectFileIdentity? Read(string path) =>
        FileIdentity.Read(path, pathFallback: true) is { } id ? new(id.Volume, id.Index, id.IndexHigh, id.CanonicalPath) : null;
}
