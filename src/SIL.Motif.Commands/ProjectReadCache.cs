using SIL.LCModel;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Worker.Baselines;

namespace SIL.Motif.Commands;

/// <summary>Projects saved facts without taking ownership of the original project or published Baseline.</summary>
internal static class ProjectReadCache
{
    /// <summary>Uses the matching Baseline, or a consistent saved-project copy when the source has changed.</summary>
    internal static T ReadCurrent<T>(ProjectLocator project, BaselineRecord? baseline,
        long liveLastWriteTicks, Func<LcmCache, long, T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (baseline is not null && File.Exists(baseline.FwDataPath) &&
            liveLastWriteTicks == baseline.SourceLastWriteUtc.UtcDateTime.Ticks)
        {
            using var reader = BaselineReadCache.Open(baseline.FwDataPath);
            return action(reader.Cache, liveLastWriteTicks);
        }
        return ReadSaved(project, (copy, cache) => action(cache, copy.SourceLastWriteUtc.UtcDateTime.Ticks));
    }

    /// <summary>Where private scratch copies are made; tests set it for their own async flow only, to see that none is left behind.</summary>
    internal static string? ScratchRoot
    {
        get => _scratchRoot.Value;
        set => _scratchRoot.Value = value;
    }

    private static readonly AsyncLocal<string?> _scratchRoot = new();

    /// <summary>Reads one complete saved file through its private scratch copy, retaining that save's timestamp.</summary>
    internal static T ReadSaved<T>(ProjectLocator project, Func<SavedProjectFilesCopy, LcmCache, T> action)
    {
        using var saved = new SavedProjectRead(project);
        return saved.Read(action);
    }
}
