namespace SIL.Motif.Worker.Store;

/// <summary>Notices a newly retained Assessment source or run, so the cap is enforced when one arrives.</summary>
/// <remarks>
/// It lists only the top level of <c>assessment-sources</c> and <c>assessment-runs</c> and remembers the names it saw;
/// the first look seeds the set, because the startup sweep already covers what was there.
/// </remarks>
internal sealed class RetentionWatch
{
    private static readonly string[] Families = ["assessment-sources", "assessment-runs"];
    private HashSet<string>? _seen;

    /// <summary>True when an entry has appeared in either family since the last call.</summary>
    internal bool NewEntry(string root)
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
        var seeded = _seen is not null;
        var added = seeded && current.Any(name => !_seen!.Contains(name));
        _seen = current;
        return added;
    }
}
