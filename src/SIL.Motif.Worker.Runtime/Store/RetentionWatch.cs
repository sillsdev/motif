namespace SIL.Motif.Worker.Store;

/// <summary>Notices a newly retained Assessment source or run, so the cap is enforced when one arrives.</summary>
/// <remarks>
/// It lists only the top level of <c>assessment-sources</c> and <c>assessment-runs</c> and remembers the names it saw;
/// the first look seeds the set, because the startup sweep already covers what was there. A watch sweep runs at most
/// once per <see cref="MinimumGap"/>, and names count as seen only once <see cref="Completed"/> says the sweep finished,
/// so a sweep that threw or was cancelled is tried again.
/// </remarks>
internal sealed class RetentionWatch(TimeProvider? clock = null)
{
    /// <summary>The least time between two watch sweeps; each one rereads every live store.</summary>
    internal static readonly TimeSpan MinimumGap = TimeSpan.FromMinutes(15);

    private static readonly string[] Families = ["assessment-sources", "assessment-runs"];
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private HashSet<string>? _seen;
    private HashSet<string>? _candidate;
    private DateTimeOffset? _lastAttempt;

    /// <summary>The over-budget state last logged, so an unchanged state is not logged again.</summary>
    internal string? LastReported { get; set; }

    /// <summary>True when an entry has appeared since the last finished sweep and the gap since the last attempt has passed.</summary>
    internal bool Due(string root)
    {
        var current = new HashSet<string>(StringComparer.Ordinal);
        foreach (var family in Families)
        {
            var directory = Path.Combine(root, family);
            if (!Directory.Exists(directory)) continue;
            try
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    var name = Path.GetFileName(path);
                    // A staging folder or a sidecar is not a retained entry yet.
                    if (name.StartsWith(".tmp-", StringComparison.Ordinal) ||
                        name.EndsWith(".owner", StringComparison.Ordinal) || name.EndsWith(".prune", StringComparison.Ordinal))
                        continue;
                    current.Add(family + "/" + name);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        if (_seen is null)
        {
            _seen = current;
            return false;
        }
        if (!current.Any(name => !_seen.Contains(name))) return false;
        if (_lastAttempt is { } last && _clock.GetUtcNow() - last < MinimumGap) return false;
        _candidate = current;
        _lastAttempt = _clock.GetUtcNow();
        return true;
    }

    /// <summary>Records that the sweep that <see cref="Due"/> asked for finished.</summary>
    internal void Completed()
    {
        if (_candidate is not null) _seen = _candidate;
        _candidate = null;
    }
}
